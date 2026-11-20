namespace MyTgBot;

public class TaskItem
{
    public int Id { get; set; }
    public long ChatId { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTime RemindAt { get; set; }
    public bool IsCompleted { get; set; }
}
