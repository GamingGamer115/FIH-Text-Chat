using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BepInEx.Configuration;
using UnityEngine.InputSystem;

namespace TextChat
{
    /// <summary>
    /// Every option lives in the BepInEx config file AND can be changed in game with /config.
    /// Values typed in game are validated first: an invalid value is never applied.
    /// </summary>
    internal static class Settings
    {
        public static readonly List<SettingInfo> All = new List<SettingInfo>();          // /config
        public static readonly List<SettingInfo> StreamAll = new List<SettingInfo>();
        public static readonly List<SettingInfo> TtsAll = new List<SettingInfo>();      // /ttsconfig    // /streamlink
        private static List<SettingInfo> Target = All;                                   // which list the builders below add to

        public static ConfigEntry<float> MessageVisibleSeconds, OffsetX, OffsetY, PingVolume, HudScale, OpacityChat, OpacityInput;
        public static ConfigEntry<bool> Autocorrect;
        public static ConfigEntry<int> MaxHistory;
        public static ConfigEntry<bool> FilterProfanity, BlockLinks, LinkWarning, Timestamps, Timestamp24Hour,
            MentionHighlight, MentionPlainName, MentionSound, SlashOpensCommand, DebugLog, ShowCharCounter,
            MultiLineInput;
        public static ConfigEntry<string> OpenKey, SendKey;

        // text-to-speech ([TextToSpeech] section, managed with /ttsconfig)
        public static ConfigEntry<bool> TtsEnabled, TtsHearYourself, TtsAuto;
        public static ConfigEntry<string> TtsVoice;
        public static ConfigEntry<int> TtsRate, TtsVolume, TtsMaxLevel;
        public const int TtsMaxChars = 150;   // hard limit per spoken part — intentionally NOT a config option

        // stream chat linking ([StreamLink] section, managed with /streamlink)
        public static ConfigEntry<bool> StreamLinkEnabled, StreamLinkIcons, StreamLinkShowEmotes;
        public static ConfigEntry<string> StreamLinkUrl, StreamLinkApiKey;
        public static ConfigEntry<int> StreamLinkMaxPerSecond;

