using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace MyTgBot;

// Keep speech recognition and a possible slow model reply off the Telegram polling loop.
internal sealed class VoiceUpdateQueue(TelegramApp app, IReadOnlySet<long> allowedUsers, bool enabled)
{
    private readonly Channel<Update> _queue = Channel.CreateBounded<Update>(
        new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true });

    internal async Task DispatchAsync(ITelegramBotClient bot, Update update, CancellationToken token)
    {
        if (!enabled || update.Message?.Voice == null)
        {
            await app.HandleAsync(bot, update, token);
            return;
        }
        if (update.Message is not { Chat.Type: ChatType.Private, From: { IsBot: false } sender } msg ||
            msg.Chat.Id != sender.Id || !allowedUsers.Contains(sender.Id)) return;
        if (!_queue.Writer.TryWrite(update))
            await bot.SendMessage(msg.Chat.Id, "Очередь голосовых занята. Попробуй чуть позже или напиши текстом.",
                cancellationToken: token);
    }

    internal async Task RunAsync(ITelegramBotClient bot, CancellationToken token)
    {
        await foreach (var update in _queue.Reader.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            try { await app.HandleAsync(bot, update, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { Console.Error.WriteLine($"Ошибка обработки голосового ({ex.GetType().Name})."); }
        }
    }
}
