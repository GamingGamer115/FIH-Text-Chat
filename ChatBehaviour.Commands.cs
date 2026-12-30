using System;
using Il2CppInterop.Runtime.Attributes;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TextChat
{
    // Gives the command engine (pure logic) a view of this chat's players and settings.
    internal sealed class CmdContext : ICommandContext
    {
        private readonly ChatBehaviour host;
        public CmdContext(ChatBehaviour host) { this.host = host; }

        public IEnumerable<string> OnlineNames() => host.MemberNames();
        public IEnumerable<string> MutedNames() => Plugin.Mutes.Entries.Select(kv => kv.Value);
        public IReadOnlyList<SettingInfo> Settings => TextChat.Settings.All;
        public IReadOnlyList<SettingInfo> StreamSettings => TextChat.Settings.StreamAll;
        public IReadOnlyList<SettingInfo> TtsSettings => TextChat.Settings.TtsAll;
    }

    // The /commands. Everything they print is local: only you ever see it.
    public partial class ChatBehaviour
    {
        [HideFromIl2Cpp]
        private void RunCommand(string line)
        {
            string name, rest;
            CommandEngine.TryParse(line, out name, out rest);

            switch (name)
            {
                case "help": CmdHelp(rest); break;
                case "clear": CmdClear(); break;
                case "mute": CmdMute(rest); break;
                case "unmute": CmdUnmute(rest); break;
                case "mutelist": CmdMuteList(); break;
                case "me": CmdMe(rest); break;
                case "config": CmdConfig(rest); break;
                case "version": CmdVersion(); break;
                case "streamlink": CmdStreamLink(rest); break;
                case "tts": CmdTts(rest); break;
                case "ttsstop": CmdTtsStop(); break;
                case "ttsconfig": CmdTtsConfig(rest); break;
                default:
                    AddLocal(LocalKind.Error, "Unknown command '/" + name + "'. Type /help for a list of commands.");
                    break;
            }
        }

        // ---------- /help ----------

        [HideFromIl2Cpp]
        private void CmdHelp(string rest)
        {
            if (!string.IsNullOrWhiteSpace(rest))
            {
                var def = CommandEngine.Find(rest.Trim().TrimStart('/'));
                if (def == null)
                {
                    AddLocal(LocalKind.Error, "There is no command called '" + rest.Trim() + "'. Type /help for the list.");
                    return;
                }
                AddLocal(LocalKind.Info, def.Usage + " - " + def.Description);
                if (def.Name == "config") AddLocal(LocalKind.Info, "Also: /config reset <setting|all>. Press Tab after /config to see every setting.");
                return;
            }

            AddLocal(LocalKind.Info, "Commands (press Tab to complete, Up/Down to pick):");
            foreach (var c in CommandEngine.Commands)
                AddLocal(LocalKind.Info, "  " + c.Usage + " - " + c.Description);
            AddLocal(LocalKind.Info, "Tips: Up/Down in an empty box recalls what you sent. Drag over chat text and press Ctrl+C to copy it. Click a link to open it (chat open).");
        }

        // ---------- /clear ----------

        [HideFromIl2Cpp]
        private void CmdClear()
        {
            entries.Clear();
            entryIdx.Clear();
            scroll = targetScroll = 0f;
            AddLocal(LocalKind.Success, "Chat history cleared (only on your screen).");
        }

        // ---------- /mute /unmute /mutelist ----------

        [HideFromIl2Cpp]
        private List<KeyValuePair<ulong, string>> OnlinePlayers()
        {
            return members.Select(kv => new KeyValuePair<ulong, string>(kv.Key, kv.Value)).ToList();
        }

        [HideFromIl2Cpp]
        private void CmdMute(string rest)
        {
            if (string.IsNullOrWhiteSpace(rest))
            {
                AddLocal(LocalKind.Error, "Who should I mute? Usage: /mute <player>");
                return;
            }

            string q = rest.Trim().TrimStart('@').Trim();
            // Same name folding as PlayerResolver (underscore -> space, lowercase) so name variants
            // cannot slip past the guard; ids compare numerically so a leading-zero SteamID64 is caught.
            string fq = (q ?? string.Empty).Replace('_', ' ').Trim().ToLowerInvariant();
            string fs = (selfName ?? string.Empty).Replace('_', ' ').Trim().ToLowerInvariant();
            if (fq == fs || (ulong.TryParse(q, out ulong qid) && qid == selfId))
            {
                AddLocal(LocalKind.Error, "You can't mute yourself.");
                return;
            }

            var found = PlayerResolver.Find(rest, OnlinePlayers());
            if (found.Count == 0)
            {
                string online = string.Join(", ", members.Values);
                AddLocal(LocalKind.Error, "No player matching '" + rest.Trim() + "' is in this lobby." + (online.Length > 0 ? " Players here: " + online + "." : ""));
                return;
            }
            if (found.Count > 1)
            {
                AddLocal(LocalKind.Error, "More than one player matches '" + rest.Trim() + "': " + string.Join(", ", found.Select(f => f.Value)) + ". Type more of the name, or use their SteamID64.");
                return;
            }

            var p = found[0];
            if (Plugin.Mutes.IsMuted(p.Key))
            {
                AddLocal(LocalKind.Info, p.Value + " is already muted.");
                return;
            }
            Plugin.Mutes.Add(p.Key, p.Value);
            AddLocal(LocalKind.Success, "Muted " + p.Value + ". Use /unmute " + p.Value + " to hear them again.");
        }

        [HideFromIl2Cpp]
        private void CmdUnmute(string rest)
        {
            if (string.IsNullOrWhiteSpace(rest))
            {
                AddLocal(LocalKind.Error, "Who should I unmute? Usage: /unmute <player|all>");
                return;
            }

            if (rest.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                int n = Plugin.Mutes.Clear();
                AddLocal(n > 0 ? LocalKind.Success : LocalKind.Info, n > 0 ? "Unmuted " + n + (n == 1 ? " player." : " players.") : "Nobody is muted.");
                return;
            }

            var mutedList = Plugin.Mutes.Entries.ToList();
            var found = PlayerResolver.Find(rest, mutedList);
            if (found.Count == 0)
            {
                AddLocal(LocalKind.Error, "'" + rest.Trim() + "' isn't muted." + (mutedList.Count > 0 ? " Muted: " + string.Join(", ", mutedList.Select(m => m.Value)) + "." : " Nobody is muted."));
                return;
            }
            if (found.Count > 1)
            {
                AddLocal(LocalKind.Error, "More than one muted player matches '" + rest.Trim() + "': " + string.Join(", ", found.Select(f => f.Value)) + ". Type more of the name.");
                return;
            }

            Plugin.Mutes.Remove(found[0].Key);
            AddLocal(LocalKind.Success, "Unmuted " + found[0].Value + ".");
        }

        [HideFromIl2Cpp]
        private void CmdMuteList()
        {
            var list = Plugin.Mutes.Entries.ToList();
            if (list.Count == 0) { AddLocal(LocalKind.Info, "Nobody is muted."); return; }
            AddLocal(LocalKind.Info, "Muted players (" + list.Count + "): " + string.Join(", ", list.Select(m => m.Value)));
        }

        // ---------- /me ----------

        [HideFromIl2Cpp]
        private void CmdMe(string rest)
        {
            if (string.IsNullOrWhiteSpace(rest))
            {
                AddLocal(LocalKind.Error, "What are you doing? Usage: /me <action>   e.g. /me waves");
                return;
            }
            if (!CheckCooldown()) return;

            if (Settings.Autocorrect.Value)
            {
                List<string> changes;
                try
                {
                    rest = Autocorrect.Fix(rest, out changes);
                }
                catch (Exception e)
                {
                    LogOnce("Autocorrect", e);
                    changes = null;    // the message MUST still go out - raw text, uncorrected
                }
                if (changes != null && changes.Count > 0)
                    AddLocal(LocalKind.Info, "Autocorrect: " + string.Join(", ", changes.Take(12)) + (changes.Count > 12 ? ", ..." : ""));
            }

            bool linkRemoved;
            // -1: room for the ActionMark prefix in SendChunk (messages no longer split, so the full box cap fits on the wire).
            string text = TextRules.Prepare(rest, TextRules.MaxInputChars - 1, Settings.BlockLinks.Value, Settings.FilterProfanity.Value, out linkRemoved);
            if (text.Length == 0) return;
            if (linkRemoved) AddLocal(LocalKind.Info, "Links aren't allowed in chat - the link in your message was removed.");

            SendChunk(text, true);
        }

        // ---------- /version ----------

        [HideFromIl2Cpp]
        private void CmdVersion()
        {
            // group everyone by the Text Chat version they run; players without it are listed separately
            var byVersion = new Dictionary<string, List<string>>();
            var missing = new List<string>();

            byVersion[Plugin.Version] = new List<string> { "You" };
            foreach (var kv in members.OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase))
            {
                string v;
                if (!versions.TryGetValue(kv.Key, out v)) { missing.Add(kv.Value); continue; }
                List<string> names;
                if (!byVersion.TryGetValue(v, out names)) byVersion[v] = names = new List<string>();
                names.Add(kv.Value);
            }

            foreach (var v in byVersion.Keys.OrderByDescending(VersionKey).ThenBy(x => x, StringComparer.Ordinal))
                AddLocal(LocalKind.Info, "Text Chat v" + v + ": " + string.Join(", ", byVersion[v]));

            if (missing.Count > 0)
                AddLocal(LocalKind.Info, "Not detecting Text Chat (can't see chat) from " + (missing.Count == 1 ? "this player" : "these players") + ": " + string.Join(", ", missing));

            if (members.Count == 0) AddLocal(LocalKind.Info, "Nobody else is in this lobby.");
        }

        // newest version first; anything that isn't a normal version number sorts last
        private static Version VersionKey(string v)
        {
            Version parsed;
            return Version.TryParse(v, out parsed) ? parsed : new Version(0, 0);
        }

        // ---------- /config and /streamlink share one implementation ----------

        [HideFromIl2Cpp]
        private void CmdConfig(string rest)
        {
            RunSettingsCommand("config", Settings.All, rest);
        }

        [HideFromIl2Cpp]
        private void CmdStreamLink(string rest)
        {
            var toks = (rest ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (toks.Length == 1 && toks[0].Equals("status", StringComparison.OrdinalIgnoreCase)) { StreamStatus(); return; }
            RunSettingsCommand("streamlink", Settings.StreamAll, rest);
        }

        [HideFromIl2Cpp]
        private void StreamStatus()
        {
            if (!Settings.StreamLinkEnabled.Value) { AddLocal(LocalKind.Info, "Stream link is OFF. Turn it on with /streamlink Enabled true"); return; }

            var lines = streams != null ? streams.StatusLines() : new List<string>();
            if (streams == null || !streams.Running) AddLocal(LocalKind.Info, "Stream link is ON, waiting until you are in a lobby.");
            else if (lines.Count == 0) AddLocal(LocalKind.Info, "Stream link is ON and connecting...");
            else
            {
                AddLocal(LocalKind.Info, "Stream link is ON:");
                foreach (var l in lines) AddLocal(LocalKind.Info, "  " + l);
            }
        }

        [HideFromIl2Cpp]
        private void RunSettingsCommand(string cmd, List<SettingInfo> all, string rest)
        {
            bool stream = cmd == "streamlink";
            var toks = (rest ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if (toks.Length == 0)
            {
                if (stream)
                {
                    AddLocal(LocalKind.Info, "Stream link settings. Change one with /streamlink <setting> <value>; press Tab to see examples.");
                    foreach (var s in all)
                        AddLocal(LocalKind.Info, "  " + s.Name + " = " + s.GetValue() + (string.IsNullOrEmpty(s.Label) ? "" : "   [" + s.Label + "]"));
                    AddLocal(LocalKind.Info, "  (/streamlink status shows the connection)");
                }
                else
                {
                    AddLocal(LocalKind.Info, (cmd == "ttsconfig" ? "Text-to-speech settings" : "Text Chat settings") + ". Change one with /" + cmd + " <setting> <value>; press Tab to see example values.");
                    foreach (var s in all) AddLocal(LocalKind.Info, "  " + s.Name + " = " + s.GetValue());
                }
                return;
            }

            // /<cmd> reset <setting|all>
            if (toks[0].Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                if (toks.Length < 2) { AddLocal(LocalKind.Error, "Reset which setting? Usage: /" + cmd + " reset <setting|all>"); return; }

                if (toks[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var s in all) s.Reset();
                    AddLocal(LocalKind.Success, stream ? "All stream link settings were reset to their defaults." : (cmd == "ttsconfig" ? "All text-to-speech settings were reset to their defaults." : "All Text Chat settings were reset to their defaults."));
                    return;
                }

                var target = CommandEngine.FindSetting(all, toks[1]);
                if (target == null) { UnknownSetting(cmd, all, toks[1]); return; }
                target.Reset();
                AddLocal(LocalKind.Success, target.Name + " was reset to its default " + (string.IsNullOrEmpty(target.GetValue()) ? "(empty)." : "(" + target.GetValue() + ")."));
                return;
            }

            var setting = CommandEngine.FindSetting(all, toks[0]);
            if (setting == null) { UnknownSetting(cmd, all, toks[0]); return; }

            // /<cmd> <setting>  -> show it
            if (toks.Length == 1)
            {
                string ex = setting.AllExamples.FirstOrDefault() ?? setting.GetDefault();
                AddLocal(LocalKind.Info, setting.Name + " = " + setting.GetValue() + "   (default " + setting.GetDefault() + ")" + (string.IsNullOrEmpty(setting.Label) ? "" : "   [" + setting.Label + "]"));
                AddLocal(LocalKind.Info, "  " + setting.Description);
                AddLocal(LocalKind.Info, "  Accepts: " + setting.Hint + ".  Example: /" + cmd + " " + setting.Name + " " + ex);
                return;
            }

            // /<cmd> <setting> <value>
            string value = string.Join(" ", toks.Skip(1));
            string error = setting.Apply(value);
            if (error != null)
            {
                AddLocal(LocalKind.Error, error);     // nothing was applied
                return;
            }

            string cur = setting.GetValue();

            string note = "";
            if (setting.Name == "Timestamps" || setting.Name == "Timestamp24Hour") note = " (applies to new messages)";
            if (stream) note = StreamNote(setting);
            AddLocal(LocalKind.Success, string.IsNullOrEmpty(cur) ? setting.Name + " was cleared." : setting.Name + " is now " + cur + "." + note);
        }

        // what to tell the player after a stream setting changed
        [HideFromIl2Cpp]
        private static string StreamNote(SettingInfo s)
        {
            var cfg = Settings.GetStreamConfig();
            switch (s.Name)
            {
                case "Enabled":
                    if (!cfg.Enabled) return " Stream chat is off.";
                    return string.IsNullOrWhiteSpace(cfg.Url)
                        ? " It connects while you're in a lobby. Add a link with /streamlink url <link>."
                        : " It connects while you're in a lobby.";
                case "Url":
                    return cfg.Url.Contains("youtube.com") && string.IsNullOrWhiteSpace(cfg.ApiKey) ? " A YouTube link also needs /streamlink YouTubeApiKey <key>." : "";
                case "YouTubeApiKey":
                    return "";
                default:
                    return "";
            }
        }

        [HideFromIl2Cpp]
        private void UnknownSetting(string cmd, List<SettingInfo> all, string typed)
        {
            string t = typed.Replace("_", "").ToLowerInvariant();
            var close = all.Where(s => s.Name.ToLowerInvariant().Contains(t) || (t.Length >= 3 && t.Contains(s.Name.ToLowerInvariant().Substring(0, 3)))).Select(s => s.Name).Take(4).ToList();
            AddLocal(LocalKind.Error, "There is no setting called '" + typed + "'." +
                (close.Count > 0 ? " Did you mean: " + string.Join(", ", close) + "?" : " Type /" + cmd + " to list them."));
        }
    }
}
