namespace YogurtTheCommunity.Options;

public class TelegramOptions
{
    public string Token { get; set; } = null!;

    public long TargetId { get; set; }

    public int? ThreadId { get; set; }
}