using Telegram.Bot;

namespace MyTgBot;

public class ReminderWorker
{
    private readonly ITelegramBotClient _bot;
    private readonly DatabaseService _db;
    private readonly IReadOnlySet<long> _allowedUsers;

    public ReminderWorker(ITelegramBotClient bot, DatabaseService db, IReadOnlySet<long> allowedUsers)
    {
        _bot = bot;
        _db = db;
        _allowedUsers = allowedUsers;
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
                foreach (var task in dueTasks.Where(task => _allowedUsers.Contains(task.ChatId)))
                {
                    try
                    {
                        await _bot.SendMessage(
                            chatId: task.ChatId,
                            text: $"⏰ Напоминание!\n{task.Text}",
                            replyMarkup: Keyboards.ReminderActions(task.Id),
                            cancellationToken: token);
                        _db.MarkTaskCompleted(task.ChatId, task.Id);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Напоминание #{task.Id} не отправлено ({ex.GetType().Name}).");
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Ошибка обработки напоминаний ({ex.GetType().Name}).");
            }
        }
    }
}
