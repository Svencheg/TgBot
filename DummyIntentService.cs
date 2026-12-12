using System.Text.RegularExpressions;

namespace MyTgBot;

public class DummyIntentService : IIntentService
{
    public Task<IntentResult> AnalyzeMessageAsync(
        string userMessage, 
        List<(string Role, string Message)> context,
        int userOffsetMinutes, CancellationToken cancellationToken = default)
    {
        var text = userMessage.Trim();

        // 1. Настройка часового пояса по текущему времени пользователя: "/time 13:45"
        var timeMatch = Regex.Match(text, @"^/time\s+(\d{1,2}):(\d{2})$", RegexOptions.IgnoreCase);
        if (timeMatch.Success)
        {
            int userHour = int.Parse(timeMatch.Groups[1].Value);
            int userMinute = int.Parse(timeMatch.Groups[2].Value);

            if (userHour is >= 0 and <= 23 && userMinute is >= 0 and <= 59)
            {
                var utcNow = DateTime.UtcNow;
                var userTimeToday = new DateTime(utcNow.Year, utcNow.Month, utcNow.Day, userHour, userMinute, 0, DateTimeKind.Utc);
                
                double rawDiff = (userTimeToday - utcNow).TotalMinutes;
                if (rawDiff < -720) rawDiff += 1440;
                if (rawDiff > 720) rawDiff -= 1440;

                int offsetMinutes = (int)(Math.Round(rawDiff / 15.0) * 15);
                double hours = offsetMinutes / 60.0;
                string sign = hours >= 0 ? "+" : "";

                return Task.FromResult(new IntentResult(
                    UserIntent.SetTimeZone,
                    null,
                    null,
                    offsetMinutes,
                    $"Часовой пояс настроен: UTC{sign}{hours:0.##}. Теперь все напоминания будут показываться по твоему местному времени!"
                ));
            }
        }

        // 2. Запрос списка задач
        if (text.Equals("/list", StringComparison.OrdinalIgnoreCase) || 
            text.Equals("задачи", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("📋 Список задач", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new IntentResult(
                UserIntent.ListTasks, null, null, null, "Вот твои активные напоминания:"
            ));
        }
      
        // 2,5. Запрос кнопки настройки времени
        if (text.Equals("🕒 Настроить время", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new IntentResult(
                UserIntent.Help,
                null,
                null,
                null,
                "Напиши своё текущее время в формате:\n`/time 14:30`"
            ));
        }


        // 3. Помощь
        if (text.Equals("/start", StringComparison.OrdinalIgnoreCase) || 
            text.Equals("/help", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new IntentResult(
                UserIntent.Help,
                null,
                null,
                null,
                "Я трекер задач.\n\n" +
                "1. Сначала настрой своё время командой:\n" +
                "• `/time 13:45` (укажи, сколько у тебя сейчас на часах)\n\n" +
                "2. Как ставить напоминания:\n" +
                "• `10м Проверить чайник`\n" +
                "• `2ч Сделать перерыв`\n" +
                "• `/list` или `задачи` — посмотреть список"
            ));
        }

        // 4. Парсинг "15м Текст" или "2ч Текст"
        var match = Regex.Match(text, @"^(\d+)\s*(м|мин|ч|час)\s+(.+)$", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            if (!int.TryParse(match.Groups[1].Value, out var amount) || amount is <= 0 or > 525600 ||
                match.Groups[2].Value.StartsWith("ч") && amount > 8760)
                return Task.FromResult(new IntentResult(UserIntent.Help, null, null, null,
                    "Укажи срок от 1 минуты до 1 года."));

            string unit = match.Groups[2].Value.ToLower();
            string taskText = match.Groups[3].Value.Trim();
            if (taskText.Length is 0 or > 1000)
                return Task.FromResult(new IntentResult(UserIntent.Help, null, null, null,
                    "Укажи текст напоминания длиной до 1000 символов."));

            DateTime remindAtUtc = unit.StartsWith("ч") 
                ? DateTime.UtcNow.AddHours(amount) 
                : DateTime.UtcNow.AddMinutes(amount);

            DateTime userLocalTime = remindAtUtc.AddMinutes(userOffsetMinutes);

            return Task.FromResult(new IntentResult(
                UserIntent.CreateTask,
                taskText,
                remindAtUtc,
                null,
                $"Принято! Напомню «{taskText}» в {userLocalTime:HH:mm}."
            ));
        }

        // 5. Обычный чат (заглушка)
        return Task.FromResult(new IntentResult(
            UserIntent.Chat,
            null,
            null,
            null,
            $"[Заглушка ИИ]: Пока не умею поддерживать диалог. Попробуй «15м Текст» или настрой время через «/time ЧЧ:ММ»."
        ));
    }
}
