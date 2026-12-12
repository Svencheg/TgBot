using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace MyTgBot;

internal sealed record SpeechConfig(Uri Endpoint, string Language, string Ffmpeg)
{
    internal static SpeechConfig Parse(string endpoint, string? language, string? ffmpeg)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) ||
            !IsLocal(ip) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !uri.AbsolutePath.EndsWith("/inference", StringComparison.Ordinal))
            throw new ArgumentException("STT_URL: укажи полный адрес /inference с локальным IP, например http://192.168.1.25:8080/inference.");

        var lang = language?.ToLowerInvariant() ?? "ru";
        if (lang != "auto" && (lang.Length is < 2 or > 3 || lang.Any(c => c is < 'a' or > 'z')))
            throw new ArgumentException("STT_LANGUAGE: укажи ru, auto или код языка, поддерживаемый Whisper.");

        return new(uri, lang, ffmpeg ?? "ffmpeg");
    }

    private static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31
            : (bytes[0] & 0xfe) == 0xfc;
    }
}

internal sealed class VoiceTranscriptionException(string message) : Exception(message);

internal sealed class VoiceTranscriptionService(HttpClient http, SpeechConfig config)
{
    internal const int MaxSeconds = 120;
    private const int MaxInputBytes = 8 * 1024 * 1024;
    private const int MaxReplyBytes = 64 * 1024;
    private const int MaxTranscriptChars = 4000;

    internal async Task<string> TranscribeAsync(ITelegramBotClient bot, Voice voice, CancellationToken token)
    {
        if (voice.Duration > MaxSeconds || voice.FileSize > MaxInputBytes)
            throw TooLong();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(110));
        var ct = deadline.Token;
        DirectoryInfo? directory = null;
        try
        {
            TGFile remote;
            try { remote = await bot.GetFile(voice.FileId, ct); }
            catch (ApiRequestException) { throw new VoiceTranscriptionException("Telegram не отдал голосовое. Попробуй отправить его ещё раз."); }
            if (remote.FileSize > MaxInputBytes) throw TooLong();
            if (string.IsNullOrWhiteSpace(remote.FilePath))
                throw new VoiceTranscriptionException("Telegram не вернул путь к голосовому.");
            directory = Directory.CreateTempSubdirectory("tgbot-voice-");
            var input = Path.Combine(directory.FullName, "telegram-audio");
            var wave = Path.Combine(directory.FullName, "voice.wav");
            try
            {
                await using var target = File.Create(input);
                await bot.DownloadFile(remote, target, ct);
                if (target.Length > MaxInputBytes) throw TooLong();
            }
            catch (ApiRequestException) { throw new VoiceTranscriptionException("Не получилось скачать голосовое из Telegram."); }

            await ConvertAsync(input, wave, ct);

            using var multipart = new MultipartFormDataContent();
            var audio = new StreamContent(File.OpenRead(wave));
            audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            multipart.Add(audio, "file", "voice.wav");
            multipart.Add(new StringContent("json"), "response_format");
            multipart.Add(new StringContent(config.Language), "language");
            multipart.Add(new StringContent("0.0"), "temperature");
            using var request = new HttpRequestMessage(HttpMethod.Post, config.Endpoint) { Content = multipart };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new VoiceTranscriptionException($"Сервер распознавания ответил HTTP {(int)response.StatusCode}. Проверь whisper-server.");
            if (response.Content.Headers.ContentLength > MaxReplyBytes) throw InvalidReply();
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int n;
            while ((n = await body.ReadAsync(bytes, ct)) != 0)
            {
                if (buffer.Length + n > MaxReplyBytes) throw InvalidReply();
                buffer.Write(bytes, 0, n);
            }
            buffer.Position = 0;
            using var json = await JsonDocument.ParseAsync(buffer, cancellationToken: ct);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String)
                throw InvalidReply();
            var transcript = value.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(transcript))
                throw new VoiceTranscriptionException("Не расслышал речь в голосовом. Попробуй ещё раз или напиши текстом.");
            if (transcript.Length > MaxTranscriptChars)
                throw new VoiceTranscriptionException("Распознанный текст слишком длинный. Разбей голосовое на части.");
            return transcript;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new VoiceTranscriptionException("Не успел распознать голосовое. Попробуй более короткую запись.");
        }
        catch (HttpRequestException)
        {
            throw new VoiceTranscriptionException("Не удалось связаться с Telegram или сервером распознавания.");
        }
        catch (JsonException) { throw InvalidReply(); }
        catch (IOException)
        {
            throw new VoiceTranscriptionException("Не удалось обработать файл голосового. Попробуй отправить его ещё раз.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new VoiceTranscriptionException("У бота нет доступа к временной папке для аудио.");
        }
        finally
        {
            if (directory != null)
                try { directory.Delete(recursive: true); }
                catch (IOException) { Console.Error.WriteLine("Не удалось очистить временную папку STT."); }
                catch (UnauthorizedAccessException) { Console.Error.WriteLine("Нет прав очистить временную папку STT."); }
        }
    }

    private async Task ConvertAsync(string input, string output, CancellationToken token)
    {
        var info = new ProcessStartInfo(config.Ffmpeg)
        {
            UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file",
            "-format_whitelist", "ogg,mp3,mov", "-threads", "1", "-i", input, "-map", "0:a:0", "-vn",
            "-t", MaxSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", output })
            info.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) throw new VoiceTranscriptionException("Не удалось запустить FFmpeg.");
        }
        catch (Win32Exception)
        {
            throw new VoiceTranscriptionException("FFmpeg не найден. Установи его на ноутбук с ботом или укажи STT_FFMPEG.");
        }
        try
        {
            // Drain stderr without storing file paths or codec diagnostics.
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.WaitForExitAsync(token);
            await drain;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
        }
        if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length <= 80)
            throw new VoiceTranscriptionException("FFmpeg не смог прочитать запись. Отправь обычное голосовое из Telegram.");
    }

    private static VoiceTranscriptionException TooLong() => new("Пришли голосовое до 2 минут и 8 МБ.");
    private static VoiceTranscriptionException InvalidReply() => new("Сервер распознавания вернул неожиданный ответ.");
}
