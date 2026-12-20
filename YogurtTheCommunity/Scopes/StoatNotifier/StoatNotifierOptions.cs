namespace YogurtTheCommunity.StoatNotifier;

public class StoatNotifierOptions
{
    public bool Enabled { get; set; }
    public string? InstanceUrl { get; set; }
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

    internal (Uri Api, string? Gateway) ResolveEndpoints()
    {
        Uri? instance = null;
        if (!string.IsNullOrWhiteSpace(InstanceUrl))
        {
            if (!Uri.TryCreate(InstanceUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out instance)
                || instance.Scheme is not ("http" or "https")
                || instance.UserInfo.Length > 0 || instance.Query.Length > 0 || instance.Fragment.Length > 0)
            {
                throw new InvalidOperationException("Set StoatNotifier.InstanceUrl to an HTTP or HTTPS instance URL without credentials, a query, or a fragment.");
            }
        }

        var apiUrl = string.IsNullOrWhiteSpace(ApiUrl) ? null : ApiUrl.Trim().TrimEnd('/') + "/";
        var api = apiUrl is null && instance is not null ? new Uri(instance, "api/") : null;
        if (api is null && (!Uri.TryCreate(apiUrl, UriKind.Absolute, out api) || api.Scheme is not ("http" or "https")))
        {
            throw new InvalidOperationException("Set StoatNotifier.InstanceUrl or a valid HTTP or HTTPS ApiUrl.");
        }

        var gateway = WebSocketUrl?.Trim();
        if (string.IsNullOrWhiteSpace(gateway) && instance is not null)
        {
            gateway = new UriBuilder(new Uri(instance, "ws"))
            {
                Scheme = instance.Scheme == "https" ? "wss" : "ws",
                Port = instance.Port
            }.Uri.AbsoluteUri;
        }

        return (api, gateway);
    }
}
