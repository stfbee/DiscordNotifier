using System.Net;
using System.Text;
using Hangfire;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using YogurtTheCommunity.DiscordNotifier.Services;
using YogurtTheCommunity.Options;

namespace YogurtTheCommunity.StoatNotifier;

public class StoatTelegramReporter(
    IOptions<StoatNotifierOptions> notifierOptions,
    IOptions<TelegramOptions> telegramOptions,
    ITelegramBotClient telegram,
    ChannelsStateManager cards,
    MessagesDataStorage storage,
    IBackgroundJobClient jobs,
    ILogger<StoatTelegramReporter> logger)
{
    private readonly SemaphoreSlim gate = new(1);
    private StoatNotifierOptions Options => notifierOptions.Value;
    private long ChatId => telegramOptions.Value.TargetId;
    private int? ThreadId => telegramOptions.Value.ThreadId;

    public async Task Notify(string message, CancellationToken token)
    {
        try
        {
            var sent = await telegram.SendMessage(ChatId, $"[Stoat] {message}", messageThreadId: ThreadId, cancellationToken: token);
            if (Options.WaitBeforeNotificationDelete > 0)
            {
                jobs.Schedule<StoatTelegramReporter>(reporter => reporter.DeleteTelegramMessage(sent.Chat.Id, sent.MessageId),
                    TimeSpan.FromSeconds(Options.WaitBeforeNotificationDelete));
            }
        }
        catch (RequestException ex) when (!token.IsCancellationRequested)
        {
            LogTelegramFailure("send notification", ex);
        }
    }

    public async Task UpdateCard(string channelId, string name, string? description, int? limit,
        IReadOnlyCollection<string> participants, CancellationToken token)
    {
        if (!Options.ShowChannelStatus) return;

        var key = ChannelKey(channelId);
        await gate.WaitAsync(token);
        try
        {
            var occupied = participants.Count > 0;
            if (occupied)
            {
                await storage.SaveDeleteMessageJobId(key, null);
            }
            else if (await storage.GetChannelStateMessage(key) is null)
            {
                return;
            }

            await cards.PublishChannelMessage(key, ChatId, ThreadId,
                Options.NeedToPinMessage, CardText(name, description, limit, participants),
                replaceOnAnyEditError: false);

            if (!occupied && await storage.GetDeleteMessageJobId(key) is null)
            {
                var generation = Guid.NewGuid().ToString("N");
                jobs.Schedule<StoatTelegramReporter>(
                    reporter => reporter.DeleteEmptyCard(channelId, generation),
                    TimeSpan.FromSeconds(Options.WaitBeforeStatusDelete));
                await storage.SaveDeleteMessageJobId(key, generation);
            }
        }
        catch (RequestException ex) when (!token.IsCancellationRequested)
        {
            LogTelegramFailure("update channel status", ex);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteEmptyCard(string channelId, string generation)
    {
        if (!Options.Enabled || !Options.ShowChannelStatus) return;

        var key = ChannelKey(channelId);
        await gate.WaitAsync();
        try
        {
            if (await storage.GetDeleteMessageJobId(key) != generation) return;

            var messageId = await storage.GetChannelStateMessage(key);
            if (messageId.HasValue)
            {
                await DeleteTelegramMessage(ChatId, messageId.Value);
                await storage.SetChannelStateMessage(key, null);
            }

            await storage.SaveDeleteMessageJobId(key, null);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteTelegramMessage(long chatId, int messageId)
    {
        try
        {
            await telegram.DeleteMessage(chatId, messageId);
        }
        catch (ApiRequestException ex) when (ex.Message.Contains("message to delete not found"))
        {
            // A moderator or an earlier job may have already removed the message.
        }
    }

    private void LogTelegramFailure(string operation, RequestException exception)
    {
        if (exception is ApiRequestException api)
        {
            logger.LogWarning("Stoat notifier could not {Operation} in Telegram (Bot API error {ErrorCode}).",
                operation, api.ErrorCode);
        }
        else
        {
            logger.LogWarning("Stoat notifier could not {Operation} in Telegram (request failed).", operation);
        }
    }

    private static string CardText(string name, string? description, int? limit,
        IReadOnlyCollection<string> participants)
    {
        const int maxCardLength = 4096;
        var count = limit is null ? "" : $" {participants.Count}/{limit}";
        var text = new StringBuilder($"[Stoat] <b>{WebUtility.HtmlEncode(name)}</b>{count}");
        var status = WebUtility.HtmlEncode(description);
        if (!string.IsNullOrWhiteSpace(status) && text.Length + status.Length < maxCardLength / 2)
        {
            text.Append('\n').Append(status);
        }

        if (participants.Count == 0) return text.Append("\n\nNobody here anymore…").ToString();

        text.Append('\n');
        var remaining = participants.Count;
        foreach (var participant in participants)
        {
            // Leave room for the omitted-participant notice and keep HTML entities intact.
            if (text.Length + participant.Length + 32 > maxCardLength) break;

            text.Append('\n').Append(participant);
            remaining--;
        }

        if (remaining > 0) text.Append($"\n… and {remaining} more");
        return text.ToString();
    }

    private string ChannelKey(string channelId) =>
        $"stoat:{ChatId}:{ThreadId}:{channelId}";
}
