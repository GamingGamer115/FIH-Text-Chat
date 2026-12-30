using System;
using System.Collections.Generic;
using System.Linq;

namespace TextChat
{
    internal enum SettingKind { Bool, Int, Float, Key, Text }

    /// <summary>One setting that can be changed with /config (and also lives in the BepInEx config file).</summary>
    internal sealed class SettingInfo
    {
        public string Name;
        public string Description;
        public SettingKind Kind;
        public double Min, Max;
        public string[] Examples = new string[0];

        public bool Secret;          // never echoed: shown as "set" / "not set", and a /command that contains it is kept out of the Up-arrow history
        public string Label;         // e.g. "safe" or "could break at any time" (shown next to the setting)
        public string HintText;      // what a Text setting accepts

        public Func<IEnumerable<string>> ExamplesFunc;   // examples that change at run time (e.g. installed voices)
        public IEnumerable<string> AllExamples => ExamplesFunc != null ? ExamplesFunc() : Examples;

        public Func<string> GetValue;
        public Func<string> GetDefault;
        public Func<string, string> Apply;   // validates + applies; returns an error message, or null on success
        public Action Reset;

        public string Hint
        {
            get
            {
                switch (Kind)
                {
                    case SettingKind.Bool: return "true or false";
                    case SettingKind.Int: return "whole number " + Fmt(Min) + " to " + Fmt(Max);
                    case SettingKind.Float: return "number " + Fmt(Min) + " to " + Fmt(Max);
                    case SettingKind.Text: return HintText ?? "text";
                    default: return "key name, e.g. T, Y, F2, Slash";
                }
            }
        }

        private static string Fmt(double d) => d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    internal interface ICommandContext
    {
        IEnumerable<string> OnlineNames();
        IEnumerable<string> MutedNames();
        IReadOnlyList<SettingInfo> Settings { get; }
        IReadOnlyList<SettingInfo> StreamSettings { get; }
        IReadOnlyList<SettingInfo> TtsSettings { get; }
    }

    internal sealed class CommandDef
    {
        public string Name, Usage, Description;
        public bool TakesArgs;
    }

    internal sealed class Suggestion
    {
        public string Text;      // what gets inserted
        public string Display;   // what the popup shows
        public string Desc;      // dim description (optional)
    }

    internal sealed class SuggestResult
    {
        public readonly List<Suggestion> Items = new List<Suggestion>();
        public int Start, End;     // range of the text that a suggestion replaces
        public string Partial = "";
        public string Usage;       // one-line usage / hint shown above the list
        public bool Active;        // show the popup at all
    }

    internal static class CommandEngine
    {
        public static readonly CommandDef[] Commands =
        {
            new CommandDef { Name = "clear",    Usage = "/clear",                         Description = "Clear your chat history",              TakesArgs = false },
            new CommandDef { Name = "config",   Usage = "/config [setting] [value]",      Description = "View or change Text Chat settings",    TakesArgs = true },
            new CommandDef { Name = "help",     Usage = "/help [command]",                Description = "List commands",                        TakesArgs = true },
            new CommandDef { Name = "me",       Usage = "/me <action>",                   Description = "Send an action, like /me waves",       TakesArgs = true },
            new CommandDef { Name = "mute",     Usage = "/mute <player>",                 Description = "Hide a player's messages",             TakesArgs = true },
            new CommandDef { Name = "mutelist", Usage = "/mutelist",                      Description = "List muted players",                   TakesArgs = false },
            new CommandDef { Name = "streamlink", Usage = "/streamlink [setting] [value]",    Description = "Show a Twitch / YouTube stream's chat here", TakesArgs = true },
            new CommandDef { Name = "tts",       Usage = "/tts <text>",                     Description = "Say something through voice chat",       TakesArgs = true },
            new CommandDef { Name = "ttsconfig", Usage = "/ttsconfig [setting] [value]",    Description = "Text-to-speech settings",                TakesArgs = true },
            new CommandDef { Name = "ttsstop",   Usage = "/ttsstop",                        Description = "Stop text-to-speech now",                TakesArgs = false },
            new CommandDef { Name = "unmute",   Usage = "/unmute <player|all>",           Description = "Show a muted player's messages again", TakesArgs = true },
            new CommandDef { Name = "version",  Usage = "/version",                       Description = "Show Text Chat versions in the lobby", TakesArgs = false },
        };

