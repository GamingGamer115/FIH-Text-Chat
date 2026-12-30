using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Interop = System.Runtime.InteropServices;

namespace TextChat
{
    /// <summary>A speech engine: gives the list of voices and turns text into 24 kHz, 16-bit, mono PCM.</summary>
    internal interface ISpeechEngine : IDisposable
    {
        IList<string> Voices();
        byte[] Synthesize(string text, string voiceName, int rate, int volume);
        void RefreshVoices();      // re-enumerate installed voices (catches installs that happened after game start)
    }

    internal sealed class TtsResult
    {
        public int Id;
        public float[] Samples;      // null when Error is set
        public string Error;
    }

    /// <summary>Converts whatever format the speech engine really produced into 24 kHz, 16-bit, mono PCM.</summary>
    internal static class SapiFormat
    {
        // SpeechAudioFormatType values for 16-bit audio: mono / stereo pairs by sample rate
        private static readonly int[] Rates = { 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000 };
        private const int FirstMono16 = 6;        // SAFT8kHz16BitMono; each step of +4 is the next rate, +1 is the stereo twin

        public static bool TryDescribe(int type, out int rate, out int channels)
        {
            rate = 0; channels = 0;
            int d = type - FirstMono16;
            if (d < 0 || d % 4 > 1) return false;
            int idx = d / 4;
            if (idx >= Rates.Length) return false;
            rate = Rates[idx];
            channels = d % 4 == 0 ? 1 : 2;
            return true;
        }

        public static byte[] ToMono24k(byte[] pcm, int type)
        {
            int rate, channels;
            if (!TryDescribe(type, out rate, out channels))
                throw new NotSupportedException("the speech engine used an audio format I can't read (type " + type + ")");

            int frames = pcm.Length / (2 * channels);
            var mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                {
                    int o = (i * channels + c) * 2;
                    sum += (short)(pcm[o] | (pcm[o + 1] << 8)) / 32768f;
                }
                mono[i] = sum / channels;
            }

            float[] outSamples = rate == TtsPlayer.SampleRate ? mono : Resample(mono, rate, TtsPlayer.SampleRate);
            var bytes = new byte[outSamples.Length * 2];
            for (int i = 0; i < outSamples.Length; i++)
            {
                float v = Math.Max(-1f, Math.Min(1f, outSamples[i]));
                short s = (short)Math.Round(v * 32767f);
                bytes[2 * i] = (byte)(s & 0xFF);
                bytes[2 * i + 1] = (byte)((s >> 8) & 0xFF);
            }
            return bytes;
        }

