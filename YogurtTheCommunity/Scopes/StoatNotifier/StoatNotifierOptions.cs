namespace YogurtTheCommunity.StoatNotifier;

public class StoatNotifierOptions
{
    public bool Enabled { get; set; }
    public string ApiUrl { get; set; } = "";
    public string? WebSocketUrl { get; set; }
    public string Token { get; set; } = "";
    public string[] ChannelIds { get; set; } = [];
    public bool NotifyOnJoin { get; set; } = true;
    public bool NotifyOnScreenShare { get; set; } = true;
    public bool ShowChannelStatus { get; set; } = true;
    public bool NeedToPinMessage { get; set; }
    public int WaitBeforeNotificationDelete { get; set; } = 60;
    public int WaitBeforeStatusDelete { get; set; } = 60;
}
