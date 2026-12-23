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
        public const string Version = "1.5.1";

        internal static Plugin Instance;
        internal static MuteList Mutes;
        private GameObject host;
        private Harmony inputHooks;
        private Harmony voiceHooks;

        public override void Load()
        {
            Instance = this;

            Settings.Init(Config);

            ProfanityFilter.Enabled = () => Settings.FilterProfanity.Value;
            ProfanityFilter.Load(Paths.ConfigPath, msg => Log.LogWarning(msg));

            Mutes = new MuteList(Path.Combine(Paths.ConfigPath, "TextChat.Muted.txt"), msg => Log.LogWarning(msg));

            // Hide keys / buttons / axes from every other mod while you type (see InputGuard.cs).
            inputHooks = new Harmony(Guid + ".inputguard");
            try { Log.LogInfo(InputGuard.Install(inputHooks)); }
            catch (System.Exception e) { Log.LogWarning("Input guard could not start: " + e.Message); }

            // Text-to-speech through the game's own voice chat (see TtsHook.cs).
            voiceHooks = new Harmony(Guid + ".tts");
            try { Log.LogInfo(TtsHook.Install(voiceHooks)); }
            catch (System.Exception e) { Log.LogWarning("Text-to-speech could not start: " + e.Message); }

            ClassInjector.RegisterTypeInIl2Cpp<ChatBehaviour>();

            host = new GameObject("TextChat_Host");
            host.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.AddComponent<ChatBehaviour>();

            Log.LogInfo($"{Name} {Version} loaded. Press {Settings.OpenKey.Value} (or /) in a multiplayer lobby to chat.");
        }
        public override bool Unload()
        {
            if (host != null)
            {
                host.SetActive(false);
                UnityEngine.Object.DestroyImmediate(host);
                host = null;
            }
            inputHooks?.UnpatchSelf();
            voiceHooks?.UnpatchSelf();
            EmoteLoader.Stop();
            TtsService.Default.CancelAll();
            TtsService.Default.Dispose();
            Instance = null;
            Mutes = null;
            return true;
        }
    }
}