        public static void Init(ConfigFile cfg)
        {
            All.Clear();
            StreamAll.Clear();
            TtsAll.Clear();
            Target = All;

            MessageVisibleSeconds = Float(cfg, "General", "MessageVisibleSeconds", 10f, 2f, 120f,
                "How long a message stays on screen (while the chat box is closed) before it fades out.", "5", "10", "20", "30");
            FilterProfanity = Bool(cfg, "General", "FilterProfanity", true,
                "Replace bad words with # characters. Extra words go in BepInEx/config/TextChat.BadWords.txt");
            BlockLinks = Bool(cfg, "General", "BlockLinks", false,
                "Remove web links (http://, www., discord.gg/...) from messages you send and receive. When false, links are clickable.");
            LinkWarning = Bool(cfg, "General", "LinkWarning", true,
                "Ask for confirmation before opening a link you clicked in chat.");
            MaxHistory = Int(cfg, "History", "MaxHistory", 300, 50, 1000,
                "Maximum number of chat lines kept in the scroll-back history (older ones are dropped).", "100", "300", "500", "1000");

            Timestamps = Bool(cfg, "Format", "Timestamps", true, "Show the time in front of each message, like [12:41].");
            Timestamp24Hour = Bool(cfg, "Format", "Timestamp24Hour", true, "Use 24-hour time for timestamps (false = 12-hour with AM/PM).");

            MentionHighlight = Bool(cfg, "Mentions", "MentionHighlight", true, "Highlight messages that mention your name (@YourName).");
            MentionPlainName = Bool(cfg, "Mentions", "MentionPlainName", true, "Also count your name without the @ as a mention.");
            MentionSound = Bool(cfg, "Mentions", "MentionSound", true, "Play a short ping when someone mentions you.");
            PingVolume = Float(cfg, "Mentions", "PingVolume", 0.5f, 0f, 1f, "Volume of the mention ping.", "0.25", "0.5", "1");

            OffsetX = Float(cfg, "Layout", "OffsetX", 4f, -600f, 1700f,
                "Distance of the chat from the right edge of the screen (in 1920x1080 UI pixels).", "4", "28", "200");
            HudScale = Float(cfg, "Layout", "HudScale", 1f, 0.1f, 4f,
                "Size of the whole chat: 1 = normal, 0.5 = half size, 2 = double size.", "0.5", "1", "1.5", "2");
            OffsetY = Float(cfg, "Layout", "OffsetY", 0f, -480f, 480f,
                "Vertical offset from the middle of the screen (positive = up, negative = down).", "0", "100", "-100");
            ShowCharCounter = Bool(cfg, "Layout", "ShowCharCounter", true,
                "Show the character counter (typed / limit) in the chat box. When off, the box uses its full width.");
            MultiLineInput = Bool(cfg, "Layout", "MultiLineInput", true,
                "Let the chat box grow over several lines as you type (Shift+Enter). When off, the box stays one line: Shift+Enter is blocked, the input doesn't scroll, and the wheel over it does nothing.");
            OpacityChat = Float(cfg, "Layout", "OpacityChat", 0.5f, 0f, 1f,
                "Opacity of the dark background behind the chat messages, 0 (fully transparent) to 1 (fully dark). 0.5 is the original look.",
                "0", "0.25", "0.5", "0.75", "1");
            OpacityInput = Float(cfg, "Layout", "OpacityInput", 0.92f, 0f, 1f,
                "Opacity of the input box's background, 0 (fully transparent) to 1 (fully dark). 0.92 is the original look.",
                "0", "0.5", "0.75", "0.92", "1");
            Autocorrect = Bool(cfg, "Format", "Autocorrect", false,
                "Fix common typos, tidy sentence starts and double spaces, and check spelling (bundled word list) in the messages you send. When something changes you get a short line saying what was fixed; other players only ever see the corrected message.");

            OpenKey = KeySetting(cfg, "Keys", "OpenKey", "T", "Key that opens the chat box.", "T", "Y", "F2", "Backquote");
            SendKey = KeySetting(cfg, "Keys", "SendKey", "Enter", "Key that sends the message.", "Enter", "NumpadEnter");
            SlashOpensCommand = Bool(cfg, "Keys", "SlashOpensCommand", true, "Pressing / opens the chat with a / already typed, ready for a command.");

            DebugLog = Bool(cfg, "Debug", "DebugLog", false, "Write chat network traffic and internal events (including text-to-speech activity) to the BepInEx log.");

            // ---------- stream chat linking: shown with /streamlink, not /config ----------
            Target = StreamAll;

            StreamLinkEnabled = Bool(cfg, "StreamLink", "Enabled", true,
                "Turn stream chat linking on or off. When on, messages from your Twitch / YouTube chat show up in the in-game chat (only on your screen). It only connects while you are in a lobby.");

            StreamLinkUrl = TextSetting(cfg, "StreamLink", "Url", "", false, null,
                "your stream's link. Twitch: https://twitch.tv/yourchannel (nothing else needed). YouTube: the live video link; this also needs YouTubeApiKey. You can paste one Twitch and one YouTube link, separated by a space.",
                "a Twitch channel link and/or a YouTube live link", ValidateUrl,
                "https://twitch.tv/yourchannel");

            StreamLinkApiKey = TextSetting(cfg, "StreamLink", "YouTubeApiKey", "", true, null,
                "a free YouTube Data API key (Google Cloud console), needed for YouTube links in Url. Better to paste it here in the config file than to type it in game while streaming.",
                "your YouTube Data API key", ValidateKey,
                "YOUR_API_KEY");

            StreamLinkIcons = Bool(cfg, "StreamLink", "ShowIcons", true, "Show a Twitch / YouTube icon before the viewer's name.");
            StreamLinkShowEmotes = Bool(cfg, "StreamLink", "ShowEmotes", true,
                "Show Twitch emotes: a small row of emote images under each Twitch message. The emote names stay in the message text.");
            StreamLinkMaxPerSecond = Int(cfg, "StreamLink", "MaxPerSecond", 3, 1, 10,
                "Most stream messages shown per second. Extra ones are hidden so a busy chat can't flood the game chat.", "1", "3", "5", "10");

            Target = All;

            // ---------- text-to-speech: shown with /ttsconfig, not /config ----------
            Target = TtsAll;

            TtsEnabled = Bool(cfg, "TextToSpeech", "Enabled", true,
                "Turn the /tts command on or off. It speaks what you type through your microphone channel, so everyone near you hears it, with or without this mod. Windows only.");
            TtsVoice = TextSetting(cfg, "TextToSpeech", "Voice", "", false, null,
                "Which installed Windows voice to use. Empty = no voice selected, and /tts refuses until you pick one. List them with /ttsconfig voices; 'default' clears the voice.",
                "an installed voice name (or 'default' to clear)", ValidateVoice);
            TtsRate = Int(cfg, "TextToSpeech", "Rate", 0, -10, 10, "Speaking speed: -10 (slowest) to 10 (fastest), 0 = normal.", "-3", "0", "3", "6");
            TtsVolume = Int(cfg, "TextToSpeech", "Volume", 100, 0, 100, "How loud the voice is, 0 to 100. 100 = MaxLevel (the voice's full 0-100 range).", "50", "75", "100");
            TtsMaxLevel = Int(cfg, "TextToSpeech", "MaxLevel", 100, 0, 100, "The real volume that 100 stands for, on the voice's 0-100 scale. Lower it to cap how loud 100 gets.", "40", "66", "80", "100");
            TtsHearYourself = Bool(cfg, "TextToSpeech", "HearYourself", true, "Also play the speech on your own speakers.");
            TtsAuto = Bool(cfg, "TextToSpeech", "AutoTTS", false,
                "Speak every plain chat message you send automatically, exactly like /tts (commands and /me are never spoken). Off by default.");
            foreach (var si in TtsAll) if (si.Name == "Voice") si.ExamplesFunc = () => new[] { "default" }.Concat(TtsService.Default.VoiceNames);

            Target = All;
        }

