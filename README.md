# Text Chat 1.5.1 (Flipping is Hard, BepInEx IL2CPP)

Build: `dotnet build -c Release` (edit `GameDir` in TextChat.csproj if your install folder differs).
The DLL is copied to `BepInEx\plugins` automatically.

Open chat: T (or / for a command). Send: Enter. Cancel: Esc. Tab completes, Up/Down pick a suggestion.
Empty box + Up/Down: recall what you sent (messages and commands). Drag over chat text, Ctrl+C copies.
Links are clickable while the chat is open; you get an "Open this link?" question first (/config LinkWarning false turns it off).

Commands: /help /clear /mute <player> /unmute <player|all> /mutelist /me <action> /config [setting] [value] /version
Every setting is in BepInEx\config\com.gaminggamer.textchat.cfg and can be changed in game with /config.
Size: /config HudScale 0.5 (half size) ... /config HudScale 2 (double size); 0.1 to 4.
While you type, every other mod (and the game) is told that no key, button or axis is pressed, so hotkeys in other mods don't fire. Mouse clicks are hidden from other mods only while the pointer is over the chat. This is always on and has no setting. (Mods that read input some other way, or via OnGUI, aren't covered.)
Other mods can also check "is the player typing in chat?" with AppDomain.CurrentDomain.GetData("TextChat.IsTyping") (a bool).
Extra bad words: BepInEx\config\TextChat.BadWords.txt   Muted players: BepInEx\config\TextChat.Muted.txt

## Stream chat linking (Twitch / YouTube -> your game chat, only on your screen)
Turn it on with `/streamlink Enabled true` (or in the config: [StreamLink] Enabled = true). It only connects while you are in a lobby.
- Twitch: `/streamlink url https://twitch.tv/yourchannel`. Nothing else needed (anonymous, read-only).
- YouTube: `/streamlink url https://youtube.com/watch?v=VIDEOID` plus a free API key: `/streamlink YouTubeApiKey <key>`.
  Put the key in the config file instead of typing it in game while you stream.
- `/streamlink` lists the settings, `/streamlink status` shows the connection, `/streamlink reset <setting|all>` resets.
- Messages show a Twitch / YouTube icon before the name. `MaxPerSecond` limits how many show per second.
- Twitch messages show a small row of emote images under the text (up to 10 per message; extra names stay as text).
  `ShowEmotes` turns it off. Emotes download once from Twitch and are cached in `BepInEx\emotes\`.

`/version` lists who runs which Text Chat version, and who has no Text Chat.

## Text-to-speech (/tts)
`/tts <text>` says the text through your voice chat. Everyone who can hear you hears it, with or without this mod.
It uses Windows' built-in voices (nothing to install; Windows only). While it speaks it replaces your microphone.
If you are muted, nobody hears it (you get a note). `/ttsstop` stops it.
`/ttsconfig` lists the settings (Enabled, Voice, Rate, Volume, MaxChars, HearYourself); Tab shows examples.
`/ttsconfig voices` lists the installed voices, `/ttsconfig status` shows whether the voice chat hook is working.
Bad words are read as "beep" and links as "link". The "speaking" indicator is kept off for you while it speaks (best effort).
