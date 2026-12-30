using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace TextChat
{
    /// <summary>
    /// While you type in the chat, every OTHER mod (and the game) is told that no key / button is pressed, and that
    /// axes are at zero. This is done by patching Unity's own input-reading functions, so it works for any mod that
    /// reads input through them, with no code in those mods and no list of mods.
    ///
    ///  - Keyboard / buttons / axes: hidden for as long as the chat is open (plus two frames after it closes).
    ///  - Mouse buttons: hidden only while the pointer is over the chat (or you are dragging inside it).
    ///  - Text Chat's own reads are exempt (OwnCode), and typing itself uses a different path (key events), untouched.
    ///  - Unity's older on-screen GUI (OnGUI / Event.current) is deliberately left alone.
    /// The patches change nothing at all when the chat is closed. Any patch that fails to apply is skipped and logged.
    /// </summary>
    internal static class InputGuard
    {
        // ---- state, written by ChatBehaviour every frame ----
        public static bool Active;           // typing (or just closed)
        public static bool MouseBlock;       // typing and the pointer is over the chat / a drag started in it
        public static bool OwnCode;          // true while Text Chat itself is reading input
        public static bool LegacyUiModule;   // the game's UI uses the old Input class for clicks: never hide legacy mouse buttons

        // key filters: legacy Input keys, Input System controls, and the same two for the mouse
        public static readonly KeyFilter LegacyKeys = new KeyFilter();
        public static readonly KeyFilter ControlKeys = new KeyFilter();
        public static readonly KeyFilter LegacyMouse = new KeyFilter();
        public static readonly KeyFilter ControlMouse = new KeyFilter();

        private static int Frame => Time.frameCount;

        // Drops latches that nothing has asked about for a while. Called by the plugin a few times a second.
        public static void Sweep()
        {
            int f = Frame;
            LegacyKeys.Sweep(f); ControlKeys.Sweep(f); LegacyMouse.Sweep(f); ControlMouse.Sweep(f);
        }

        /// <summary>
        /// Unload (mod menu): drop all the per-generation state. The patches themselves are removed by the
        /// plugin via Harmony.UnpatchSelf, so a reload behaves exactly like a fresh install.
        /// </summary>
        public static void Reset()
        {
            Active = false; MouseBlock = false; OwnCode = false; LegacyUiModule = false;
            LegacyKeys.Clear(); ControlKeys.Clear(); LegacyMouse.Clear(); ControlMouse.Clear();
        }

        // =====================================================================
        //  Installing the patches
        // =====================================================================

        public static string Install(Harmony harmony)
        {
            int ok = 0, failed = 0;

            Action<MethodBase, string> patch = (m, post) =>
            {
                if (m == null) return;
                try
                {
                    var postfix = typeof(InputGuard).GetMethod(post, BindingFlags.Static | BindingFlags.NonPublic);
                    harmony.Patch(m, postfix: new HarmonyMethod(postfix));
                    ok++;
                }
                catch (Exception e)
                {
                    failed++;
                    try { Plugin.Instance.Log.LogWarning("[InputGuard] could not patch " + m.DeclaringType + "." + m.Name + ": " + e.Message); } catch { }
                }
            };

            // ---- the old UnityEngine.Input class ----
            foreach (var m in typeof(Input).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                var ps = m.GetParameters();
                bool keyCode = ps.Length == 1 && ps[0].ParameterType == typeof(KeyCode);

                switch (m.Name)
                {
                    case "GetKey":      patch(m, keyCode ? nameof(LegacyKeyHeld) : nameof(HideBool)); break;
                    case "GetKeyDown":  patch(m, keyCode ? nameof(LegacyKeyDown) : nameof(HideBool)); break;
                    case "GetKeyUp":    patch(m, keyCode ? nameof(LegacyKeyUp) : nameof(HideBool)); break;
                    case "GetButton":
                    case "GetButtonDown":
                    case "GetButtonUp":
                    case "get_anyKey":
                    case "get_anyKeyDown": patch(m, nameof(HideBool)); break;
                    case "GetAxis":
                    case "GetAxisRaw":     patch(m, nameof(HideAxis)); break;
                    case "GetMouseButton":     patch(m, nameof(LegacyMouseHeld)); break;
                    case "GetMouseButtonDown": patch(m, nameof(LegacyMouseDown)); break;
                    case "GetMouseButtonUp":   patch(m, nameof(LegacyMouseUp)); break;
                }
            }

            // ---- Input System buttons (keyboard keys, gamepad / mouse buttons) ----
            foreach (var m in typeof(ButtonControl).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.GetParameters().Length != 0) continue;
                switch (m.Name)
                {
                    case "get_isPressed":            patch(m, nameof(ControlHeld)); break;
                    case "get_wasPressedThisFrame":  patch(m, nameof(ControlDown)); break;
                    case "get_wasReleasedThisFrame": patch(m, nameof(ControlUp)); break;
                }
            }

            return "input guard: " + ok + " patch(es) applied" + (failed > 0 ? ", " + failed + " skipped" : "");
        }

        // =====================================================================
        //  Patches (all postfixes: the real function runs first, we only adjust what it returns)
        // =====================================================================

        // --- legacy keyboard ---
        private static void LegacyKeyHeld(KeyCode __0, ref bool __result)
        {
            if (OwnCode) return;
            try { __result = LegacyKeys.Held((long)(int)__0, __result, Active, Frame); } catch { }
        }

        private static void LegacyKeyDown(KeyCode __0, ref bool __result)
        {
            if (OwnCode) return;
            try { __result = LegacyKeys.Down((long)(int)__0, __result, Active, Frame); } catch { }
        }

        private static void LegacyKeyUp(KeyCode __0, ref bool __result)
        {
            if (OwnCode) return;
            try { __result = LegacyKeys.Up((long)(int)__0, __result, Active, Frame); } catch { }
        }

        // named buttons, string keys, "any key": simply hidden while typing
        private static void HideBool(ref bool __result)
        {
            if (!OwnCode && Active) __result = false;
        }

        private static void HideAxis(ref float __result)
        {
            if (!OwnCode && Active) __result = 0f;
        }

        // --- legacy mouse (only over the chat) ---
        private static void LegacyMouseHeld(int __0, ref bool __result)
        {
            if (OwnCode || LegacyUiModule) return;
            try { __result = LegacyMouse.Held(__0, __result, MouseBlock, Frame); } catch { }
        }

        private static void LegacyMouseDown(int __0, ref bool __result)
        {
            if (OwnCode || LegacyUiModule) return;
            try { __result = LegacyMouse.Down(__0, __result, MouseBlock, Frame); } catch { }
        }

        private static void LegacyMouseUp(int __0, ref bool __result)
        {
            if (OwnCode || LegacyUiModule) return;
            try { __result = LegacyMouse.Up(__0, __result, MouseBlock, Frame); } catch { }
        }

        // --- Input System buttons ---
        private static bool Idle() => !Active && !MouseBlock && ControlKeys.Count == 0 && ControlMouse.Count == 0;

        private static bool IsMouse(ButtonControl c)
        {
            var dev = c.device;
            var cur = Mouse.current;
            return dev != null && cur != null && dev.Pointer == cur.Pointer;
        }

        private static void ControlHeld(ButtonControl __instance, ref bool __result)
        {
            if (OwnCode || Idle()) return;
            try
            {
                long k = __instance.Pointer.ToInt64();
                __result = IsMouse(__instance) ? ControlMouse.Held(k, __result, MouseBlock, Frame)
                                               : ControlKeys.Held(k, __result, Active, Frame);
            }
            catch { }
        }

        private static void ControlDown(ButtonControl __instance, ref bool __result)
        {
            if (OwnCode || Idle()) return;
            try
            {
                long k = __instance.Pointer.ToInt64();
                __result = IsMouse(__instance) ? ControlMouse.Down(k, __result, MouseBlock, Frame)
                                               : ControlKeys.Down(k, __result, Active, Frame);
            }
            catch { }
        }

        private static void ControlUp(ButtonControl __instance, ref bool __result)
        {
            if (OwnCode || Idle()) return;
            try
            {
                long k = __instance.Pointer.ToInt64();
                __result = IsMouse(__instance) ? ControlMouse.Up(k, __result, MouseBlock, Frame)
                                               : ControlKeys.Up(k, __result, Active, Frame);
            }
            catch { }
        }

    }
}