        // What the stream linker needs, read fresh from the config.
        public static StreamConfig GetStreamConfig()
        {
            return new StreamConfig
            {
                Enabled = StreamLinkEnabled.Value,
                Url = StreamLinkUrl.Value ?? "",
                ApiKey = StreamLinkApiKey.Value ?? "",
                MaxPerSecond = StreamLinkMaxPerSecond.Value
            };
        }

        // ---------- text settings (links, keys) ----------

        private delegate string TextValidator(string raw, SettingInfo info, out string normalized);   // returns an error, or null

        private static string ValidateUrl(string raw, SettingInfo info, out string normalized)
        {
            normalized = null;
            List<StreamTarget> list; string err;
            if (!global::TextChat.StreamUrl.TryParseList(raw, out list, out err)) return Invalid(info, raw, err);
            normalized = global::TextChat.StreamUrl.NormalizedList(list);
            return null;
        }

        // the voice must be one of the installed Windows voices (matched by name; "default" = the system default)
        private static string ValidateVoice(string raw, SettingInfo info, out string normalized)
        {
            normalized = null;
            string v = (raw ?? "").Trim();
            if (v.Equals("default", StringComparison.OrdinalIgnoreCase) || v.Equals("system", StringComparison.OrdinalIgnoreCase)) { normalized = ""; return null; }

            TtsService.Default.Start();
            var names = TtsService.Default.VoiceNames;
            if (names.Count == 0)
                return Invalid(info, raw, TtsService.Default.Problem != null ? "text-to-speech isn't available here (" + TtsService.Default.Problem + ")"
                                                                              : "the voice list hasn't loaded yet, try again in a moment (/ttsconfig voices)");

            var exact = names.Where(n => string.Equals(n, v, StringComparison.OrdinalIgnoreCase)).ToList();
            var part = exact.Count > 0 ? exact : names.Where(n => n.IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (part.Count == 0) return Invalid(info, raw, "that voice isn't installed. Installed: " + string.Join(", ", names));
            if (part.Count > 1) return Invalid(info, raw, "that matches several voices (" + string.Join(", ", part) + "), type more of the name");

            normalized = part[0];
            return null;
        }

        // never echoes the key back
        private static string ValidateKey(string raw, SettingInfo info, out string normalized)
        {
            normalized = null;
            string k = (raw ?? "").Trim();
            if (k.Length < 30 || k.Length > 60 || !System.Text.RegularExpressions.Regex.IsMatch(k, "^[A-Za-z0-9_\\-]+$"))
                return "That doesn't look like a YouTube API key (they are about 39 letters, numbers, - and _). Nothing was changed.";
            normalized = k;
            return null;
        }

        private static ConfigEntry<string> TextSetting(ConfigFile cfg, string section, string name, string def, bool secret, string label,
            string desc, string hint, TextValidator validate, params string[] examples)
        {
            var e = cfg.Bind(section, name, def, desc);
            SettingInfo info = null;
            info = new SettingInfo
            {
                Name = name, Description = desc, Kind = SettingKind.Text, Examples = examples, Secret = secret, Label = label, HintText = hint,
                GetValue = () => secret ? (string.IsNullOrWhiteSpace(e.Value) ? "not set" : "set") : (string.IsNullOrWhiteSpace(e.Value) ? "(none)" : e.Value),
                GetDefault = () => secret ? "not set" : (string.IsNullOrEmpty(def) ? "(none)" : def),
                Reset = () => { e.Value = def; },
                Apply = raw =>
                {
                    string normalized;
                    string error = validate(raw, info, out normalized);
                    if (error != null) return error;
                    e.Value = normalized;
                    return null;
                }
            };
            Target.Add(info);
            return e;
        }

        // ---------- builders ----------

        private static ConfigEntry<bool> Bool(ConfigFile cfg, string section, string name, bool def, string desc)
        {
            var e = cfg.Bind(section, name, def, desc);
            SettingInfo info = null;
            info = new SettingInfo
            {
                Name = name, Description = desc, Kind = SettingKind.Bool,
                Examples = new[] { "true", "false" },
                GetValue = () => e.Value ? "true" : "false",
                GetDefault = () => def ? "true" : "false",
                Reset = () => { e.Value = def; },
                Apply = raw =>
                {
                    bool v;
                    if (!TryBool(raw, out v)) return Invalid(info, raw, "expected true or false");
                    e.Value = v;
                    return null;
                }
            };
            Target.Add(info);
            return e;
        }

        private static ConfigEntry<float> Float(ConfigFile cfg, string section, string name, float def, float min, float max, string desc, params string[] examples)
        {
            var e = cfg.Bind(section, name, def, new ConfigDescription(desc, new AcceptableValueRange<float>(min, max)));
            SettingInfo info = null;
            info = new SettingInfo
            {
                Name = name, Description = desc, Kind = SettingKind.Float, Min = min, Max = max, Examples = examples,
                GetValue = () => e.Value.ToString("0.##", CultureInfo.InvariantCulture),
                GetDefault = () => def.ToString("0.##", CultureInfo.InvariantCulture),
                Reset = () => { e.Value = def; },
                Apply = raw =>
                {
                    double v;
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out v) || double.IsNaN(v) || double.IsInfinity(v))
                        return Invalid(info, raw, "expected a number between " + Num(min) + " and " + Num(max));
                    float f = (float)v;   // compare as floats: 0.1 (double) is slightly below 0.1f, which wrongly failed a "0.1" minimum
                    if (f < min || f > max)
                        return Invalid(info, raw, "the value must be between " + Num(min) + " and " + Num(max));
                    e.Value = f;
                    return null;
                }
            };
            Target.Add(info);
            return e;
        }

