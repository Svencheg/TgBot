using System.Net;
using System.Text.Json;

namespace MyTgBot;

public enum MoonrakerPrintAction
{
    Pause,
    Resume,
    Cancel
}

public sealed record MoonrakerPrintStatus(
    string KlipperState,
    string? KlipperMessage,
    string? PrintState,
    string? Filename,
    double? Progress,
    double? PrintDurationSeconds,
    double? NozzleTemperature,
    double? NozzleTarget,
    double? BedTemperature,
    double? BedTarget,
    int? CurrentLayer,
    int? TotalLayers,
    string? PrintMessage);

public sealed class MoonrakerException(string message) : Exception(message);

public sealed class MoonrakerService
{
    private const string StatusPath =
        "printer/objects/query?webhooks=state,state_message&print_stats=state,filename,print_duration,info,message"
        + "&virtual_sdcard=progress&display_status=progress&extruder=temperature,target&heater_bed=temperature,target";

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string? _apiKey;

    // Supply a dedicated HttpClient configured to reject redirects, especially with an API key.
    public MoonrakerService(HttpClient httpClient, Uri baseUri, string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri || baseUri.Scheme is not ("http" or "https")
            || baseUri.UserInfo.Length != 0 || baseUri.Query.Length != 0 || baseUri.Fragment.Length != 0)
        {
            throw new ArgumentException("MOONRAKER_URL должен быть HTTP(S)-адресом без логина, query и фрагмента.", nameof(baseUri));
        }

