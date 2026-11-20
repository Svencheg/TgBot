using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyTgBot;

public class GeminiIntentService : IIntentService
{
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly DummyIntentService _fastFallback = new();
    private const string Endpoint = "https://googleapis.com";

    public GeminiIntentService(HttpClient httpClient, string apiKey)
    {
        _httpClient = httpClient;
        _apiKey = apiKey;
    }

    public async Task<IntentResult> AnalyzeMessageAsync(
        string userMessage,
        List<(string Role, string Message)> context,
        int userOffsetMinutes)
    {
        // 1. Быстрый локальный перехват кнопок и строгих команд (не тратим токены и время)
        var fastResult = await _fastFallback.AnalyzeMessageAsync(userMessage, context, userOffsetMinutes);
        if (fastResult.Intent != UserIntent.Chat)
        {
            return fastResult;
        }

        // 2. Если это свободный текст — отправляем в Gemini 2.5 Flash
        var userLocalNow = DateTime.UtcNow.AddMinutes(userOffsetMinutes);

        string systemInstruction =
            $"Ты умный ассистент-планировщик в Telegram.\n" +
            $"Текущее локальное время пользователя: {userLocalNow:yyyy-MM-dd HH:mm} (день недели: {userLocalNow.DayOfWeek}).\n" +
            $"Смещение часового пояса пользователя от UTC: {userOffsetMinutes} минут.\n\n" +
            $"Твоя задача — понять намерение пользователя и вернуть строго JSON:\n" +
            $"- Если пользователь просит о чем-то напомнить или создать задачу: intent = 'CreateTask', taskText = суть задачи, remindAtLocal = точное локальное время срабатывания в формате 'yyyy-MM-ddTHH:mm:ss'. Если дата не указана, но время сегодня уже прошло — ставь на завтра.\n" +
            $"- Если просит показать список задач/напоминаний: intent = 'ListTasks'.\n" +
            $"- Если хочет сменить/настроить часовой пояс или говорит сколько у него сейчас времени (например 'у меня сейчас 15:20'): intent = 'SetTimeZone', newOffsetMinutes = вычисленное смещение от UTC ({DateTime.UtcNow:HH:mm} UTC), кратное 15 минутам.\n" +
            $"- Если просит справку/помощь: intent = 'Help'.\n" +
            $"- Если просто общается: intent = 'Chat'.\n" +
            $"В поле replyMessage напиши дружелюбный, краткий ответ на русском языке (если создал задачу — подтверди текст и время).";

        // Собираем историю диалога (context) + текущее сообщение
        var contents = new List<object>();
        foreach (var (role, msg) in context)
        {
            contents.Add(new
            {
                role = role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "model" : "user",
                parts = new[] { new { text = msg } }
            });
        }
        contents.Add(new
        {
            role = "user",
            parts = new[] { new { text = userMessage } }
        });

        var requestBody = new
        {
            system_instruction = new { parts = new[] { new { text = systemInstruction } } },
            contents,
            generationConfig = new
            {
                temperature = 0.2,
                responseMimeType = "application/json",
                responseSchema = new
                {
                    type = "OBJECT",
                    properties = new
                    {
                        intent = new
                        {
                            type = "STRING",
                            @enum = new[] { "CreateTask", "ListTasks", "SetTimeZone", "Chat", "Help" }
                        },
                        taskText = new { type = "STRING", nullable = true },
                        remindAtLocal = new { type = "STRING", nullable = true },
                        newOffsetMinutes = new { type = "INTEGER", nullable = true },
                        replyMessage = new { type = "STRING" }
                    },
                    required = new[] { "intent", "replyMessage" }
                }
            }
        };

        try
        {
            var response = await _httpClient.PostAsJsonAsync($"{Endpoint}?key={_apiKey}", requestBody);
            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync();
                Console.WriteLine($"[Gemini Error] {response.StatusCode}: {errBody}");
                return new IntentResult(UserIntent.Chat, null, null, null,
                    "Не удалось связаться с ИИ. Попробуй задать напоминание в формате `15м Текст`.");
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            string? jsonText = doc.RootElement
                .GetProperty("candidates")
                .GetProperty("content")
                .GetProperty("parts")
                .GetProperty("text")
                .GetString();

            if (string.IsNullOrWhiteSpace(jsonText))
                throw new Exception("Пустой ответ от Gemini");

            var parsed = JsonSerializer.Deserialize<GeminiIntentDto>(jsonText, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            })!;

            var intentEnum = Enum.TryParse<UserIntent>(parsed.Intent, true, out var res)
                ? res
                : UserIntent.Chat;

            // Переводим локальное время от Gemini обратно в UTC для твоей базы данных
            DateTime? remindAtUtc = null;
            if (intentEnum == UserIntent.CreateTask && DateTime.TryParse(parsed.RemindAtLocal, out var localDt))
            {
                remindAtUtc = DateTime.SpecifyKind(localDt.AddMinutes(-userOffsetMinutes), DateTimeKind.Utc);
            }

            return new IntentResult(
                intentEnum,
                parsed.TaskText,
                remindAtUtc,
                parsed.NewOffsetMinutes,
                parsed.ReplyMessage
            );
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Gemini Exception] {ex.Message}");
            return new IntentResult(UserIntent.Chat, null, null, null,
                "Произошла ошибка при обработке запроса ИИ. Попробуй еще раз или используй `15м Текст`.");
        }
    }

    private record GeminiIntentDto(
        [property: JsonPropertyName("intent")] string Intent,
        [property: JsonPropertyName("taskText")] string? TaskText,
        [property: JsonPropertyName("remindAtLocal")] string? RemindAtLocal,
        [property: JsonPropertyName("newOffsetMinutes")] int? NewOffsetMinutes,
        [property: JsonPropertyName("replyMessage")] string ReplyMessage
    );
}
