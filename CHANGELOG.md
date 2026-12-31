# Changelog

## v1.5.3

### Fixed
- TTS: hooks now install cleanly on all supported game builds — voice types are resolved by full name against the game assemblies first, with a guarded fallback for older builds. Also removes the HarmonyX assembly-scan warnings during TTS setup.

## v1.5.2

### Added
- Autocorrect (off by default): fixes common typos, tidies sentence starts and double spaces, and checks spelling against a bundled word list. Outgoing messages only, with a line showing what changed; never touches URLs, numbers or @mentions.
- Auto-TTS (off by default): speak every plain chat message you send, exactly like /tts. Commands and /me are never spoken.
- Opacity settings for the chat background and input box (OpacityChat, OpacityInput); defaults keep the original look.
- Mod-menu unload/reload: unloading tears everything down cleanly (threads, Harmony patches, emote cache, key hooks), and reloading behaves like a fresh install.

### Changes
- TTS: speaking while muted no longer drops your voice — it goes out and is counted as a "muted push" in /ttsconfig status.
- TTS fallback cadence now matches the game's frame length, so speech plays at the right speed.
- Install report now says "PARTIALLY installed" when the input hook is missing, so you know speech can't be injected yet.
- Old config keys (PanelOpacity, InputOpacity, Auto) migrate to the new names on load, values kept.

### Fixed
- Emote cache: bad downloads are deleted instead of served, undecodable entries self-heal on load, and downloads are size-capped.
- TTS: fixed a stale result leaking into the next session, an unbounded pending queue, and runaway speech-engine respawns.
- Twitch: messages arriving before the JOIN handshake are re-queued (up to 3 retries) instead of lost.
- YouTube: duplicate messages dropped, messages over 1 MB rejected, socket disposed safely.
- GIF decoding: dispose leaks and LZW edge cases fixed.
- /mute no longer lets you mute yourself.
- Timestamps anchor correctly and emote-slot selection works in multi-slot lines.
- /clear resets text selection.
- O(1) lookups in the hot chat paths.
- Stream-link queue capped at 500 entries.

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
