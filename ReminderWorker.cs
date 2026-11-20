using Telegram.Bot;

namespace MyTgBot;

public class ReminderWorker
{
    private readonly ITelegramBotClient _bot;
    private readonly DatabaseService _db;

    public ReminderWorker(ITelegramBotClient bot, DatabaseService db)
    {
        _bot = bot;
        _db = db;
    }

    public async Task StartAsync(CancellationToken token)
    {
        // PeriodicTimer — современный и экономичный таймер в .NET (не грузит батарею)
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                var dueTasks = _db.GetDueTasks();
                foreach (var task in dueTasks)
                {
                    await _bot.SendMessage(
                        chatId: task.ChatId,
                        text: $"⏰ **Напоминание!**\n{task.Text}",
                        replyMarkup: Keyboards.ReminderActions(task.Id),
                        cancellationToken: token
                    );

                    _db.MarkTaskCompleted(task.Id);
                    Console.WriteLine($"[Будильник] Сработала задача #{task.Id}: {task.Text}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Ошибка будильника]: {ex.Message}");
            }
        }
    }
}