        public static CommandDef Find(string name)
        {
            foreach (var c in Commands)
                if (c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return c;
            return null;
        }

        public static SettingInfo FindSetting(IEnumerable<SettingInfo> all, string name)
        {
            string n = Norm(name);
            foreach (var s in all) if (Norm(s.Name) == n) return s;
            return null;
        }

        private static string Norm(string s) => (s ?? "").Replace("_", "").Replace("-", "").ToLowerInvariant();

        // "/config  MaxHistory 200" -> name = "config", rest = "MaxHistory 200"
        // index in `s` of the char after the last whitespace (start of the last word); 0 when there is none
        private static int WordStart(string s)
        {
            for (int i = s.Length - 1; i >= 0; i--)
                if (char.IsWhiteSpace(s[i])) return i + 1;
            return 0;
        }

        public static bool TryParse(string line, out string name, out string rest)
        {
            name = ""; rest = "";
            if (string.IsNullOrEmpty(line) || line[0] != '/') return false;
            string body = line.Substring(1).TrimStart();
            int i = 0;
            while (i < body.Length && !char.IsWhiteSpace(body[i])) i++;
            if (i >= body.Length) { name = body.ToLowerInvariant(); return true; }
            name = body.Substring(0, i).ToLowerInvariant();
            rest = body.Substring(i).Trim();
            return true;
        }

        // A /command that carries a secret setting's value must not be kept in the Up-arrow history.
        public static bool IsSecretCommand(string line, ICommandContext ctx)
        {
            string name, rest;
            if (!TryParse(line, out name, out rest)) return false;
            var toks = rest.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (toks.Length < 2) return false;
            // The secret setting may live in any of the three lists (config / streamlink / ttsconfig).
            foreach (var list in new[] { ctx.StreamSettings, ctx.Settings, ctx.TtsSettings })
            {
                var s = FindSetting(list, toks[0]);
                if (s != null && s.Secret) return true;
            }
            return false;
        }

        // ------------------------------------------------------------------
        //  Suggestions (Minecraft-style)
        // ------------------------------------------------------------------

        public static SuggestResult Suggest(string text, int caret, ICommandContext ctx, bool forTab)
        {
            var r = new SuggestResult();
            if (text == null) text = "";
            caret = Math.Max(0, Math.Min(caret, text.Length));
            string before = text.Substring(0, caret);

            if (before.Length > 0 && before[0] == '/' && !before.StartsWith("//", StringComparison.Ordinal))
            {
                SuggestCommand(before, caret, ctx, r);
                return r;
            }

            // Normal chat: "@name" is always completed; plain words only when Tab is pressed (like Minecraft).
            int ws = WordStart(before);
            string word = before.Substring(ws);
            if (word.Length == 0) return r;

            bool at = word[0] == '@';
            if (!at && !forTab) return r;

            string partial = at ? word.Substring(1) : word;
            r.Start = at ? ws + 1 : ws;
            r.End = caret;
            r.Partial = partial;

            foreach (var n in Distinct(ctx.OnlineNames()))
            {
                string token = n.Replace(' ', '_');
                if (StartsWithI(token, partial) || StartsWithI(n, partial))
                    r.Items.Add(new Suggestion { Text = token, Display = (at ? "@" : "") + token });
            }
            Sort(r);
            r.Active = r.Items.Count > 0;
            return r;
        }

        private static void SuggestCommand(string before, int caret, ICommandContext ctx, SuggestResult r)
        {
            r.Active = true;
            string body = before.Substring(1);
            string[] parts = body.Split(new[] { ' ', '\t' });   // space or tab; keeps empty entries so a trailing separator still yields an empty last part

            // --- the command name itself ---
            if (parts.Length == 1)
            {
                string partial = parts[0];
                r.Start = 1; r.End = caret; r.Partial = partial;
                foreach (var c in Commands)
                    if (StartsWithI(c.Name, partial))
                        r.Items.Add(new Suggestion { Text = c.Name, Display = "/" + c.Name, Desc = c.Description });
                Sort(r);
                if (r.Items.Count == 0) r.Usage = "Unknown command - type /help";
                return;
            }

            var def = Find(parts[0]);
            if (def == null) { r.Usage = "Unknown command: /" + parts[0] + " - type /help"; return; }
            r.Usage = def.Usage;

            int argStart = 1 + parts[0].Length + 1;     // index in `before` where the first argument starts

            switch (def.Name)
            {
                case "mute":
                case "unmute":
                {
                    // the whole rest of the line is the player name (Steam names can contain spaces)
                    string partial = before.Substring(argStart);
                    if (partial.StartsWith("@", StringComparison.Ordinal)) { partial = partial.Substring(1); argStart++; }
                    r.Start = argStart; r.End = caret; r.Partial = partial;

                    foreach (var n in Distinct(def.Name == "mute" ? ctx.OnlineNames() : ctx.MutedNames()))
                        if (StartsWithI(n, partial) || StartsWithI(n.Replace(' ', '_'), partial))
                            r.Items.Add(new Suggestion { Text = n, Display = n });
                    if (def.Name == "unmute" && StartsWithI("all", partial))
                        r.Items.Add(new Suggestion { Text = "all", Display = "all", Desc = "Unmute everyone" });
                    Sort(r);
                    return;
                }

                case "config":
                    SuggestSettings("config", ctx.Settings, new[] { "reset" }, before, parts, argStart, caret, r);
                    return;

                case "streamlink":
                    SuggestSettings("streamlink", ctx.StreamSettings, new[] { "reset", "status" }, before, parts, argStart, caret, r);
                    return;

                case "ttsconfig":
                    SuggestSettings("ttsconfig", ctx.TtsSettings, new[] { "reset", "status", "voices" }, before, parts, argStart, caret, r);
                    return;

                case "help":
                    if (parts.Length == 2)
                    {
                        r.Start = argStart; r.End = caret; r.Partial = parts[1];
                        foreach (var c in Commands)
                            if (StartsWithI(c.Name, parts[1]))
                                r.Items.Add(new Suggestion { Text = c.Name, Display = c.Name, Desc = c.Description });
                        Sort(r);
                    }
                    return;

                default:
                    return;     // usage line only
            }
        }

        private static string KeywordDesc(string k)
        {
            switch (k)
            {
                case "reset": return "Restore a default";
                case "voices": return "List the installed voices";
                default: return "Show how it is doing";
            }
        }

        private static void SuggestSettings(string cmd, IReadOnlyList<SettingInfo> settings, string[] keywords, string before, string[] parts, int argStart, int caret, SuggestResult r)
        {
            string a1 = parts[1];
            bool isStream = cmd == "streamlink";

            if (parts.Length == 2)
            {
                r.Start = argStart; r.End = caret; r.Partial = a1;
                r.Usage = "/" + cmd + " <setting> <value>   or   /" + cmd + " reset <setting|all>" + (keywords.Contains("status") ? "   or   /" + cmd + " status" : "");
                foreach (var k in keywords)
                    if (StartsWithI(k, a1))
                        r.Items.Add(new Suggestion { Text = k, Display = k, Desc = KeywordDesc(k) });
                foreach (var s in settings)
                    if (StartsWithI(Norm(s.Name), Norm(a1)))
                        r.Items.Add(new Suggestion { Text = s.Name, Display = s.Name, Desc = s.Description });
                Sort(r);
                return;
            }

            if (a1.Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                r.Usage = "/" + cmd + " reset <setting|all>";
                if (parts.Length == 3)
                {
                    r.Start = argStart + a1.Length + 1; r.End = caret; r.Partial = parts[2];
                    if (StartsWithI("all", parts[2])) r.Items.Add(new Suggestion { Text = "all", Display = "all", Desc = "Reset every setting" });
                    foreach (var s in settings)
                        if (StartsWithI(Norm(s.Name), Norm(parts[2])))
                            r.Items.Add(new Suggestion { Text = s.Name, Display = s.Name, Desc = "default: " + s.GetDefault() });
                    Sort(r);
                }
                return;
            }

            foreach (var k in keywords)
                if (k != "reset" && a1.Equals(k, StringComparison.OrdinalIgnoreCase)) { r.Usage = "/" + cmd + " " + k; return; }

            var setting = FindSetting(settings, a1);
            if (setting == null)
            {
                r.Usage = "Unknown setting '" + a1 + "' - press Tab to list settings";
                return;
            }

            if (parts.Length == 3 || (setting.Kind == SettingKind.Text && parts.Length > 3))
            {
                // text values (links) are the whole rest of the line
                string partial = before.Substring(argStart + a1.Length + 1);
                r.Start = argStart + a1.Length + 1; r.End = caret; r.Partial = partial;
                string label = string.IsNullOrEmpty(setting.Label) ? "" : " (" + setting.Label + ")";
                r.Usage = "/" + cmd + " " + setting.Name + " <" + setting.Hint + ">" + label + "   (now " + setting.GetValue() + ")";
                foreach (var ex in setting.AllExamples)
                    if (StartsWithI(ex, partial))
                        r.Items.Add(new Suggestion { Text = ex, Display = ex, Desc = ex == setting.GetValue() ? "current" : null });
                // keep the order the author gave the examples in (e.g. 5, 10, 20), don't sort
                return;
            }

            r.Usage = "Too many arguments - /" + cmd + " " + setting.Name + " <" + setting.Hint + ">";
        }

        // ------------------------------------------------------------------
        //  helpers
        // ------------------------------------------------------------------

        private static bool StartsWithI(string s, string prefix)
        {
            return s != null && s.StartsWith(prefix ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> Distinct(IEnumerable<string> names)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in names)
                if (!string.IsNullOrWhiteSpace(n) && seen.Add(n)) yield return n;
        }

        private static void Sort(SuggestResult r)
        {
            var sorted = r.Items.OrderBy(i => i.Display ?? i.Text, StringComparer.OrdinalIgnoreCase).ToList();
            r.Items.Clear();
            r.Items.AddRange(sorted);
        }
    }

    /// <summary>Finds a player by name / @name / SteamID64.</summary>
    internal static class PlayerResolver
    {
        public static List<KeyValuePair<ulong, string>> Find(string query, IEnumerable<KeyValuePair<ulong, string>> candidates)
        {
            var result = new List<KeyValuePair<ulong, string>>();
            if (string.IsNullOrWhiteSpace(query)) return result;

            string q = query.Trim().TrimStart('@').Trim();
            var list = candidates.ToList();

            ulong id;
            if (q.Length >= 15 && ulong.TryParse(q, out id))
            {
                foreach (var c in list) if (c.Key == id) result.Add(c);
                if (result.Count > 0) return result;
            }

            string nq = Fold(q);
            foreach (var c in list) if (Fold(c.Value) == nq) result.Add(c);
            if (result.Count > 0) return result;

            foreach (var c in list) if (Fold(c.Value).StartsWith(nq, StringComparison.Ordinal)) result.Add(c);
            return result;
        }

        private static string Fold(string s) => (s ?? "").Replace('_', ' ').Trim().ToLowerInvariant();
    }
}
