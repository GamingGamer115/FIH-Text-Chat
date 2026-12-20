using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TextChat
{
    internal enum StreamPlatform { Twitch, YouTube }

    internal enum StreamEventKind { Message, Status, Error }

    /// <summary>One chat message from a stream.</summary>
    internal sealed class StreamMessage
    {
        public StreamPlatform Platform;
        public string Name;
        public string Text;
        public string ColorHex;      // "RRGGBB" when the platform tells us the viewer's name color (Twitch)
        public bool IsAction;        // Twitch "/me"
        public string Extra;         // e.g. "Super Chat $5.00"
        public List<string> EmoteIds; // Twitch emote ids in first-use order (null = none)
        public Dictionary<string,string> EmoteNames; // Twitch emote id -> name (null = none); matched in the body so the name renders as an inline image when the sprite loads
    }

    /// <summary>Something a chat client reports to the game: a message, a status change or an error.</summary>
    internal sealed class StreamEvent
    {
        public StreamEventKind Kind;
        public StreamPlatform Platform;
        public string Source;        // "Twitch" or "YouTube"
        public StreamMessage Message;
        public string Text;

        public static StreamEvent Msg(string source, StreamMessage m) => new StreamEvent { Kind = StreamEventKind.Message, Platform = m.Platform, Source = source, Message = m };
        public static StreamEvent Status(StreamPlatform p, string source, string text) => new StreamEvent { Kind = StreamEventKind.Status, Platform = p, Source = source, Text = text };
        public static StreamEvent Error(StreamPlatform p, string source, string text) => new StreamEvent { Kind = StreamEventKind.Error, Platform = p, Source = source, Text = text };
    }

    internal sealed class StreamTarget
    {
        public StreamPlatform Platform;
        public string Id;            // Twitch channel name (lowercase) or YouTube video id
        public string Normalized => Platform == StreamPlatform.Twitch ? "https://twitch.tv/" + Id : "https://youtube.com/watch?v=" + Id;
        public string Label => Platform == StreamPlatform.Twitch ? "Twitch #" + Id : "YouTube " + Id;
    }

    /// <summary>Turns a pasted link into a stream to read chat from.</summary>
    internal static class StreamUrl
    {
        private static readonly Regex TwitchName = new Regex("^[A-Za-z0-9_]{3,25}$", RegexOptions.CultureInvariant);
        private static readonly Regex YouTubeId = new Regex("^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant);

        private static readonly HashSet<string> TwitchReserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "videos", "directory", "downloads", "jobs", "store", "settings", "p", "turbo", "subscriptions", "friends",
            "wallet", "drops", "inventory", "prime", "search", "privacy", "login", "signup", "u", "popout", "embed",
            "moderator", "dashboard", "clips", "team", "event", "schedule", "following", "payments", "broadcast"
        };

        public static bool TryParse(string raw, out StreamTarget target, out string error)
        {
            target = null; error = null;
            if (string.IsNullOrWhiteSpace(raw)) { error = "Paste a Twitch channel link or a YouTube live link."; return false; }

            string s = raw.Trim();
            if (s.IndexOf("://", StringComparison.Ordinal) < 0) s = "https://" + s;

            Uri u;
            if (!Uri.TryCreate(s, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https"))
            {
                error = "'" + Shorten(raw) + "' isn't a link I understand.";
                return false;
            }

            string host = u.Host.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host.Substring(4);

            var seg = new List<string>();
            foreach (var p in u.AbsolutePath.Split('/')) if (p.Length > 0) seg.Add(Uri.UnescapeDataString(p));
            var query = ParseQuery(u.Query);

            // ---------- Twitch ----------
            if (host == "twitch.tv" || host == "m.twitch.tv" || host == "go.twitch.tv" || host == "player.twitch.tv")
            {
                if (host == "go.twitch.tv")
                {
                    error = "That's a Twitch vanity share link (go.twitch.tv/...) that doesn't say which channel it is. Open it in a browser and paste the channel link instead (twitch.tv/<name>).";
                    return false;
                }

                string channel = null;
                if (host == "player.twitch.tv") query.TryGetValue("channel", out channel);
                else if (seg.Count >= 2 && (seg[0].Equals("popout", StringComparison.OrdinalIgnoreCase) || seg[0].Equals("embed", StringComparison.OrdinalIgnoreCase) || seg[0].Equals("moderator", StringComparison.OrdinalIgnoreCase))) channel = seg[1];
                else if (seg.Count >= 1) channel = seg[0];

                if (string.IsNullOrEmpty(channel) || !TwitchName.IsMatch(channel) || TwitchReserved.Contains(channel))
                {
                    error = host == "player.twitch.tv"
                        ? "That's an embedded-player link without a channel. Paste the channel link instead (twitch.tv/<name>)."
                        : "That Twitch link doesn't point at a channel. Use something like https://twitch.tv/yourchannel";
                    return false;
                }
                target = new StreamTarget { Platform = StreamPlatform.Twitch, Id = channel.ToLowerInvariant() };
                return true;
            }

            // ---------- YouTube ----------
            if (host == "youtube.com" || host == "m.youtube.com" || host == "studio.youtube.com" || host == "music.youtube.com" || host == "youtu.be")
            {
                string id = null;
                if (host == "youtu.be") { if (seg.Count >= 1) id = seg[0]; }
                else if (seg.Count >= 1 && (seg[0] == "watch" || seg[0] == "live_chat")) query.TryGetValue("v", out id);
                else if (seg.Count >= 2 && (seg[0] == "live" || seg[0] == "embed" || seg[0] == "v")) id = seg[1];
                else if (seg.Count >= 3 && seg[0] == "video" && host == "studio.youtube.com") id = seg[1];
                else if (seg.Count >= 1 && (seg[0].StartsWith("@", StringComparison.Ordinal) || seg[0] == "channel" || seg[0] == "c" || seg[0] == "user"))
                {
                    error = "That's a channel link. Paste the link of the live video itself (youtube.com/watch?v=... or youtube.com/live/...).";
                    return false;
                }

                if (string.IsNullOrEmpty(id) || !YouTubeId.IsMatch(id))
                {
                    error = "I couldn't find a video in that YouTube link. Use the live video link (youtube.com/watch?v=... or youtube.com/live/...).";
                    return false;
                }
                target = new StreamTarget { Platform = StreamPlatform.YouTube, Id = id };
                return true;
            }

            error = "Only Twitch and YouTube links work (for example https://twitch.tv/yourchannel).";
            return false;
        }

        // "link1 link2" or "link1, link2": at most one Twitch and one YouTube link.
        public static bool TryParseList(string raw, out List<StreamTarget> targets, out string error)
        {
            targets = new List<StreamTarget>(); error = null;
            if (string.IsNullOrWhiteSpace(raw)) { error = "Paste a Twitch channel link or a YouTube live link."; return false; }

            foreach (var token in raw.Split(new[] { ' ', ',', ';', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                StreamTarget t;
                if (!TryParse(token, out t, out error)) { targets = null; return false; }
                foreach (var existing in targets)
                    if (existing.Platform == t.Platform)
                    {
                        targets = null;
                        error = "Only one " + t.Platform + " link can be linked at a time.";
                        return false;
                    }
                targets.Add(t);
            }
            return true;
        }

        public static string NormalizedList(List<StreamTarget> targets)
        {
            var parts = new List<string>();
            foreach (var t in targets) parts.Add(t.Normalized);
            return string.Join(" ", parts);
        }

        private static Dictionary<string, string> ParseQuery(string q)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(q)) return d;
            foreach (var pair in q.TrimStart('?').Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                d[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1));
            }
            return d;
        }

        private static string Shorten(string s) => s.Length > 40 ? s.Substring(0, 39) + "\u2026" : s;
    }
}
