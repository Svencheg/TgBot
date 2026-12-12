using Telegram.Bot.Types.ReplyMarkups;

namespace MyTgBot;

public static class Keyboards
{
    // 1. Постоянная нижняя клавиатура для быстрых вызовов
    public static ReplyKeyboardMarkup MainMenu => new(new[]
    {
        new KeyboardButton[] { "🖨 Принтер", "📷 Фото печати", "📋 Список задач" },
        new KeyboardButton[] { "📂 Файлы принтера", "📤 Загрузить G-code" },
        new KeyboardButton[] { "⏸ Пауза", "▶ Продолжить", "Отменить печать" },
        new KeyboardButton[] { "Добавить напоминание", "🕒 Настроить время" },
        new KeyboardButton[] { "Очистить диалог", "Помощь" }
    })
    {
        IsPersistent = true,
        ResizeKeyboard = true // Делает кнопки компактными по высоте, а не на пол-экрана
    };

    // 2. Инлайн-кнопки под сработавшим напоминанием
    public static InlineKeyboardMarkup ReminderActions(int taskId) => new(new[]
    {
        new[]
        {
            InlineKeyboardButton.WithCallbackData("✅ Готово", $"done:{taskId}"),
            InlineKeyboardButton.WithCallbackData("💤 +15 мин", $"snooze:{taskId}:15"),
            InlineKeyboardButton.WithCallbackData("💤 +1 час", $"snooze:{taskId}:60")
        }
    });

    // 3. Инлайн-кнопки удаления под списком активных задач
    public static InlineKeyboardMarkup TaskListActions(List<TaskItem> tasks)
    {
        var rows = new List<InlineKeyboardButton[]>();

        foreach (var task in tasks)
        {
            // Обрезаем слишком длинный текст задачи на кнопке, чтобы красиво влезал в экран телефона
            string shortTitle = task.Text.Length > 20 ? task.Text[..20] + "..." : task.Text;
            rows.Add(new[]
            {
                InlineKeyboardButton.WithCallbackData($"❌ Удалить: {shortTitle}", $"del:{task.Id}")
            });
        }

        return new InlineKeyboardMarkup(rows);
    }
}
