using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TextChat
{
    internal sealed class IrcMessage
    {
        public Dictionary<string, string> Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Prefix = "";
        public string Command = "";
        public List<string> Params = new List<string>();
        public string Trailing;
    }

    /// <summary>Parses the IRC lines Twitch chat speaks (with IRCv3 tags).</summary>
    internal static class IrcParser
    {
        public static IrcMessage Parse(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            var m = new IrcMessage();
            int pos = 0;

            if (line[0] == '@')
            {
                int sp = line.IndexOf(' ');
                if (sp < 0) return null;
                foreach (var tag in line.Substring(1, sp - 1).Split(';'))
                {
                    int eq = tag.IndexOf('=');
                    if (eq < 0) m.Tags[tag] = "";
                    else m.Tags[tag.Substring(0, eq)] = UnescapeTag(tag.Substring(eq + 1));
                }
                pos = sp + 1;
            }

            while (pos < line.Length && line[pos] == ' ') pos++;
            if (pos < line.Length && line[pos] == ':')
            {
                int sp = line.IndexOf(' ', pos);
                if (sp < 0) return null;
                m.Prefix = line.Substring(pos + 1, sp - pos - 1);
                pos = sp + 1;
            }

            while (pos < line.Length && line[pos] == ' ') pos++;
            int cmdEnd = line.IndexOf(' ', pos);
            if (cmdEnd < 0) { m.Command = line.Substring(pos); return m; }
            m.Command = line.Substring(pos, cmdEnd - pos);
            pos = cmdEnd + 1;

            while (pos < line.Length)
            {
                if (line[pos] == ':') { m.Trailing = line.Substring(pos + 1); break; }
                int sp = line.IndexOf(' ', pos);
                if (sp < 0) { m.Params.Add(line.Substring(pos)); break; }
                m.Params.Add(line.Substring(pos, sp - pos));
                pos = sp + 1;
            }
            return m;
        }

        public static string UnescapeTag(string v)
        {
            if (v.IndexOf('\\') < 0) return v;
            var sb = new StringBuilder(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                if (v[i] == '\\' && i + 1 < v.Length)
                {
                    char n = v[++i];
                    switch (n)
                    {
                        case ':': sb.Append(';'); break;
                        case 's': sb.Append(' '); break;
                        case 'r': sb.Append('\r'); break;
                        case 'n': sb.Append('\n'); break;
                        case '\\': sb.Append('\\'); break;
                        default: sb.Append(n); break;
                    }
                }
                else sb.Append(v[i]);
            }
            return sb.ToString();
        }

        // PRIVMSG -> StreamMessage (null for anything else)
        public static StreamMessage ToChatMessage(IrcMessage m)
        {
            if (m == null || m.Command != "PRIVMSG" || m.Trailing == null) return null;

            string name;
            if (!m.Tags.TryGetValue("display-name", out name) || string.IsNullOrWhiteSpace(name))
            {
                int bang = m.Prefix.IndexOf('!');
                name = bang > 0 ? m.Prefix.Substring(0, bang) : m.Prefix;
            }

            string color = null;
            string c;
            if (m.Tags.TryGetValue("color", out c) && c.Length == 7 && c[0] == '#') color = c.Substring(1).ToUpperInvariant();

            // emotes tag = <id>:<start>-<end> per emote, slash-delimited. The id is BEFORE the ':';
            // the ranges point at the emote NAME inside the raw text (m.Trailing), so we can recover
            // the name and render the emote as an inline image in its place once the image loads.
            List<string> emotes = null;
            Dictionary<string,string> emoteNames = null;
            string em;
            if (m.Tags.TryGetValue("emotes", out em) && !string.IsNullOrEmpty(em))
            {
                emotes = new List<string>();
                emoteNames = new Dictionary<string,string>();
                foreach (var part in em.Split('/'))
                {
                    int colon = part.IndexOf(':');
                    if (colon < 1) continue;
                    string id = part.Substring(0, colon);
                    if (emotes.IndexOf(id) < 0) emotes.Add(id);

                    if (!emoteNames.ContainsKey(id))
                    {
                        string ranges = part.Substring(colon + 1);   // e.g. "0-4,9-13" or "7-11"
                        int comma = ranges.IndexOf(',');
                        string first = comma >= 0 ? ranges.Substring(0, comma) : ranges;   // first range "a-b"
                        int dash = first.IndexOf('-');
                        if (dash > 0)
                        {
                            int a, b;
                            if (int.TryParse(first.Substring(0, dash), out a) && int.TryParse(first.Substring(dash + 1), out b))
                            {
                                int len = b - a + 1;
                                if (len > 0 && a >= 0 && a + len <= m.Trailing.Length)
                                    emoteNames[id] = m.Trailing.Substring(a, len);
                            }
                        }
                    }
                }
                if (emotes.Count == 0) { emotes = null; emoteNames = null; }
            }

            string text = m.Trailing;
            bool action = false;
            if (text.Length > 8 && text.StartsWith("\u0001ACTION ", StringComparison.Ordinal) && text[text.Length - 1] == '\u0001')
            {
                action = true;
                text = text.Substring(8, text.Length - 9);
            }

            return new StreamMessage { Platform = StreamPlatform.Twitch, Name = name, Text = text, ColorHex = color, IsAction = action, EmoteIds = emotes, EmoteNames = emoteNames };
        }
    }

    /// <summary>
    /// Reads a Twitch channel's chat anonymously (read-only) over Twitch's IRC-over-WebSocket endpoint.
    /// Runs on a background task; everything it learns goes out through `emit`.
    /// </summary>
    internal sealed class TwitchChatClient
    {
        public static readonly Uri DefaultEndpoint = new Uri("wss://irc-ws.chat.twitch.tv:443");

        private readonly string channel;
        private readonly Action<StreamEvent> emit;
        private readonly Uri endpoint;
        private const string Source = "Twitch";
        private const int MaxPendingChars = 1024 * 1024;   // one IRC line is nowhere near this; a broken stream must not grow the buffer forever

        public TwitchChatClient(string channel, Action<StreamEvent> emit, Uri endpoint = null)
        {
            this.channel = channel.ToLowerInvariant();
            this.emit = emit;
            this.endpoint = endpoint ?? DefaultEndpoint;
        }

        public async Task RunAsync(CancellationToken ct)
        {
            int delay = 2;
            bool announcedLoss = false, announcedConnecting = false;

            while (!ct.IsCancellationRequested)
            {
                bool connected = false;
                try
                {
                    using (var ws = new ClientWebSocket())
                    {
                        if (!announcedConnecting) { announcedConnecting = true; emit(StreamEvent.Status(StreamPlatform.Twitch, Source, "connecting to #" + channel + "...")); }
                        await ws.ConnectAsync(endpoint, ct).ConfigureAwait(false);

                        await Send(ws, "CAP REQ :twitch.tv/tags twitch.tv/commands", ct).ConfigureAwait(false);
                        await Send(ws, "PASS SCHMOOPIIE", ct).ConfigureAwait(false);   // any value works for anonymous read-only logins
                        // NICK first, wait for the verdict, only then JOIN. Up to 3 nick re-rolls on a collision.
                        bool nicked = false;
                        for (int attempt = 0; attempt < 4 && !nicked && !ct.IsCancellationRequested; attempt++)
                        {
                            await Send(ws, "NICK justinfan" + new Random().Next(10000, 99999), ct).ConfigureAwait(false);
                            var answer = await WaitNickAnswer(ws, ct).ConfigureAwait(false);
                            if (answer.Kind == NickAnswerKind.Ok) { nicked = true; break; }
                            if (answer.Kind == NickAnswerKind.InUse) continue;    // nickname already taken: roll a fresh one
                            if (answer.Kind == NickAnswerKind.Refused) emit(StreamEvent.Error(StreamPlatform.Twitch, Source, "Twitch refused the anonymous connection: " + answer.Detail));
                            else if (answer.Kind == NickAnswerKind.Timeout) emit(StreamEvent.Error(StreamPlatform.Twitch, Source, "Twitch sent no answer to NICK; assuming the connection is dead."));
                            break;   // Closed: the server dropped us, nothing to retry on this socket
                        }

                        if (nicked) await Send(ws, "JOIN #" + channel, ct).ConfigureAwait(false);
                        connected = nicked ? await ReadLoop(ws, ct).ConfigureAwait(false) : false;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e)
                {
                    if (!announcedLoss)
                    {
                        announcedLoss = true;
                        emit(StreamEvent.Error(StreamPlatform.Twitch, Source, "can't reach Twitch (" + Brief(e) + "). Retrying in the background."));
                    }
                }

                if (ct.IsCancellationRequested) return;
                if (connected) { delay = 2; announcedLoss = false; announcedConnecting = false; emit(StreamEvent.Status(StreamPlatform.Twitch, Source, "connection lost, reconnecting...")); }

                try { await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                delay = Math.Min(delay * 2, 30);
            }
        }

        // returns true if we were joined at some point
        private async Task<bool> ReadLoop(ClientWebSocket ws, CancellationToken ct)
        {
            bool joined = false;
            var buffer = new byte[8192];
            var pending = new StringBuilder();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;

                pending.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage)
                {
                    if (pending.Length > MaxPendingChars) pending.Clear();   // drop the oversized message instead of growing unbounded
                    continue;
                }

                string frame = pending.ToString();
                pending.Clear();

                foreach (var line in frame.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var m = IrcParser.Parse(line);
                    if (m == null) continue;

                    switch (m.Command)
                    {
                        case "PING":
                            await Send(ws, "PONG :" + (m.Trailing ?? "tmi.twitch.tv"), ct).ConfigureAwait(false);
                            break;

                        case "RECONNECT":
                            return joined;

                        case "JOIN":
                            if (!joined) { joined = true; emit(StreamEvent.Status(StreamPlatform.Twitch, Source, "connected to #" + channel)); }
                            break;

                        case "NOTICE":
                            if (m.Trailing != null && (m.Trailing.IndexOf("Login", StringComparison.OrdinalIgnoreCase) >= 0 || m.Trailing.IndexOf("authentication", StringComparison.OrdinalIgnoreCase) >= 0))
                                emit(StreamEvent.Error(StreamPlatform.Twitch, Source, "Twitch refused the anonymous connection: " + m.Trailing));
                            break;

                        case "PRIVMSG":
                            var msg = IrcParser.ToChatMessage(m);
                            if (msg != null) emit(StreamEvent.Msg(Source, msg));
                            break;
                    }
                }
            }
            return joined;
        }

        private enum NickAnswerKind { Ok, InUse, Refused, Timeout, Closed }

        private sealed class NickAnswer
        {
            public NickAnswerKind Kind;
            public string Detail = "";
        }

        // Waits for the server's verdict on NICK before we JOIN: a nickname collision (ERR_NICKNAMEINUSE)
        // otherwise lets JOIN go out while we are still unauthenticated, and the channel goes silent
        // with no error at all (the old code just sat on "connecting...").
        private async Task<NickAnswer> WaitNickAnswer(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[8192];
            var pending = new StringBuilder();
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(5000);
                while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    string frame;
                    try
                    {
                        frame = await ReadWholeMessage(ws, buffer, pending, cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (ct.IsCancellationRequested) throw;
                        break;   // our 5 s deadline expired: no verdict at all
                    }
                    if (frame == null) return new NickAnswer { Kind = NickAnswerKind.Closed };

                    foreach (var line in frame.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var m = IrcParser.Parse(line);
                        if (m == null) continue;
                        switch (m.Command)
                        {
                            case "PING":
                                await Send(ws, "PONG :" + (m.Trailing ?? "tmi.twitch.tv"), cts.Token).ConfigureAwait(false);
                                break;
                            case "001":
                                return new NickAnswer { Kind = NickAnswerKind.Ok };
                            case "ERR_NICKNAMEINUSE":
                                return new NickAnswer { Kind = NickAnswerKind.InUse };
                            case "NOTICE":
                                string t = m.Trailing ?? "";
                                if (t.IndexOf("WELCOME", StringComparison.OrdinalIgnoreCase) >= 0)
                                    return new NickAnswer { Kind = NickAnswerKind.Ok };   // anonymous logins get this instead of 001
                                return new NickAnswer { Kind = NickAnswerKind.Refused, Detail = t };
                        }
                        // CAP ack, WELCOME, PRIVMSG, etc. are not a verdict - keep waiting.
                    }
                }
            }
            return new NickAnswer { Kind = NickAnswerKind.Timeout };
        }

        // Reads one complete WebSocket message (reassembling continuation fragments). Null on a Close frame.
        private static async Task<string> ReadWholeMessage(ClientWebSocket ws, byte[] buffer, StringBuilder pending, CancellationToken ct)
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                pending.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (result.EndOfMessage)
                {
                    string frame = pending.ToString();
                    pending.Clear();
                    return frame;
                }
                if (pending.Length > MaxPendingChars) pending.Clear();   // same rule as ReadLoop
            }
            return null;
        }

        private static Task Send(ClientWebSocket ws, string line, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\r\n");
            return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }

        private static string Brief(Exception e)
        {
            string m = e.GetBaseException().Message;
            return m.Length > 80 ? m.Substring(0, 79) + "\u2026" : m;
        }
    }
}
