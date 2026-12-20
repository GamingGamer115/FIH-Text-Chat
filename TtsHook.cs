using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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

        // diagnostics (/ttsconfig status)
        public static long FramesSeen, FramesReplaced, SpeakingBlocked, LocalUiBlocked;
        public static long MuteDrops;        // speech dropped because you are CONFIRMED muted
        public static long UnknownDrops;     // speech dropped because the mute state could not be read (safety)
        public static volatile bool Dropped;          // a drop happened this run (either reason); drives the user message
        public static volatile bool MuteStateUnknown; // the last drop was the "unreadable" kind, not a confirmed mute
        public static string LastProblem;

        // voice-chat facts read from the game by name (0 / false when not yet read)
        public static volatile int GameSampleRate;     // VcConfig.SamplesPerSecond, 0 = not read yet
        public static volatile bool LocalEcho;         // MetaVc.ShouldLocalEcho: the game echoes YOUR voice back to you
        public static volatile bool LocalEchoKnown;    // have we read ShouldLocalEcho yet?

        private static float[] scratch;
        private static PropertyInfo cannotSpeak, mutedRp, rpValue, isLocal;
        private static PropertyInfo gameRate, localEcho;
        private static bool searchedMute, searchedLocal;
        private static volatile bool searchedRate, searchedEcho;   // read from both the voice thread and the main thread
        private static bool badSamplesLogged;      // log the unusable-samples case at most once
        private static bool firstReplaceLogged;    // log the first successful replacement at most once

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
        private static long realMicAtArm;                 // InputNonNull at the moment B' was armed (disarm if it grows)
        private static long baseInputNull;                // InputNull when the current speech session started (arm-test baseline)
        private static long baseInputNonNull;             // InputNonNull when the current speech session started
        private static bool sessionBaselined;
        private static bool pushTriedThisSession;         // tried to arm once in this active session (no per-frame retry)
        private static volatile bool pushInProgress;      // B' is inside its own Invoke right now (the C' prefix must skip)
        private static bool sendNullLogged, sendNonNullLogged;  // demoted SendFrame diagnostics (once each)
        private static object metaVcCap;                  // MetaVc instance, captured from the SendFrame prefix
        private static bool searchedAudioMeta;
        private static PropertyInfo audioMeta;            // VcAudioInput.metaVc

        // ------------------------------------------------------------------
        //  Installing
        // ------------------------------------------------------------------

        public static string Install(Harmony harmony)
        {
            var parts = new List<string>();

            Type metaVc = FindType("MetaVoiceChat.MetaVc", "MetaVc");
            if (metaVc == null) return "text-to-speech: the game's voice chat code (MetaVc) wasn't found, so TTS is unavailable";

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
                Type pv = FindType("PlayerVoice", "PlayerVoice");
                MethodInfo ui = pv != null ? AccessTools.Method(pv, "OnIsSpeakingChanged") : null;
                if (ui != null)
                {
                    harmony.Patch(ui, prefix: new HarmonyMethod(typeof(TtsHook).GetMethod(nameof(PlayerVoiceSpeakingPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    LocalUiHooked = true;
                    parts.Add("speaking icon");
                }
            }
            catch (Exception e) { LastProblem = "speaking icon hook: " + e.Message; }

            return "text-to-speech: installed (" + string.Join(", ", parts) + ")";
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
            return "voice hook " + (Installed ? "on" : "OFF") + (InstalledInput ? ", input hook on" : ", input hook OFF") + ", speaking flag " + (SpeakingHooked ? "on" : "off") + ", speaking icon " + (LocalUiHooked ? "on" : "off") +
                    "; " + rate +
                    "; game input frames seen " + InputSeen + " (null " + InputNull + ", filled with speech " + InputNonNull + ")" +
                    (PushArmed ? " - B' fallback ARMED, supplied " + PushFrames : PushFrames > 0 ? " - B' supplied " + PushFrames + " earlier" : "") +
                    "; voice frames seen " + FramesSeen + ", replaced with speech " + FramesReplaced + ", dropped (muted) " + MuteDrops + ", dropped (mute unreadable) " + UnknownDrops +
                    ", speaking flag blocked " + SpeakingBlocked + ", icon blocked " + LocalUiBlocked + (LastProblem != null ? "; last problem: " + LastProblem : "");
        }

        // ------------------------------------------------------------------
        //  Patches (prefixes: they run before the game's own code)
        // ------------------------------------------------------------------

        // MetaVc.SendFrame(int index, Il2CppStructArray<float> samples) — diagnostics only.
        // The real injection now happens upstream, in SendAndFilterFramePrefix. We only record what shape the
        // samples argument arrives in here, so the log tells us whether real mic data is actually reaching the encoder.
        private static void SendFramePrefix(object __instance, object __0, object __1)
        {
            FramesSeen++;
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
            InputSeen++;
            if (audioInput == null) { try { audioInput = __instance; } catch { } }   // keep the input object for B'

            if (!Player.Active) return;

            Il2CppStructArray<float> sArr = __1 as Il2CppStructArray<float>;
            if (sArr == null)
            {
                InputNull++;
                if (!badSamplesLogged)
                {
                    badSamplesLogged = true;
                    string what = __1 == null ? "a NULL samples array" : "an unusable samples array (" + TypeOf(__1) + ")";
                    try { Plugin.Instance.Log.LogWarning("[TextChat] TTS: SendAndFilterFrame got " + what + " while TTS active - the game's mic path isn't delivering data here; the B' fallback may take over"); } catch { }
                }
                return;   // nothing to fill in place; B' may supply its own carrier
            }
            InputNonNull++;

            try
            {
                if (DropIfMuted(GetMetaVc(__instance))) return;   // muted (or unreadable): speech must not go out

                int n = sArr.Length;
                if (scratch == null || scratch.Length != n) scratch = new float[n];
                if (!Player.NextFrame(scratch)) return;

                for (int i = 0; i < n; i++) sArr[i] = scratch[i];  // replaces the microphone for this frame (per-element only)
                FramesReplaced++;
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
            if (__0 && Player.Active) { SpeakingBlocked++; return false; }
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
                    const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    Type t = __instance.GetType();
                    isLocal = t.GetProperty("IsLocalPlayer", inst);
                    if (isLocal == null) isLocal = t.GetProperty("isLocalPlayer", inst);   // the runtime dump spells it lowercase
                }
                if (isLocal != null && (bool)isLocal.GetValue(__instance)) { LocalUiBlocked++; return false; }
            }
            catch { }
            return true;
        }

        // ------------------------------------------------------------------
        //  B' fallback: supply frames through the same call, when the game's own path never delivers them
        // ------------------------------------------------------------------

        // Per frame, main thread. Arms only while the C' hook fires but never with real samples; the C' fill and
        // the B' push never run at the same time (the prefix skips B''s own calls).
        [HideFromIl2Cpp]
        public static void TickPush()
        {
            if (!InstalledInput || audioInput == null || sendAndFilter == null) return;

            if (!Player.Active)
            {
                if (PushArmed) { PushArmed = false; pushTriedThisSession = false; pushNextMs = -1; TtsLog("B' fallback disarmed (speech finished)"); }
                sessionBaselined = false;
                return;
            }

            if (!sessionBaselined) { sessionBaselined = true; baseInputNull = InputNull; baseInputNonNull = InputNonNull; }

            if (PushArmed)
            {
                if (InputNonNull > realMicAtArm)   // the game's own path started delivering real frames again
                {
                    PushArmed = false;
                    pushTriedThisSession = false;
                    TtsLog("B' fallback disarmed: the game's own mic path is delivering real frames again");
                    return;
                }
                if (Environment.TickCount < pushNextMs) return;
                pushNextMs = Environment.TickCount + 20;   // 50 Hz - the game's own frame period
                DoPush();
                return;
            }

            if (!pushTriedThisSession && InputNull - baseInputNull >= 30 && InputNonNull <= baseInputNonNull)   // ~0.6 s of null-only fires since speech started
            {
                pushTriedThisSession = true;
                if (EnsurePushArr())
                {
                    PushArmed = true;
                    realMicAtArm = InputNonNull;
                    pushNextMs = 0;
                    TtsLog("B' fallback ARMED: the input hook fires but never with real samples, so frames are supplied directly (" + pushArr.Length + " per frame)");
                }
                else
                {
                    TtsLog("B' fallback could not start: " + (LastProblem ?? "unknown"));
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
                if (!Player.NextFrame(scratch)) return;    // nothing to say for this frame

                for (int i = 0; i < n; i++) pushArr[i] = scratch[i];

                pushInProgress = true;
                try { sendAndFilter.Invoke(audioInput, new object[] { pushIdx++, pushArr }); }
                finally { pushInProgress = false; }

                PushFrames++;
                FramesReplaced++;   // counts as delivered, so the watchdog in ChatBehaviour.Tts stays quiet
            }
            catch (Exception e) { LastProblem = "B' push: " + e.Message; PushArmed = false; }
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
        // MetaVc exposes), falling back to 480 (20 ms at 24 kHz) when it can't be read.
        [HideFromIl2Cpp]
        private static int PushFrameLen()
        {
            try
            {
                object mv = metaVcCap;
                if (mv != null)
                {
                    MethodInfo gc = mv.GetType().GetMethod("get_config", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (gc != null)
                    {
                        object cfg = gc.Invoke(mv, null);
                        if (cfg != null)
                        {
                            PropertyInfo spf = cfg.GetType().GetProperty("samplesPerFrame", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            if (spf != null)
                            {
                                int v = Convert.ToInt32(spf.GetValue(cfg));
                                if (v > 0) return v;
                            }
                        }
                    }
                }
            }
            catch (Exception e) { LastProblem = "samplesPerFrame read: " + e.Message; }
            return 480;
        }

        // ------------------------------------------------------------------
        //  helpers
        // ------------------------------------------------------------------

        // true if the player can't speak right now, or if we can't tell (then speech must not go out)
        [HideFromIl2Cpp]
        private static bool IsMuted(object metaVc)
        {
            try
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                if (!searchedMute)
                {
                    searchedMute = true;
                    Type t = metaVc.GetType();
                    cannotSpeak = t.GetProperty("CannotSpeak", all);
                    if (cannotSpeak == null)
                    {
                        mutedRp = t.GetProperty("isInputMuted", all);
                        if (mutedRp != null) rpValue = mutedRp.PropertyType.GetProperty("Value", all);
                    }
                }

                if (cannotSpeak != null) { MuteStateUnknown = false; return (bool)cannotSpeak.GetValue(metaVc); }
                if (mutedRp != null && rpValue != null) { MuteStateUnknown = false; return (bool)rpValue.GetValue(mutedRp.GetValue(metaVc)); }
            }
            catch (Exception e) { LastProblem = "mute check: " + e.Message; }
            MuteStateUnknown = true;
            return true;
        }

        // true (and bookkeeping done) if the speech must be dropped: muted, or the mute state unreadable (safety)
        [HideFromIl2Cpp]
        private static bool DropIfMuted(object metaVc)
        {
            if (!IsMuted(metaVc)) return false;
            Player.Cancel();
            Dropped = true;
            if (MuteStateUnknown) { UnknownDrops++; TtsLog("dropped: mute state unreadable, kept silent (unreadable-drops " + UnknownDrops + ")"); }
            else { MuteDrops++; TtsLog("dropped: you are muted (muted-drops " + MuteDrops + ")"); }
            return true;
        }

        // The MetaVc that owns the given VcAudioInput (the metaVc property); falls back to the MetaVc captured
        // from the SendFrame diagnostics hook. null when neither is available (IsMuted then drops - safe).
        [HideFromIl2Cpp]
        private static object GetMetaVc(object audioIn)
        {
            try
            {
                if (audioIn != null)
                {
                    if (!searchedAudioMeta)
                    {
                        searchedAudioMeta = true;
                        Type t = audioIn.GetType();
                        const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                        audioMeta = t.GetProperty("metaVc", inst);
                        if (audioMeta == null) audioMeta = t.GetProperty("MetaVc", inst);
                    }
                    if (audioMeta != null)
                    {
                        object mv = audioMeta.GetValue(audioIn);
                        if (mv != null) return mv;
                    }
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
                    localEcho = mv.GetType().GetProperty("ShouldLocalEcho", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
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

        [HideFromIl2Cpp]
        private static string TypeOf(object o)
        {
            try
            {
                System.Type t = o.GetType();
                return t.FullName + " in " + (t.Assembly != null ? t.Assembly.GetName().Name : "?");
            }
            catch { return "unknown"; }
        }

        public static Type FindType(string fullName, string shortName)
        {
            Type t = AccessTools.TypeByName(fullName);
            if (t != null) return t;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray(); }
                catch { continue; }

                foreach (var x in types)
                    if (x.Name == shortName) return x;
            }
            return null;
        }
    }
}
