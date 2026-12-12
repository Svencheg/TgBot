using System.Globalization;
using System.Security.Cryptography;

namespace MyTgBot;

internal sealed class PrinterControls(MoonrakerService moonraker, bool allowControl, TimeProvider? time = null)
{
    internal MoonrakerService Files => moonraker;
    internal bool CanControl => allowControl;
    private sealed record PendingCancel(string Code, string Filename, double Duration, DateTimeOffset ExpiresAt);
    private readonly Dictionary<long, PendingCancel> _pending = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _clock = time ?? TimeProvider.System;

    internal async Task<string> RunAsync(string command, string argument, long userId, CancellationToken token)
    {
        if (command == "/printer")
            return Format(await moonraker.GetStatusAsync(token));
        if (!allowControl)
            return "Управление выключено. Статус доступен через /printer.";

        await _gate.WaitAsync(token);
        try
        {
            var status = await moonraker.GetStatusAsync(token);
            if (status.KlipperState != "ready")
                return "Klipper не готов. Посмотри /printer.";

            switch (command)
            {
                case "/pause" when status.PrintState == "printing":
                    await moonraker.ExecuteAsync(MoonrakerPrintAction.Pause, token);
                    return "Moonraker принял команду паузы. Проверить состояние: /printer.";
                case "/resume" when status.PrintState == "paused":
                    await moonraker.ExecuteAsync(MoonrakerPrintAction.Resume, token);
                    return "Moonraker принял команду продолжения. Проверить состояние: /printer.";
                case "/cancel" when status.PrintState is "printing" or "paused"
                                    && !string.IsNullOrWhiteSpace(status.Filename)
                                    && status.PrintDurationSeconds is >= 0:
                    var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
                    _pending[userId] = new(code, status.Filename, status.PrintDurationSeconds.Value,
                        _clock.GetUtcNow().AddSeconds(30));
                    return $"Отменить печать {status.Filename}? В течение 30 секунд отправь /cancel_confirm {code}.";
                case "/cancel_confirm":
                    if (!_pending.TryGetValue(userId, out var pending) ||
                        pending.ExpiresAt <= _clock.GetUtcNow() || !pending.Code.Equals(argument, StringComparison.OrdinalIgnoreCase))
                        return "Нет действующего подтверждения. Сначала отправь /cancel.";
                    _pending.Remove(userId);
                    if (status.PrintState is not ("printing" or "paused") || status.Filename != pending.Filename ||
                        status.PrintDurationSeconds is not >= 0 || status.PrintDurationSeconds.Value < pending.Duration)
                        return "Задание изменилось. Ничего не отменено.";
                    await moonraker.ExecuteAsync(MoonrakerPrintAction.Cancel, token);
                    return "Moonraker принял команду отмены. Проверить состояние: /printer.";
                default:
                    return "Эта команда недоступна при текущем состоянии печати. Посмотри /printer.";
            }
        }
        finally { _gate.Release(); }
    }

    private static string Format(MoonrakerPrintStatus s)
    {
        if (s.KlipperState != "ready")
            return $"Klipper: {s.KlipperState}" + (string.IsNullOrWhiteSpace(s.KlipperMessage) ? "" : $"\n{s.KlipperMessage}");
        var state = s.PrintState switch
        {
            "printing" => "печать", "paused" => "пауза", "standby" => "ожидание",
            "complete" => "завершено", "cancelled" => "отменено", "error" => "ошибка",
            _ => s.PrintState ?? "нет данных"
        };
        var lines = new List<string> { $"Принтер: {state}" };
        if (!string.IsNullOrWhiteSpace(s.Filename)) lines.Add($"Файл: {s.Filename}");
        if (s.Progress is double p && double.IsFinite(p)) lines.Add($"Прогресс: {Math.Clamp(p, 0, 1):P0}");
        if (s.PrintDurationSeconds is double seconds && seconds is >= 0 and < 31536000)
            lines.Add($"Время печати: {TimeSpan.FromSeconds(seconds).ToString("c", CultureInfo.InvariantCulture)}");
        if (s.CurrentLayer is int layer)
            lines.Add($"Слой: {layer}" + (s.TotalLayers is int total ? $"/{total}" : ""));
        if (s.NozzleTemperature is double nozzle) lines.Add($"Сопло: {Temp(nozzle, s.NozzleTarget)}");
        if (s.BedTemperature is double bed) lines.Add($"Стол: {Temp(bed, s.BedTarget)}");
        if (!string.IsNullOrWhiteSpace(s.PrintMessage)) lines.Add(s.PrintMessage);
        return string.Join('\n', lines);
    }

    private static string Temp(double measured, double? target) =>
        target is double t ? $"{measured:0.#} / {t:0.#} °C" : $"{measured:0.#} °C";
}
