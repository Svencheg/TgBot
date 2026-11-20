namespace MyTgBot;

public enum UserIntent
{
    CreateTask,
    ListTasks,
    SetTimeZone, // Новое намерение: настройка часового пояса
    Chat,
    Help
}

public record IntentResult(
    UserIntent Intent,
    string? TaskText,
    DateTime? RemindAtUtc,
    int? NewOffsetMinutes,
    string ReplyMessage
);

public interface IIntentService
{
    Task<IntentResult> AnalyzeMessageAsync(
        string userMessage, 
        List<(string Role, string Message)> context,
        int userOffsetMinutes
    );
}
