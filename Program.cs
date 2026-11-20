using System.Text;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

using MyTgBot;

Console.WriteLine("1. Старт программы...");

// Объявляем переменные снаружи try, чтобы их видели все функции ниже
DatabaseService db = null!;
var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

//DatabaseService db = null!;
//IIntentService intentService = new DummyIntentService();
var secrets = LoadSecrets("secrets.txt");

string botToken = secrets.GetValueOrDefault("BOT_TOKEN") 
    ?? Environment.GetEnvironmentVariable("BOT_TOKEN") 
    ?? throw new Exception("Не найден BOT_TOKEN в secrets.txt");

string geminiApiKey = secrets.GetValueOrDefault("GEMINI_API_KEY").Trim()
    ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY") 
    ?? throw new Exception("Не найден GEMINI_API_KEY в secrets.txt");
IIntentService intentService = new GeminiIntentService(httpClient, geminiApiKey);

try
{
    Console.WriteLine("2. Инициализация базы данных...");
    db = new DatabaseService("tasks.db");

    Console.WriteLine("3. Инициализация бота...");
    // ВСТАВЬТЕ СЮДА ВАШ ТОКЕН ОТ @BotFather
    var botClient = new TelegramBotClient(botToken);

    var reminderWorker = new ReminderWorker(botClient, db);

    using var cts = new CancellationTokenSource();
    _ = reminderWorker.StartAsync(cts.Token);

    var receiverOptions = new ReceiverOptions
    {
        AllowedUpdates = Array.Empty<UpdateType>()
    };

    botClient.StartReceiving(
        updateHandler: HandleUpdateAsync,
        errorHandler: HandlePollingErrorAsync,
        receiverOptions: receiverOptions,
        cancellationToken: cts.Token
    );

    Console.WriteLine("4. Подключаюсь к серверам Telegram...");
    var me = await botClient.GetMe();
    Console.WriteLine($"5. Бот @{me.Username} запущен! Нажмите Enter для остановки.");
    Console.ReadLine();

    cts.Cancel();
}
catch (Exception ex)
{
    Console.WriteLine("\n=== ОШИБКА ПРИ ЗАПУСКЕ ===");
    Console.WriteLine(ex.ToString());
}

// --- ОБРАБОТКА ВХОДЯЩИХ СООБЩЕНИЙ ---
async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken token)
{
    // --- 1. ОБРАБОТКА НАЖАТИЙ НА ИНЛАЙН-КНОПКИ ---
    if (update.CallbackQuery is { Data: { } data, Message: { } cbMessage } callback)
    {
        var cbChatId = cbMessage.Chat.Id;
        var parts = data.Split(':');

        // Всегда подтверждаем нажатие, чтобы у кнопки пропали "часики" загрузки
        await bot.AnswerCallbackQuery(callback.Id, cancellationToken: token);

        if (parts[0] == "done" && int.TryParse(parts[1], out int doneId))
        {
            db.MarkTaskCompleted(doneId);
            await bot.EditMessageText(
                chatId: cbChatId,
                messageId: cbMessage.MessageId,
                text: $"{cbMessage.Text}\n\n✅ *Выполнено!*",
                cancellationToken: token
            );
        }
        else if (parts[0] == "snooze" && int.TryParse(parts[1], out int snoozeId) && int.TryParse(parts[2], out int mins))
        {
            db.SnoozeTask(snoozeId, mins);
            int offset = db.GetUserOffsetMinutes(cbChatId);
            var newLocalTime = DateTime.UtcNow.AddMinutes(mins + offset);

            await bot.EditMessageText(
                chatId: cbChatId,
                messageId: cbMessage.MessageId,
                text: $"{cbMessage.Text}\n\n💤 *Отложено до {newLocalTime:HH:mm}*",
                cancellationToken: token
            );
        }
        else if (parts[0] == "del" && int.TryParse(parts[1], out int delId))
        {
            db.DeleteTask(delId);
            await bot.EditMessageText(
                chatId: cbChatId,
                messageId: cbMessage.MessageId,
                text: "🗑 Задача удалена.",
                cancellationToken: token
            );
        }

        return;
    }

    // --- 2. ОБРАБОТКА ОБЫЧНЫХ СООБЩЕНИЙ И НИЖНИХ КНОПОК ---
    if (update.Message is not { Text: { } messageText } message)
        return;

    var chatId = message.Chat.Id;

    var context = db.GetRecentContext(chatId, limit: 10);
    int userOffset = db.GetUserOffsetMinutes(chatId);

    db.AddChatMessage(chatId, "user", messageText);

    var result = await intentService.AnalyzeMessageAsync(messageText, context, userOffset);
    string finalReply = result.ReplyMessage;
    InlineKeyboardMarkup? inlineKeyboard = null;

    switch (result.Intent)
    {
        case UserIntent.SetTimeZone:
            if (result.NewOffsetMinutes != null)
            {
                db.SetUserOffsetMinutes(chatId, result.NewOffsetMinutes.Value);
            }
            break;

        case UserIntent.CreateTask:
            if (result.TaskText != null && result.RemindAtUtc != null)
            {
                db.AddTask(chatId, result.TaskText, result.RemindAtUtc.Value);
            }
            break;

        case UserIntent.ListTasks:
            var tasks = db.GetActiveTasks(chatId);
            if (tasks.Count == 0)
            {
                finalReply = "У тебя пока нет активных напоминаний.";
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine(result.ReplyMessage);
                foreach (var t in tasks)
                {
                    var localTime = t.RemindAt.ToUniversalTime().AddMinutes(userOffset);
                    sb.AppendLine($"• [{localTime:dd.MM HH:mm}] {t.Text}");
                }
                finalReply = sb.ToString();
                // Прикрепляем кнопки удаления под списком задач
                inlineKeyboard = Keyboards.TaskListActions(tasks);
            }
            break;

        case UserIntent.Help:
        case UserIntent.Chat:
            break;
    }

    db.AddChatMessage(chatId, "assistant", finalReply);

    // Если есть инлайн-кнопки (для списка задач), показываем их; иначе — держим нижнее меню
    if (inlineKeyboard != null)
    {
        await bot.SendMessage(
            chatId: chatId,
            text: finalReply,
            replyMarkup: inlineKeyboard,
            cancellationToken: token
        );
    }
    else
    {
        await bot.SendMessage(
            chatId: chatId,
            text: finalReply,
            replyMarkup: Keyboards.MainMenu,
            cancellationToken: token
        );
    }
}


Task HandlePollingErrorAsync(ITelegramBotClient bot, Exception exception, CancellationToken token)
{
    Console.WriteLine($"[Ошибка Telegram]: {exception.Message}");
    return Task.CompletedTask;
}

static Dictionary<string, string> LoadSecrets(string path)
{
    var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (!File.Exists(path)) return dict;

    foreach (var line in File.ReadAllLines(path))
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

        var parts = trimmed.Split('=', 2);
        if (parts.Length == 2)
            dict[parts[0].Trim()] = parts[1].Trim();
    }
    return dict;
}

