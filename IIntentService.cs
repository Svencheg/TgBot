namespace MyTgBot;

public enum UserIntent
{
    CreateTask,
    ListTasks,
    SetTimeZone, // Новое намерение: настройка часового пояса
    Chat,
    Help,
    PrinterPhoto, PrintFiles, UploadHelp, PrinterStatus, PausePrint, ResumePrint, CancelPrint, ResetChat,
    ReminderHelp, TimeHelp, CompleteTask, DeleteTask, Snooze15, Snooze60, LightOn, LightOff, LightStatus, LightBrightness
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
        int userOffsetMinutes,
        CancellationToken cancellationToken = default
    );
}
