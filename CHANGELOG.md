# Changelog

## v1.5.1

### Changed
- TTS volume range is now 0–100 (matches the actual SAPI scale; 100–125 had no effect).
- TTS HearYourself is now `true` by default (you hear your own TTS speech on your speakers).
- TTS Voice: an empty value now means "no voice selected" and `/tts` refuses to speak until you pick one. Type `default` to clear the voice.

### Fixed
- TTS: no more dips between sentence parts (fade now only at utterance start/end, not per-part boundary).
- TTS: the "nobody heard that" watchdog now shows diagnostic counters and the last recorded failure reason in chat.
- TTS: all diagnostic frame counters are now thread-safe.
- Stream-linker: `CancellationTokenSource` disposed on stop (leak fix).
- YouTube: HTTP responses disposed after reading (leak fix).
- Selection: last character of a split chat line is now selectable.
- Chat scroll: new messages during typing now track the scroll target correctly.
- `/reset` with empty default: shows "(empty)."
- `/set` with empty value: shows "was cleared".
- Profanity filter: removed fuzzy one-edit-away matching to reduce false positives.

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
