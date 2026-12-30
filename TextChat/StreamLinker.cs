using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TextChat
{
    /// <summary>What the linker needs from the config.</summary>
    internal sealed class StreamConfig
    {
        public bool Enabled;
        public string Url = "";          // Twitch channel and/or YouTube live link (YouTube needs ApiKey)
        public string ApiKey = "";
        public int MaxPerSecond = 3;

        public string Signature => Enabled + "|" + Url + "|" + ApiKey;
    }

    /// <summary>
    /// Starts / stops the chat readers, collects what they report on a queue and hands it to the game on the main
    /// thread, limited to MaxPerSecond messages so a busy stream can't flood the chat.
    /// No Unity types in here; the readers run on background tasks.
    /// </summary>
    internal sealed class StreamLinker
    {
        private readonly Func<StreamConfig> getConfig;
        private readonly Func<double> clock;
        private readonly ConcurrentQueue<StreamEvent> queue = new ConcurrentQueue<StreamEvent>();
        private readonly object stateLock = new object();
        private readonly Dictionary<string, string> state = new Dictionary<string, string>();   // source -> last status text
        private readonly Dictionary<string, string> lastShown = new Dictionary<string, string>();

        private CancellationTokenSource cts;
        private string activeSignature = "";
        private bool running;
        private readonly List<IDisposable> disposableClients = new List<IDisposable>();   // clients that own their HttpClient (main-thread only)

        // delivery limiter
        private double windowStart;
        private int windowCount;
        private int hidden;
        private double hiddenSince;
        private StreamPlatform hiddenPlatform = StreamPlatform.Twitch;   // where the hidden messages came from, for the summary line

        // overridable for tests
        public Uri TwitchEndpoint;
        public Func<HttpClient> HttpFactory;
        public string YouTubeApiBase = "https://www.googleapis.com/youtube/v3";
        public Func<TimeSpan, TimeSpan> TimeScale;

        public bool Running => running;

        public StreamLinker(Func<StreamConfig> getConfig, Func<double> clock)
        {
            this.getConfig = getConfig;
            this.clock = clock;
        }

        /// <summary>Call every frame. `wanted` is false when the player isn't in a lobby: nothing runs then.</summary>
        public void Tick(bool wanted, Action<StreamEvent> deliver)
        {
            var cfg = getConfig();
            string wantSig = wanted && cfg.Enabled ? cfg.Signature : "";

            if (wantSig != activeSignature)
            {
                Stop();
                activeSignature = wantSig;
                if (wantSig.Length > 0) Start(cfg);
            }

            Drain(cfg, deliver);
        }

        public void Stop()
        {
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
                cts = null;
            }
            running = false;
            foreach (var c in disposableClients) { try { c.Dispose(); } catch { } }
            disposableClients.Clear();
            lock (stateLock) state.Clear();
            lastShown.Clear();
            windowStart = 0; windowCount = 0; hidden = 0; hiddenSince = 0;
            StreamEvent ignored;
            while (queue.TryDequeue(out ignored)) { }
            activeSignature = "";
        }

        // One line per connection for /streamlink status.
        public List<string> StatusLines()
        {
            var lines = new List<string>();
            lock (stateLock)
                foreach (var kv in state) lines.Add(kv.Key + ": " + kv.Value);
            return lines;
        }

        // ------------------------------------------------------------------

        // Backstop for a pathological flood (consumer paused, burst replay, ...): the queue may
        // briefly exceed this, but not grow without bound. Oldest drops first - in a chat feed
        // the newest events are the valuable ones.
        private const int QueueCap = 500;

        private void Report(StreamEvent e)
        {
            queue.Enqueue(e);
            StreamEvent drop;
            while (queue.Count > QueueCap && queue.TryDequeue(out drop)) { }
        }

        // for tests
        internal void Inject(StreamEvent e) => queue.Enqueue(e);

        private void Start(StreamConfig cfg)
        {
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            running = true;

            var targets = new List<StreamTarget>();
            string error;
            List<StreamTarget> parsed;

            if (!string.IsNullOrWhiteSpace(cfg.Url))
            {
                if (StreamUrl.TryParseList(cfg.Url, out parsed, out error)) targets.AddRange(parsed);
                else Report(StreamEvent.Error(StreamPlatform.Twitch, "Stream link", "the saved link is no good: " + error));
            }

            if (targets.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(cfg.Url))
                    Report(StreamEvent.Status(StreamPlatform.Twitch, "Stream link", "turned on, but no link is set yet. Use /streamlink url <link>."));
                return;
            }

            foreach (var t in targets)
            {
                if (t.Platform == StreamPlatform.Twitch)
                {
                    var client = new TwitchChatClient(t.Id, Report, TwitchEndpoint);
                    Task.Run(() => client.RunAsync(ct));
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(cfg.ApiKey))
                    {
                        Report(StreamEvent.Error(StreamPlatform.YouTube, YouTubeApiChatClient.Source,
                            "a YouTube link needs a free API key: /streamlink YouTubeApiKey <key>."));
                        continue;
                    }
                    var client = new YouTubeApiChatClient(t.Id, cfg.ApiKey, Report, HttpFactory != null ? HttpFactory() : null, YouTubeApiBase, TimeScale);
                    disposableClients.Add(client);   // Stop() disposes it (no-op if it was handed a shared HttpClient)
                    Task.Run(() => client.RunAsync(ct));
                }
            }
        }

        private void Drain(StreamConfig cfg, Action<StreamEvent> deliver)
        {
            double now = clock();
            int perSecond = Math.Max(1, Math.Min(cfg.MaxPerSecond, 20));
            int handled = 0;

            StreamEvent e;
            // `running`: after Stop() a worker may still enqueue (its Task is cancelled, not dead) -
            // dequeue those strays and drop them instead of delivering to a UI that is no longer listening.
            while (handled < 60 && running && queue.TryDequeue(out e))
            {
                handled++;

                if (e.Kind != StreamEventKind.Message)
                {
                    string shown = (e.Kind == StreamEventKind.Error ? "problem: " : "") + e.Text;
                    lock (stateLock) state[e.Source] = shown;

                    string previous;
                    if (lastShown.TryGetValue(e.Source, out previous) && previous == shown) continue;   // don't repeat the same line
                    lastShown[e.Source] = shown;
                    deliver(e);
                    continue;
                }

                if (now - windowStart >= 1.0) { windowStart = now; windowCount = 0; }
                if (windowCount >= perSecond)
                {
                    if (hidden == 0) { hiddenSince = now; hiddenPlatform = e.Platform; }
                    hidden++;
                    continue;
                }
                windowCount++;
                deliver(e);
            }

            if (hidden > 0 && now - hiddenSince >= 5.0)    // one summary line per few seconds, not one per message
            {
                int n = hidden;
                hidden = 0;
                deliver(StreamEvent.Status(hiddenPlatform, "Stream link", "(" + n + " stream message" + (n == 1 ? "" : "s") + " hidden: they were arriving too fast. Change this with /streamlink MaxPerSecond)"));
            }
        }
    }
}