        private static ConfigEntry<int> Int(ConfigFile cfg, string section, string name, int def, int min, int max, string desc, params string[] examples)
        {
            var e = cfg.Bind(section, name, def, new ConfigDescription(desc, new AcceptableValueRange<int>(min, max)));
            SettingInfo info = null;
            info = new SettingInfo
            {
                Name = name, Description = desc, Kind = SettingKind.Int, Min = min, Max = max, Examples = examples,
                GetValue = () => e.Value.ToString(CultureInfo.InvariantCulture),
                GetDefault = () => def.ToString(CultureInfo.InvariantCulture),
                Reset = () => { e.Value = def; },
                Apply = raw =>
                {
                    int v;
                    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        return Invalid(info, raw, "expected a whole number between " + min + " and " + max);
                    if (v < min || v > max)
                        return Invalid(info, raw, "the value must be between " + min + " and " + max);
                    e.Value = v;
                    return null;
                }
            };
            Target.Add(info);
            return e;
        }

        private static ConfigEntry<string> KeySetting(ConfigFile cfg, string section, string name, string def, string desc, params string[] examples)
        {
            var e = cfg.Bind(section, name, def, desc);
            SettingInfo info = null;
            info = new SettingInfo
            {
                Name = name, Description = desc, Kind = SettingKind.Key, Examples = examples,
                GetValue = () => e.Value,
                GetDefault = () => def,
                Reset = () => { e.Value = def; },
                Apply = raw =>
                {
                    Key key; string canon;
                    if (!KeyUtil.TryParse(raw, out key, out canon))
                        return Invalid(info, raw, "that isn't a key name I know (try T, Y, F2, Slash, Backquote, Enter)");
                    if (key == Key.Tab || key == Key.Escape)
                        return Invalid(info, raw, canon + " is reserved (Tab = auto-complete, Escape = cancel)");
                    if (name == "OpenKey" && key == Key.Enter)
                        return Invalid(info, raw, "Enter is used to send messages");

                    string other = name == "OpenKey" ? (SendKey != null ? SendKey.Value : null) : (OpenKey != null ? OpenKey.Value : null);
                    if (other != null && string.Equals(other, canon, StringComparison.OrdinalIgnoreCase))
                        return Invalid(info, raw, "OpenKey and SendKey can't be the same key");

                    e.Value = canon;
                    return null;
                }
            };
            Target.Add(info);
            return e;
        }

        // ---------- helpers ----------

        private static string Num(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);

        private static string Invalid(SettingInfo info, string raw, string why)
        {
            string ex = info.Examples != null && info.Examples.Length > 0 ? info.Examples[0] : info.GetDefault();
            string cmd = StreamAll.Contains(info) ? "streamlink" : (TtsAll.Contains(info) ? "ttsconfig" : "config");
            return "Invalid value '" + raw + "' for " + info.Name + ": " + why + ". Nothing was changed. Example: /" + cmd + " " + info.Name + " " + ex;
        }

        private static bool TryBool(string raw, out bool v)
        {
            v = false;
            if (raw == null) return false;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "true": case "on": case "yes": case "y": case "1": case "enable": case "enabled": v = true; return true;
                case "false": case "off": case "no": case "n": case "0": case "disable": case "disabled": v = false; return true;
                default: return false;
            }
        }
    }
}
