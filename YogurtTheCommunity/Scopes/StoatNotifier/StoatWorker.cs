using System.Net.WebSockets;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using YogurtTheCommunity.Options;

namespace YogurtTheCommunity.StoatNotifier;

public class StoatWorker(
    IOptions<StoatNotifierOptions> notifierOptions,
    IOptions<TelegramOptions> telegramOptions,
    IHttpClientFactory httpClientFactory,
    StoatTelegramReporter reporter,
    ILogger<StoatWorker> logger) : BackgroundService
{
    private StoatNotifierOptions Options => notifierOptions.Value;
    private readonly Dictionary<string, (JsonElement Profile, DateTimeOffset RefreshAt)> users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VoiceChannel> channels = new(StringComparer.Ordinal);
    private DateTimeOffset retryUserLookupAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Options.Enabled)
        {
            logger.LogInformation("Stoat notifier is disabled (StoatNotifier.Enabled).");
            return;
        }

        var apiUrl = Options.ApiUrl.TrimEnd('/') + "/";
        if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var api) || api.Scheme is not ("https" or "http")
            || string.IsNullOrWhiteSpace(Options.Token) || Options.ChannelIds.Length == 0
            || Options.ChannelIds.Any(string.IsNullOrWhiteSpace)
            || Options.WaitBeforeStatusDelete < 0 || Options.WaitBeforeNotificationDelete < 0)
        {
            throw new InvalidOperationException(
                "Configure StoatNotifier ApiUrl and Token, at least one ChannelId, and non-negative deletion delays.");
        }

        if (telegramOptions.Value.TargetId == 0)
        {
            throw new InvalidOperationException("Configure Telegram.TargetId before enabling Stoat notifications.");
        }

        using var http = httpClientFactory.CreateClient(nameof(StoatWorker));
        http.BaseAddress = api;
        http.DefaultRequestHeaders.Add("X-Bot-Token", Options.Token);
        var delay = TimeSpan.FromSeconds(2);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var gateway = Options.WebSocketUrl;
                if (string.IsNullOrWhiteSpace(gateway))
                {
                    var instance = await http.GetFromJsonAsync<JsonElement>("", stoppingToken);
                    gateway = String(instance, "ws");
                }

                if (!Uri.TryCreate(gateway, UriKind.Absolute, out var gatewayUri)
                    || gatewayUri.Scheme is not ("ws" or "wss"))
                {
                    throw new InvalidOperationException(
                        "Stoat API did not provide a valid WebSocket URL. Check StoatNotifier.ApiUrl or WebSocketUrl.");
                }

                var socketUri = new UriBuilder(gatewayUri);
                var query = socketUri.Query.TrimStart('?');
                socketUri.Query = (query.Length > 0 ? query + "&" : "") + "version=1&format=json";
                await Connect(http, socketUri.Uri, () => delay = TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Stoat connection ended. Reconnecting in {Delay}.", delay);
            }

            await Task.Delay(delay, stoppingToken);
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
        }
    }

    private async Task Connect(HttpClient http, Uri gateway, Action onReady, CancellationToken stoppingToken)
    {
        using var socket = new ClientWebSocket();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        logger.LogInformation("Connecting to the Stoat gateway at {Host}:{Port}{Path}.",
            gateway.Host, gateway.Port, gateway.AbsolutePath);
        await socket.ConnectAsync(gateway, connectTimeout.Token);
        await Send(socket, new { type = "Authenticate", token = Options.Token }, connectTimeout.Token);

        channels.Clear();
        var ready = false;
        var heartbeat = Ping(socket, session);
        try
        {
            var buffer = new byte[16 * 1024];
            while (!session.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                using var receiveTimeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                receiveTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                WebSocketReceiveResult frame;
                do
                {
                    frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), receiveTimeout.Token);
                    if (frame.MessageType == WebSocketMessageType.Close)
                    {
                        logger.LogWarning("Stoat gateway closed the WebSocket ({CloseStatus}).", frame.CloseStatus);
                        return;
                    }
                    if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > 32 * 1024 * 1024)
                    {
                        throw new InvalidDataException("Invalid Stoat gateway JSON message.");
                    }

                    message.Write(buffer, 0, frame.Count);
                } while (!frame.EndOfMessage);

                message.Position = 0;
                using var json = await JsonDocument.ParseAsync(message, cancellationToken: session.Token);
                foreach (var item in Events(json.RootElement))
                {
                    var type = String(item, "type");
                    if (type == "Error")
                    {
                        var code = item.TryGetProperty("data", out var data) ? String(data, "type") : "";
                        if (code.Length == 0) code = String(item, "error");

                        throw new InvalidOperationException(code == "InvalidSession"
                            ? "Stoat rejected the bot token (InvalidSession)."
                            : "Stoat gateway returned an error.");
                    }

                    if (type == "Logout")
                    {
                        throw new InvalidOperationException("Stoat gateway logged the bot out.");
                    }

                    if (type == "Authenticated")
                    {
                        logger.LogInformation("Stoat bot authenticated.");
                    }
                    else if (type == "Ready")
                    {
                        await RestoreState(http, item, session.Token);
                        ready = true;
                        onReady();
                    }
                    else if (ready)
                    {
                        await Handle(http, type, item, session.Token);
                    }
                }
            }
        }
        finally
        {
            await session.CancelAsync();
            await heartbeat;
        }
    }

    private static async Task Ping(ClientWebSocket socket, CancellationTokenSource session)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
            while (await timer.WaitForNextTickAsync(session.Token))
            {
                await Send(socket, new { type = "Ping", data = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                    session.Token);
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
        }
        catch
        {
            await session.CancelAsync();
            throw;
        }
    }

    private async Task RestoreState(HttpClient http, JsonElement payload, CancellationToken token)
    {
        if (!payload.TryGetProperty("voice_states", out _))
        {
            throw new InvalidDataException("Stoat Ready did not include voice_states. Check the backend version.");
        }

        channels.Clear();
        foreach (var user in Array(payload, "users"))
        {
            CacheUser(String(user, "_id"), user.Clone());
        }

        foreach (var metadata in Array(payload, "channels"))
        {
            var id = String(metadata, "_id");
            if (Options.ChannelIds.Contains(id))
            {
                channels[id] = new VoiceChannel(String(metadata, "name", id), Description(metadata),
                    UserLimit(metadata));
            }
        }

        foreach (var state in Array(payload, "voice_states"))
        {
            if (!channels.TryGetValue(String(state, "id"), out var channel)) continue;

            foreach (var participant in Array(state, "participants"))
            {
                channel.Participants[String(participant, "id")] = VoiceState.From(participant);
            }
        }

        logger.LogInformation("Stoat gateway is ready. The bot can see {VisibleChannelCount} of {ChannelCount} configured channels.",
            channels.Count, Options.ChannelIds.Distinct().Count());

        foreach (var id in Options.ChannelIds.Distinct())
        {
            if (channels.TryGetValue(id, out var channel))
            {
                await RefreshCard(http, id, channel, token);
            }
            else
            {
                logger.LogWarning("Stoat bot cannot see configured channel {ChannelId}.", id);
                await reporter.UpdateCard(id, id, null, null, [], token);
            }
        }
    }

    private async Task Handle(HttpClient http, string type, JsonElement payload, CancellationToken token)
    {
        var id = String(payload, "id");
        var userId = String(payload, "user");
        switch (type)
        {
            case "VoiceChannelJoin":
                await Join(http, id, payload.GetProperty("state"), token);
                break;
            case "VoiceChannelLeave":
                await Leave(http, id, userId, token);
                break;
            case "VoiceChannelMove":
                await Leave(http, String(payload, "from"), userId, token);
                await Join(http, String(payload, "to"), payload.GetProperty("state"), token);
                break;
            case "UserVoiceStateUpdate":
                var channelId = String(payload, "channel_id");
                if (!channels.TryGetValue(channelId, out var channel)
                    || !channel.Participants.TryGetValue(id, out var previous)) break;

                var updated = previous.Apply(payload.GetProperty("data"));
                if (updated == previous) break;

                channel.Participants[id] = updated;
                if (!previous.ScreenSharing && updated.ScreenSharing && Options.NotifyOnScreenShare)
                {
                    var user = await GetUser(http, id, token);
                    await reporter.Notify($"{DisplayName(user)} started sharing their screen in {channel.Name}", token);
                }

                await RefreshCard(http, channelId, channel, token);
                break;
            case "ChannelCreate":
                id = String(payload, "_id");
                if (Options.ChannelIds.Contains(id))
                {
                    channels.TryAdd(id, new VoiceChannel(String(payload, "name", id),
                        Description(payload), UserLimit(payload)));
                }
                break;
            case "ChannelUpdate":
                if (!channels.TryGetValue(id, out var changed)) break;

                var data = payload.GetProperty("data");
                changed.Name = String(data, "name", changed.Name);
                var clear = Array(payload, "clear");
                if (data.TryGetProperty("description", out _) || clear.Any(field => field.GetString() == "Description"))
                {
                    changed.Description = Description(data);
                }

                if (data.TryGetProperty("voice", out _) || clear.Any(field => field.GetString() == "Voice"))
                {
                    changed.Limit = UserLimit(data);
                }

                await RefreshCard(http, id, changed, token);
                break;
            case "ChannelDelete":
                if (channels.Remove(id, out var removed))
                {
                    await reporter.UpdateCard(id, removed.Name, removed.Description, removed.Limit, [], token);
                }
                break;
            case "UserUpdate":
                if (users.TryGetValue(id, out var previousUser))
                {
                    // Refresh the full record on demand and retain the last good name if the API is down.
                    users[id] = (previousUser.Profile, DateTimeOffset.MinValue);
                }

                if (!channels.Values.Any(channel => channel.Participants.ContainsKey(id))) break;
                foreach (var (key, voice) in channels)
                {
                    if (voice.Participants.ContainsKey(id)) await RefreshCard(http, key, voice, token);
                }
                break;
        }
    }

    private async Task Join(HttpClient http, string channelId, JsonElement state, CancellationToken token)
    {
        if (!channels.TryGetValue(channelId, out var channel)) return;

        var id = String(state, "id");
        var participant = VoiceState.From(state);
        var joined = !channel.Participants.ContainsKey(id);
        channel.Participants[id] = participant;

        if (joined && Options.NotifyOnJoin)
        {
            var user = await GetUser(http, id, token);
            await reporter.Notify($"{DisplayName(user)} joined {channel.Name}", token);
        }

        await RefreshCard(http, channelId, channel, token);
    }

    private async Task Leave(HttpClient http, string channelId, string userId, CancellationToken token)
    {
        if (channels.TryGetValue(channelId, out var channel) && channel.Participants.Remove(userId))
        {
            await RefreshCard(http, channelId, channel, token);
        }
    }

    private async Task RefreshCard(HttpClient http, string id, VoiceChannel channel, CancellationToken token)
    {
        if (!Options.ShowChannelStatus) return;

        var rows = new List<string>();
        foreach (var (userId, state) in channel.Participants)
        {
            var user = await GetUser(http, userId, token);
            var flags = (state.ScreenSharing ? " 📺" : "") + (!state.Publishing ? " 🙊" : "")
                + (!state.Receiving ? " 🙉" : "") + (state.Camera ? " 📹" : "")
                + (user.ValueKind == JsonValueKind.Object && user.TryGetProperty("bot", out _) ? " 🤖" : "");
            var status = user.ValueKind == JsonValueKind.Object && user.TryGetProperty("status", out var value)
                ? String(value, "text") : "";
            var name = System.Net.WebUtility.HtmlEncode(DisplayName(user));
            rows.Add(name + flags + (status.Length == 0 ? "" : $" ({System.Net.WebUtility.HtmlEncode(status)})"));
        }

        await reporter.UpdateCard(id, channel.Name, channel.Description, channel.Limit, rows, token);
    }

    private async Task<JsonElement> GetUser(HttpClient http, string id, CancellationToken token)
    {
        users.TryGetValue(id, out var cached);
        var now = DateTimeOffset.UtcNow;
        if (now < cached.RefreshAt || now < retryUserLookupAt) return cached.Profile;

        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var response = await http.GetAsync($"users/{Uri.EscapeDataString(id)}",
                HttpCompletionOption.ResponseHeadersRead, lookup.Token);
            if (!response.IsSuccessStatusCode) return cached.Profile;

            var user = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: lookup.Token);
            if (UserName(user) is null) return cached.Profile;

            CacheUser(id, user);
            return user;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && lookup.IsCancellationRequested)
        {
            PauseUserLookups("timed out");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            PauseUserLookups(ex.GetType().Name);
        }

        return cached.Profile;
    }

    private void CacheUser(string id, JsonElement user)
    {
        if (id.Length > 0 && UserName(user) is not null)
            users[id] = (user, DateTimeOffset.UtcNow.AddMinutes(5));
    }

    private void PauseUserLookups(string reason)
    {
        retryUserLookupAt = DateTimeOffset.UtcNow.AddSeconds(15);
        logger.LogWarning("Stoat user lookup failed ({Reason}). Using cached names where available for 15 seconds.", reason);
    }

    private static string DisplayName(JsonElement user) => UserName(user) ?? "Unknown Stoat user";

    private static string? UserName(JsonElement user)
    {
        var name = String(user, "display_name");
        if (string.IsNullOrWhiteSpace(name)) name = String(user, "username");
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string Description(JsonElement channel) => String(channel, "description");

    private static int? UserLimit(JsonElement channel) =>
        channel.TryGetProperty("voice", out var voice) && voice.ValueKind == JsonValueKind.Object
        && voice.TryGetProperty("max_users", out var limit) && limit.ValueKind == JsonValueKind.Number
        && limit.TryGetInt32(out var count) ? count : null;

    private static string String(JsonElement value, string name, string fallback = "") =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString()! : fallback;

    private static JsonElement[] Array(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Array
            ? property.EnumerateArray().ToArray()
            : [];

    private static IEnumerable<JsonElement> Events(JsonElement payload) =>
        String(payload, "type") == "Bulk" ? Array(payload, "v").SelectMany(Events) : [payload];

    private static Task Send(ClientWebSocket socket, object payload, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(payload)),
            WebSocketMessageType.Text, true, token);

    private sealed class VoiceChannel(string name, string? description, int? limit)
    {
        public string Name { get; set; } = name;
        public string? Description { get; set; } = description;
        public int? Limit { get; set; } = limit;
        public Dictionary<string, VoiceState> Participants { get; } = new(StringComparer.Ordinal);
    }

    private sealed record VoiceState(bool Publishing, bool Receiving, bool ScreenSharing, bool Camera)
    {
        public static VoiceState From(JsonElement value) => new VoiceState(false, true, false, false).Apply(value);

        public VoiceState Apply(JsonElement value) => new(
            ReadFlag(value, "is_publishing", Publishing), ReadFlag(value, "is_receiving", Receiving),
            ReadFlag(value, "screensharing", ScreenSharing), ReadFlag(value, "camera", Camera));

        private static bool ReadFlag(JsonElement value, string name, bool fallback) =>
            value.TryGetProperty(name, out var property)
                && property.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? property.GetBoolean() : fallback;
    }
}
