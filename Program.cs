using MyTgBot;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

if (args is ["--self-test"] or ["--self-test-stt"])
    return await BotSelfTest.RunAsync(includeVoice: args[0] == "--self-test-stt");

if (args is ["--check-ollama"])
{
    using var client = PrivateHttp(170);
    var llm = new LocalChatService(client, Environment.GetEnvironmentVariable("SVEN_OLLAMA_URL")!,
        Environment.GetEnvironmentVariable("SVEN_OLLAMA_MODEL")!);
    var check = await llm.AnalyzeMessageAsync("Что сейчас происходит с принтером?", [], 180);
    Console.WriteLine(check.Intent);
    return check.Intent == UserIntent.PrinterStatus ? 0 : 1;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var sigterm = OperatingSystem.IsLinux()
    ? System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM,
        context => { context.Cancel = true; stop.Cancel(); })
    : null;

try
{
    var config = BotSettings.Read("secrets.txt");
    using var moonHttp = PrivateHttp(8);
    using var modelHttp = PrivateHttp(90);
    using var sttHttp = PrivateHttp(100);
    using var geminiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    using var db = new DatabaseService(config.DatabasePath);
    var printer = config.MoonrakerUrl == null ? null : new PrinterControls(
        new MoonrakerService(moonHttp, config.MoonrakerUrl, config.MoonrakerKey), config.PrinterControl);
    var local = config.LocalLlmUrl == null ? null : new LocalChatService(
        modelHttp, config.LocalLlmUrl, config.LocalLlmModel!, config.LocalLlmKey);
    var gemini = local != null || config.GeminiKey == null ? null : new GeminiIntentService(geminiHttp, config.GeminiKey);
    var bot = new TelegramBotClient(config.BotToken);
    var voice = config.Speech == null ? null : new VoiceTranscriptionService(sttHttp, config.Speech);
    using var cameraHttp = PrivateHttp(10);
    cameraHttp.MaxResponseContentBufferSize = 10_000_000;
    var endpoint = Environment.GetEnvironmentVariable("SVEN_OLLAMA_URL");
    var ollama = endpoint == null ? null : new LocalChatService(modelHttp, endpoint,
        Environment.GetEnvironmentVariable("SVEN_OLLAMA_MODEL") ?? "qwen-uncensored:latest");
    var pc = config.AllowedUsers.Count == 1 && File.Exists("pc/cert.pem") ?
        new PcControl(config.AllowedUsers.Single()) : null;
    using var lampHttp = PrivateHttp(4);
    var lamp = new PrinterLight(lampHttp, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".config", "sven-light", "light.json"));
    var app = new TelegramApp(config.AllowedUsers, db, printer, local, gemini, voice, cameraHttp, ollama, pc, lamp);
    var me = await bot.GetMe(cancellationToken: stop.Token);
    Console.WriteLine($"@{me.Username} запущен. Для остановки нажми Ctrl+C.");
    if (config.AllowedUsers.Count == 0)
        Console.WriteLine("Доступ закрыт. В личном чате доступна только команда /id.");

    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
    var pcWorker = pc?.Run(bot, lifetime.Token) ?? Task.CompletedTask;
    var reminders = new ReminderWorker(bot, db, config.AllowedUsers).StartAsync(lifetime.Token);
    var voiceQueue = new VoiceUpdateQueue(app, config.AllowedUsers, voice != null);
    var voiceWorker = voiceQueue.RunAsync(bot, lifetime.Token);
    try
    {
        await bot.ReceiveAsync(
            updateHandler: voiceQueue.DispatchAsync,
            errorHandler: HandlePollingErrorAsync,
            receiverOptions: new ReceiverOptions { AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery], DropPendingUpdates = true },
            cancellationToken: lifetime.Token);
    }
    finally
    {
        lifetime.Cancel();
        try { await Task.WhenAll(reminders, voiceWorker, pcWorker); } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (ArgumentException ex)
{
    // Configuration errors we produced explicitly are safe; avoid printing exception parameters.
    Console.Error.WriteLine(ex.ParamName == null && !string.IsNullOrEmpty(ex.Message) &&
        (ex.Message.StartsWith("Укажи ") || ex.Message.StartsWith("Для ") ||
         ex.Message.StartsWith("BOT_ALLOWED_USER_IDS:") || ex.Message.StartsWith("PRINTER_CONTROL:") ||
         ex.Message.StartsWith("MOONRAKER_URL:") || ex.Message.StartsWith("LOCAL_LLM_BASE_URL:") || ex.Message.StartsWith("STT_URL:") ||
         ex.Message.StartsWith("STT_LANGUAGE:"))
        ? ex.Message : "Некорректная конфигурация бота. Проверь BOT_TOKEN и адреса API.");
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Бот остановлен ({ex.GetType().Name}). Проверь настройки, доступ к Telegram и права на базу.");
    return 1;
}

static HttpClient PrivateHttp(int seconds) => new(new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseProxy = false
}) { Timeout = TimeSpan.FromSeconds(seconds) };

static Task HandlePollingErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken token)
{
    if (!token.IsCancellationRequested)
        Console.Error.WriteLine($"Ошибка Telegram ({exception.GetType().Name}).");
    return Task.CompletedTask;
}
