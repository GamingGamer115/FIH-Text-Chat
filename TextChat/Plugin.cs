using System.IO;
using BepInEx;
using HarmonyLib;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace TextChat
{
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BasePlugin
    {
        public const string Guid = "com.gaminggamer.textchat";
        public const string Name = "Text Chat";
        public const string Version = "1.5.2";

        internal static Plugin Instance;
        internal static MuteList Mutes;

        // Kept so Unload() can undo exactly what Load() set up (mod-menu unload/reload support).
        private Harmony inputGuardHarmony;
        private Harmony ttsHarmony;
        private UnityEngine.GameObject host;
        private static int loadGen;   // Harmony ids must be unique per process: a reload would collide with the dead generation's id

        public override void Load()
        {
            Instance = this;

            MigrateConfig();

            Settings.Init(Config);

            // If the config-file migration above failed (it logged), the old values were
            // salvaged from the file - push them into the renamed entries now that they exist.
            ApplyMigratedValues();

            ProfanityFilter.Enabled = () => Settings.FilterProfanity.Value;
            ProfanityFilter.Load(Paths.ConfigPath, msg => Log.LogWarning(msg));

            Mutes = new MuteList(Path.Combine(Paths.ConfigPath, "TextChat.Muted.txt"), msg => Log.LogWarning(msg));

            // Hide keys / buttons / axes from every other mod while you type (see InputGuard.cs).
            inputGuardHarmony = new Harmony(Guid + ".inputguard." + System.Threading.Interlocked.Increment(ref loadGen));
            try { Log.LogInfo(InputGuard.Install(inputGuardHarmony)); }
            catch (System.Exception e) { Log.LogWarning("Input guard could not start: " + e.Message); }

            // Text-to-speech through the game's own voice chat (see TtsHook.cs).
            ttsHarmony = new Harmony(Guid + ".tts." + System.Threading.Interlocked.Increment(ref loadGen));
            try { Log.LogInfo(TtsHook.Install(ttsHarmony)); }
            catch (System.Exception e) { Log.LogWarning("Text-to-speech could not start: " + e.Message); }

            // Re-registration of an already-injected type throws, and after an unload the previous generation
            // may still be registered (its assembly is collected later, not synchronously). Treat both cases as
            // "registered" — AddComponent below uses whatever native type IL2CPP currently resolves.
            try
            {
                if (ClassInjector.IsTypeRegisteredInIl2Cpp(typeof(ChatBehaviour)))
                    Log.LogWarning("ChatBehaviour is already registered with IL2CPP (a previous load is still registered) - reusing the existing registration");
                else
                    ClassInjector.RegisterTypeInIl2Cpp<ChatBehaviour>();
            }
            catch (System.Exception e) { Log.LogWarning("could not register ChatBehaviour with IL2CPP: " + e.Message); }

            host = new GameObject("TextChat_Host");
            host.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.AddComponent<ChatBehaviour>();

            Log.LogInfo($"{Name} {Version} loaded. Press {Settings.OpenKey.Value} (or /) in a multiplayer lobby to chat.");
        }

        /// <summary>
        /// Mod-menu unload (ScriptEngine.IL2CPP calls this, then unloads the assembly; a reload is a fresh
        /// Load() in the same process). Everything Load() set up is undone here, in reverse order, with a
        /// breadcrumb in the log for every stage that fails. The critical part is stopping OUR threads — a
        /// live thread executing this assembly pins it and the reload would end up with two live copies.
        /// </summary>
        public override bool Unload()
        {
            bool ok = true;

            // 1. Speech: stop the worker + watchdog threads, then hand the next load a fresh service.
            try { TtsService.StopAndReplace(); }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: stopping text-to-speech failed: " + e.Message); }

            // 2. Undo the Harmony patches and drop the per-generation state they read.
            try { if (inputGuardHarmony != null) inputGuardHarmony.UnpatchSelf(); }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: unpatching the input guard failed: " + e.Message); }
            inputGuardHarmony = null;
            try { InputGuard.Reset(); }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: resetting the input guard failed: " + e.Message); }

            try { if (ttsHarmony != null) ttsHarmony.UnpatchSelf(); }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: unpatching text-to-speech failed: " + e.Message); }
            ttsHarmony = null;
            try { TtsHook.Reset(); }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: resetting text-to-speech failed: " + e.Message); }

            // 3. Emotes: stop the worker (so it stops writing the cache), destroy the UI (its OnDestroy
            //    wipes the cache), then re-arm the loader for the next load.
            try { EmoteLoader.Shutdown(); }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: stopping the emote loader failed: " + e.Message); }

            try
            {
                // DestroyImmediate: Unload runs on the main thread and OnDestroy (cache wipe) must have
                // finished before the loader is re-armed below.
                if (host != null) UnityEngine.Object.DestroyImmediate(host);
            }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: destroying the chat UI failed: " + e.Message); }
            host = null;

            try { EmoteLoader.Reset(); }
            catch (System.Exception e) { ok = false; Log.LogWarning("unload: resetting the emote loader failed: " + e.Message); }

            // 4. Drop our static references (a reload gets fresh ones).
            Mutes = null;
            if (Instance == this) Instance = null;

            Log.LogInfo(ok ? "Text Chat unloaded cleanly." : "Text Chat unloaded, but some cleanup steps failed - see the log above.");
            return ok;
        }

        // ---------------- v1.5 -> v1.6 config key migration ----------------
        //
        // PanelOpacity -> OpacityChat, InputOpacity -> OpacityInput (both in [Layout]) and
        // Auto -> AutoTTS (in [TextToSpeech] only). BepInEx reads the cfg at the first
        // Config.Bind, so the OLD key lines must be renamed in the file BEFORE
        // Settings.Init runs. Values are preserved; the old key lines are gone. A fresh
        // install (no cfg) or an already-migrated cfg is left untouched. If the file
        // rewrite fails (locked / read-only), whatever values were found are salvaged and
        // applied in memory by ApplyMigratedValues right after Settings.Init.

        private static float? migOpacityChat;
        private static float? migOpacityInput;
        private static bool? migTtsAuto;

        private void MigrateConfig()
        {
            migOpacityChat = null;
            migOpacityInput = null;
            migTtsAuto = null;
            try
            {
                string file = Path.Combine(Paths.ConfigPath, Guid + ".cfg");
                if (!File.Exists(file)) return;

                string[] lines = File.ReadAllLines(file);
                bool changed = false;
                string section = null;
                for (int i = 0; i < lines.Length; i++)
                {
                    string t = lines[i].TrimStart();
                    if (t.Length > 2 && t.StartsWith("[") && t.EndsWith("]"))
                    {
                        section = t.Substring(1, t.Length - 2).Trim();
                        continue;
                    }
                    if (section == "Layout")
                    {
                        string v = KeyValue(t, "PanelOpacity");
                        if (v != null)
                        {
                            lines[i] = "OpacityChat = " + v;
                            migOpacityChat = ParseFloat(v);
                            changed = true;
                            continue;
                        }
                        v = KeyValue(t, "InputOpacity");
                        if (v != null)
                        {
                            lines[i] = "OpacityInput = " + v;
                            migOpacityInput = ParseFloat(v);
                            changed = true;
                        }
                    }
                    else if (section == "TextToSpeech")
                    {
                        string v = KeyValue(t, "Auto");
                        if (v != null)
                        {
                            lines[i] = "AutoTTS = " + v;
                            bool b;
                            if (bool.TryParse(v, out b)) migTtsAuto = b;
                            changed = true;
                        }
                    }
                }
                if (!changed) return;

                File.WriteAllLines(file, lines);
                Log.LogInfo("Config keys renamed (values preserved): PanelOpacity -> OpacityChat, InputOpacity -> OpacityInput, Auto -> AutoTTS.");
            }
            catch (System.Exception e)
            {
                Log.LogWarning("Could not rename the old config keys in the config file: " + e.Message
                    + (migOpacityChat.HasValue || migOpacityInput.HasValue || migTtsAuto.HasValue
                        ? " The salvaged values are applied in memory for this run."
                        : " The old values stay under their old names in the config file."));
            }
        }

        // Pushes the salvaged old values into the renamed entries. The values came from a
        // working v1.5 config, so they are in range and the BepInEx setters accept them.
        private void ApplyMigratedValues()
        {
            if (migOpacityChat.HasValue)
            {
                try { Settings.OpacityChat.Value = migOpacityChat.Value; }
                catch (System.Exception e) { Log.LogWarning("Could not apply the salvaged OpacityChat value: " + e.Message); }
            }
            if (migOpacityInput.HasValue)
            {
                try { Settings.OpacityInput.Value = migOpacityInput.Value; }
                catch (System.Exception e) { Log.LogWarning("Could not apply the salvaged OpacityInput value: " + e.Message); }
            }
            if (migTtsAuto.HasValue)
            {
                try { Settings.TtsAuto.Value = migTtsAuto.Value; }
                catch (System.Exception e) { Log.LogWarning("Could not apply the salvaged AutoTTS value: " + e.Message); }
            }
        }

        // The value part of a "Key = Value" line. The key must match exactly at the start of
        // the line, so "Auto" never matches "AutoTTS" or "AutoTts". Null when not that key.
        private string KeyValue(string line, string key)
        {
            if (!line.StartsWith(key)) return null;
            if (line.Length == key.Length) return null;
            char c = line[key.Length];
            if (c != '=' && c != ' ' && c != '\t') return null;
            int eq = line.IndexOf('=');
            if (eq < 0) return null;
            return line.Substring(eq + 1).Trim();
        }

        private float? ParseFloat(string v)
        {
            float f;
            if (float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f))
                return f;
            return null;
        }
    }
}
