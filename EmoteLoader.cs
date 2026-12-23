using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using BepInEx;
using Il2CppInterop.Runtime.Attributes;

namespace TextChat
{
    /// <summary>A Twitch emote whose image has finished loading (turn it into a sprite on the main thread).</summary>
    internal sealed class EmoteReady
    {
        public string Id;
        public byte[] Bytes;          // the raw PNG/GIF download — the still path decodes it
        public byte[][] Frames;      // null = still; otherwise one full-canvas RGBA blob per frame
        public int[] FrameDelaysCs;  // delays in centiseconds, parallel to Frames (null = still)
    }

    /// <summary>
    /// Loads Twitch emote images on a background thread, from Twitch's emote CDN, with a disk cache
    /// at BepInEx\plugins\TextChat\emotes (next to the plugin's own DLL). WipeCache removes it on
    /// game exit (the user prefers re-downloading over the cache growing on disk). No Unity types in
    /// here: the only cross-thread handoff is a queue of raw byte blobs (see Poll).
    ///
    /// Emote ids come from Twitch's IRC "emotes" tag (added by Twitch's server, not the viewer),
    /// and are numeric. A failed id is negative-cached for this run: logged once, never retried.
    /// </summary>
    internal static class EmoteLoader
    {
        private const int MaxEmoteBytes = 16 * 1024 * 1024; // full-res animated emotes can be a few MB; reject anything bigger

        private static readonly ConcurrentQueue<string> pending = new ConcurrentQueue<string>();
        private static readonly ConcurrentQueue<EmoteReady> delivery = new ConcurrentQueue<EmoteReady>();
        private static readonly ConcurrentDictionary<string, byte> known = new ConcurrentDictionary<string, byte>(); // in flight, done or failed
        private static int workerRunning;
        private static HttpClient client;
        private static readonly CancellationTokenSource stop = new CancellationTokenSource();

        // id -> candidate URLs, first one that answers wins. Template from the Twitch dev docs:
        //   static-cdn.jtvnw.net/emoticons/v2/{id}/{format}/{theme_mode}/{scale}
        // format "default" = animated GIF if the emote has one, otherwise PNG (our decoders handle
        // both). Theme "dark" matches the chat UI (most emotes have no light/dark difference).
        // Scales: 3.0 is the largest value every emote offers; 2.0 / 1.0 are fallbacks. The mod
        // scales the result down to the display height.
        private static string[] UrlsFor(string id)
        {
            return new string[]
            {
                "https://static-cdn.jtvnw.net/emoticons/v2/" + id + "/default/dark/3.0",
                "https://static-cdn.jtvnw.net/emoticons/v2/" + id + "/default/dark/2.0",
                "https://static-cdn.jtvnw.net/emoticons/v2/" + id + "/default/dark/1.0"
            };
        }

        // PNG signature or GIF8 header — anything else (JSON/HTML error bodies) is not an image.
        [HideFromIl2Cpp]
        private static bool IsImageBytes(byte[] b)
        {
            if (b == null || b.Length < 6) return false;
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true;
            if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return true;
            return false;
        }

        internal static void Stop()
        {
            stop.Cancel();
            client?.Dispose();
        }

        /// <summary>Ask for these emote ids. Deduplicated; a no-op for ids already loaded or already failed.</summary>
        public static void Request(IReadOnlyList<string> ids)
        {
            if (stop.IsCancellationRequested || ids == null || ids.Count == 0) return;
            for (int i = 0; i < ids.Count; i++)
            {
                string id = ids[i];
                if (string.IsNullOrEmpty(id) || !known.TryAdd(id, 0)) continue;
                pending.Enqueue(id);
                StartWorker();
            }
        }

        /// <summary>Main thread: collect the emote byte blobs that finished since the last call.</summary>
        public static List<EmoteReady> Poll()
        {
            var outList = new List<EmoteReady>();
            EmoteReady r;
            while (delivery.TryDequeue(out r)) outList.Add(r);
            return outList;
        }

        [HideFromIl2Cpp]
        private static void StartWorker()
        {
            if (Interlocked.Exchange(ref workerRunning, 1) == 1) return;
            var t = new Thread(WorkerLoop) { IsBackground = true, Name = "TextChat-Emotes" };
            t.Start();
        }

