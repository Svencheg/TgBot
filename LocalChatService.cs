using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MyTgBot;

public sealed class LocalChatService
{
    private const int MaxChats = 32;
    private const int MaxMessages = 12;
    private const int MaxInputLength = 4000;
    private const int MaxOutputLength = 6000;
    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly string _model;
    private readonly AuthenticationHeaderValue? _authorization;
    // Serialize history updates and requests. This also avoids overloading one local model.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<long, List<ChatMessage>> _histories = new();
    private readonly LinkedList<long> _recency = new();

    public LocalChatService(HttpClient httpClient, string baseUrl, string model, string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !uri.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.Ordinal))
            throw new ArgumentException("Адрес локальной модели должен быть HTTP(S)-адресом API с окончанием /v1.", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("Укажи точный идентификатор локальной модели.", nameof(model));
        if (apiKey?.Any(char.IsControl) == true)
            throw new ArgumentException("Ключ локальной модели содержит недопустимые символы.", nameof(apiKey));

        _httpClient = httpClient;
        _endpoint = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/chat/completions");
        _model = model.Trim();
        if (!string.IsNullOrWhiteSpace(apiKey))
            _authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
    }

    public async Task<string> ReplyAsync(long chatId, string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new LocalChatException("Напиши сообщение для локальной модели.");
        if (text.Length > MaxInputLength)
            throw new LocalChatException($"Сообщение для локальной модели должно быть не длиннее {MaxInputLength} символов.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var token = timeout.Token;
        try
        {
            await _gate.WaitAsync(token);
            try
            {
                var history = _histories.TryGetValue(chatId, out var previous)
                    ? new List<ChatMessage>(previous) : new List<ChatMessage>();
                history.Add(new ChatMessage("user", text.Trim()));

                using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
                {
                    Content = JsonContent.Create(new { model = _model, messages = history, stream = false, max_tokens = 1024 })
                };
                request.Headers.Authorization = _authorization;
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (!response.IsSuccessStatusCode)
                    throw new LocalChatException(response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Сервер локальной модели отклонил доступ. Проверь ключ API.",
                        HttpStatusCode.NotFound => "Сервер не нашёл модель или маршрут. Проверь адрес API и точное имя модели.",
                        HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => "Сервер локальной модели сейчас занят или недоступен.",
                        _ => $"Сервер локальной модели вернул HTTP {(int)response.StatusCode}. Проверь его настройки."
                    });

                using var payload = await ReadResponseAsync(response.Content, token);
                if (payload.RootElement.ValueKind != JsonValueKind.Object
                    || !payload.RootElement.TryGetProperty("choices", out var choices)
                    || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
                    || choices[0].ValueKind != JsonValueKind.Object
                    || !choices[0].TryGetProperty("message", out var message)
                    || message.ValueKind != JsonValueKind.Object
                    || !message.TryGetProperty("content", out var content)
                    || content.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(content.GetString()))
                    throw new LocalChatException("Локальная модель не вернула текст. Проверь, что она загружена и доступна для чата.");

                var result = content.GetString()!.Trim();
                if (result.Length > MaxOutputLength)
                {
                    var take = char.IsHighSurrogate(result[MaxOutputLength - 1]) ? MaxOutputLength - 1 : MaxOutputLength;
                    result = result[..take] + "…";
                }

                history.Add(new ChatMessage("assistant", result));
                if (history.Count > MaxMessages)
                    history.RemoveRange(0, history.Count - MaxMessages);
                _histories[chatId] = history;
                _recency.Remove(chatId);
                _recency.AddLast(chatId);
                if (_recency.Count > MaxChats)
                {
                    _histories.Remove(_recency.First!.Value);
                    _recency.RemoveFirst();
                }
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LocalChatException("Локальная модель не ответила вовремя.");
        }
        catch (HttpRequestException)
        {
            throw new LocalChatException("Не удалось подключиться к локальной модели. Проверь сервер и доступ к нему по локальной сети.");
        }
        catch (IOException)
        {
            throw new LocalChatException("Связь с сервером локальной модели прервалась.");
        }
        catch (JsonException)
        {
            throw new LocalChatException("Сервер локальной модели вернул ответ в неподдерживаемом формате.");
        }
    }

    public async Task ResetAsync(long chatId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _histories.Remove(chatId);
            _recency.Remove(chatId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<JsonDocument> ReadResponseAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
            throw new LocalChatException("Сервер локальной модели вернул слишком большой ответ.");

        await using var source = await content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await source.ReadAsync(chunk.AsMemory(), token)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new LocalChatException("Сервер локальной модели вернул слишком большой ответ.");
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return await JsonDocument.ParseAsync(buffer, cancellationToken: token);
    }

    private sealed record ChatMessage(string Role, string Content);
}

public sealed class LocalChatException(string message) : Exception(message) { }