        // straight-line interpolation: plenty for speech
        public static float[] Resample(float[] src, int fromRate, int toRate)
        {
            if (src.Length == 0 || fromRate == toRate) return src;
            int n = (int)((long)src.Length * toRate / fromRate);
            var dst = new float[n];
            double step = (double)fromRate / toRate;
            for (int i = 0; i < n; i++)
            {
                double pos = i * step;
                int i0 = (int)pos;
                int i1 = Math.Min(i0 + 1, src.Length - 1);
                float t = (float)(pos - i0);
                dst[i] = src[Math.Min(i0, src.Length - 1)] * (1f - t) + src[i1] * t;
            }
            return dst;
        }
    }

    /// <summary>
    /// Windows' built-in speech engine (SAPI), driven through COM. There are two independent bindings:
    /// an early-bound one (the SAPI interfaces are compiled in here, so every call goes straight to a
    /// DISPID and never looks a member name up) and the old late-bound one (dynamic name lookups — that is
    /// where "Unknown name (0x80020006)" came from). Every operation runs on the binding that last worked
    /// and, if it throws, retries on the other. Windows only. COM objects must live on one single-threaded-
    /// apartment thread: TtsService creates and uses this object only from its own worker thread.
    /// </summary>
    internal sealed class SapiEngine : ISpeechEngine
    {
        private readonly ISpeechEngine[] engines;
        private int active;          // index of the binding that last worked

        public SapiEngine()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                throw new PlatformNotSupportedException("text-to-speech needs Windows (it uses Windows' built-in speech)");

            // Both bindings are created on this thread (TtsService's STA worker) and stay there for life.
            var list = new List<ISpeechEngine>();
            try { list.Add(new SapiEngineEarly()); }
            catch (Exception e) { DLog("early-bound SAPI binding unavailable: " + Brief(e)); }
            try { list.Add(new SapiEngineLate()); }
            catch (Exception e) { DLog("late-bound SAPI binding unavailable: " + Brief(e)); }
            if (list.Count == 0)
                throw new InvalidOperationException("Windows' speech engine (SAPI) wasn't found on this computer");

            engines = list.ToArray();
            DLog(engines.Length + " SAPI binding(s) ready");
        }

        public IList<string> Voices() => Run(e => e.Voices());

        public byte[] Synthesize(string text, string voiceName, int rate, int volume)
            => Run(e => e.Synthesize(text, voiceName, rate, volume));

        public void RefreshVoices() => Run<object>(e => { e.RefreshVoices(); return null; });

        public void Dispose()
        {
            foreach (var e in engines) { try { e.Dispose(); } catch { } }
        }

        private T Run<T>(Func<ISpeechEngine, T> op)
        {
            Exception first = null;
            for (int k = 0; k < engines.Length; k++)
            {
                int i = engines.Length == 1 ? 0 : (active + k) % engines.Length;
                try
                {
                    active = i;
                    return op(engines[i]);
                }
                catch (Exception e)
                {
                    if (first == null) first = e;
                    if (engines.Length > 1) DLog("SAPI binding " + i + " failed (" + Brief(e) + "); retrying on the other");
                }
            }
            throw first;
        }

        /// <summary>SAPI's GetData can come back as a byte[], as a string (a BSTR of packed bytes), or as a generic array.</summary>
        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        internal static byte[] ToBytes(object data)
        {
            if (data is byte[] bytes) return bytes;
            if (data is string s)
            {
                bytes = new byte[s.Length];
                for (int i = 0; i < s.Length; i++) bytes[i] = (byte)s[i];    // each char carries one byte of audio in its low byte
                return bytes;
            }
            if (data is System.Array arr)
            {
                var list = new List<byte>(arr.Length);
                foreach (object o in arr) list.Add(Convert.ToByte(o));
                return list.ToArray();
            }
            throw new InvalidOperationException("the speech engine returned audio in a shape I can't read");
        }

        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        internal static string Brief(Exception e)
        {
            string m = e.GetBaseException().Message ?? e.GetType().Name;
            return m.Length > 120 ? m.Substring(0, 119) + "\u2026" : m;
        }

        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        internal static void DLog(string s)
        {
            try { if (Settings.DebugLog.Value) Plugin.Instance.Log.LogInfo("[TextChat] TTS: " + s); } catch { }
        }
    }

    /// <summary>SAPI through early-bound COM interfaces: every call is made by DISPID, never by member name.</summary>
    internal sealed class SapiEngineEarly : ISpeechEngine
    {
        private const int SaftType24kHz16BitMono = 26;      // SpeechAudioFormatType.SAFT24kHz16BitMono
        private const int SvsfIsNotXml = 16;                // speak the text as plain text: no &lt;silence&gt; / &lt;bookmark&gt; tricks

        private static readonly System.Guid ClsidSpVoice = new System.Guid("96749377-3391-11D2-9EE3-00C04F797396");
        private static readonly System.Guid ClsidSpMemoryStream = new System.Guid("5FB7EF7D-DFF4-468A-B6B7-2FCBD188F994");
        private static readonly System.Guid ClsidSpAudioFormat = new System.Guid("9EF96870-E160-4792-820D-48CF0649E4EC");

        private readonly ISpVoice voice;
        private readonly ISpAudioFormat format;
        private ISpToken[] tokens = new ISpToken[0];
        private string[] names = new string[0];
        private string[] ids = new string[0];

        public SapiEngineEarly()
        {
            // Fully qualified on purpose: the game's Assembly-CSharp.dll defines its own
            // top-level Activator (global namespace), which C# name resolution prefers over
            // using System; — an unqualified Activator.CreateInstance would not compile.
            voice = (ISpVoice)System.Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidSpVoice));
            format = (ISpAudioFormat)System.Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidSpAudioFormat));
            format.Type = SaftType24kHz16BitMono;
            RefreshVoices();
        }

        public IList<string> Voices() => names;

        // The installed-voice set can change while the game is running (a voice gets installed or
        // removed), and some voices are only visible to certain apps, so the list is re-read on demand.
        public void RefreshVoices()
        {
            ISpTokens all = voice.GetVoices();
            int count = all.Count;
            var toks = new ISpToken[count];
            var nm = new string[count];
            var id = new string[count];
            for (int i = 0; i < count; i++)
            {
                ISpToken t = all.Item(i);
                toks[i] = t;
                nm[i] = t.GetDescription();
                id[i] = t.Id;
            }
            tokens = toks; names = nm; ids = id;
        }

        public byte[] Synthesize(string text, string voiceName, int rate, int volume)
        {
            if (!string.IsNullOrEmpty(voiceName))
            {
                // Match the voice by its description (what the user sees) or by its token id (what
                // some voice installers report), so a name from either source selects the same voice.
                int idx = -1;
                for (int i = 0; i < names.Length; i++)
                {
                    if (string.Equals(names[i], voiceName, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                    if (string.Equals(ids[i], voiceName, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                }
                if (idx >= 0) voice.Voice = tokens[idx];
            }

            voice.Rate = Math.Max(-10, Math.Min(10, rate));
            voice.Volume = Math.Max(0, Math.Min(100, volume));

            // a fresh in-memory stream for every sentence, so nothing from the last one is left in it
            ISpMemoryStream stream = (ISpMemoryStream)System.Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidSpMemoryStream));
            try
            {
                ISpBaseStream baseStream = stream;     // the voice's stream property is the base stream, like the IDL says
                baseStream.Format = format;
                voice.AudioOutputStream = baseStream;
                voice.Speak(text, SvsfIsNotXml);        // synchronous: returns once everything is in the stream

                byte[] bytes = SapiEngine.ToBytes(stream.GetData());
                if (bytes.Length == 0) return bytes;      // no sound: the caller turns this into a friendly error

                // what format did the engine REALLY write? convert it to 24 kHz mono if it isn't that already
                int type = SaftType24kHz16BitMono;
                try { type = baseStream.Format.Type; } catch { }
                return type == SaftType24kHz16BitMono ? bytes : SapiFormat.ToMono24k(bytes, type);
            }
            finally
            {
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(stream); } catch { }
            }
        }

        public void Dispose()
        {
            try { System.Runtime.InteropServices.Marshal.ReleaseComObject(voice); } catch { }
            try { System.Runtime.InteropServices.Marshal.ReleaseComObject(format); } catch { }
        }
    }

    /// <summary>SAPI through COM by name (dynamic InvokeMember) — the old binding, kept as the fallback.</summary>
    internal sealed class SapiEngineLate : ISpeechEngine
    {
        private const int SaftType24kHz16BitMono = 26;      // SpeechAudioFormatType.SAFT24kHz16BitMono
        private const int SvsfIsNotXml = 16;                // speak the text as plain text: no &lt;silence&gt; / &lt;bookmark&gt; tricks

        private readonly object voice;
        private readonly object format;
        private List<object> tokens = new List<object>();
        private List<string> names = new List<string>();
        private List<string> ids = new List<string>();

        public SapiEngineLate()
        {
            Type voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
            Type formatType = Type.GetTypeFromProgID("SAPI.SpAudioFormat");
            if (voiceType == null || formatType == null)
                throw new InvalidOperationException("Windows' speech engine (SAPI) wasn't found on this computer");

            voice = System.Activator.CreateInstance(voiceType);
            format = System.Activator.CreateInstance(formatType);
            Put(format, "Type", SaftType24kHz16BitMono);

            RefreshVoices();
        }

        public IList<string> Voices() => names;

        public void RefreshVoices()
        {
            var newTokens = new List<object>();
            var newNames = new List<string>();
            var newIds = new List<string>();
            object all = Call(voice, "GetVoices");
            int count = Convert.ToInt32(Get(all, "Count"));
            for (int i = 0; i < count; i++)
            {
                object token = ItemByIndex(all, i);
                newTokens.Add(token);
                newNames.Add(Convert.ToString(Call(token, "GetDescription")));
                newIds.Add(Convert.ToString(Get(token, "Id")));   // Id is a property; GetId does not exist (that was the Unknown-name bug)
            }
            tokens = newTokens;
            names = newNames;
            ids = newIds;
        }

        public byte[] Synthesize(string text, string voiceName, int rate, int volume)
        {
            if (!string.IsNullOrEmpty(voiceName))
            {
                int idx = -1;
                for (int i = 0; i < names.Count; i++)
                {
                    if (string.Equals(names[i], voiceName, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                    if (string.Equals(ids[i], voiceName, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                }
                if (idx >= 0) PutObject(voice, "Voice", tokens[idx]);
            }

            Put(voice, "Rate", Math.Max(-10, Math.Min(10, rate)));
            Put(voice, "Volume", Math.Max(0, Math.Min(100, volume)));

            // a fresh in-memory stream for every sentence, so nothing from the last one is left in it
            Type streamType = Type.GetTypeFromProgID("SAPI.SpMemoryStream");
            object stream = System.Activator.CreateInstance(streamType);
            try
            {
                PutObject(stream, "Format", format);
                PutObject(voice, "AudioOutputStream", stream);
                Call(voice, "Speak", text, SvsfIsNotXml);     // synchronous: returns once everything is in the stream

                byte[] bytes = SapiEngine.ToBytes(Call(stream, "GetData"));
                if (bytes.Length == 0) return bytes;            // no sound: the caller turns this into a friendly error

                // what format did the engine REALLY write? convert it to 24 kHz mono if it isn't that already
                int type = SaftType24kHz16BitMono;
                try { type = Convert.ToInt32(Get(Get(stream, "Format"), "Type")); } catch { }
                return type == SaftType24kHz16BitMono ? bytes : SapiFormat.ToMono24k(bytes, type);
            }
            finally
            {
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(stream); } catch { }
            }
        }

        public void Dispose()
        {
            try { System.Runtime.InteropServices.Marshal.ReleaseComObject(voice); } catch { }
            try { System.Runtime.InteropServices.Marshal.ReleaseComObject(format); } catch { }
        }

        // ---- late-bound COM helpers (no compile-time reference to any COM library) ----

        private static object Call(object o, string name, params object[] args)
        {
            try { return o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args); }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        // ISpObjectTokens.Item is a parameterized default property, not a plain method: on this Mono
        // runtime InvokeMethod on it can fail. Try the method form first, then the property form
        // with the index as the argument.
        private static object ItemByIndex(object o, int index)
        {
            object[] args = { index };
            try
            {
                return o.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, o, args);
            }
            catch (TargetInvocationException) { }   // COM error is on the inner exception; try the property form
            catch (Exception) { }                   // Mono: a parameterized default property is not callable as a method at all
            try
            {
                return o.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, o, args);
            }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        private static object Get(object o, string name)
        {
            try { return o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null); }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        private static void Put(object o, string name, object value)
        {
            try { o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value }); }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        // properties that take another COM object (put-by-reference): try that form first, then the plain one
        private static void PutObject(object o, string name, object value)
        {
            try { o.GetType().InvokeMember(name, BindingFlags.PutRefDispProperty, null, o, new[] { value }); return; }
            catch (Exception) { }
            Put(o, name, value);
        }
    }

    // ---- early-bound SAPI interfaces; GUIDs and DISPIDs verified against the SAPI type library (sapiaut.idl) ----

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("C74A3ADC-B727-4500-A84A-B526721C8B8C"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIDispatch)]
    internal interface ISpToken
    {
        [System.Runtime.InteropServices.DispId(1)]
        string Id { get; }

        // Zero parameters on purpose: the IDL's Locale argument has a default value, so a 0-arg call is
        // exactly what the late-bound path did in-game (and what VBScript does).
        [System.Runtime.InteropServices.DispId(4)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.BStr)]
        string GetDescription();
    }

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("9285B776-2E7B-4BC0-B53E-580EB6FA967F"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIDispatch)]
    internal interface ISpTokens
    {
        [System.Runtime.InteropServices.DispId(1)]
        int Count { get; }

        // Item is a plain method at DISPID_VALUE (-1) in the SAPI IDL — not a parameterized property.
        [System.Runtime.InteropServices.DispId(-1)]
        ISpToken Item(int index);
    }

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("E6E9C590-3E18-40E3-8299-061F98BDE7C7"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIDispatch)]
    internal interface ISpAudioFormat
    {
        [System.Runtime.InteropServices.DispId(1)]
        int Type { get; set; }
    }

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("6450336F-7D49-4CED-8097-49D6DEE37294"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIDispatch)]
    internal interface ISpBaseStream
    {
        [System.Runtime.InteropServices.DispId(1)]
        ISpAudioFormat Format { get; set; }
    }

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("EEB14B68-808B-4ABE-A5EA-B51DA7588008"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIDispatch)]
    internal interface ISpMemoryStream : ISpBaseStream
    {
        [System.Runtime.InteropServices.DispId(100)]
        void SetData(object data);

        [System.Runtime.InteropServices.DispId(101)]
        object GetData();
    }

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("269316D8-57BD-11D2-9EEE-00C04F797396"),
     System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIDispatch)]
    internal interface ISpVoice
    {
        [System.Runtime.InteropServices.DispId(2)]
        ISpToken Voice { get; set; }

        [System.Runtime.InteropServices.DispId(4)]
        ISpBaseStream AudioOutputStream { get; set; }

        [System.Runtime.InteropServices.DispId(5)]
        int Rate { get; set; }

        [System.Runtime.InteropServices.DispId(6)]
        int Volume { get; set; }

        // Zero parameters on purpose: the IDL's RequiredAttributes/OptionalAttributes both have default
        // values, and the 0-arg form is what the late-bound path called successfully in-game.
        [System.Runtime.InteropServices.DispId(17)]
        ISpTokens GetVoices();

        [System.Runtime.InteropServices.DispId(12)]
        int Speak([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.BStr)] string text, int flags);
    }

    /// <summary>
    /// Runs the speech engine on its own background thread and hands finished audio back on a queue, so the game
    /// never waits for speech to be generated.
    /// </summary>
    internal sealed class TtsService : IDisposable
    {
        public const int MaxSeconds = 20;

        public static TtsService Default = new TtsService(() => new SapiEngine());

        private sealed class Job
        {
            public int Id;
            public string Text, Voice;
            public int Rate, Volume, Generation;
            public bool Refresh;               // a voice-list refresh request, not a speech job
            public ManualResetEventSlim Done;  // set when the refresh has been processed
            public int reported;               // 1 once a result (or the watchdog's error) has been handed in for this job
            public int counted;                // 1 once its outstanding slot has been freed (worker finally or watchdog, whoever first)
        }

        private readonly Func<ISpeechEngine> factory;
        private readonly BlockingCollection<Job> jobs = new BlockingCollection<Job>();
        // Hard backstop on the pending queue (checked in Request). The caller already refuses once
        // TtsBusyCap speech is in flight, but that check rides on the best-effort `outstanding` counter;
        // this guarantees the queue can't grow without bound if that counter ever diverges.
        private const int MaxPendingJobs = 8;
        private readonly ConcurrentQueue<TtsResult> results = new ConcurrentQueue<TtsResult>();
        private readonly object startLock = new object();
        private readonly object cancelLock = new object();   // makes (generation re-check + report) atomic against CancelAll
        private Thread worker;
        private int nextId;
        private int generation;
        private int outstanding;
        private volatile string problem;
        private volatile bool ready;
        private volatile IReadOnlyList<string> voices = new List<string>();

        // hang recovery: the worker is inside a COM Synthesize call (volatile flags are its whole visible state)
        private volatile bool synthRunning;      // the worker is inside engine.Synthesize right now
        private volatile int synthSinceMs;       // Environment.TickCount when that call started
        private volatile Job synthJob;           // the job the worker is synthesizing
        private int respawns;                    // how often the worker was replaced after a hang
        private int lastRespawnMs;               // Environment.TickCount of the last respawn (rate limit)
        private volatile int workerSeq;          // current worker generation; a stale worker exits when it sees a newer one
        private Thread watchdog;
        private volatile bool stopped;   // set by Stop() on unload: no new threads, the watchdog loop exits
        private const int SynthTimeoutMs = MaxSeconds * 1000 + 5000;   // a Synthesize call taking longer than this is treated as hung (must cover a MaxSeconds-long utterance + slack)

        public TtsService(Func<ISpeechEngine> factory) { this.factory = factory; }

        /// <summary>null when speech works (or hasn't been tried yet); otherwise why it can't.</summary>
        public string Problem => problem;
        public bool Ready => ready;
        public IReadOnlyList<string> VoiceNames => voices;
        public int Outstanding => Volatile.Read(ref outstanding);

        /// <summary>Starts the engine in the background (safe to call as often as you like).</summary>
        public void Start()
        {
            lock (startLock)
            {
                if (stopped) return;
                if (worker != null && worker.IsAlive) return;   // a worker that died unobserved is replaced, not treated as alive
                workerSeq = 1;
                worker = new Thread(() => Work(1)) { IsBackground = true, Name = "TextChat-TTS" };
                if (OperatingSystem.IsWindows()) worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                if (watchdog == null)
                {
                    watchdog = new Thread(Watchdog) { IsBackground = true, Name = "TextChat-TTS-Watchdog" };
                    watchdog.Start();
                }
            }
        }

        /// <summary>Queues a sentence. Returns its id, or -1 if speech isn't available.</summary>
        public int Request(string text, string voice, int rate, int volume)
        {
            if (stopped) return -1;
            Start();
            if (problem != null) return -1;
            if (jobs.Count >= MaxPendingJobs) return -1;   // queue backstop - caller treats it as "unavailable"
            int id = Interlocked.Increment(ref nextId);
            Interlocked.Increment(ref outstanding);
            try
            {
                jobs.Add(new Job { Id = id, Text = text, Voice = voice, Rate = rate, Volume = volume, Generation = Volatile.Read(ref generation) });
            }
            catch
            {
                Interlocked.Decrement(ref outstanding);   // Add threw (service shutting down) — don't leak the slot
                return -1;
            }
            return id;
        }

        public bool TryTake(out TtsResult r) => results.TryDequeue(out r);

        /// <summary>
        /// Re-enumerates the installed voices on the worker thread (the speech engine's COM objects
        /// must stay on that thread) and returns the fresh list. Returns the previous list if the
        /// refresh does not finish in time.
        /// </summary>
        public IReadOnlyList<string> RefreshVoices(int timeoutMs)
        {
            Start();
            var done = new ManualResetEventSlim(false);
            try { jobs.Add(new Job { Refresh = true, Done = done }); }
            catch { return VoiceNames; }        // service already shut down
            if (!done.Wait(timeoutMs)) return VoiceNames;
            return VoiceNames;
        }

        /// <summary>Forget everything that is still waiting to be generated.</summary>
        public void CancelAll()
        {
            lock (cancelLock)
            {
                Interlocked.Increment(ref generation);
                TtsResult ignored;
                while (results.TryDequeue(out ignored)) { }
            }
        }

        public void Dispose()
        {
            try { jobs.CompleteAdding(); } catch { }
        }

        /// <summary>
        /// Unload (mod menu): cancel the pending speech, end the worker's job queue (the worker thread then
        /// finishes and exits on its own) and stop the watchdog loop. After this the service is dead —
        /// <see cref="StopAndReplace"/> gives the next load a fresh one.
        /// </summary>
        public void Stop()
        {
            stopped = true;
            synthRunning = false;
            synthJob = null;
            try { CancelAll(); } catch { }
            Job leftover;
            while (jobs.TryTake(out leftover)) { }   // a worker respawned after a hang exits immediately instead of speaking the rest
            try { jobs.CompleteAdding(); } catch { }
        }

        /// <summary>
        /// Unload (mod menu): stop the running service (its worker + watchdog threads — a live thread executing
        /// our assembly pins it across the unload) and hand out a fresh one, so the next Load() starts clean.
        /// </summary>
        public static void StopAndReplace()
        {
            TtsService old = Default;
            if (old != null)
            {
                try { old.Stop(); } catch { }
            }
            Default = new TtsService(() => new SapiEngine());
        }

        // ------------------------------------------------------------------

        private void Work(int seq)
        {
            ISpeechEngine engine = null;
            try
            {
                engine = factory();
                voices = engine.Voices().ToList();
                DLog("speech engine started: " + voices.Count + " installed voice(s)");
                ready = true;
            }
            catch (Exception e)
            {
                problem = e.GetType().Name + ": " + Brief(e);
                ready = false;
            }

            foreach (var job in jobs.GetConsumingEnumerable())
            {
                if (job.Refresh)
                {
                    try
                    {
                        if (engine != null)
                        {
                            engine.RefreshVoices();
                            voices = engine.Voices().ToList();
                            DLog("re-enumerated installed voices: " + voices.Count + " voice(s)");
                        }
                    }
                    catch { /* keep the list we already had */ }
                    if (job.Done != null) job.Done.Set();
                    continue;
                }

                try
                {
                    if (job.Generation != Volatile.Read(ref generation)) continue;   // cancelled while waiting

                    if (engine == null) { Report(job, new TtsResult { Id = job.Id, Error = "text-to-speech isn't available: " + problem }); continue; }

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    synthJob = job;
                    synthSinceMs = Environment.TickCount;
                    synthRunning = true;
                    byte[] pcm;
                    try { pcm = engine.Synthesize(job.Text, job.Voice, job.Rate, job.Volume); }
                    finally { synthRunning = false; }
                    sw.Stop();
                    if (Volatile.Read(ref job.reported) != 0) continue;   // the hang watchdog already reported an error for this
                    DLog("synthesized id=" + job.Id + " in " + sw.Elapsed.TotalMilliseconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "ms -> " + pcm.Length + " bytes of pcm");
                    int maxSamples = MaxSeconds * TtsPlayer.SampleRate;
                    if (pcm.Length / 2 > maxSamples) DLog("utterance id=" + job.Id + " was longer than " + MaxSeconds + "s, so the end was cut off");
                    float[] samples = Pcm16ToFloat(pcm, maxSamples);
                    // re-check the generation under the cancel lock so a concurrent CancelAll can't drain the
                    // results queue after our check but before our enqueue (that result would leak into the next session)
                    bool cancelled;
                    lock (cancelLock)
                    {
                        cancelled = job.Generation != Volatile.Read(ref generation);
                        if (!cancelled)
                            Report(job, samples.Length == 0
                                ? new TtsResult { Id = job.Id, Error = "the speech engine produced no sound for that text" }
                                : new TtsResult { Id = job.Id, Samples = samples });
                    }
                }
                catch (Exception e)
                {
                    Report(job, new TtsResult { Id = job.Id, Error = "speech failed: " + Brief(e) });
                }
                finally
                {
                    // exactly once, even if the watchdog already freed the slot for a hang that later un-hung
                    if (Interlocked.CompareExchange(ref job.counted, 1, 0) == 0) Interlocked.Decrement(ref outstanding);
                }
                if (seq != workerSeq) return;   // replaced after a hang — exit before consuming any more jobs
            }

            try { if (engine != null) engine.Dispose(); } catch { }
        }

        /// <summary>Hands in a result for this job, but only if nothing else (e.g. the hang watchdog) has reported for it yet.</summary>
        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        private bool Report(Job job, TtsResult r)
        {
            if (Interlocked.CompareExchange(ref job.reported, 1, 0) != 0) return false;
            try { results.Enqueue(r); } catch { }   // the service was shut down - drop the result rather than kill the caller
            return true;
        }

        /// <summary>
        /// Background watchdog: a COM Synthesize call that takes too long is treated as hung. The worker thread
        /// can't be unwound (the COM call can't be cancelled), so report an error for that job and replace the
        /// worker with a fresh thread and a fresh engine. The abandoned thread is a background thread that dies
        /// with the process; if it ever unhangs it just becomes a second (harmless) consumer of the job queue.
        /// </summary>
        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        private void Watchdog()
        {
            bool errLogged = false;
            while (!stopped)
            {
                try
                {
                    Thread.Sleep(1000);
                    Job hung = synthJob;
                    if (hung == null || !synthRunning) continue;
                    if (Environment.TickCount - synthSinceMs < SynthTimeoutMs) continue;

                    if (!Report(hung, new TtsResult { Id = hung.Id, Error = "the speech engine hung on that sentence, so it was restarted; try /tts again" })) continue;   // it finished after all
                    if (Interlocked.CompareExchange(ref hung.counted, 1, 0) == 0) Interlocked.Decrement(ref outstanding);   // its finally will never run
                    DLog("speech engine hung for over " + (SynthTimeoutMs / 1000) + "s on id=" + hung.Id + " - replacing the worker with a fresh engine");
                    RespawnWorker();
                }
                catch (Exception e)
                {
                    if (!errLogged) { DLog("watchdog error (will keep running): " + Brief(e)); errLogged = true; }
                }
            }
        }

        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        private void RespawnWorker()
        {
            if (stopped) return;
            // rate limit: a persistently broken engine must not churn a fresh thread + COM engine more than
            // once a minute. Only the watchdog calls this, so a sleep here is safe.
            int waitMs = 30000 - (Environment.TickCount - lastRespawnMs);
            if (waitMs > 0) Thread.Sleep(waitMs);
            if (stopped) return;   // Stop() landed during the rate-limit sleep — don't spawn a worker for the next load
            lastRespawnMs = Environment.TickCount;
            int seq = Interlocked.Increment(ref workerSeq);
            Thread t = new Thread(() => Work(seq)) { IsBackground = true, Name = "TextChat-TTS-" + Interlocked.Increment(ref respawns) };
            if (OperatingSystem.IsWindows()) t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        /// <summary>16-bit little-endian PCM -> floats in [-1, 1], capped at maxSamples.</summary>
        public static float[] Pcm16ToFloat(byte[] pcm, int maxSamples)
        {
            if (pcm == null || pcm.Length < 2) return new float[0];
            int n = Math.Min(pcm.Length / 2, maxSamples);
            var f = new float[n];
            for (int i = 0; i < n; i++)
                f[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)) / 32768f;
            return f;
        }

        private static string Brief(Exception e)
        {
            string m = e.GetBaseException().Message ?? e.GetType().Name;
            return m.Length > 120 ? m.Substring(0, 119) + "\u2026" : m;
        }

        [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
        private static void DLog(string s)
        {
            try { if (Settings.DebugLog.Value) Plugin.Instance.Log.LogInfo("[TextChat] TTS: " + s); } catch { }
        }
    }
}
