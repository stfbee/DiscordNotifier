Just a simple service for notifying about discord channel joins to Telegram

# Quick Start

## Discord Bot
1. Create Discord app via [official guide](https://discord.com/developers/docs/quick-start/getting-started)
2. Copypaste token from "Bot" page to `appsettings.json` (`DiscordNotifier.Token` section)
3. Turn off "Public bot" setting

## Telegram Section
1. Create Telegram bot via [@BotFather](https://t.me/BotFather)
2. Copypaste bot's token to `appsettings.json` (`Telegram.Token` section)
3. Goto `https://api.telegram.org/bot<token>/getUpdates` via your browser
4. Add bot to your channel/chat
5. If you are want to specify topic, create it and send any message to it
6. Refresh page at browser
7. You will see some events about chat, you need next values:
```json
{
  "ok": true,
  "result": [
    {
      "update_id": 112498495,
      "message": {
        "message_id": 69978,
        ...
        "chat": {
          "id": -10101782938225, <--- This is Telegram.TargetId
          "title": "...",
        },
        "new_chat_participant": {
          "id": <yours_bot_id>,
          "is_bot": true,
          "first_name": "<Your's bot name>",
          "username": "<yours_bot_username>"
        },
        ...
      }
    },
    {
      "message": {
        "message_id": ...,
        ...
        "message_thread_id": 69979, <--- This is Telegram.ThreadId
        "forum_topic_created": {
          "name": "<Topic name>",
          ...
        },
        "is_topic_message": true
      }
    }
  ]
}
```
8. Set `Telegram.TargetId` and, for a forum topic, `Telegram.ThreadId` in
   `appsettings.json`. Discord and Stoat share this destination. Existing
   deployments can keep `DiscordNotifier.TelegramTargetId` and
   `DiscordNotifier.TelegramThreadId`. Both workers use those values when
   `Telegram.TargetId` is unset or zero.

## Deploy and run

### Docker Compose
Just start it via `docker compose up -d`

### Any other way
Change `ConnectionStrings.Redis` field at `appsettings.json` to correct value and start app as you want.
## Deploy through Portainer from Git

Point the stack at this repository and use `docker-compose.yml` as its
Compose path. Set the following values in **Environment variables** and
redeploy the stack.

```dotenv
ConnectionStrings__Redis=redis:6379
Telegram__Token=telegram-bot-token
Telegram__TargetId=-1001234567890
DiscordNotifier__Enabled=true
DiscordNotifier__Token=discord-bot-token
StoatNotifier__Enabled=true
StoatNotifier__InstanceUrl=https://stoat.example.com/
StoatNotifier__Token=stoat-bot-token
StoatNotifier__ChannelIds__0=01EXAMPLEVOICECHANNELID001
```

Set `Telegram__ThreadId` for a forum topic. For a Stoat-only deployment
set `DiscordNotifier__Enabled=false` and omit the Discord token. Set
`StoatNotifier__ApiUrl` or `StoatNotifier__WebSocketUrl` only if you
need custom routes. For additional monitored channels, add their indexed
`StoatNotifier__ChannelIds__N` entries to the Compose environment list
and to the stack variables. Keep real tokens in Portainer.

## Stoat voice notifications

The worker uses the Stoat LiveKit gateway events. It was implemented against the
Stoat v0.16.5 protocol. In your Stoat deployment directory, run
`docker compose images api events voice-ingress` to check your image tags. It can send a Telegram message when someone joins a
configured channel or starts sharing a screen. It also tracks departures,
moves, and changes to the microphone and camera in a Telegram message that
lists current participants. An empty channel's message expires after a delay.

1. Sign in to your own Stoat web client. Open **User Settings → My Bots**,
   create a bot, and open its settings.
2. Select **Copy Token** and save the token locally. Use **Invite Bot** to add
   the bot to your Stoat server and give its role **ViewChannel** on the voice
   channels that you want to monitor. You can use the invite URL under your
   instance's own hostname if your client opens another hostname.
3. Copy the channel IDs from the web client's channel URLs or context menu.
4. Edit the `StoatNotifier` section in the existing
   `YogurtTheCommunity/appsettings.json`. Both workers use the same
   `Telegram` settings above. Set `DiscordNotifier.Enabled` to `false` for a
   Stoat-only deployment. With the included Compose file,
   `ConnectionStrings.Redis` should point to `redis:6379`.

```json
{
  "StoatNotifier": {
    "Enabled": true,
    "InstanceUrl": "https://stoat.example.com/",
    "Token": "stoat-bot-token",
    "ChannelIds": ["01EXAMPLEVOICECHANNELID001"]
  }
}
```

Add more entries to `ChannelIds` to watch more channels. Set
`NeedToPinMessage` in `StoatNotifier` to `true` if the Telegram bot can
pin messages. Set `NotifyOnJoin`, `NotifyOnScreenShare`, or
`ShowChannelStatus` to `false` to disable that feature.
`WaitBeforeNotificationDelete` sets how long join and screen-sharing
notifications stay in Telegram. It defaults to 60 seconds. Set it to
`0` to keep those notifications. `WaitBeforeStatusDelete` controls the
empty channel card and also defaults to 60 seconds.

Run `docker compose up -d --build`. With the standard self-hosted routes,
`InstanceUrl` supplies both the API path `/api` and the WebSocket path `/ws`.
In Portainer, pass the instance URL to the container as
`StoatNotifier__InstanceUrl`.

For a reverse proxy with custom routes, set `StoatNotifier.ApiUrl` or
`StoatNotifier.WebSocketUrl` to override the corresponding default. With
only `ApiUrl` configured, the bot reads the WebSocket URL from the API root.
The container needs access to both endpoints and Telegram.

Keep real tokens out of Git. You can supply them at runtime through
`Telegram__Token` and `StoatNotifier__Token` if your deployment already
injects environment variables. To use both integrations, enable Discord
and Stoat in the same deployment so one worker receives Telegram updates.
