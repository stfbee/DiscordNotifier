using Discord.WebSocket;
using Hangfire;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using YogurtTheCommunity.Options;

namespace YogurtTheCommunity.DiscordNotifier.Services;

public class ChannelsStateManager(
    ITelegramBotClient botClient,
    IOptions<DiscordNotifierOptions> notifierOptions,
    IOptions<TelegramOptions> telegramOptions,
    IBackgroundJobClient jobs,
    MessagesDataStorage messagesDataStorage)
{
    private long ChatId => telegramOptions.Value.TargetId;

    private int? ThreadId => telegramOptions.Value.ThreadId;

    private bool NeedToPinMessage => notifierOptions.Value.NeedToPinMessage;

    public async Task UpdateChannelInfo(SocketVoiceChannel voiceChannel)
    {
        var channelId = voiceChannel.Id;
        var tags = string.Empty;
        var hasUsers = voiceChannel.ConnectedUsers.Count > 0;

        if (voiceChannel.UserLimit.HasValue)
        {
            tags += $"{voiceChannel.ConnectedUsers.Count}/{voiceChannel.UserLimit}";
        }

        var users = hasUsers
            ? string.Join("\n", voiceChannel.ConnectedUsers.Select(UserToText).ToArray())
            : "Nobody here anymore...";

        var channelStatus = voiceChannel.Status is null ? string.Empty : "\n" + voiceChannel.Status;
        var stateMessage = $"[Discord] <b>{voiceChannel.Name}</b> {tags}{channelStatus}\n\n{users}";

        if (!await PublishChannelMessage(channelId.ToString(), ChatId, ThreadId, NeedToPinMessage, stateMessage))
        {
            return;
        }

        if (hasUsers)
        {
            await CancelChannelMessageDelete(channelId);
        }
        else
        {
            var jobId = jobs.Schedule(
                (ChannelsStateManager m) => m.DeleteChannelMessage(channelId),
                TimeSpan.FromSeconds(notifierOptions.Value.WaitBeforeStatusDelete)
            );

            await messagesDataStorage.SaveDeleteMessageJobId(channelId.ToString(), jobId);
        }
    }

    internal async Task<bool> PublishChannelMessage(
        string channelKey, long chatId, int? threadId, bool pinMessage, string text, bool replaceOnAnyEditError = true)
    {
        var messageId = await messagesDataStorage.GetChannelStateMessage(channelKey);
        if (messageId.HasValue)
        {
            try
            {
                await botClient.EditMessageText(chatId, messageId.Value, text, parseMode: ParseMode.Html);
                return true;
            }
            catch (ApiRequestException ex)
            {
                if (ex.Message.Contains("not modified")) return false;
                if (!replaceOnAnyEditError && !ex.Message.Contains("message to edit not found")) throw;
            }
        }

        var message = await botClient.SendMessage(chatId, text, parseMode: ParseMode.Html,
            messageThreadId: threadId);

        await messagesDataStorage.SetChannelStateMessage(channelKey, message.MessageId);
        if (pinMessage)
        {
            await botClient.PinChatMessage(chatId, message.MessageId);
        }

        return true;
    }

    public async Task DeleteChannelMessage(ulong channelId)
    {
        var messageId = await messagesDataStorage.GetChannelStateMessage(channelId.ToString());

        if (!messageId.HasValue) return;

        try
        {
            await botClient.DeleteMessage(ChatId, messageId.Value);
            await messagesDataStorage.SetChannelStateMessage(channelId.ToString(), null);
        }
        catch
        {
            // ignored
        }
    }

    public async Task CancelChannelMessageDelete(ulong channelId)
    {
        var jobId = await messagesDataStorage.GetDeleteMessageJobId(channelId.ToString());

        if (jobId is null) return;

        jobs.Delete(jobId);
    }

    private string UserToText(SocketGuildUser user)
    {
        var name = user.DisplayName;
        var tags = string.Empty;

        if (user.IsStreaming)
        {
            tags += "📺";
        }

        if (user.IsMuted || user.IsSelfMuted)
        {
            tags += "🙊";
        }

        if (user.IsDeafened || user.IsSelfDeafened)
        {
            tags += "🙉";
        }

        if (user.IsBot)
        {
            tags += "🤖";
        }

        if (user.IsVideoing)
        {
            tags += "📹";
        }

        var activities = string.Join(", ", user.Activities.Select(a => a.Name));

        var res = $"{name} {tags}";

        if (activities.Length > 0)
        {
            res += $" ({activities})";
        }

        return res;
    }
}