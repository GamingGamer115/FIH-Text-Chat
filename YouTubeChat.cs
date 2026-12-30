using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TextChat
{
    // Bounded most-recent-N id set: dedupe without an ever-growing set, and without ever
    // wiping the whole thing (a wipe re-emits the API's recent window as if it were new).
    internal sealed class CappedIdSet
    {
        private readonly Queue<string> _order = new Queue<string>();
        private readonly HashSet<string> _set = new HashSet<string>();
        private readonly int _cap;

        public CappedIdSet(int cap) { _cap = cap; }

        // true = id not seen before (safe to emit); false = duplicate.
        public bool Add(string id)
        {
            if (!_set.Add(id)) return false;
            _order.Enqueue(id);
            if (_order.Count > _cap) _set.Remove(_order.Dequeue());
            return true;
        }
    }

    /// <summary>Pure parsing helpers for both YouTube readers (no network, easy to test).</summary>
    internal static class YouTubeParse
    {
        // ------------------------------------------------------------------
        //  Official API
        // ------------------------------------------------------------------

        public sealed class ApiError { public int Status; public string Reason = ""; public string Message = ""; }

        public static ApiError ParseApiError(int status, string body)
        {
            var e = new ApiError { Status = status };
            try
            {
                using (var doc = JsonDocument.Parse(body))
                {
                    JsonElement err;
                    if (doc.RootElement.TryGetProperty("error", out err))
                    {
                        JsonElement msg, errors;
                        if (err.TryGetProperty("message", out msg)) e.Message = msg.GetString() ?? "";
                        if (err.TryGetProperty("errors", out errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                        {
                            JsonElement reason;
                            if (errors[0].TryGetProperty("reason", out reason)) e.Reason = reason.GetString() ?? "";
                        }
                    }
                }
            }
            catch { }
            return e;
        }

        // videos?part=liveStreamingDetails response -> activeLiveChatId (null if none); `found` says whether the video exists
        public static string ParseLiveChatId(string body, out bool found)
        {
            found = false;
            using (var doc = JsonDocument.Parse(body))
            {
                JsonElement items;
                if (!doc.RootElement.TryGetProperty("items", out items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) return null;
                found = true;

                JsonElement lsd, id;
                if (items[0].TryGetProperty("liveStreamingDetails", out lsd) && lsd.TryGetProperty("activeLiveChatId", out id))
                    return id.GetString();
                return null;
            }
        }

        // 64-bit FNV-1a over a string -> 16 hex chars: a cheap, stable key for messages that carry no id of their own.
        private static string Fnv1a64Hex(string s)
        {
            ulong h = 14695981039346656037UL;
            foreach (var ch in s)
            {
                h ^= (uint)ch;
                h *= 1099511628211UL;
            }
            return h.ToString("x16");
        }

        // liveChat/messages response
        public static List<StreamMessage> ParseApiMessages(string body, CappedIdSet seen, out string nextPageToken, out int pollingIntervalMs)
        {
            var list = new List<StreamMessage>();
            nextPageToken = null;
            pollingIntervalMs = 5000;

            using (var doc = JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                JsonElement v;
                if (root.TryGetProperty("nextPageToken", out v)) nextPageToken = v.GetString();
                if (root.TryGetProperty("pollingIntervalMillis", out v) && v.TryGetInt32(out int ms)) pollingIntervalMs = ms;

                JsonElement items;
                if (!root.TryGetProperty("items", out items) || items.ValueKind != JsonValueKind.Array) return list;

                foreach (var item in items.EnumerateArray())
                {
                    string id = item.TryGetProperty("id", out v) ? v.GetString() : null;
                    if (id != null) { if (!seen.Add(id)) continue; }
                    else if (!seen.Add("n:" + Fnv1a64Hex(item.GetRawText()))) continue;   // no id of its own: dedupe by content hash

                    JsonElement snippet;
                    if (!item.TryGetProperty("snippet", out snippet)) continue;
                    string type = snippet.TryGetProperty("type", out v) ? v.GetString() : "";

                    string name = "YouTube viewer";
                    JsonElement author;
                    if (item.TryGetProperty("authorDetails", out author) && author.TryGetProperty("displayName", out v) && !string.IsNullOrWhiteSpace(v.GetString()))
                        name = v.GetString();

                    string text = null, extra = null;
                    if (type == "textMessageEvent")
                    {
                        JsonElement d;
                        if (snippet.TryGetProperty("textMessageDetails", out d) && d.TryGetProperty("messageText", out v)) text = v.GetString();
                        else if (snippet.TryGetProperty("displayMessage", out v)) text = v.GetString();
                    }
                    else if (type == "superChatEvent")
                    {
                        JsonElement d;
                        if (snippet.TryGetProperty("superChatDetails", out d))
                        {
                            if (d.TryGetProperty("amountDisplayString", out v)) extra = "Super Chat " + v.GetString();
                            if (d.TryGetProperty("userComment", out v)) text = v.GetString();
                        }
                        if (string.IsNullOrEmpty(text)) text = "";
                    }
                    if (text == null) continue;
                    if (text.Length == 0 && extra == null) continue;

                    list.Add(new StreamMessage { Platform = StreamPlatform.YouTube, Name = name, Text = text, Extra = extra });
                }
            }
            return list;
        }

    }

    // ----------------------------------------------------------------------
    //  YouTube - official Data API  (needs the viewer's own API key)
    // ----------------------------------------------------------------------

    internal sealed class YouTubeApiChatClient : IDisposable
    {
        public const string Source = "YouTube";
        private readonly string videoId, apiKey, baseUrl;
        private readonly Action<StreamEvent> emit;
        private readonly HttpClient http;
        private readonly bool ownsHttp;
        private readonly Func<TimeSpan, TimeSpan> scale;   // tests shrink the waits

        public YouTubeApiChatClient(string videoId, string apiKey, Action<StreamEvent> emit,
            HttpClient http = null, string baseUrl = "https://www.googleapis.com/youtube/v3", Func<TimeSpan, TimeSpan> scale = null)
        {
            this.videoId = videoId; this.apiKey = apiKey; this.emit = emit; this.baseUrl = baseUrl.TrimEnd('/');
            this.ownsHttp = http == null;
            this.http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            this.scale = scale ?? (t => t);
        }

        public void Dispose()
        {
            if (ownsHttp) http.Dispose();    // a caller-supplied HttpClient is the caller's to dispose
        }

        private void Err(string text) => emit(StreamEvent.Error(StreamPlatform.YouTube, Source, text));
        private void Info(string text) => emit(StreamEvent.Status(StreamPlatform.YouTube, Source, text));
        private Task Wait(TimeSpan t, CancellationToken ct) => Task.Delay(scale(t), ct);

        public async Task RunAsync(CancellationToken ct)
        {
            bool saidNotLive = false, saidQuota = false;
            int netFail = 0;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // ---- 1. find the live chat of the video ----
                    string url = baseUrl + "/videos?part=liveStreamingDetails&id=" + Uri.EscapeDataString(videoId) + "&key=" + Uri.EscapeDataString(apiKey);
                    bool ok;
                    int status;
                    string body;
                    // disposed even if ReadBodyCapped throws (1 MB cap, or a network drop mid-read)
                    using (var res = await http.GetAsync(url, ct).ConfigureAwait(false))
                    {
                        ok = res.IsSuccessStatusCode;
                        status = (int)res.StatusCode;
                        body = await ReadBodyCapped(res.Content, MaxBodyBytes, ct).ConfigureAwait(false);
                    }

                    if (!ok)
                    {
                        var e = YouTubeParse.ParseApiError(status, body);
                        if (e.Reason == "quotaExceeded" || e.Reason == "dailyLimitExceeded")
                        {
                            if (!saidQuota) { saidQuota = true; Err("today's YouTube quota is used up. I'll check again in 30 minutes (it resets daily)."); }
                            await Wait(TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
                            continue;
                        }
                        if (e.Reason == "keyInvalid" || e.Reason == "badRequest" || status == 400)
                        { Err("YouTube didn't accept the API key. Check it with /streamlink YouTubeApiKey <key>. (" + e.Message + ")"); return; }
                        if (e.Reason == "accessNotConfigured" || e.Reason == "forbidden" || status == 403)
                        { Err("YouTube refused the request: " + (e.Message.Length > 0 ? e.Message : "forbidden") + " (the key needs the YouTube Data API v3 turned on)"); return; }
                        throw new HttpRequestException("HTTP " + status);
                    }

                    saidQuota = false; netFail = 0;
                    bool found;
                    string chatId = YouTubeParse.ParseLiveChatId(body, out found);
                    if (!found) { Err("YouTube says that video doesn't exist. Check the link."); return; }
                    if (string.IsNullOrEmpty(chatId))
                    {
                        if (!saidNotLive) { saidNotLive = true; Info("that video isn't live right now (or its chat is off). I'll keep checking once a minute."); }
                        await Wait(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                        continue;
                    }
                    saidNotLive = false;

                    // ---- 2. read the chat ----
                    if (!await PollChat(chatId, ct).ConfigureAwait(false)) return;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;   // a real stop (/unlink, unload) — OCE from GetAsync/Task.Delay
                    netFail++;
                    // An OCE that is NOT a cancellation is the HttpClient's timeout — a network failure,
                    // not a user cancel: report it and keep retrying instead of dying silently.
                    string why = ex is OperationCanceledException ? "timed out" : Brief(ex);
                    if (netFail == 1) Err("can't reach YouTube (" + why + "). Retrying in the background.");
                    try { await Wait(TimeSpan.FromSeconds(Math.Min(10 * netFail, 60)), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        // false = stop for good (fatal error); true = chat ended, go back and look for a new one
        private async Task<bool> PollChat(string chatId, CancellationToken ct)
        {
            string pageToken = null;
            bool first = true;
            var seen = new CappedIdSet(5000);
            bool saidQuota = false;
            int fail = 0;

            while (!ct.IsCancellationRequested)
            {
                string url = baseUrl + "/liveChat/messages?liveChatId=" + Uri.EscapeDataString(chatId) + "&part=snippet,authorDetails&maxResults=200&key=" + Uri.EscapeDataString(apiKey)
                           + (pageToken != null ? "&pageToken=" + Uri.EscapeDataString(pageToken) : "");
                int pollMs = 5000;
                try
                {
                    bool ok;
                    int status;
                    string body;
                    // disposed even if ReadBodyCapped throws (1 MB cap, or a network drop mid-read)
                    using (var res = await http.GetAsync(url, ct).ConfigureAwait(false))
                    {
                        ok = res.IsSuccessStatusCode;
                        status = (int)res.StatusCode;
                        body = await ReadBodyCapped(res.Content, MaxBodyBytes, ct).ConfigureAwait(false);
                    }

                    if (!ok)
                    {
                        var e = YouTubeParse.ParseApiError(status, body);
                        if (e.Reason == "liveChatEnded" || e.Reason == "liveChatNotFound") { Info("the stream's chat ended."); await Wait(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); return true; }
                        if (e.Reason == "quotaExceeded" || e.Reason == "dailyLimitExceeded")
                        {
                            if (!saidQuota) { saidQuota = true; Err("today's YouTube quota is used up. I'll try again in 30 minutes."); }
                            await Wait(TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
                            continue;
                        }
                        if (e.Reason == "rateLimitExceeded" || e.Reason == "userRateLimitExceeded") { await Wait(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); continue; }
                        if (status == 401 || status == 403)
                        { Err("YouTube won't let an API key read this chat: " + (e.Message.Length > 0 ? e.Message : "forbidden") + ". It may need a sign-in."); return false; }
                        throw new HttpRequestException("HTTP " + status);
                    }

                    saidQuota = false; fail = 0;
                    string next;
                    var msgs = YouTubeParse.ParseApiMessages(body, seen, out next, out pollMs);
                    if (next != null) pageToken = next;

                    if (first)
                    {
                        first = false;        // everything in the first answer is old; only show what comes after
                        Info("connected to the YouTube chat");
                    }
                    else foreach (var m in msgs) emit(StreamEvent.Msg(Source, m));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    fail++;
                    if (fail == 1) Err("lost the YouTube chat (" + Brief(ex) + "). Retrying.");
                    pollMs = Math.Min(10000 * fail, 60000);
                }

                await Wait(TimeSpan.FromMilliseconds(Math.Max(pollMs, 2000)), ct).ConfigureAwait(false);
            }
            return false;
        }

        private const int MaxBodyBytes = 1024 * 1024; // YouTube JSON replies are at most tens of KB; 1 MB is generous headroom

        // Read an HTTP body with a hard size cap: stop and throw once more than maxBytes arrive,
        // so an untrusted or misbehaving response cannot stream us unbounded memory.
        private static async Task<string> ReadBodyCapped(HttpContent content, int maxBytes, CancellationToken ct)
        {
            using (var ms = new MemoryStream())
            {
                var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
                var buf = new byte[8192];
                int n, total = 0;
                while ((n = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                {
                    ms.Write(buf, 0, n);
                    total += n;
                    if (total > maxBytes) throw new IOException();
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static string Brief(Exception e)
        {
            string m = e.GetBaseException().Message;
            return m.Length > 80 ? m.Substring(0, 79) + "\u2026" : m;
        }
    }

}
