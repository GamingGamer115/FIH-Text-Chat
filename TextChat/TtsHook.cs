using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace TextChat
{
    /// <summary>
    /// Puts text-to-speech into the game's own voice chat (the MetaVc package), so everybody who can hear you hears it,
    /// with or without this mod.
    ///
    /// Every voice-chat frame of the microphone is handed to the encoder through VcAudioInput.SendAndFilterFrame.
    /// While there is speech to send, the sample array that call receives is filled with the speech, so the game's
    /// own filters and encoder carry it. If the game's own path never delivers real samples (a null heartbeat), a
    /// fallback starts supplying frames through the same call. Nothing else about voice chat changes.
    ///
    ///  - If you are muted (or the mute state can't be read) the speech is dropped: you stay muted.
    ///  - While speech is playing the "speaking" indicator is not switched on for you (best effort, see Install).
    ///  - Everything is found by NAME at runtime, so there is no reference to the game's voice assembly. If the game
    ///    changes and a name isn't found, the patch is skipped and the command says text-to-speech isn't available.
    /// </summary>
    internal static class TtsHook
    {
        public static readonly TtsPlayer Player = new TtsPlayer();

        public static bool Installed;            // the SendFrame patch is in (diagnostics only)
        public static bool InstalledInput;       // the SendAndFilterFrame patch is in (C', the real injection point)
        public static bool SpeakingHooked;       // MetaVc.SetIsSpeaking patch is in
        public static bool LocalUiHooked;        // PlayerVoice.OnIsSpeakingChanged patch is in
        public static bool TickHooked;           // PlayerVoice.TickUpdate patch is in (proactive input capture)

        // diagnostics (/ttsconfig status)
        // Written on the game's voice thread, read on main: all writes go through Interlocked, decision reads through Volatile.Read
        public static long FramesSeen, FramesReplaced, SpeakingBlocked, LocalUiBlocked;
        public static long MutedPushes;       // frames delivered while muted / mute state unreadable (bypass active - these used to be drops)
        public static volatile bool MuteStateUnknown; // the last drop was the "unreadable" kind, not a confirmed mute
        public static string LastProblem;

        // voice-chat facts read from the game by name (0 / false when not yet read)
        public static volatile int GameSampleRate;     // VcConfig.SamplesPerSecond, 0 = not read yet
        public static volatile bool LocalEcho;         // MetaVc.ShouldLocalEcho: the game echoes YOUR voice back to you
        public static volatile bool LocalEchoKnown;    // have we read ShouldLocalEcho yet?

        private static float[] scratch;
        private static PropertyInfo cannotSpeak, mutedRp, rpValue, isLocal;
        private static PropertyInfo gameRate, localEcho;
        private static PropertyInfo configProp, samplesPerFrameProp;
        private static bool searchedLocal;
        private static volatile bool searchedRate, searchedEcho;   // read from both the voice thread and the main thread
        private static bool badSamplesLogged;      // log the unusable-samples case at most once
        private static bool firstReplaceLogged;    // log the first successful replacement at most once
        private static bool muteNullLogged;        // log the "no MetaVc for the mute check" case at most once
        private static bool muteStrategyLogged;    // log which mute-read strategy worked, at most once
        private static bool bypassLogged;          // log the mute-bypass (speaking while muted) at most once
        private static bool muteFailLogged;        // log the "no strategy could read the mute state" case, at most once
        private static bool metaFailLogged;        // log the "metaVc property not found" case, at most once

        // --- C' input hook (the real injection point) + B' fallback state ---
        public static long InputSeen;       // the game's own SendAndFilterFrame fired (its mic path)
        public static long InputNull;       // ... and the samples array was NULL or unusable (a heartbeat, not mic data)
        public static long InputNonNull;    // ... and the samples array was real (C' filled it with speech)
        public static bool PushArmed;       // B' fallback is currently supplying frames to the game
        public static long PushFrames;      // frames B' has supplied

        private static object audioInput;                 // VcAudioInput instance, captured from the C' prefix
        private static MethodInfo sendAndFilter;          // VcAudioInput.SendAndFilterFrame (saved in Install)
        private static Il2CppStructArray<float> pushArr;  // B''s carrier array, allocated once (the only unverified allocation here)
        private static int pushIdx;
        private static int pushNextMs = -1;               // Environment.TickCount when the next B' push is due
        private static int pushPeriodMs = 40;             // the game's frame period in ms, derived from the frame length at arm (960 @ 24 kHz = 40 ms)
        private static long realMicAtArm;                 // InputNonNull at the moment B' was armed (disarm if it grows)
        private static long baseInputNull;                // InputNull when the current speech session started (arm-test baseline)
        private static long baseInputNonNull;             // InputNonNull when the current speech session started
        private static bool sessionBaselined;
        private static bool pushTriedThisSession;         // tried to arm once in this active session (no per-frame retry)
        private static bool pushProven;                   // B' already proved it's the right path this run (pushed >=1 frame): re-arm instantly, skip the 0.75 s mic-wait - kills the dead air between /tts parts
        private static volatile bool pushInProgress;      // mutual exclusion for the shared scratch buffer: B' holds it for the WHOLE fill+invoke (set/cleared in DoPush), the C' prefix must not touch scratch while it is set - it checks it at its top AND right before use
        private static bool sendNullLogged, sendNonNullLogged;  // demoted SendFrame diagnostics (once each)
        private static object metaVcCap;                  // MetaVc instance, captured from the SendFrame prefix or PlayerVoice
        private static Type aiType;                       // VcAudioInput (saved in Install): base for the metaVc lookup - never instance.GetType() (the UnityEngine.Object base here)
        private static PropertyInfo audioMeta;            // VcAudioInput.metaVc

        // Proactive resolution (the mic pipeline may be fully idle, so the hooks never capture the objects)
        private static int ensureNextMs;                  // Environment.TickCount when the next EnsureInput attempt is allowed
        private static bool ensureFailedLogged;           // log the resolution failure at most once
        private static bool pushLenFallbackLogged;        // log the frame-length fallback at most once
        private static int sessionStartMs;                // Environment.TickCount when the current session baselined

        // PlayerVoice-first resolution: the game's own per-player wrapper holds the local owner, its mic input
        // and the owning MetaVc directly, so the VcAudioInput.metaVc back-reference is never needed.
        private static Type pvType;                        // PlayerVoice (saved in Install when its icon hook lands)
        private static PropertyInfo pvIsLocal, pvAudioInput, pvMetaVc;
        private static bool tickCaptureFailedLogged;       // the PlayerVoice tick-capture prefix logged its failure at most once
        private static Type metaVcType;                    // MetaVc (saved in Install): the authoritative type for ALL MetaVc property lookups

        // ------------------------------------------------------------------
        //  Installing
        // ------------------------------------------------------------------

        public static string Install(Harmony harmony)
        {
            var parts = new List<string>();

            Type metaVc = FindType("MetaVoiceChat.MetaVc", "MetaVc");
            if (metaVc == null) return "text-to-speech: the game's voice chat code (MetaVc) wasn't found, so TTS is unavailable";
            metaVcType = metaVc;   // saved: property lookups must resolve against THIS type, never instance.GetType() (which yields the UnityEngine.Object base here)

            MethodInfo send = AccessTools.Method(metaVc, "SendFrame");
            if (send == null) return "text-to-speech: MetaVc.SendFrame wasn't found, so TTS is unavailable";

            try
            {
                harmony.Patch(send, prefix: new HarmonyMethod(typeof(TtsHook).GetMethod(nameof(SendFramePrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                Installed = true;
                parts.Add("voice hook");
            }
            catch (Exception e) { return "text-to-speech: could not hook voice chat (" + e.Message + ")"; }

            // C': the real injection point. Every microphone frame is handed to the encoder through
            // VcAudioInput.SendAndFilterFrame; we fill THAT array with speech so the game's own filters
            // and encoder carry it. (SendFrame, hooked above, is diagnostics-only now.)
            try
            {
                Type ai = FindType("MetaVoiceChat.Input.VcAudioInput", "VcAudioInput");
                if (ai != null)
                {
                    MethodInfo saf = AccessTools.Method(ai, "SendAndFilterFrame");
                    if (saf != null)
                    {
                        aiType = ai;                       // saving the type: the metaVc lookup resolves against it, not instance.GetType()
                        sendAndFilter = saf;
                        harmony.Patch(saf, prefix: new HarmonyMethod(typeof(TtsHook).GetMethod(nameof(SendAndFilterFramePrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                        InstalledInput = true;
                        parts.Add("input hook");
                    }
                }
            }
            catch (Exception e) { LastProblem = "input hook: " + e.Message; }

            // best effort: keep the speaking indicator off while speech plays
            try
            {
                MethodInfo spk = AccessTools.Method(metaVc, "SetIsSpeaking");
                if (spk != null)
                {
                    harmony.Patch(spk, prefix: new HarmonyMethod(typeof(TtsHook).GetMethod(nameof(SetIsSpeakingPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    SpeakingHooked = true;
                    parts.Add("speaking flag");
                }
            }
            catch (Exception e) { LastProblem = "speaking flag hook: " + e.Message; }

            try
            {
                Type pv = FindType("EHS.VoiceChat.PlayerVoice", "PlayerVoice");
                if (pv != null) pvType = pv;   // keep the type for the property cache: isLocalPlayer/audioInput/metaVc are the authoritative local-owner source for EnsureInput

                MethodInfo ui = pv != null ? AccessTools.Method(pv, "OnIsSpeakingChanged") : null;
                if (ui != null)
                {
                    harmony.Patch(ui, prefix: new HarmonyMethod(typeof(TtsHook).GetMethod(nameof(PlayerVoiceSpeakingPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    LocalUiHooked = true;
                    parts.Add("speaking icon");
                }

                // B' needs the input + MetaVc objects, but when the mic pipeline is fully idle the hooks above
                // never fire. Capture them proactively from the game's own per-frame PlayerVoice entry point
                // (TickUpdate: exactly one native caller = a manager driving it every frame). The prefix fast-exits
                // when already resolved and logs a failure at most once, so its per-frame cost is negligible.
                MethodInfo tick = pv != null ? AccessTools.Method(pv, "TickUpdate") : null;
                if (tick != null)
                {
                    harmony.Patch(tick, prefix: new HarmonyMethod(typeof(TtsHook).GetMethod(nameof(PlayerVoiceTickPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    TickHooked = true;
                    parts.Add("tick capture");
                }
            }
            catch (Exception e) { LastProblem = "speaking icon hook: " + e.Message; }

            if (InstalledInput)
                return "text-to-speech: installed (" + string.Join(", ", parts) + ")";
            return "text-to-speech: PARTIALLY installed (" + string.Join(", ", parts) + ") - the input hook is OFF, so there is no way to inject speech yet (the B' fallback needs it too); see /ttsconfig status";
        }

        public static string Describe()
        {
            ReadGameRate();
            ReadLocalEcho();
            string rate = GameSampleRate == 0
                        ? "voice rate unknown"
                        : GameSampleRate == TtsPlayer.SampleRate
                            ? "voice rate " + GameSampleRate + " Hz (matches speech)"
                            : "WARNING: voice rate " + GameSampleRate + " Hz but speech is synthesized at " + TtsPlayer.SampleRate + " Hz - speech may sound at the wrong speed/pitch";
            return "voice hook " + (Installed ? "on" : "OFF") + (InstalledInput ? ", input hook on" : ", input hook OFF") + ", speaking flag " + (SpeakingHooked ? "on" : "off") + ", speaking icon " + (LocalUiHooked ? "on" : "off") + ", tick capture " + (TickHooked ? "on" : "off") +
                    "; " + rate +
                    "; input " + (audioInput != null ? "resolved (" + TypeOf(audioInput) + ")" : "NOT resolved yet") + ", MetaVc " + (metaVcCap != null ? "resolved" : "NOT resolved") +
                    "; game input frames seen " + InputSeen + " (null " + InputNull + ", filled with speech " + InputNonNull + ")" +
                    (PushArmed ? " - B' fallback ARMED, supplied " + PushFrames : PushFrames > 0 ? " - B' supplied " + PushFrames + " earlier" : "") +
                    "; voice frames seen " + FramesSeen + ", replaced with speech " + FramesReplaced + ", delivered-while-muted (bypass) " + MutedPushes +
                    ", speaking flag blocked " + SpeakingBlocked + ", icon blocked " + LocalUiBlocked + (LastProblem != null ? "; last problem: " + LastProblem : "");
        }

        /// <summary>
        /// Unload (mod menu): drop all the per-generation state after the plugin has unpatched itself, so a
        /// reload behaves exactly like a fresh install. The PropertyInfo/Type caches stay — the game's types
        /// are still loaded in this process.
        /// </summary>
        public static void Reset()
        {
            try { Player.Cancel(); } catch { }

            Installed = false; InstalledInput = false; SpeakingHooked = false; LocalUiHooked = false; TickHooked = false;
            LastProblem = null;
            audioInput = null;
            metaVcCap = null;
            scratch = null;

            PushArmed = false;
            pushInProgress = false;
            pushIdx = 0;
            pushNextMs = -1;
            realMicAtArm = 0;
            baseInputNull = 0;
            baseInputNonNull = 0;
            sessionBaselined = false;
            pushTriedThisSession = false;
            pushProven = false;

            Interlocked.Exchange(ref FramesSeen, 0);
            Interlocked.Exchange(ref FramesReplaced, 0);
            Interlocked.Exchange(ref SpeakingBlocked, 0);
            Interlocked.Exchange(ref LocalUiBlocked, 0);
            Interlocked.Exchange(ref MutedPushes, 0);
            MuteStateUnknown = false;
            Interlocked.Exchange(ref InputSeen, 0);
            Interlocked.Exchange(ref InputNull, 0);
            Interlocked.Exchange(ref InputNonNull, 0);
            Interlocked.Exchange(ref PushFrames, 0);

            // Re-arm the once-only diagnostic flags so the next generation logs its first-time
            // findings again (a reload should read like a fresh install, for the log as well).
            badSamplesLogged = false;
            firstReplaceLogged = false;
            muteNullLogged = false;
            muteStrategyLogged = false;
            bypassLogged = false;
            muteFailLogged = false;
            metaFailLogged = false;
            sendNullLogged = false;
            sendNonNullLogged = false;
            ensureFailedLogged = false;
            pushLenFallbackLogged = false;
            tickCaptureFailedLogged = false;
        }

        // ------------------------------------------------------------------
        //  Patches (prefixes: they run before the game's own code)
        // ------------------------------------------------------------------

        // MetaVc.SendFrame(int index, Il2CppStructArray<float> samples) — diagnostics only.
        // The real injection now happens upstream, in SendAndFilterFramePrefix. We only record what shape the
        // samples argument arrives in here, so the log tells us whether real mic data is actually reaching the encoder.
        private static void SendFramePrefix(object __instance, object __0, object __1)
        {
            Interlocked.Increment(ref FramesSeen);
            if (metaVcCap == null && __instance != null) metaVcCap = __instance;   // keep the MetaVc (B' reads samplesPerFrame from it)

            if (!Player.Active) return;
            bool real = (__1 is Il2CppStructArray<float>) || (__1 is float[]);
            if (real)
            {
                if (!sendNonNullLogged) { sendNonNullLogged = true; TtsLog("SendFrame saw REAL samples while TTS active - speech is reaching the encoder"); }
            }
            else if (!sendNullLogged)
            {
                sendNullLogged = true;
                try { Plugin.Instance.Log.LogWarning("[TextChat] TTS: SendFrame got NULL samples while TTS active (a heartbeat, not mic data) - see /ttsconfig status"); } catch { }
                TtsLog("SendFrame got NULL samples while TTS active (heartbeat)");
            }
        }

        // C' — VcAudioInput.SendAndFilterFrame(int index, Il2CppStructArray<float> samples).
        // The microphone's frame is handed to the encoder through here. While there is speech to send we fill
        // the array the game passes us with that speech, then let the game's own filters and encoder run.
        // This is the single consumer of Player (B' only supplies a carrier, and its own calls are skipped below).
        private static void SendAndFilterFramePrefix(object __instance, object __0, object __1)
        {
            if (pushInProgress) return;   // B''s own call going through the patch - do not count it, do not consume Player twice
            Interlocked.Increment(ref InputSeen);
            if (audioInput == null) { try { audioInput = __instance; } catch { } }   // keep the input object for B'

            if (!Player.Active) return;

            Il2CppStructArray<float> sArr = __1 as Il2CppStructArray<float>;
            if (sArr == null)
            {
                Interlocked.Increment(ref InputNull);
                if (!badSamplesLogged)
                {
                    badSamplesLogged = true;
                    string what = __1 == null ? "a NULL samples array" : "an unusable samples array (" + TypeOf(__1) + ")";
                    try { Plugin.Instance.Log.LogWarning("[TextChat] TTS: SendAndFilterFrame got " + what + " while TTS active - the game's mic path isn't delivering data here; the B' fallback may take over"); } catch { }
                }
                return;   // nothing to fill in place; B' may supply its own carrier
            }
            Interlocked.Increment(ref InputNonNull);

            try
            {
                if (DropIfMuted(GetMetaVc(__instance))) return;   // mute state is read + counted (bypass: it never drops); the frame goes out regardless

                int n = sArr.Length;
                if (pushInProgress) return;   // re-check: B' may have started its push since the top-of-method check. The top check + this one sandwich the scratch read, so this side never reads scratch while B' holds the flag and is writing it
                if (scratch == null || scratch.Length != n) scratch = new float[n];
                if (!Player.NextFrame(scratch)) return;

                for (int i = 0; i < n; i++) sArr[i] = scratch[i];  // replaces the microphone for this frame (per-element only)
                Interlocked.Increment(ref FramesReplaced);
                if (!firstReplaceLogged)
                {
                    firstReplaceLogged = true;
                    int gr = ReadGameRate();
                    ReadLocalEcho();
                    TtsLog("first speech frame injected via input hook (samples " + n + ")" +
                           (gr != 0 && gr != TtsPlayer.SampleRate ? "; WARNING: game voice rate " + gr + " Hz != speech " + TtsPlayer.SampleRate + " Hz" : "") +
                           (LocalEchoKnown ? (LocalEcho ? "; local echo ON (game plays your voice back - local preview will be auto-skipped)" : "; local echo OFF") : ""));
                }
            }
            catch (Exception e) { LastProblem = "SendAndFilterFrame: " + e.Message; }
        }

        // MetaVc.SetIsSpeaking(bool value): returning false skips the original
        private static bool SetIsSpeakingPrefix(object __instance, bool __0)
        {
            if (__0 && Player.Active) { Interlocked.Increment(ref SpeakingBlocked); return false; }
            return true;
        }

        // PlayerVoice.OnIsSpeakingChanged(bool): only for YOUR OWN voice, never for other players
        private static bool PlayerVoiceSpeakingPrefix(object __instance, bool __0)
        {
            if (!__0 || !Player.Active) return true;
            try
            {
                if (!searchedLocal)
                {
                    searchedLocal = true;
                    // resolve on the type found in Install - instance.GetType() returns the UnityEngine.Object base here
                    Type t = pvType ?? FindType("EHS.VoiceChat.PlayerVoice", "PlayerVoice");
                    if (t != null)
                    {
                        const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                        isLocal = t.GetProperty("IsLocalPlayer", inst);
                        if (isLocal == null) isLocal = t.GetProperty("isLocalPlayer", inst);   // the runtime dump spells it lowercase
                    }
                }
                if (isLocal != null && (bool)isLocal.GetValue(__instance)) { Interlocked.Increment(ref LocalUiBlocked); return false; }
            }
            catch { }
            return true;
        }

        // ------------------------------------------------------------------
        //  B' fallback: supply frames through the same call, when the game's own path never delivers them
        // ------------------------------------------------------------------

        // Per frame, main thread. Arms when no real mic samples arrive within 0.75 s of the session starting,
        // whatever the pipeline's state (null heartbeats, or fully idle with the mic muted at the OS level);
        // the C' fill and the B' push never run at the same time (the prefix skips B''s own calls).
        [HideFromIl2Cpp]
        public static void TickPush()
        {
            if (!InstalledInput || sendAndFilter == null) return;

            if (!Player.Active)
            {
                if (PushArmed) { PushArmed = false; pushTriedThisSession = false; pushNextMs = -1; TtsLog("B' fallback disarmed (speech finished)"); }
                sessionBaselined = false;
                return;
            }

            if (!sessionBaselined)
            {
                sessionBaselined = true;
                baseInputNull = Volatile.Read(ref InputNull);
                baseInputNonNull = Volatile.Read(ref InputNonNull);
                sessionStartMs = Environment.TickCount;
            }

            if (PushArmed)
            {
                if (Volatile.Read(ref InputNonNull) > realMicAtArm)   // the game's own path started delivering real frames again
                {
                    PushArmed = false;
                    pushTriedThisSession = false;
                    pushProven = false;   // the real mic is back: a fresh B' arm must wait out the mic again
                    TtsLog("B' fallback disarmed: the game's own mic path is delivering real frames again");
                    return;
                }
                if (Environment.TickCount - pushNextMs < 0) return;   // diff form: a raw < breaks across the 24-day TickCount wrap
                pushNextMs = Environment.TickCount + pushPeriodMs;   // one frame per game frame period (pushPeriodMs, derived from the frame length)
                DoPush();
                return;
            }

            // Arm when no real mic frames have arrived ~0.75 s into the session. This covers a null-heartbeat
            // pipeline AND a fully idle one (mic muted at the OS level: the hooks never fire at all). The input
            // object is resolved proactively (EnsureInput) instead of waiting for a hook to hand it to us.
            if (!pushTriedThisSession
                && EnsureInput()
                && (pushProven || Environment.TickCount - sessionStartMs >= 750)   // proven this run: re-arm instantly (no dead air between /tts parts); first arm: still wait out the real mic
                && Volatile.Read(ref InputNonNull) <= baseInputNonNull)
            {
                pushTriedThisSession = true;
                if (EnsurePushArr())
                {
                    PushArmed = true;
                    realMicAtArm = Volatile.Read(ref InputNonNull);
                    pushNextMs = 0;
                    pushPeriodMs = Math.Max(1, pushArr.Length * 1000 / TtsPlayer.SampleRate);   // match the game's own frame cadence, or the speech plays at the wrong speed
                    if (pushProven) TtsLog("B' re-ARMED instantly (proven path, no 0.75 s wait): frames supplied directly (" + pushArr.Length + " per frame, every " + pushPeriodMs + " ms)");
                    else TtsLog("B' fallback ARMED: no real mic frames after 0.75 s, so frames are supplied directly (" + pushArr.Length + " per frame, every " + pushPeriodMs + " ms)");
                }
                else
                {
                    TtsLog("B' fallback could not start: " + (LastProblem ?? "unknown"));
                }
            }
        }

        // Proactively find the local player's VcAudioInput (and its owning MetaVc), so the B'
        // fallback works even when the hooks never fired (a fully idle mic pipeline can't hand the objects to us).
        // Main thread only. Throttled to one attempt per 500 ms; never throws. True when audioInput AND metaVcCap
        // are usable. Source: PlayerVoice (the game's own per-player wrapper: audioInput + metaVc + isLocalPlayer
        // in one place, the only route with a verified local owner - overrides whatever a hook captured).
        [HideFromIl2Cpp]
        public static bool EnsureInput()
        {
            if (audioInput != null && metaVcCap != null) return true;   // a missing MetaVc must be backfilled, not skipped
            int now = Environment.TickCount;
            if (now - ensureNextMs < 0) return false;   // diff form: a raw < breaks across the 24-day TickCount wrap
            ensureNextMs = now + 500;

            try
            {
                return TryResolveViaPlayerVoice();
            }
            catch (Exception e)
            {
                if (!ensureFailedLogged) { ensureFailedLogged = true; LastProblem = "input resolve: " + e.GetType().Name + ": " + e.Message; }
                return false;
            }
        }

        // The game's own per-player wrapper (EHS.VoiceChat.PlayerVoice) holds the local player's mic input and
        // MetaVc directly - no back-reference to chase. Exactly one instance in a lobby is local (Init(isLocal)).
        // Returns true when both audioInput and metaVcCap are set from it.
        [HideFromIl2Cpp]
        private static bool TryResolveViaPlayerVoice()
        {
            try
            {
                if (pvIsLocal == null && !CachePvProps())
                {
                    if (!ensureFailedLogged) { ensureFailedLogged = true; LastProblem = "input resolve (PlayerVoice): PlayerVoice properties not available (type missing, or isLocalPlayer not found)"; TtsLogAlways(LastProblem); }
                    return false;
                }

                var objs = UnityEngine.Object.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.From(pvType));
                if (objs == null || objs.Length == 0)
                {
                    if (!ensureFailedLogged) { ensureFailedLogged = true; LastProblem = "input resolve (PlayerVoice): no instance in the scene yet"; TtsLogAlways(LastProblem); }
                    return false;
                }

                int locals = 0;
                foreach (object pv in objs)
                {
                    if (pv == null) continue;
                    if (!(bool)pvIsLocal.GetValue(pv)) continue;   // pvIsLocal is non-null here (resolved above)
                    locals++;
                    object ai = pvAudioInput != null ? pvAudioInput.GetValue(pv) : null;
                    object mv = pvMetaVc != null ? pvMetaVc.GetValue(pv) : null;
                    if (ai == null || mv == null)
                    {
                        if (!ensureFailedLogged) { ensureFailedLogged = true; LastProblem = "input resolve (PlayerVoice): local instance found but audioInput=" + (ai == null ? "null" : "ok") + ", metaVc=" + (mv == null ? "null" : "ok") + " - not usable yet"; TtsLogAlways(LastProblem); }
                        continue;
                    }
                    audioInput = ai;      // authoritative: overrides any object a hook captured earlier
                    metaVcCap = mv;
                    ensureFailedLogged = false;
                    if (LastProblem != null && LastProblem.StartsWith("input resolve", StringComparison.Ordinal)) LastProblem = null;
                    TtsLogAlways("input resolved proactively (PlayerVoice): " + TypeOf(ai) + " (MetaVc " + TypeOf(mv) + ")");
                    return true;
                }

                if (!ensureFailedLogged)
                {
                    ensureFailedLogged = true;
                    LastProblem = "input resolve (PlayerVoice): found " + objs.Length + " PlayerVoice object(s), " + locals + " local - none had a usable audioInput+metaVc pair yet";
                    TtsLogAlways(LastProblem);
                }
            }
            catch (Exception e)
            {
                // Part A: the runtime stack trace names the EXACT throw line (the static decomp can't tell us which
                // reflection call in this path is the ICAST). Log always, unthrottled, with the full trace + inner.
                string inner = e.InnerException != null ? " | inner " + e.InnerException.GetType().Name + ": " + e.InnerException.Message : "";
                TtsLogAlways("PlayerVoice resolve failed: " + e.GetType().Name + " : " + e.Message + " | " + e.StackTrace + inner);
            }
            return false;
        }

        // Shared property cache for the PlayerVoice-first path: find the type once and cache the three property
        // descriptors (isLocalPlayer / audioInput / metaVc) so neither the per-frame tick prefix nor EnsureInput's
        // FindObjectsOfTypeAll path does reflection lookups repeatedly.
        [HideFromIl2Cpp]
        private static bool CachePvProps()
        {
            if (pvType == null) pvType = FindType("EHS.VoiceChat.PlayerVoice", "PlayerVoice");
            if (pvType == null) return false;

            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            pvIsLocal = pvType.GetProperty("isLocalPlayer", flags) ?? pvType.GetProperty("IsLocalPlayer", flags);
            pvAudioInput = pvType.GetProperty("audioInput", flags);
            pvMetaVc = pvType.GetProperty("metaVc", flags);
            return pvIsLocal != null;
        }

        // PlayerVoice.TickUpdate() — runs every frame for the local player, BEFORE the game's own code.
        // This is the proactive capture: Harmony's __instance is a GENUINE typed PlayerVoice (the same fact the
        // working hooks at SendFrame/SendAndFilterFrame and OnIsSpeakingChanged rely on - GetValue/Invoke on __instance
        // all succeed there). FindObjectsOfTypeAll, by contrast, hands out base-typed wrappers in this build, which is
        // why the EnsureInput path ICASTs. Reading the cached properties on __instance therefore works where it
        // didn't on the FindObjects results. Fast-exits in a couple of comparisons once resolved; failure once.
        [HideFromIl2Cpp]
        private static void PlayerVoiceTickPrefix(object __instance)
        {
            if (audioInput != null && metaVcCap != null) return;
            if (__instance == null) return;

            try
            {
                if (pvIsLocal == null && !CachePvProps()) return;

                if (!(bool)pvIsLocal.GetValue(__instance)) return;   // remote player's voice wrapper - not ours

                object ai = pvAudioInput != null ? pvAudioInput.GetValue(__instance) : null;
                object mv = pvMetaVc != null ? pvMetaVc.GetValue(__instance) : null;
                if (ai == null || mv == null)
                {
                    if (!ensureFailedLogged)
                    {
                        ensureFailedLogged = true;
                        LastProblem = "input resolve (PlayerVoice tick): local instance found but audioInput=" + (ai == null ? "null" : "ok") + ", metaVc=" + (mv == null ? "null" : "ok") + " - not usable yet";
                        TtsLogAlways(LastProblem);
                    }
                    return;
                }

                audioInput = ai;      // authoritative: overrides any object a hook captured earlier
                metaVcCap = mv;
                ensureFailedLogged = false;
                if (LastProblem != null && LastProblem.StartsWith("input resolve", StringComparison.Ordinal)) LastProblem = null;
                TtsLogAlways("input resolved proactively (PlayerVoice tick capture): " + TypeOf(ai) + " (MetaVc " + TypeOf(mv) + ")");
            }
            catch (Exception e)
            {
                if (!tickCaptureFailedLogged)
                {
                    tickCaptureFailedLogged = true;
                    string inner = e.InnerException != null ? " | inner " + e.InnerException.GetType().Name + ": " + e.InnerException.Message : "";
                    TtsLogAlways("PlayerVoice tick capture failed: " + e.GetType().Name + " : " + e.Message + inner);
                }
            }
        }

        [HideFromIl2Cpp]
        private static void DoPush()
        {
            if (pushArr == null) { PushArmed = false; return; }

            if (DropIfMuted(GetMetaVc(audioInput)))
            {
                PushArmed = false;
                pushTriedThisSession = false;
                TtsLog("B' fallback disarmed: muted, or the mute state was unreadable (kept silent)");
                return;
            }

            try
            {
                int n = pushArr.Length;
                if (scratch == null || scratch.Length != n) scratch = new float[n];
                pushInProgress = true;   // hold the flag for the WHOLE fill+invoke (released in the finally below): the C' prefix checks it at its top and again right before its scratch read, so it can never touch the shared scratch while B' is writing it
                try
                {
                    if (!Player.NextFrame(scratch)) return;    // nothing to say for this frame
                    for (int i = 0; i < n; i++) pushArr[i] = scratch[i];
                    sendAndFilter.Invoke(audioInput, new object[] { pushIdx++, pushArr });
                    Interlocked.Increment(ref PushFrames);
                    pushProven = true;   // B' works: from now on re-arm instantly (no 0.75 s dead air between /tts parts)
                    Interlocked.Increment(ref FramesReplaced);   // counts as delivered, so the watchdog in ChatBehaviour.Tts stays quiet
                }
                finally { pushInProgress = false; }
            }
            catch (Exception e) { LastProblem = "B' push: " + e.Message; PushArmed = false; pushTriedThisSession = false; }   // must reset the arm flag too, or one transient throw kills B' for the whole run (re-arm is gated on !pushTriedThisSession)
        }

        [HideFromIl2Cpp]
        private static bool EnsurePushArr()
        {
            if (pushArr != null) return true;
            int n = PushFrameLen();
            try
            {
                pushArr = new Il2CppStructArray<float>(n);
                return true;
            }
            catch (Exception e) { LastProblem = "B' carrier allocation: " + e.Message; return false; }
        }

        // The frame length the game expects: VcConfig.samplesPerFrame (an instance property on the config that
        // MetaVc exposes). All lookups resolve against the types saved in Install - instance.GetType() yields the
        // UnityEngine.Object base here and finds nothing. Fallback 960 (40 ms at 24 kHz): the game's real mic
        // frames are 960 samples, observed in the logs.
        [HideFromIl2Cpp]
        private static int PushFrameLen()
        {
            try
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                if (samplesPerFrameProp == null && configProp == null && metaVcType != null)
                {
                    configProp = metaVcType.GetProperty("config", all);
                    if (configProp != null)
                    {
                        Type vc = FindType("MetaVoiceChat.VcConfig", "VcConfig");
                        if (vc != null) samplesPerFrameProp = vc.GetProperty("samplesPerFrame", all);
                    }
                    if (configProp == null) TtsLogAlways("frame length: config property not found on " + metaVcType.FullName);
                    else if (samplesPerFrameProp == null) TtsLogAlways("frame length: samplesPerFrame not found on VcConfig");
                }
                object mv = metaVcCap;
                if (mv != null && configProp != null && samplesPerFrameProp != null)
                {
                    object cfg = configProp.GetValue(mv);
                    if (cfg != null)
                    {
                        int v = Convert.ToInt32(samplesPerFrameProp.GetValue(cfg));
                        if (v > 0) return v;
                    }
                }
            }
            catch (Exception e) { LastProblem = "samplesPerFrame read: " + e.Message; }
            if (!pushLenFallbackLogged) { pushLenFallbackLogged = true; TtsLog("samplesPerFrame unreadable - assuming 960 (40 ms @ 24 kHz); if the game uses a different frame length, speech may be garbled"); }
            return 960;
        }

        // ------------------------------------------------------------------
        //  helpers
        // ------------------------------------------------------------------

        // true if the player can't speak right now, or if we can't tell (then speech must not go out)
        [HideFromIl2Cpp]
        private static bool IsMuted(object metaVc)
        {
            if (metaVc == null)
            {
                MuteStateUnknown = true;
                if (!muteNullLogged)
                {
                    muteNullLogged = true;
                    LastProblem = "mute check: no MetaVc available - the input was never fully resolved";
                    TtsLogAlways(LastProblem);
                }
                return true;
            }
            // Lookups resolve against metaVcType (found in Install): instance.GetType() returns the
            // UnityEngine.Object base in this build and finds nothing. Two independent strategies, each in
            // its own try/catch so one strategy throwing can't hide the other:
            //   1. CannotSpeak (public property, getter opaque but callable through the interop shim)
            //   2. isInputMuted.Value (all-public chain)
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            if (metaVcType != null && cannotSpeak == null && mutedRp == null)
            {
                cannotSpeak = metaVcType.GetProperty("CannotSpeak", all);
                mutedRp = metaVcType.GetProperty("isInputMuted", all);
                if (mutedRp != null) rpValue = mutedRp.PropertyType.GetProperty("Value", all);
                if (cannotSpeak == null && mutedRp == null) TtsLogAlways("mute state: neither CannotSpeak nor isInputMuted found on " + metaVcType.FullName);
            }

            if (cannotSpeak != null)
            {
                try
                {
                    MuteStateUnknown = false;
                    if (muteFailLogged) { muteFailLogged = false; LastProblem = null; }   // a successful read clears a stale "unreadable" report
                    if (!muteStrategyLogged) { muteStrategyLogged = true; TtsLogAlways("mute check: reading via CannotSpeak"); }
                    return (bool)cannotSpeak.GetValue(metaVc);
                }
                catch (Exception e)
                {
                    if (!muteFailLogged) { muteFailLogged = true; LastProblem = "mute check: CannotSpeak threw " + e.GetType().Name + ": " + e.Message; TtsLogAlways(LastProblem); }
                }
            }
            if (mutedRp != null && rpValue != null)
            {
                try
                {
                    MuteStateUnknown = false;
                    if (muteFailLogged) { muteFailLogged = false; LastProblem = null; }
                    if (!muteStrategyLogged) { muteStrategyLogged = true; TtsLogAlways("mute check: reading via isInputMuted.Value"); }
                    return (bool)rpValue.GetValue(mutedRp.GetValue(metaVc));
                }
                catch (Exception e)
                {
                    if (!muteFailLogged) { muteFailLogged = true; LastProblem = "mute check: isInputMuted read threw " + e.GetType().Name + ": " + e.Message; TtsLogAlways(LastProblem); }
                }
            }
            if (!muteFailLogged) { muteFailLogged = true; LastProblem = "mute check: no strategy could read the mute state on " + (metaVcType != null ? metaVcType.FullName : "MetaVc"); TtsLogAlways(LastProblem); }
            MuteStateUnknown = true;
            return true;
        }

        // BYPASS ACTIVE (user decision): speech is delivered even when muted, or when the mute state can't be
        // read. The mute state is still read and counted (MutedPushes) for /ttsconfig status, but nothing is
        // ever dropped here - this used to be the single drop point for C' and the B' self-disarm.
        [HideFromIl2Cpp]
        private static bool DropIfMuted(object metaVc)
        {
            if (!IsMuted(metaVc)) return false;
            Interlocked.Increment(ref MutedPushes);
            if (!bypassLogged)
            {
                bypassLogged = true;
                TtsLog("bypass active: " + (MuteStateUnknown ? "mute state unreadable" : "you are muted") + " - speaking anyway (muted-pushes " + Volatile.Read(ref MutedPushes) + ")");
            }
            return false;
        }

        // The MetaVc that owns the given VcAudioInput (the metaVc property); falls back to the MetaVc captured
        // from the SendFrame diagnostics hook or resolved via PlayerVoice. null when neither is available (IsMuted
        // then drops - safe). The property is resolved once, against the VcAudioInput type saved in Install.
        [HideFromIl2Cpp]
        private static object GetMetaVc(object audioIn)
        {
            try
            {
                if (audioIn != null && audioMeta == null)
                {
                    const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    Type t = aiType;
                    if (t == null) t = FindType("MetaVoiceChat.Input.VcAudioInput", "VcAudioInput");   // resolve by name first: audioIn.GetType() is the UnityEngine.Object base in this build and the lookup would silently find nothing
                    if (t == null) t = audioIn.GetType();
                    audioMeta = t.GetProperty("metaVc", inst);
                    if (audioMeta == null) audioMeta = t.GetProperty("MetaVc", inst);
                    if (audioMeta == null && !metaFailLogged) { metaFailLogged = true; TtsLogAlways("metaVc: property not found on " + t.FullName); }
                }
                if (audioMeta != null)
                {
                    object mv = audioMeta.GetValue(audioIn);
                    if (mv != null) return mv;
                }
                return metaVcCap;
            }
            catch { return metaVcCap; }
        }

        // The game's voice sample rate (VcConfig.SamplesPerSecond), read by name. 0 when it can't be read.
        [HideFromIl2Cpp]
        public static int ReadGameRate()
        {
            if (GameSampleRate != 0) return GameSampleRate;
            try
            {
                if (!searchedRate)
                {
                    searchedRate = true;
                    Type vc = FindType("MetaVoiceChat.VcConfig", "VcConfig");
                    if (vc != null)
                        gameRate = vc.GetProperty("SamplesPerSecond", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                if (gameRate != null)
                {
                    int r = Convert.ToInt32(gameRate.GetValue(null));
                    if (r > 0) { GameSampleRate = r; return r; }
                }
            }
            catch (Exception e) { LastProblem = "rate read: " + e.Message; }
            return 0;
        }

        // Does the game echo the local player's OWN voice back to them? (MetaVc.ShouldLocalEcho, an INSTANCE property,
        // read by name on the captured MetaVc.) When it does, the local preview (TtsHearYourself) is skipped so the
        // speech isn't heard twice.
        [HideFromIl2Cpp]
        public static void ReadLocalEcho()
        {
            if (LocalEchoKnown) return;
            try
            {
                object mv = metaVcCap;
                if (mv == null) return;   // not captured yet - try again on a later call
                if (!searchedEcho)
                {
                    searchedEcho = true;
                    if (metaVcType != null)
                        localEcho = metaVcType.GetProperty("ShouldLocalEcho", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (localEcho == null) TtsLogAlways("local echo: ShouldLocalEcho not found on " + (metaVcType != null ? metaVcType.FullName : "MetaVc"));
                }
                if (localEcho != null)
                {
                    LocalEcho = Convert.ToBoolean(localEcho.GetValue(mv));
                    LocalEchoKnown = true;
                }
            }
            catch { }
        }

        [HideFromIl2Cpp]
        private static void TtsLog(string s)
        {
            try { if (Settings.DebugLog.Value) Plugin.Instance.Log.LogInfo("[TextChat] TTS: " + s); } catch { }
        }

        // Always logged to the BepInEx log (DebugLog setting off must not hide input-resolution diagnostics)
        [HideFromIl2Cpp]
        private static void TtsLogAlways(string s)
        {
            try { Plugin.Instance.Log.LogInfo("[TextChat] TTS: " + s); } catch { }
        }

        [HideFromIl2Cpp]
        private static string TypeOf(object o)
        {
            try
            {
                System.Type t = o.GetType();
                string name = t.FullName ?? t.Name;
                string asm = (t.Assembly != null ? t.Assembly.GetName().Name : "?");

                // This build reports game-side objects as the UnityEngine.Object base: when that happens, say so
                // and probe what the value actually is, so the message explains itself instead of naming a base type.
                if (name == "UnityEngine.Object")
                    return name + " in " + asm + " (base type reported by this build; managed array: " + (o is Array ? "yes" : "no") + ")";
                return name + " in " + asm;
            }
            catch { return "unknown"; }
        }

        public static Type FindType(string fullName, string shortName)
        {
            // Assembly-CSharp (and firstpass) first: the voice-chat types live there, and GetName() can
            // throw for runtime-emitted assemblies, so the sort key swallows that.
            var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                .OrderByDescending(assembly =>
                {
                    string n;
                    try { n = assembly.GetName().Name; } catch { n = null; }
                    return n is "Assembly-CSharp" or "Assembly-CSharp-firstpass";
                })
                .ToArray();

            // Full-name lookup avoids enumerating unrelated IL2CPP wrapper types.
            foreach (var assembly in assemblies)
            {
                try
                {
                    var type = assembly.GetType(fullName, throwOnError: false);
                    if (type != null) return type;
                }
                catch (TypeLoadException) { }
                catch (System.IO.FileNotFoundException) { }
                catch (System.IO.FileLoadException) { }
            }

            // Older builds may have the same type under a different namespace.
            foreach (var assembly in assemblies)
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch { continue; }

                foreach (var type in types)
                    if (type?.Name == shortName) return type;
            }
            return null;
        }
    }
}
