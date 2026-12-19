using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyTgBot;

public class GeminiIntentService : IIntentService
{
    private string? _lastWorkingModel;
    private DateTime _lastModelCheck = DateTime.MinValue;
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly DummyIntentService _fastFallback = new();

    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    private List<string>? _availableModels;
    private DateTime _modelsCheckedAt;
    private readonly SemaphoreSlim _modelsLock = new(1, 1);

    // Предпочтительный порядок моделей (будут пробоваться первыми, если доступны)
    private static readonly string[] PreferredModelOrder =
    {
        "gemini-3.8-flash",
        "gemini-3.5-flash-lite",
        "gemini-3.6-flash",
        "gemini-flash-latest",
        "gemini-3.1-flash-lite",
        "gemini-2.5-flash",          // на всякий случай, если ещё живёт
        "gemini-2.5-flash-lite"
    };

    public GeminiIntentService(HttpClient httpClient, string apiKey)
    {
        _httpClient = httpClient;
        _apiKey = apiKey;
    }

    public async Task<IntentResult> AnalyzeMessageAsync(
        string userMessage,
        List<(string Role, string Message)> context,
        int userOffsetMinutes, CancellationToken cancellationToken = default)
    {
        // 1. Быстрый локальный перехват
        var fastResult = await _fastFallback.AnalyzeMessageAsync(userMessage, context, userOffsetMinutes, cancellationToken);
        if (fastResult.Intent != UserIntent.Chat)
            return fastResult;

        // 2. Получаем (или берём из кэша) список моделей
        var models = await GetAvailableModelsAsync(cancellationToken);
        if (models.Count == 0)
        {
            Console.WriteLine("[Gemini] Не удалось получить список моделей");
            return FallbackMessage("Не удалось связаться с ИИ. Попробуй формат `15м Текст`.");
        }

        var systemInstruction = IntentPrompt(userOffsetMinutes);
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
                            @enum = Enum.GetNames<UserIntent>()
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

        var recent = _lastWorkingModel;
        var candidates = recent != null && models.Contains(recent) &&
            (DateTime.UtcNow - _lastModelCheck) < TimeSpan.FromMinutes(30)
            ? new[] { recent }.Concat(models.Where(m => m != recent))
            : models;
        foreach (var model in candidates.Take(3))
        {
            var result = await TryGenerateWithModelAsync(model, requestBody, userOffsetMinutes, cancellationToken);
            if (result != null)
            {
                _lastWorkingModel = model;
                _lastModelCheck = DateTime.UtcNow;
                return result;
            }
        }

        return FallbackMessage("Все доступные модели ИИ сейчас недоступны. Попробуй позже или используй формат `15м Текст`.");
    }

    private async Task<List<string>> GetAvailableModelsAsync(CancellationToken cancellationToken)
    {
        if (_availableModels != null && DateTime.UtcNow - _modelsCheckedAt < TimeSpan.FromMinutes(15))
            return _availableModels;

        await _modelsLock.WaitAsync(cancellationToken);
        try
        {
            if (_availableModels != null && DateTime.UtcNow - _modelsCheckedAt < TimeSpan.FromMinutes(15))
                return _availableModels;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/models?pageSize=100");
                request.Headers.Add("x-goog-api-key", _apiKey);
                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    Console.Error.WriteLine($"[Gemini] Models HTTP {(int)response.StatusCode}");
                    return [];
                }

                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                var models = new List<string>();

                if (doc.RootElement.TryGetProperty("models", out var modelsArray))
                {
                    foreach (var m in modelsArray.EnumerateArray())
                    {
                        if (!m.TryGetProperty("name", out var nameProp)) continue;
                        var fullName = nameProp.GetString();
                        if (string.IsNullOrEmpty(fullName)) continue;

                        // Проверяем поддержку generateContent
                        bool supportsGenerate = false;
                        if (m.TryGetProperty("supportedGenerationMethods", out var methods))
                        {
                            foreach (var method in methods.EnumerateArray())
                            {
                                if (method.GetString()?.Equals("generateContent", StringComparison.OrdinalIgnoreCase) == true)
                                {
                                    supportsGenerate = true;
                                    break;
                                }
                            }
                        }

                        if (!supportsGenerate) continue;

                        // Берём короткое имя (без "models/")
                        var shortName = fullName.StartsWith("models/") ? fullName[7..] : fullName;
                        models.Add(shortName);
                    }
                }

                // Сортируем: сначала предпочтительные
                var ordered = PreferredModelOrder
                    .Where(p => models.Contains(p, StringComparer.OrdinalIgnoreCase))
                    .ToList();

                // Добавляем остальные flash/lite
                ordered.AddRange(models
                    .Where(m => !ordered.Contains(m, StringComparer.OrdinalIgnoreCase) &&
                                (m.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
                                 m.Contains("lite", StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(m => m));

                // Если совсем ничего — берём хоть что-то
                if (ordered.Count == 0)
                    ordered = models.Take(5).ToList();

                if (ordered.Count != 0)
                {
                    _modelsCheckedAt = DateTime.UtcNow;
                    _availableModels = ordered;
                }
                return ordered;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Gemini] Models: {ex.GetType().Name}");
                return [];
            }
        }
        finally
        {
            _modelsLock.Release();
        }
    }

