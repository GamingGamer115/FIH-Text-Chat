# FIH-Text-Chat

| Keybind | Feature |
| --- | --- |
| `T` | Open chat |
| `/` | Open a command |
| `Enter` | Send a message |
| `Shift+Enter` | New line (multi-line input) |
| `Esc` | Cancel/close chat |
| `Tab` | Complete a command or player name (hold to keep stepping) |
| `Up` / `Down` | Move through autocomplete suggestions (hold to keep stepping) |
| `Up` / `Down` with the caret at the start | Recall sent messages and commands; Down past the newest restores what you were typing |
| `Shift+Up` / `Shift+Down` | Select text in the input box |
| `Ctrl+Backspace` | Delete the word before the cursor (or the selected text) |
| `Ctrl+Delete` | Delete the word after the cursor (or the selected text) |
| `Ctrl+C` after selecting text | Copy selected chat text |

## Features
- Multiplayer chat. Messages up to 450 characters are sent as one message.
- **Text-to-speech**: `/tts <text>` says the text through your voice chat — everyone who can hear you hears it, with or without this mod. Windows-only, uses your installed Windows voices, nothing to install. `/ttsstop` stops it, `/ttsconfig` manages it (voice, rate, volume, and more). Bad words read as "beep", links as "link" (150 chars per spoken part).
- **Multi-line input** (on by default): the chat box grows over several lines as you type (Discord-style), with a character counter (`typed / limit`), its own scrollbar, and wheel scrolling over the input. `MultiLineInput` off restores the single-line box.
- Commands: help, history clearing, muting, action messages, configuration, text-to-speech, version checks, and stream chat linking.
- Autocomplete: press Tab to complete commands and player names; type @ followed by a name to get mention suggestions. Use Up/Down to navigate suggestions; hold them to keep stepping.
- History recall: Up at the start of your text walks to older messages, Down walks back and restores your in-progress text.
- Word deletion: Ctrl+Backspace / Ctrl+Delete removes whole words in the chat box, including any selected text.
- Mentions: highlight messages that mention your name and optionally play a ping sound.
- Chat history and timestamps: adjustable history length, message fade duration, smooth wheel scrolling, timestamps, and 12-/24-hour formatting.
- Link controls: block links and received messages, or click a link while chat is open and confirm before opening it.
- Profanity filtering: masks detected words with # characters. The filter includes multiple languages and supports a custom word list.
- Autocorrect (off by default): fixes common typos, tidies sentence starts and double spaces, and checks spelling against a bundled word list — only in the messages you send, with a short line showing what changed. It's conservative: lowercase words only, never touches URLs, numbers or @mentions, and leaves a word alone when more than one real word fits.
- Persistent mutes: muted players remain muted after restarting the game.
- In-game configuration: view, change, and reset settings with /config, /ttsconfig, or /streamlink; changes are validated before they are applied.
- Text selection: drag across chat text and press Ctrl+C to copy it.
- Stream chat linking: messages from your Twitch or YouTube live chat appear in your in-game chat (only on your screen), with a platform icon or badge, a per-second cap so a busy stream can't flood the chat, and Twitch emotes rendered as images (still and animated) where their name appears in the message.

- Input guard: while the chat is open, every other mod (and the game) is told that no key, button or axis is pressed, so hotkeys in other mods don't fire while you type. Mouse clicks are hidden from other mods only while the pointer is over the chat. Always on, no setting. Other mods can also check `AppDomain.CurrentDomain.GetData("TextChat.IsTyping")` (a bool).

Multiplayer Note: Players need Text Chat installed to see messages sent through this mod. Players without it can still appear in join/leave notifications. Text-to-speech is the exception: it speaks through the game's own voice chat, so everyone nearby hears it regardless of whether they have the mod.

