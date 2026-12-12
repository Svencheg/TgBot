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

public sealed class DatabaseService : IDisposable
{
    private readonly LiteDatabase _db;

    public DatabaseService(string dbPath = "tasks.db")
    {
        _db = new LiteDatabase(new ConnectionString { Filename = dbPath, Connection = ConnectionType.Direct });
    }

    public void Dispose() => _db.Dispose();

    // --- НАСТРОЙКИ ЧАСОВОГО ПОЯСА ---

    public int GetUserOffsetMinutes(long chatId)
    {
        var settings = _db.GetCollection<UserSettings>("user_settings");
        var user = settings.FindById(chatId);
        return user?.UtcOffsetMinutes ?? 0;
    }

    public void SetUserOffsetMinutes(long chatId, int offsetMinutes)
    {
        var settings = _db.GetCollection<UserSettings>("user_settings");
        settings.Upsert(new UserSettings
        {
            ChatId = chatId,
            UtcOffsetMinutes = offsetMinutes
        });
    }

    // --- МЕТОДЫ ДЛЯ ЗАДАЧ (ВСЁ В UTC) ---

    public void AddTask(long chatId, string text, DateTime remindAtUtc)
    {
        var tasks = _db.GetCollection<TaskItem>("tasks");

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
        var tasks = _db.GetCollection<TaskItem>("tasks");

        return tasks
            .Find(t => t.ChatId == chatId && !t.IsCompleted)
            .OrderBy(t => t.RemindAt)
            .ToList();
    }

    public List<TaskItem> GetDueTasks()
    {
        var tasks = _db.GetCollection<TaskItem>("tasks");

        var now = DateTime.UtcNow;
        return tasks
            .Find(t => !t.IsCompleted && t.RemindAt <= now)
            .ToList();
    }

    public bool MarkTaskCompleted(long chatId, int taskId)
    {
        var tasks = _db.GetCollection<TaskItem>("tasks");
        var task = tasks.FindById(taskId);
        if (task == null || task.ChatId != chatId) return false;
        task.IsCompleted = true;
        return tasks.Update(task);
    }

    public bool DeleteTask(long chatId, int taskId)
    {
        var tasks = _db.GetCollection<TaskItem>("tasks");
        var task = tasks.FindById(taskId);
        return task != null && task.ChatId == chatId && tasks.Delete(taskId);
    }

    public bool SnoozeTask(long chatId, int taskId, int addMinutes)
    {
        var tasks = _db.GetCollection<TaskItem>("tasks");
        var task = tasks.FindById(taskId);
        if (task == null || task.ChatId != chatId || addMinutes is not (15 or 60)) return false;
        task.RemindAt = DateTime.UtcNow.AddMinutes(addMinutes);
        task.IsCompleted = false;
        return tasks.Update(task);
    }

    // --- МЕТОДЫ ДЛЯ КОНТЕКСТА ДИАЛОГА ---

    public void ClearChatHistory(long chatId) =>
        _db.GetCollection<ChatHistoryItem>("chat_history").DeleteMany(h => h.ChatId == chatId);

    public void AddChatMessage(long chatId, string role, string message)
    {
        var history = _db.GetCollection<ChatHistoryItem>("chat_history");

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
        var history = _db.GetCollection<ChatHistoryItem>("chat_history");

        return history
            .Find(h => h.ChatId == chatId)
            .OrderByDescending(h => h.Id)
            .Take(limit)
            .OrderBy(h => h.Id)
            .Select(h => (h.Role, h.Message))
            .ToList();
    }
}
