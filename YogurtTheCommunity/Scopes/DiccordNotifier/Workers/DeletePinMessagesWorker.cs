using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;
using YogurtTheCommunity.Abstractions;
using YogurtTheCommunity.Options;

namespace YogurtTheCommunity.DiscordNotifier.Workers;

public class DeletePinMessagesWorker(IOptions<TelegramOptions> telegramOptions) : ITelegramUpdateListener
{
    public async Task OnUpdate(ITelegramBotClient client, Update update, CancellationToken cts)
    {
        if (update is not { ChannelPost : { Chat.Id: var chatId, PinnedMessage: not null, MessageId: var messageId } }
            || chatId != telegramOptions.Value.TargetId) return;

        try
        {
            await client.DeleteMessage(chatId, messageId, cts);
        }
        catch
        {
            // ignored
        }
    }
}