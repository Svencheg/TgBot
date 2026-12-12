using System.Text;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace MyTgBot;

internal sealed class TelegramApp(
    IReadOnlySet<long> allowedUsers, DatabaseService db, PrinterControls? printer,
    LocalChatService? local, IIntentService? gemini, VoiceTranscriptionService? voice = null, HttpClient? cameraHttp = null)
{
    private readonly PrinterFileMenu _files = new(printer);
    private readonly DummyIntentService _offline = new();

    internal async Task HandleAsync(ITelegramBotClient bot, Update update, CancellationToken token)
    {
        if (update.CallbackQuery is { } callback)
        {
            await bot.AnswerCallbackQuery(callback.Id, cancellationToken: token);
            if (callback.Message is not { } cm || cm.Chat.Type != ChatType.Private ||
                !allowedUsers.Contains(callback.From.Id) || cm.Chat.Id != callback.From.Id ||
                callback.Data is not { } data) return;

            if (System.Text.RegularExpressions.Regex.IsMatch(data, @"^cancel:[A-F0-9]{8}$"))
            {
                await HandleTextAsync(bot, cm.Chat.Id, callback.From.Id, "/cancel_confirm " + data[7..], false, token);
                return;
            }
            if (data.StartsWith("pf:", StringComparison.Ordinal))
            {
                await _files.ShowAsync(bot, cm.Chat.Id, data, token);
                return;
            }
            var parts = data.Split(':');
            if (parts.Length < 2 || !int.TryParse(parts[1], out var taskId) || taskId <= 0) return;
            var reply = parts[0] switch
            {
                "done" when parts.Length == 2 && db.MarkTaskCompleted(cm.Chat.Id, taskId) => "✅ Выполнено.",
                "snooze" when parts.Length == 3 && int.TryParse(parts[2], out var mins) && mins is 15 or 60 &&
                    db.SnoozeTask(cm.Chat.Id, taskId, mins) => $"💤 Отложено на {mins} мин.",
                "del" when parts.Length == 2 && db.DeleteTask(cm.Chat.Id, taskId) => "🗑 Задача удалена.",
                _ => null
            };
            if (reply != null)
                await bot.EditMessageText(cm.Chat.Id, cm.MessageId, reply, cancellationToken: token);
            return;
        }

        if (update.Message is not { From: { } sender } msg || msg.Chat.Type != ChatType.Private ||
            sender.IsBot || msg.Chat.Id != sender.Id) return;

        if (msg.Document is { } document && allowedUsers.Contains(sender.Id))
        {
            await _files.UploadAsync(bot, msg.Chat.Id, document, token);
            return;
        }
        if (msg.Voice is { } recording)
        {
            if (!allowedUsers.Contains(sender.Id)) return;
            if (voice == null)
            {
                await SendAsync(bot, msg.Chat.Id, "Голосовые пока не настроены. Можешь написать текстом.", null, token);
                return;
            }
            try
            {
                var transcript = await voice.TranscribeAsync(bot, recording, token);
                await HandleTextAsync(bot, msg.Chat.Id, sender.Id, transcript, fromVoice: true, token);
            }
            catch (VoiceTranscriptionException ex) { await SendAsync(bot, msg.Chat.Id, ex.Message, null, token); }
            return;
        }

        if (msg.Text is { } text)
            await HandleTextAsync(bot, msg.Chat.Id, sender.Id, text, fromVoice: false, token);
    }

    private async Task HandleTextAsync(ITelegramBotClient bot, long chatId, long senderId, string text,
        bool fromVoice, CancellationToken token)
    {
        // Voice text is never interpreted as an explicit slash command.
        var (command, argument) = fromVoice ? (null, "") : ParseCommand(text);
        if (!fromVoice && command == null)
        {
            command = text switch
            {
                "📷 Фото печати" => "/photo", "📂 Файлы принтера" => "/files", "📤 Загрузить G-code" => "/upload",
                "🖨 Принтер" => "/printer", "⏸ Пауза" => "/pause", "▶ Продолжить" => "/resume",
                "Отменить печать" => "/cancel", "Помощь" => "/help", "Очистить диалог" => "/reset",
                "📋 Список задач" => "/list", "Добавить напоминание" => "/new_hint",
                "🕒 Настроить время" => "/time_hint", _ => null
            };
            if (System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d{1,2}:\d{2}$"))
                (command, argument) = ("/time", text);
        }
        if (command == "/id")
        {
            await SendAsync(bot, chatId, $"Твой Telegram ID: {senderId}", null, token);
            return;
        }
        if (!allowedUsers.Contains(senderId)) return;

        string answer;
        ReplyMarkup? markup = null;
        switch (command)
        {
            case "/photo":
                var address = Environment.GetEnvironmentVariable("PRINTER_SNAPSHOT_URL");
                if (cameraHttp == null || string.IsNullOrWhiteSpace(address))
                {
                    answer = "Камера печати не настроена.";
                    break;
                }
                try
                {
                    using var response = await cameraHttp.GetAsync(address, token);
                    response.EnsureSuccessStatusCode();
                    var bytes = await response.Content.ReadAsByteArrayAsync(token);
                    if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8)
                    {
                        answer = "Камера не вернула JPEG-снимок.";
                        break;
                    }
                    using var frame = new MemoryStream(bytes, writable: false);
                    await bot.SendPhoto(chatId, InputFile.FromStream(frame, "print.jpg"),
                        replyMarkup: Keyboards.MainMenu, cancellationToken: token);
                    return;
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is HttpRequestException or OperationCanceledException or Telegram.Bot.Exceptions.ApiRequestException)
                {
                    answer = "Не удалось получить или отправить снимок. Попробуй ещё раз.";
                }
                break;
            case "/files":
                await _files.ShowAsync(bot, chatId, null, token);
                return;
            case "/upload":
                answer = "Прикрепи .gcode как документ (до 20 МБ). После загрузки выбери его в меню «📂 Файлы принтера».";
                break;
            case "/printer": case "/pause": case "/resume": case "/cancel": case "/cancel_confirm":
                try
                {
                    answer = printer == null ? "Moonraker не настроен." :
                        await printer.RunAsync(command, argument, senderId, token);
                    if (command == "/cancel" && System.Text.RegularExpressions.Regex.Match(answer, @"/cancel_confirm ([A-F0-9]{8})\.$") is { Success: true } match)
                    {
                        answer = answer[..answer.IndexOf('?')] + "? Подтверди в течение 30 секунд.";
                        markup = new InlineKeyboardMarkup(InlineKeyboardButton.WithCallbackData("Подтвердить отмену печати", "cancel:" + match.Groups[1].Value));
                    }
                }
                catch (MoonrakerException ex) { answer = ex.Message; }
                break;
            case "/ask":
                answer = local == null ? "Локальная модель не настроена." :
                    string.IsNullOrWhiteSpace(argument) ? "Напиши /ask и вопрос." :
                    await LocalReplyAsync(chatId, argument, token);
                break;
            case "/reset":
                if (local != null) await local.ResetAsync(chatId, token);
                db.ClearChatHistory(chatId);
                answer = "История диалога очищена.";
                break;
            case "/start": case "/help":
                answer = "Выбери действие на клавиатуре. Чтобы поговорить, просто напиши сообщение.";
                break;
            case "/time_hint":
                answer = "Введи своё текущее время, например 14:30.";
                break;
            case "/new_hint":
                answer = "Напиши, когда и о чём напомнить, например: 15м Проверить печать.";
                break;
            default:
                if (command != null && command is not ("/list" or "/time"))
                {
                    answer = "Неизвестная команда. Смотри /help.";
                    break;
                }
                var offset = db.GetUserOffsetMinutes(chatId);
                var reminderText = command == null || argument.Length == 0 ? command ?? text : $"{command} {argument}";
                if (fromVoice && text.TrimStart().StartsWith('/'))
                {
                    answer = "Голосовые не выполняют команды со слешем. Команды боту отправляй текстом.";
                    break;
                }
                var result = await _offline.AnalyzeMessageAsync(reminderText, [], offset);
                if (fromVoice && result.Intent == UserIntent.Chat && local == null)
                {
                    answer = "Для ответа на голосовое нужно настроить локальную модель. Расшифровку в Gemini не отправил.";
                    break;
                }
                if (command == "/time" && result.Intent == UserIntent.Chat)
                {
                    answer = "Формат: /time ЧЧ:ММ. Укажи своё текущее время.";
                    break;
                }
                if (result.Intent == UserIntent.Chat && local != null)
                {
                    answer = await LocalReplyAsync(chatId, text, token);
                    break;
                }
                if (result.Intent == UserIntent.Chat && gemini != null)
                {
                    var history = db.GetRecentContext(chatId, 10);
                    using var cloudDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cloudDeadline.CancelAfter(TimeSpan.FromSeconds(25));
                    try { result = await gemini.AnalyzeMessageAsync(text, history, offset, cloudDeadline.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        answer = "Gemini не ответил вовремя. Напоминания по формату «15м Текст» доступны без него.";
                        break;
                    }
                    var action = result.Intent switch
                    {
                        UserIntent.PrinterPhoto => "/photo", UserIntent.PrintFiles => "/files", UserIntent.UploadHelp => "/upload",
                        UserIntent.PrinterStatus => "/printer", UserIntent.PausePrint => "/pause",
                        UserIntent.ResumePrint => "/resume", UserIntent.CancelPrint => "/cancel",
                        UserIntent.Help => "/help", UserIntent.ResetChat => "/reset",
                        UserIntent.ReminderHelp => "/new_hint", UserIntent.TimeHelp => "/time_hint",
                        _ => null
                    };
                    if (action != null)
                    {
                        await HandleTextAsync(bot, chatId, senderId, action, false, token);
                        return;
                    }
                    if (result.Intent is UserIntent.CompleteTask or UserIntent.DeleteTask or UserIntent.Snooze15 or UserIntent.Snooze60)
                    {
                        var matches = db.GetActiveTasks(chatId).Where(t =>
                            string.Equals(t.Text.Trim(), result.TaskText?.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                        if (matches.Count != 1 || string.IsNullOrWhiteSpace(result.TaskText) ||
                            !text.Contains(result.TaskText.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            answer = "Укажи точное название одного напоминания. Посмотреть названия можно кнопкой «📋 Список задач».";
                            break;
                        }
                        var id = matches[0].Id;
                        answer = result.Intent switch
                        {
                            UserIntent.DeleteTask when db.DeleteTask(chatId, id) => "Напоминание удалено.",
                            UserIntent.CompleteTask when db.MarkTaskCompleted(chatId, id) => "Отмечено как выполненное.",
                            UserIntent.Snooze15 when db.SnoozeTask(chatId, id, 15) => "Отложено на 15 минут.",
                            UserIntent.Snooze60 when db.SnoozeTask(chatId, id, 60) => "Отложено на час.",
                            _ => "Напоминание уже изменилось."
                        };
                        break;
                    }
                    db.AddChatMessage(chatId, "user", text);
                    db.AddChatMessage(chatId, "assistant", result.ReplyMessage);
                }

                answer = result.ReplyMessage;
                switch (result.Intent)
                {
                    case UserIntent.SetTimeZone:
                        if (result.NewOffsetMinutes is int minutes && minutes is >= -720 and <= 840)
                            db.SetUserOffsetMinutes(chatId, minutes);
                        else answer = "Не удалось определить смещение. Попробуй /time ЧЧ:ММ.";
                        break;
                    case UserIntent.CreateTask:
                        if (!string.IsNullOrWhiteSpace(result.TaskText) && result.RemindAtUtc is DateTime when &&
                            when > DateTime.UtcNow && when <= DateTime.UtcNow.AddYears(2))
                            db.AddTask(chatId, result.TaskText, when);
                        else answer = "Не удалось поставить напоминание. Попробуй, например: 15м Проверить печать.";
                        break;
                    case UserIntent.ListTasks:
                        var tasks = db.GetActiveTasks(chatId);
                        if (tasks.Count == 0) answer = "У тебя пока нет активных напоминаний.";
                        else
                        {
                            var sb = new StringBuilder("Активные напоминания:\n");
                            foreach (var t in tasks.Take(20))
                                sb.AppendLine($"• [{t.RemindAt.ToUniversalTime().AddMinutes(offset):dd.MM HH:mm}] {t.Text}");
                            if (tasks.Count > 20) sb.AppendLine($"Первые 20 из {tasks.Count}.");
                            answer = sb.ToString();
                            markup = Keyboards.TaskListActions(tasks.Take(20).ToList());
                        }
                        break;
                }
                markup ??= Keyboards.MainMenu;
                break;
        }
        if (fromVoice) answer = $"Распознал: {text}\n\n{answer}";
        await SendAsync(bot, chatId, answer, markup ?? Keyboards.MainMenu, token);
    }

    private async Task<string> LocalReplyAsync(long chatId, string text, CancellationToken token)
    {
        try { return await local!.ReplyAsync(chatId, text, token); }
        catch (LocalChatException ex) { return ex.Message; }
    }

    internal static (string? Command, string Argument) ParseCommand(string text)
    {
        text = text.Trim();
        if (!text.StartsWith('/')) return (null, "");
        int firstSpace = 0;
        while (firstSpace < text.Length && !char.IsWhiteSpace(text[firstSpace])) firstSpace++;
        return (text[..firstSpace].Split('@')[0].ToLowerInvariant(), text[firstSpace..].Trim());
    }

    internal static IEnumerable<string> SplitMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { yield return "Пустой ответ."; yield break; }
        while (text.Length > 3800)
        {
            int length = 3800;
            if (char.IsHighSurrogate(text[length - 1])) length--;
            yield return text[..length];
            text = text[length..];
        }
        if (!string.IsNullOrWhiteSpace(text)) yield return text;
    }

    private static async Task SendAsync(ITelegramBotClient bot, long chat, string text, ReplyMarkup? markup, CancellationToken ct)
    {
        var chunks = SplitMessage(text).ToArray();
        for (int i = 0; i < chunks.Length; i++)
            await bot.SendMessage(chat, chunks[i], replyMarkup: i == chunks.Length - 1 ? markup : null, cancellationToken: ct);
    }
}