## Settings overview
All settings can be viewed and changed with '/config'. Use '/config reset <setting>' to restore one default, or '/config reset all' to restore every default.
| Setting | Default | Purpose |
| --- | --- | --- |
| `MessageVisibleSeconds` | `10` | How long messages remain visible while chat is closed (2–120 seconds). |
| `FilterProfanity` | `true` | Mask detected profanity. |
| `BlockLinks` | `false` | Remove web links from sent and received messages instead of making them clickable. |
| `LinkWarning` | `true` | Ask for confirmation before opening a clicked link. |
| `MaxHistory` | `300` | Maximum number of chat lines in scroll-back history (50–1000). |
| `Timestamps` | `true` | Show timestamps on messages. |
| `Timestamp24Hour` | `true` | Use 24-hour timestamps instead of 12-hour AM/PM. |
| `Autocorrect` | `false` | Fix common typos, tidy sentence starts and double spaces, and check spelling (bundled word list) in the messages you send; you get a short line saying what was fixed. |
| `MentionHighlight` | `true` | Highlight messages that mention you. |
| `MentionPlainName` | `true` | Treat your plain name as a mention as well as `@name`. |
| `MentionSound` | `true` | Play a sound when you are mentioned. |
| `PingVolume` | `0.5` | Mention-ping volume (0–1). |
| `OffsetX` | `4` | Horizontal chat offset from the right edge (−600–1700). |
| `HudScale` | `1` | Size of the whole chat (0.5 = half, 2 = double) (range: 0.1 – 4) |
| `OffsetY` | `0` | Vertical chat offset from screen center (−480–480). |
| `ShowCharCounter` | `true` | Show the "typed / limit" character counter in the chat box; when off, the box uses its full width. |
| `MultiLineInput` | `true` | Let the chat box grow over several lines (Shift+Enter for new lines). Off = single-line box. |
| `OpacityChat` | `0.5` | Opacity of the dark background behind chat messages, 0 (transparent) to 1 (fully dark). |
| `OpacityInput` | `0.92` | Opacity of the input box's background, 0 (transparent) to 1 (fully dark). |
| `OpenKey` | `T` | Key that opens chat. |
| `SendKey` | `Enter` | Key that sends a message. |
| `SlashOpensCommand` | `true` | Open chat with `/` already entered when the slash key is pressed. |
| `DebugLog` | `false` | Write chat network and internal debug information (including text-to-speech activity) to the BepInEx log. |

Stream chat linking is managed with '/streamlink' (view with '/streamlink', reset with '/streamlink reset <setting|all>').
| Setting | Default | Purpose |
| --- | --- | --- |
| `Enabled` | `true` | Turn stream chat linking on or off. Connects only while in a lobby. |
| `Url` | *(none)* | Your Twitch channel link and/or YouTube live link (separated by a space). |
| `YouTubeApiKey` | *(none)* | Free YouTube Data API key, needed for YouTube links. |
| `ShowIcons` | `true` | Show a Twitch / YouTube icon before the viewer's name. When off, a colored `[Twitch]` / `[YouTube]` text badge is shown instead. |
| `ShowEmotes` | `true` | Render Twitch emotes as images (still and animated) where their name appears in a message; falls back to the text name if an emote can't load. |
| `MaxPerSecond` | `3` | Most stream messages shown per second (1–10); extras are hidden. |

Text-to-speech is managed with '/ttsconfig' (view with '/ttsconfig', reset with '/ttsconfig reset <setting|all>', list installed voices with '/ttsconfig voices', check the voice-chat hook with '/ttsconfig status').
| Setting | Default | Purpose |
| --- | --- | --- |
| `Enabled` | `true` | Turn the `/tts` command on or off. |
| `Voice` | *(none)* | Which installed Windows voice to use. Empty = no voice selected, and `/tts` refuses to speak until you pick one. List them with `/ttsconfig voices`; type `default` to clear the voice. |
| `Rate` | `0` | Speaking speed: −10 (slowest) to 10 (fastest), 0 = normal. |
| `Volume` | `100` | How loud the voice is, 0–100. 100 = MaxLevel (the voice's full 0–100 range). |
| `MaxLevel` | `100` | The real volume that 100 stands for (0–100); lower it to cap how loud the voice gets. |
| `HearYourself` | `true` | Also play the speech on your own speakers. |
| `AutoTTS` | `false` | Speak every plain chat message you send automatically, exactly like `/tts` (commands and `/me` are never spoken). |
