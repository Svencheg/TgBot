using LiteDB;

namespace MyTgBot;

public class ChatHistoryItem
{
    public int Id { get; set; }
    public long ChatId { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

// Новая модель для хранения настроек часового пояса пользователя
public class UserSettings
{
    [BsonId]
    public long ChatId { get; set; }
    public int UtcOffsetMinutes { get; set; } = 0; // По умолчанию UTC+0, пока пользователь не задаст своё время
}

public class DatabaseService
{
    private readonly string _dbPath;

    public DatabaseService(string dbPath = "tasks.db")
    {
        _dbPath = $"Filename={dbPath};Connection=shared";
    }

    // --- НАСТРОЙКИ ЧАСОВОГО ПОЯСА ---

    public int GetUserOffsetMinutes(long chatId)
    {
        using var db = new LiteDatabase(_dbPath);
        var settings = db.GetCollection<UserSettings>("user_settings");
        var user = settings.FindById(chatId);
        return user?.UtcOffsetMinutes ?? 0;
    }

    public void SetUserOffsetMinutes(long chatId, int offsetMinutes)
    {
        using var db = new LiteDatabase(_dbPath);
        var settings = db.GetCollection<UserSettings>("user_settings");
        settings.Upsert(new UserSettings
        {
            ChatId = chatId,
            UtcOffsetMinutes = offsetMinutes
        });
    }

    // --- МЕТОДЫ ДЛЯ ЗАДАЧ (ВСЁ В UTC) ---

    public void AddTask(long chatId, string text, DateTime remindAtUtc)
    {
        using var db = new LiteDatabase(_dbPath);
        var tasks = db.GetCollection<TaskItem>("tasks");

        tasks.Insert(new TaskItem
        {
            ChatId = chatId,
            Text = text,
            RemindAt = remindAtUtc,
            IsCompleted = false
        });
    }

    public List<TaskItem> GetActiveTasks(long chatId)
    {
        using var db = new LiteDatabase(_dbPath);
        var tasks = db.GetCollection<TaskItem>("tasks");

        return tasks
            .Find(t => t.ChatId == chatId && !t.IsCompleted)
            .OrderBy(t => t.RemindAt)
            .ToList();
    }

    public List<TaskItem> GetDueTasks()
    {
        using var db = new LiteDatabase(_dbPath);
        var tasks = db.GetCollection<TaskItem>("tasks");

        // Сравниваем строго с мировым временем UtcNow
        return tasks
            .Find(t => !t.IsCompleted && t.RemindAt <= DateTime.UtcNow)
            .ToList();
    }

    public void MarkTaskCompleted(int taskId)
    {
        using var db = new LiteDatabase(_dbPath);
        var tasks = db.GetCollection<TaskItem>("tasks");

        var task = tasks.FindById(taskId);
        if (task != null)
        {
            task.IsCompleted = true;
            tasks.Update(task);
        }
    }

      public void DeleteTask(int taskId)
    {
        using var db = new LiteDatabase(_dbPath);
        var tasks = db.GetCollection<TaskItem>("tasks");
        tasks.Delete(taskId);
    }

    public void SnoozeTask(int taskId, int addMinutes)
    {
        using var db = new LiteDatabase(_dbPath);
        var tasks = db.GetCollection<TaskItem>("tasks");

        var task = tasks.FindById(taskId);
        if (task != null)
        {
            task.RemindAt = DateTime.UtcNow.AddMinutes(addMinutes);
            task.IsCompleted = false; // Снова делаем задачу активной!
            tasks.Update(task);
        }
    }


    // --- МЕТОДЫ ДЛЯ КОНТЕКСТА ДИАЛОГА ---

    public void AddChatMessage(long chatId, string role, string message)
    {
        using var db = new LiteDatabase(_dbPath);
        var history = db.GetCollection<ChatHistoryItem>("chat_history");

        history.Insert(new ChatHistoryItem
        {
            ChatId = chatId,
            Role = role,
            Message = message,
            CreatedAt = DateTime.UtcNow
        });
    }

    public List<(string Role, string Message)> GetRecentContext(long chatId, int limit = 10)
    {
        using var db = new LiteDatabase(_dbPath);
        var history = db.GetCollection<ChatHistoryItem>("chat_history");

        return history
            .Find(h => h.ChatId == chatId)
            .OrderByDescending(h => h.Id)
            .Take(limit)
            .OrderBy(h => h.Id)
            .Select(h => (h.Role, h.Message))
            .ToList();
    }
}
