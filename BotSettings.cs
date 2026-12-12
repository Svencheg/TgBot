using System.Globalization;

namespace MyTgBot;

internal sealed record BotSettings(string BotToken, HashSet<long> AllowedUsers, string? GeminiKey,
    Uri? MoonrakerUrl, string? MoonrakerKey, bool PrinterControl,
    string? LocalLlmUrl, string? LocalLlmModel, string? LocalLlmKey, string DatabasePath, SpeechConfig? Speech)
{
    internal static BotSettings Read(string secretsPath, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var file = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(secretsPath))
            foreach (var line in File.ReadLines(secretsPath))
            {
                if (line.TrimStart().StartsWith('#')) continue;
                var pair = line.Split('=', 2);
                if (pair.Length == 2) file[pair[0].Trim()] = pair[1].Trim();
            }
        string? Value(string key)
        {
            // An explicitly empty environment variable disables an optional value in the file.
            var value = env(key) ?? file.GetValueOrDefault(key);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        var token = Value("BOT_TOKEN") ?? throw new ArgumentException("Укажи BOT_TOKEN.");
        var users = new HashSet<long>();
        foreach (var part in (Value("BOT_ALLOWED_USER_IDS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var user) || user <= 0)
                throw new ArgumentException("BOT_ALLOWED_USER_IDS: нужны числовые Telegram user ID через запятую.");
            users.Add(user);
        }

        var switchValue = Value("PRINTER_CONTROL");
        if (switchValue != null && !bool.TryParse(switchValue, out _))
            throw new ArgumentException("PRINTER_CONTROL: укажи true или false.");
        bool control = bool.TryParse(switchValue, out var enabled) && enabled;
        var rawMoon = Value("MOONRAKER_URL");
        Uri? moon = rawMoon == null ? null : HttpUri(rawMoon, "MOONRAKER_URL");
        if (control && moon == null)
            throw new ArgumentException("Для PRINTER_CONTROL=true укажи MOONRAKER_URL.");

        var local = Value("LOCAL_LLM_BASE_URL");
        var model = Value("LOCAL_LLM_MODEL");
        if ((local == null) != (model == null))
            throw new ArgumentException("Для локального чата нужны LOCAL_LLM_BASE_URL и LOCAL_LLM_MODEL.");
        if (local != null) HttpUri(local, "LOCAL_LLM_BASE_URL");

        var stt = Value("STT_URL") is { } speechEndpoint
            ? SpeechConfig.Parse(speechEndpoint, Value("STT_LANGUAGE"), Value("STT_FFMPEG")) : null;

        return new(token, users, Value("GEMINI_API_KEY"), moon, Value("MOONRAKER_API_KEY"), control,
            local, model, Value("LOCAL_LLM_API_KEY"), Value("BOT_DB_PATH") ?? "tasks.db", stt);
    }

    private static Uri HttpUri(string value, string name)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException($"{name}: нужен HTTP(S)-адрес без логина, пароля и параметров.");
        return uri;
    }
}