        [HideFromIl2Cpp]
        private static void WorkerLoop()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    string id;
                    if (!pending.TryDequeue(out id)) { stop.Token.WaitHandle.WaitOne(50); continue; }
                    try { TryFetch(id); }
                    catch (Exception ex) { Warn("emote " + id + " worker error: " + ex.GetType().Name + ": " + ex.Message); }
                }
            }
            finally
            {
                Interlocked.Exchange(ref workerRunning, 0);  // never leave the flag stuck on if the thread dies
            }
        }

        [HideFromIl2Cpp]
        private static void TryFetch(string id)
        {
            byte[] bytes = FromDisk(id);
            bool fromDisk = bytes != null;
            if (bytes == null) bytes = Download(id);
            if (stop.IsCancellationRequested) return;
            if (bytes == null)
            {
                Warn("emote " + id + " could not be loaded (skipped for this run)");
                return;
            }
            if (!fromDisk) ToDisk(id, bytes);  // don't rewrite the cache when the bytes already came from it
            var ready = new EmoteReady { Id = id, Bytes = bytes };
            if (bytes.Length >= 13 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
            {
                int[] delays;
                byte[][] frames = GifDecoder.ToFrames(bytes, out delays);
                if (frames != null && frames.Length > 1) // 1 frame = a static GIF: use the still path
                {
                    ready.Frames = frames;
                    ready.FrameDelaysCs = delays;
                }
            }
            LogInfo("emote " + id + " loaded (" + bytes.Length + " bytes"
                + (ready.Frames != null ? ", " + ready.Frames.Length + " frames" : "") + ")");
            delivery.Enqueue(ready);
        }

        // ---- disk cache (BepInEx\plugins\TextChat\emotes\<id>.png) ----

        [HideFromIl2Cpp]
        private static bool SafeId(string id)
        {
            if (id == null || id.Length == 0 || id.Length > 32) return false;
            foreach (var ch in id)
            {
                if (!(ch >= '0' && ch <= '9' || ch >= 'a' && ch <= 'z' || ch >= 'A' && ch <= 'Z' || ch == '_' || ch == '-')) return false;
            }
            return true;
        }

        [HideFromIl2Cpp]
        private static string CacheFile(string id)
        {
            // Paths.BepInExRoot isn't in this BepInEx build: the config dir is <BepInEx root>\config.
            try
            {
                string root = Path.GetDirectoryName(Paths.ConfigPath);
                if (root == null) return null;
                return Path.Combine(root, "plugins", "TextChat", "emotes", id + ".png");
            }
            catch { return null; }
        }

        [HideFromIl2Cpp]
        private static byte[] FromDisk(string id)
        {
            if (!SafeId(id)) return null;
            try
            {
                string file = CacheFile(id);
                if (file != null && File.Exists(file))
                {
                    byte[] b = File.ReadAllBytes(file);
                    if (b == null || b.Length == 0)
                    {
                        try { File.Delete(file); } catch { }
                        return null;
                    }
                    if (b.Length > MaxEmoteBytes) // cache outgrew the cap (or was tampered with): self-heal, re-download
                    {
                        try { File.Delete(file); } catch { }
                        return null;
                    }
                    if (!IsImageBytes(b)) // a CDN error body got cached (JSON/HTML): self-heal, re-download
                    {
                        try { File.Delete(file); } catch { }
                        return null;
                    }
                    return b;
                }
            }
            catch { }
            return null;
        }

        [HideFromIl2Cpp]
        private static void ToDisk(string id, byte[] bytes)
        {
            if (!SafeId(id)) return;
            try
            {
                string file = CacheFile(id);
                if (file == null) return;
                string dir = Path.GetDirectoryName(file);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(file, bytes);
            }
            catch { }
        }

        /// <summary>Delete the whole disk cache (BepInEx\plugins\TextChat\emotes). Called on game exit.
        /// Never touches the folder holding the DLL itself — the cache is a subfolder of it.</summary>
        public static void WipeCache()
        {
            try
            {
                string root = Path.GetDirectoryName(Paths.ConfigPath);
                if (root == null) return;
                string dir = Path.Combine(root, "plugins", "TextChat", "emotes");
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }

        // ---- network (worker thread only) ----

        [HideFromIl2Cpp]
        private static HttpClient Http()
        {
            if (client == null)
            {
                var c = new HttpClient();
                c.Timeout = TimeSpan.FromSeconds(15);
                c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TextChat-mod", "1.4"));
                client = c;
            }
            return client;
        }

        [HideFromIl2Cpp]
        private static byte[] Download(string id)
        {
            foreach (var url in UrlsFor(id))
            {
                try
                {
                    using (var resp = Http().GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop.Token).GetAwaiter().GetResult())
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            Warn("emote " + id + " fetch " + url + " -> HTTP " + (int)resp.StatusCode);
                            continue;
                        }
                        byte[] b = resp.Content.ReadAsByteArrayAsync(stop.Token).GetAwaiter().GetResult();
                        if (b != null && b.Length > 0 && b.Length <= MaxEmoteBytes && IsImageBytes(b)) return b;
                        Warn("emote " + id + " fetch " + url + " returned " + (b == null ? "null" : b.Length.ToString()) + " bytes, not an image (rejected)");
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
                catch (ObjectDisposedException) when (stop.IsCancellationRequested) { return null; }
                catch (Exception ex)
                {
                    Warn("emote " + id + " fetch " + url + " threw " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            return null;
        }

        // ---- logging (matches the codebase's [TextChat] prefix) ----

        [HideFromIl2Cpp]
        private static void Warn(string msg)
        {
            try
            {
                var p = Plugin.Instance;
                if (p != null) p.Log.LogWarning("[TextChat] " + msg);
            }
            catch { }
        }

        [HideFromIl2Cpp]
        private static void LogInfo(string msg)
        {
            try
            {
                var p = Plugin.Instance;
                if (p != null && Settings.DebugLog.Value) p.Log.LogInfo("[TextChat] " + msg);
            }
            catch { }
        }
    }
}
