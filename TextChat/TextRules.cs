using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace TextChat
{
    /// <summary>Pure text helpers (no Unity / BepInEx dependencies).</summary>
    internal static class TextRules
    {
        public const int MaxInputChars = 450;   // what the box accepts; a chat message goes out whole, as ONE message

        // ---------- sanitizing ----------

        // Strip control / invisible / direction-override characters, flatten newlines, trim and cap the length
        // (without splitting a surrogate pair).
        public static string Sanitize(string s, int cap)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (c == '\n' || c == '\r' || c == '\t') { sb.Append(' '); continue; }
                if (c < ' ' || c == '\u007f' || (c >= '\u0080' && c <= '\u009f')) continue;
                if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
                if (char.IsWhiteSpace(c)) { sb.Append(' '); continue; }
                sb.Append(c);
            }
            return Truncate(sb.ToString().Trim(), cap);
        }

        public static string Truncate(string s, int cap)
        {
            if (s.Length <= cap) return s;
            s = s.Substring(0, cap);
            if (s.Length > 0 && char.IsHighSurrogate(s[s.Length - 1])) s = s.Substring(0, s.Length - 1);
            return s.TrimEnd();
        }

        public static string SanitizeName(string s)
        {
            s = Sanitize(s, 24);
            return s.Length == 0 ? "Player" : s;
        }

        // Stop players from injecting TextMeshPro rich-text tags.
        public static string Esc(string s)
        {
            return string.IsNullOrEmpty(s) ? "" : s.Replace('<', '\u2039').Replace('>', '\u203a');
        }

        // ---------- links ----------

        private static readonly Regex LinkRx = new Regex(
            @"(?:https?://|ftp://|www\.)\S+" +
            @"|(?<![\w@./-])(?:[a-z0-9][a-z0-9\-]{0,61}\.)+(?:com|net|org|gg|io|ly|tv|xyz|info|biz|app|dev|gl|tk|cc|link|click|site|online|store|shop|club|ru|cn|de|fr|uk|jp|kr|br)(?![\w-])(?:[/:?#]\S*)?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public const string LinkReplacement = "[link removed]";

        private static readonly char[] TrailPunct = ".,;:!?)]}'\"".ToCharArray();   // peeled off the end of a link ("see example.com.")

        // Normalizes what the player typed into a safe http(s) URL. Returns the real host so the warning can show it.
        public static bool TryNormalizeUrl(string raw, out string url, out string host)
        {
            url = null; host = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string s = raw.Trim();
            if (s.IndexOf("://", StringComparison.Ordinal) < 0) s = "https://" + s;   // www.x.com and bare domains

            Uri u;
            if (!Uri.TryCreate(s, UriKind.Absolute, out u)) return false;
            if (u.Scheme != "http" && u.Scheme != "https") return false;
            if (string.IsNullOrEmpty(u.Host) || u.Host.IndexOf('.') < 0) return false;

            url = u.AbsoluteUri;
            host = u.IdnHost;      // punycode for look-alike (non-ASCII) domains
            return true;
        }

        // Escapes `text` for TextMeshPro and turns web links into clickable <link> tags.
        // Each link's real URL goes into `urls` (the tag only carries its index).
        public static string Linkify(string text, List<string> urls, int maxLinks)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder();
            int pos = 0;

            foreach (Match m in LinkRx.Matches(text))
            {
                string v = m.Value;
                int cut = v.Length;
                while (cut > 0 && Array.IndexOf(TrailPunct, v[cut - 1]) >= 0) cut--;
                string shown = v.Substring(0, cut);

                string url, host;
                if (urls.Count >= maxLinks || shown.Length == 0 || !TryNormalizeUrl(shown, out url, out host)) continue;

                sb.Append(Esc(text.Substring(pos, m.Index - pos)));
                sb.Append("<link=\"").Append(urls.Count).Append("\"><u><color=#6CB4FF>").Append(Esc(shown)).Append("</color></u></link>");
                urls.Add(url);
                pos = m.Index + shown.Length;
            }

            sb.Append(Esc(text.Substring(pos)));
            return sb.ToString();
        }

        // The visible text of a rich-text string (every '<' in our rich text starts a tag, because player text is escaped).
        public static string StripTags(string rich)
        {
            if (string.IsNullOrEmpty(rich)) return "";
            var sb = new StringBuilder(rich.Length);
            bool inTag = false;
            foreach (var c in rich)
            {
                if (c == '<') inTag = true;
                else if (c == '>' && inTag) inTag = false;
                else if (!inTag) sb.Append(c);
            }
            return sb.ToString();
        }

        public static string StripLinks(string text, out bool changed)
        {
            changed = false;
            if (string.IsNullOrEmpty(text)) return text;
            if (!LinkRx.IsMatch(text)) return text;
            changed = true;
            return LinkRx.Replace(text, LinkReplacement);
        }

        // ---------- mentions ----------

        private static bool IsWordCh(char c) => char.IsLetterOrDigit(c) || c == '_';

        public static bool Mentions(string text, string name, bool matchPlainName)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(text)) return false;

            string t = text.ToLowerInvariant();
            string n = name.Trim().ToLowerInvariant();
            var forms = new HashSet<string> { n, n.Replace(' ', '_'), n.Replace(" ", "") };

            foreach (var f in forms)
            {
                if (f.Length == 0) continue;

                // "@name"
                int from = 0, i;
                while ((i = t.IndexOf("@" + f, from, StringComparison.Ordinal)) >= 0)
                {
                    int end = i + 1 + f.Length;
                    bool okBefore = i == 0 || !IsWordCh(t[i - 1]);
                    if (okBefore && (end >= t.Length || !IsWordCh(t[end]))) return true;
                    from = i + 1;
                }

                // plain "name"
                if (matchPlainName)
                {
                    bool ascii = true;
                    foreach (var c in f) if (c > 127) { ascii = false; break; }
                    if (f.Length < (ascii ? 3 : 2)) continue;   // too short to match safely

                    from = 0;
                    while ((i = t.IndexOf(f, from, StringComparison.Ordinal)) >= 0)
                    {
                        int end = i + f.Length;
                        bool okBefore = i == 0 || !IsWordCh(t[i - 1]);
                        bool okAfter = end >= t.Length || !IsWordCh(t[end]);
                        if (okBefore && okAfter) return true;
                        from = i + 1;
                    }
                }
            }
            return false;
        }

        // ---------- full pipeline ----------

        // Sanitize -> strip links -> mask bad words -> re-cap. Used for text we send and text we receive.
        public static string Prepare(string raw, int cap, bool blockLinks, bool filterProfanity, out bool linkRemoved)
        {
            linkRemoved = false;
            string s = Sanitize(raw, cap);
            if (s.Length == 0) return s;

            if (blockLinks)
            {
                s = StripLinks(s, out linkRemoved);
            }
            if (filterProfanity) s = ProfanityFilter.Clean(s);
            return Truncate(s, cap);
        }
    }
}