        _http = httpClient;
        _baseUri = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + '/');
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        if (_apiKey?.Any(char.IsControl) == true)
            throw new ArgumentException("MOONRAKER_API_KEY содержит недопустимые символы.", nameof(apiKey));
    }

    public async Task<MoonrakerPrintStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await SendAsync(HttpMethod.Get, StatusPath, cancellationToken);
        var status = Property(result, "status");
        var webhooks = Property(status, "webhooks");
        var klipperState = ReadString(webhooks, "state");
        if (klipperState is null)
            throw new MoonrakerException("Moonraker не вернул состояние Klipper.");

        var print = Property(status, "print_stats");
        var layers = Property(print, "info");
        var extruder = Property(status, "extruder");
        var bed = Property(status, "heater_bed");
        var progress = ReadNumber(Property(status, "display_status"), "progress")
            ?? ReadNumber(Property(status, "virtual_sdcard"), "progress");

        return new MoonrakerPrintStatus(
            klipperState,
            ReadString(webhooks, "state_message"),
            ReadString(print, "state"),
            ReadString(print, "filename"),
            progress is double knownProgress ? Math.Clamp(knownProgress, 0, 1) : null,
            ReadNumber(print, "print_duration"),
            ReadNumber(extruder, "temperature"),
            ReadNumber(extruder, "target"),
            ReadNumber(bed, "temperature"),
            ReadNumber(bed, "target"),
            ReadInt(layers, "current_layer"),
            ReadInt(layers, "total_layer"),
            ReadString(print, "message"));
    }

    public async Task ExecuteAsync(MoonrakerPrintAction action, CancellationToken cancellationToken = default)
    {
        var path = action switch
        {
            MoonrakerPrintAction.Pause => "printer/print/pause",
            MoonrakerPrintAction.Resume => "printer/print/resume",
            MoonrakerPrintAction.Cancel => "printer/print/cancel",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        // Do not retry physical-device actions: the operation might have run even if a response was lost.
        var result = await SendAsync(HttpMethod.Post, path, cancellationToken);
        if (result.ValueKind != JsonValueKind.String || result.GetString() != "ok")
            throw UnconfirmedAction();
    }

    internal sealed record PrintFile(string Path, long Size, double Modified);

    internal async Task<List<PrintFile>> FilesAsync(CancellationToken ct)
    {
        var list = await SendAsync(HttpMethod.Get, "server/files/list?root=gcodes", ct);
        if (list.ValueKind != JsonValueKind.Array) throw InvalidResponse(false);
        var files = new List<PrintFile>();
        foreach (var item in list.EnumerateArray())
        {
            var path = ReadString(item, "path");
            if (path == null || !path.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase) ||
                path.Contains('\\') || path.Any(char.IsControl) || path.Split('/').Any(s => s is "" or "." or "..")) continue;
            if (Property(item,"size") is { ValueKind: JsonValueKind.Number } size &&
                size.TryGetInt64(out var length) && ReadNumber(item,"modified") is double modified)
                files.Add(new(path, length, modified));
        }
        return files.OrderByDescending(f => f.Modified).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
    }

    internal async Task StartAsync(PrintFile file, CancellationToken ct)
    {
        var status = await GetStatusAsync(ct);
        if (status.KlipperState != "ready" || status.PrintState is not ("standby" or "complete" or "cancelled"))
            throw new MoonrakerException("Принтер занят или не готов к запуску.");
        if (!(await FilesAsync(ct)).Contains(file))
            throw new MoonrakerException("Файл изменился или удалён. Открой список заново.");
        var result = await SendAsync(HttpMethod.Post, "printer/print/start?filename=" + Uri.EscapeDataString(file.Path), ct);
        if (result.ValueKind != JsonValueKind.String || result.GetString() != "ok") throw UnconfirmedAction();
    }

    internal async Task<string> UploadAsync(string name, Stream data, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("gcodes"), "root");
        var part = new StreamContent(data);
        // Keep a unique filename even when two documents have the same title.
        var stored = Guid.NewGuid().ToString("N")[..12] + "-" + name;
        part.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"file\"; filename=\"{stored}\"");
        form.HeaderEncodingSelector = (_, _) => System.Text.Encoding.UTF8;
        form.Add(part);
        var result = await SendAsync(HttpMethod.Post, "server/files/upload", ct, form);
        return ReadString(Property(result, "item"), "path") ?? throw UnconfirmedAction();
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, CancellationToken cancellationToken, HttpContent? content = null)
    {
        var isAction = method == HttpMethod.Post;
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, path)) { Content = content };
        if (_apiKey != null)
            request.Headers.Add("X-Api-Key", _apiKey);

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new MoonrakerException("Moonraker не разрешил доступ. Проверь MOONRAKER_API_KEY и настройки доступа.");
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new MoonrakerException("Moonraker не нашёл нужный API. Проверь MOONRAKER_URL.");
                if (isAction)
                    throw UnconfirmedAction();
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                    throw new MoonrakerException("Moonraker доступен, но Klipper пока не готов.");
                throw new MoonrakerException($"Не удалось получить состояние принтера (HTTP {(int)response.StatusCode}).");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var result = content == null ? Property(json.RootElement, "result") : json.RootElement;
            if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                throw InvalidResponse(isAction);
            return result.Clone();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw isAction ? UnconfirmedAction() : new MoonrakerException("Moonraker не ответил вовремя.");
        }
        catch (HttpRequestException)
        {
            throw isAction ? UnconfirmedAction() : new MoonrakerException("Не удалось подключиться к Moonraker.");
        }
        catch (IOException)
        {
            throw isAction ? UnconfirmedAction() : new MoonrakerException("Соединение с Moonraker прервалось.");
        }
        catch (JsonException)
        {
            throw InvalidResponse(isAction);
        }
    }

    private static MoonrakerException UnconfirmedAction() =>
        new("Moonraker не подтвердил команду. Проверь /printer перед повтором.");

    private static MoonrakerException InvalidResponse(bool isAction) =>
        isAction ? UnconfirmedAction() : new("Moonraker вернул неожиданный ответ.");

    private static JsonElement Property(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadString(JsonElement owner, string name)
    {
        var property = Property(owner, name);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private static double? ReadNumber(JsonElement owner, string name)
    {
        var property = Property(owner, name);
        return property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var value)
            && double.IsFinite(value) ? value : null;
    }

    private static int? ReadInt(JsonElement owner, string name)
    {
        var property = Property(owner, name);
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value) ? value : null;
    }
}