    private async Task<IntentResult?> TryGenerateWithModelAsync(string model, object requestBody, int userOffsetMinutes, CancellationToken cancellationToken)
    {
        const int maxRetries = 2;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    $"{BaseUrl}/models/{Uri.EscapeDataString(model)}:generateContent") { Content = JsonContent.Create(requestBody) };
                request.Headers.Add("x-goog-api-key", _apiKey);
                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable ||
                    response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    Console.WriteLine($"[Gemini] {model} → {response.StatusCode} (попытка {attempt}/{maxRetries})");
                    if (attempt < maxRetries)
                    {
                        await Task.Delay(1500 * attempt, cancellationToken);
                        continue;
                    }
                    return null; // переходим к следующей модели
                }

                if (!response.IsSuccessStatusCode)
                {
                    Console.Error.WriteLine($"[Gemini] Generate HTTP {(int)response.StatusCode}");
                    return null;
                }

                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);

                if (!doc.RootElement.TryGetProperty("candidates", out var candidates) ||
                    candidates.GetArrayLength() == 0)
                {
                    Console.WriteLine($"[Gemini] {model} вернул пустой candidates");
                    return null;
                }

                var jsonText = candidates[0]
                    .GetProperty("content")
                    .GetProperty("parts")[0]
                    .GetProperty("text")
                    .GetString();

                if (string.IsNullOrWhiteSpace(jsonText))
                    return null;

                return ParseIntent(jsonText, userOffsetMinutes);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Gemini] Generate: {ex.GetType().Name}");
                if (attempt == maxRetries) return null;
            }
        }

        return null;
    }

    private IntentResult FallbackMessage(string message) =>
        new(UserIntent.Chat, null, null, null, message);

    private record GeminiIntentDto(
        [property: JsonPropertyName("intent")] string Intent,
        [property: JsonPropertyName("taskText")] string? TaskText,
        [property: JsonPropertyName("remindAtLocal")] string? RemindAtLocal,
        [property: JsonPropertyName("newOffsetMinutes")] int? NewOffsetMinutes,
        [property: JsonPropertyName("replyMessage")] string? ReplyMessage
    );
    internal static string IntentPrompt(int userOffsetMinutes)
    {
        var userLocalNow = DateTime.UtcNow.AddMinutes(userOffsetMinutes);

        string systemInstruction =
            $"Ты умный ассистент-планировщик в Telegram.\n" +
            $"Текущее локальное время пользователя: {userLocalNow:yyyy-MM-dd HH:mm} (день недели: {userLocalNow.DayOfWeek}).\n" +
            $"Смещение часового пояса пользователя от UTC: {userOffsetMinutes} минут.\n\n" +
            "Выбирай действие только по последнему сообщению пользователя. История нужна для контекста. " +
            "Для вопроса о состоянии, температуре или ходе печати выбери PrinterStatus. Только для прямой просьбы сейчас поставить печать на паузу, продолжить или отменить — PausePrint, ResumePrint или CancelPrint. " +
            "Вопрос о том, как это сделать, отрицание, цитата, гипотеза или обсуждение команды не являются просьбой её выполнить. При сомнении выбери Chat и уточни. " +
            "Если просят снимок камеры печати, выбери PrinterPhoto. Для выбора файла или запуска новой печати выбери PrintFiles: пользователь сам выбирает и подтверждает файл. Для загрузки файла выбери UploadHelp. " +
            "Для очистки диалога выбери ResetChat. Если просят добавить напоминание без деталей — ReminderHelp, настроить время без указанного времени — TimeHelp. " +
            "Для завершения, удаления, переноса напоминания на 15 или 60 минут выбери CompleteTask, DeleteTask, Snooze15, Snooze60. В taskText скопируй название задачи из запроса пользователя. При неизвестной длительности уточни. " +
            "Не сообщай об успехе действий: результат сообщит бот.\\n" +
            $"Твоя задача — понять намерение пользователя и вернуть строго JSON:\n" +
            $"- Если пользователь просит о чем-то напомнить или создать задачу: intent = 'CreateTask', taskText = суть задачи, remindAtLocal = точное локальное время срабатывания в формате 'yyyy-MM-ddTHH:mm:ss'. Если дата не указана, но время сегодня уже прошло — ставь на завтра.\n" +
            $"- Если просит показать список задач/напоминаний: intent = 'ListTasks'.\n" +
            $"- Если хочет сменить/настроить часовой пояс или говорит сколько у него сейчас времени (например 'у меня сейчас 15:20'): intent = 'SetTimeZone', newOffsetMinutes = вычисленное смещение от UTC ({DateTime.UtcNow:HH:mm} UTC), кратное 15 минутам.\n" +
            $"- Если просит справку/помощь: intent = 'Help'.\n" +
            $"- Если просто общается: intent = 'Chat'.\n" +
            $"В поле replyMessage напиши дружелюбный, краткий ответ на русском языке (если создал задачу — подтверди текст и время).";

        return systemInstruction;
    }

    internal static IntentResult? ParseIntent(string jsonText, int userOffsetMinutes)
    {
        var parsed = JsonSerializer.Deserialize<GeminiIntentDto>(jsonText, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (parsed == null) return null;

        var intentEnum = Enum.GetNames<UserIntent>().Contains(parsed.Intent) && Enum.TryParse<UserIntent>(parsed.Intent, out var res)
            ? res
            : UserIntent.Chat;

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
            parsed.ReplyMessage ?? "Готово."
        );
    }
}
