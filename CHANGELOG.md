# Changelog

## v1.5.1

### Fixed
- Emote cache self-heals if it's over the cap or tampered with.
- Twitch IRC pending buffer capped at 1 MB.
- Stream-linker no longer leaks HttpClient instances.
- IME cursor now follows the grown input bar.
- "N stream messages hidden" notice shows the correct platform (was always Twitch).
- Better error messages for `go.twitch.tv` vanity and `player.twitch.tv` embed links.

## v1.5.0

### New
- **Text-to-speech** — `/tts <text>` says the text through your voice chat, so everyone who can hear you hears it, with or without this mod. Windows-only, uses your installed Windows voices. `/ttsstop` stops it; `/ttsconfig` manages voice, speed, and volume.
- **Multi-line input** — the chat box grows over several lines as you type (Discord-style), with `Shift+Enter` for new lines. Off it goes back to the single-line box.
- **Character counter** — "typed / limit" shown in the input bar; toggle with `ShowCharCounter`.
- **Key repeat** — hold `Tab`, `Up`, or `Down` to keep stepping through suggestions.
- **Text selection** — `Shift+Up` / `Shift+Down` selects text in the input box.

### Changed
- Messages up to 450 characters are now sent as **one message** — no more splitting into parts.
- Smarter history recall: `Up` at the start of your text walks to older messages; `Down` past the newest restores what you were typing.
- Smooth wheel scrolling over the chat.
- `Enter` no longer auto-applies the highlighted suggestion (`Tab` does that).
