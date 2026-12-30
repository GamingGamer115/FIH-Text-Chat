using System;
using System.Collections.Generic;
using UnityEngine.InputSystem;

namespace TextChat
{
    /// <summary>Turns text like "t", "esc" or "/" into an Input System key, for the OpenKey / SendKey settings.</summary>
    internal static class KeyUtil
    {
        private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "esc", "Escape" }, { "return", "Enter" }, { "/", "Slash" }, { "\\", "Backslash" }, { "`", "Backquote" },
            { "-", "Minus" }, { "=", "Equals" }, { ".", "Period" }, { ",", "Comma" }, { ";", "Semicolon" }, { "'", "Quote" },
            { "[", "LeftBracket" }, { "]", "RightBracket" }, { "space", "Space" }, { "ctrl", "LeftCtrl" }, { "shift", "LeftShift" }, { "alt", "LeftAlt" }
        };

        public static bool TryParse(string raw, out Key key, out string canonical)
        {
            key = Key.None;
            canonical = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string s = raw.Trim();
            string mapped;
            if (Aliases.TryGetValue(s, out mapped)) s = mapped;
            else if (s.Length == 1 && char.IsDigit(s[0])) s = "Digit" + s;

            if (long.TryParse(s, out _)) return false;                   // don't accept raw enum numbers
            if (!Enum.TryParse(s, true, out Key k)) return false;
            if (!Enum.IsDefined(typeof(Key), k)) return false;
            if (k == Key.None || k == Key.IMESelected) return false;

            key = k;
            canonical = k.ToString();
            return true;
        }

        // Either Shift key down (Enter sends, Shift+Enter inserts a newline).
        public static bool ShiftHeld(Keyboard kb)
        {
            if (kb == null) return false;
            try { return kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed; }
            catch { return false; }
        }

        // Name of the keyboard control for a key, e.g. Enter -> "enter", LeftCtrl -> "leftCtrl", Digit1 -> "1".
        public static string ControlName(string canonicalKeyName)
        {
            if (string.IsNullOrEmpty(canonicalKeyName)) return "";
            if (canonicalKeyName.StartsWith("Digit", StringComparison.Ordinal) && canonicalKeyName.Length == 6)
                return "digit" + canonicalKeyName.Substring(5);
            return char.ToLowerInvariant(canonicalKeyName[0]) + canonicalKeyName.Substring(1);
        }
    }
}
