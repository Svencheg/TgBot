using System.Collections.Concurrent;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace MyTgBot;

internal sealed class PrinterFileMenu(PrinterControls? printer)
{
    private sealed record Menu(string Id, List<MoonrakerService.PrintFile> Files, DateTime Until, int Selected = -1);
    private readonly ConcurrentDictionary<long, Menu> _menus = new();
    private const int PageSize = 8;
    private const int Limit = 20 * 1024 * 1024;

    internal async Task ShowAsync(ITelegramBotClient bot, long chat, string? action, CancellationToken ct)
    {
        string reply;
        InlineKeyboardMarkup? keyboard = null;
        try
        {
            if (printer == null) throw new MoonrakerException("Moonraker не настроен.");
            Menu menu;
            var page = 0;
            if (action == null)
            {
                menu = new(Guid.NewGuid().ToString("N")[..16], await printer.Files.FilesAsync(ct), DateTime.UtcNow.AddMinutes(10));
                _menus[chat] = menu;
            }
            else
            {
                var fields = action.Split(':');
                if (fields.Length != 4 || !_menus.TryGetValue(chat, out var saved) || saved.Id != fields[1] ||
                    saved.Until <= DateTime.UtcNow || !int.TryParse(fields[3], out int index) || index < 0 ||
                    index >= saved.Files.Count) throw new MoonrakerException("Список устарел. Открой «📂 Файлы принтера» заново.");
                menu = saved;
                var file = saved.Files[index];
                if (fields[2] == "page") page = index / PageSize;
                else if (fields[2] == "pick" && printer.CanControl)
                {
                    var selected = saved with { Selected = index, Id = Guid.NewGuid().ToString("N")[..16] };
                    if (!_menus.TryUpdate(chat, selected, saved)) throw new MoonrakerException("Открой список заново.");
                    await bot.SendMessage(chat, $"Запустить печать файла «{file.Path}»?",
                        replyMarkup: new InlineKeyboardMarkup(InlineKeyboardButton.WithCallbackData("Начать печать", $"pf:{selected.Id}:start:{index}")), cancellationToken: ct);
                    return;
                }
                else if (fields[2] == "start" && printer.CanControl && saved.Selected == index &&
                    _menus.TryUpdate(chat, saved with { Selected = -1, Until = DateTime.MinValue }, saved))
                {
                    await printer.Files.StartAsync(file, ct);
                    await bot.SendMessage(chat, $"Moonraker подтвердил запуск: {file.Path}", cancellationToken: ct);
                    return;
                }
                else throw new MoonrakerException("Запуск недоступен. Открой список заново.");
            }
            var rows = new List<InlineKeyboardButton[]>();
            for (int i = page * PageSize; i < Math.Min(menu.Files.Count, (page + 1) * PageSize); i++)
                rows.Add([InlineKeyboardButton.WithCallbackData(menu.Files[i].Path, $"pf:{menu.Id}:pick:{i}")]);
            var nav = new List<InlineKeyboardButton>();
            if (page > 0) nav.Add(InlineKeyboardButton.WithCallbackData("Назад", $"pf:{menu.Id}:page:{(page-1)*PageSize}"));
            if ((page+1)*PageSize < menu.Files.Count) nav.Add(InlineKeyboardButton.WithCallbackData("Дальше", $"pf:{menu.Id}:page:{(page+1)*PageSize}"));
            if (nav.Count > 0) rows.Add(nav.ToArray());
            if (rows.Count > 0) keyboard = new InlineKeyboardMarkup(rows);
            reply = rows.Count == 0 ? "На принтере пока нет файлов .gcode." : $"Файлы принтера · страница {page+1} из {(menu.Files.Count+PageSize-1)/PageSize}";
        }
        catch (MoonrakerException ex) { reply = ex.Message; }
        await bot.SendMessage(chat, reply, replyMarkup: keyboard, cancellationToken: ct);
    }

    internal async Task UploadAsync(ITelegramBotClient bot, long chat, Document doc, CancellationToken ct)
    {
        string reply;
        try
        {
            if (printer?.CanControl != true) throw new MoonrakerException("Загрузка отключена в настройках принтера.");
            var name = doc.FileName;
            if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase) ||
                System.Text.Encoding.UTF8.GetByteCount(name) > 230 || name.Any(c => char.IsControl(c) || "/\\\"".Contains(c)))
                throw new MoonrakerException("Пришли документ с обычным именем и расширением .gcode.");
            if (doc.FileSize is not (> 0 and <= Limit)) throw new MoonrakerException("Допустимый размер файла — до 20 МБ.");
            var remote = await bot.GetFile(doc.FileId, ct);
            if (remote.FileSize != doc.FileSize) throw new MoonrakerException("Не удалось проверить размер файла.");
            using var data = new MemoryStream(new byte[(int)doc.FileSize.Value], writable: true);
            data.SetLength(0);
            await bot.DownloadFile(remote, data, ct);
            if (data.Length != doc.FileSize) throw new MoonrakerException("Файл получен не полностью.");
            data.Position = 0;
            var path = await printer.Files.UploadAsync(name, data, ct);
            reply = $"Загружен файл {path}. Для запуска открой «📂 Файлы принтера».";
        }
        catch (MoonrakerException ex) { reply = ex.Message; }
        catch (Exception) when (!ct.IsCancellationRequested) { reply = "Передача не подтверждена. Проверь список файлов принтера."; }
        await bot.SendMessage(chat, reply, cancellationToken: ct);
    }
}