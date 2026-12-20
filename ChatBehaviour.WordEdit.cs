using Il2CppInterop.Runtime.Attributes;
using UnityEngine;
using UnityEngine.InputSystem;

namespace TextChat
{
    // Ctrl+Backspace / Ctrl+Delete: word-unit deletion in the chat input.
    //
    // A plain Backspace/Delete still deletes one character (the field's native behaviour). When Ctrl is held, we
    // delete the whole word in the pressed direction instead — plus the run of whitespace before it (Backspace) or
    // after it (Delete). If the caret is not on a word character, the run of non-word characters in that direction
    // goes instead (punctuation and whitespace alike): the comma after hello, or both marks of hello!!.
    // If text is selected (drag-select, double-click, Ctrl+A), the selection is deleted instead of a word and the
    // caret collapses to the selection start — the same as every normal editor. The edit rewrites the text through
    // SetInput, the same path every other programmatic edit in this class uses.
    //
    // The field's native one-character delete does not stack on top of ours: while the chat is open, InputGuard
    // hides every key read from the game's own input path (legacy Input class and Input-System button getters), so
    // on the frames we act the input module never sees the Backspace / Delete press and the field's native handler
    // never fires; Text Chat's own reads (OwnCode) are exempt and see the real state. (See InputGuard.)
    // Surrogate pairs are never split: a caret or selection boundary landing between a pair's two halves is snapped
    // before the pair, and every walk below steps in whole UTF-16 units (UnitLen / UnitStart).
    public partial class ChatBehaviour
    {
        [HideFromIl2Cpp]
        private void HandleWordDelete()
        {
            if (input == null) return;
            var kb = Keyboard.current;
            if (kb == null) return;
            if (!(kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed)) return;

            bool back = kb.backspaceKey.wasPressedThisFrame;
            if (!back && !kb.deleteKey.wasPressedThisFrame) return;

            string t = input.text ?? "";

            // An active selection (e.g. after Ctrl+A) is deleted instead of a word.
            if (TryDeleteSelection(t)) return;

            int caret = Mathf.Clamp(input.caretPosition, 0, t.Length);
            if (!SafeBoundary(t, caret)) caret--;   // never sit between the two halves of a surrogate pair
            int start = caret, end = caret;

            if (back)
            {
                while (start > 0 && IsWordCh(t, UnitStart(t, start - 1))) start = UnitStart(t, start - 1);            // the word the caret sits on
                if (start == caret)
                    while (start > 0 && !IsWordCh(t, UnitStart(t, start - 1))) start = UnitStart(t, start - 1);      // not on a word: its run of non-word chars
                else
                    while (start > 0 && char.IsWhiteSpace(t[start - 1])) start--;                                     // then the whitespace run before the word
            }
            else
            {
                while (end < t.Length && IsWordCh(t, end)) end += UnitLen(t, end);                                    // the word the caret sits on
                if (end == caret)
                    while (end < t.Length && !IsWordCh(t, end)) end += UnitLen(t, end);                               // not on a word: its run of non-word chars
                else
                    while (end < t.Length && char.IsWhiteSpace(t[end])) end++;                                         // then the whitespace run after the word
            }

            if (start == end) return;   // caret at the edge with nothing to delete in that direction

            SetInput(t.Substring(0, start) + t.Substring(end), start);
        }

        // If the field has an active selection (anchor != focus), deletes that range and collapses the caret to
        // the selection start. Returns false when there is no selection (or the probe fails), so the word walk
        // above still runs. selectionAnchorPosition / selectionFocusPosition are public on this TMP build
        // (verified in the interop export); the try/catch is only insurance against a runtime throw.
        [HideFromIl2Cpp]
        private bool TryDeleteSelection(string t)
        {
            try
            {
                int a = input.selectionAnchorPosition;
                int f = input.selectionFocusPosition;
                if (a == f) return false;   // no selection — normal word delete
                int lo = Mathf.Clamp(Mathf.Min(a, f), 0, t.Length);
                int hi = Mathf.Clamp(Mathf.Max(a, f), 0, t.Length);
                if (!SafeBoundary(t, lo)) lo--;   // never split a surrogate pair
                if (!SafeBoundary(t, hi)) hi--;
                if (lo == hi) return false;
                SetInput(t.Substring(0, lo) + t.Substring(hi), lo);
                try { input.selectionAnchorPosition = lo; input.selectionFocusPosition = lo; } catch { }
                return true;
            }
            catch { return false; }
        }

        // Same word characters TextRules uses (letters, digits, underscore), but pair-aware: a surrogate pair is
        // judged as its full code point, so supplementary letters (e.g. CJK extension) count as word characters,
        // and a lone unpaired surrogate never does.
        [HideFromIl2Cpp]
        private static bool IsWordCh(string t, int i)
        {
            char c = t[i];
            if (char.IsHighSurrogate(c) && i + 1 < t.Length && char.IsLowSurrogate(t[i + 1]))
                return IsSuppWordCp(char.ConvertToUtf32(c, t[i + 1]));
            return char.IsLetterOrDigit(c) || c == '_';
        }

        // Word characters in the supplementary plane (code points above 0xFFFF). This reference set's char surface
        // has only the char overloads (no int code-point overloads), so the realistic chat case - CJK ideographs in
        // the extension planes - is classified explicitly, and everything else (emoji, symbols) counts as non-word,
        // which is exactly the legacy per-unit behaviour for those and can never split a pair.
        [HideFromIl2Cpp]
        private static bool IsSuppWordCp(int cp)
        {
            if (cp >= 0x20000 && cp <= 0x2A6DF) return true;   // CJK Unified Ideographs Extension B
            if (cp >= 0x2B740 && cp <= 0x2EBEF) return true;   // CJK Unified Ideographs Extensions C-E
            if (cp >= 0x2F800 && cp <= 0x2FA1F) return true;   // CJK Compatibility Ideographs Supplement
            if (cp >= 0x30000 && cp <= 0x362DF) return true;   // CJK Unified Ideographs Extensions F-I
            return false;
        }

        // Size in UTF-16 code units of the unit starting at i (a surrogate pair is one unit of two).
        [HideFromIl2Cpp]
        private static int UnitLen(string t, int i)
        {
            char c = t[i];
            return char.IsHighSurrogate(c) && i + 1 < t.Length && char.IsLowSurrogate(t[i + 1]) ? 2 : 1;
        }

        // First index of the unit containing j (j - 1 when j is a pair's low half; j itself otherwise).
        [HideFromIl2Cpp]
        private static int UnitStart(string t, int j)
        {
            return char.IsLowSurrogate(t[j]) && j > 0 && char.IsHighSurrogate(t[j - 1]) ? j - 1 : j;
        }

        // Whether i is a boundary that does not fall between the two halves of a surrogate pair.
        [HideFromIl2Cpp]
        private static bool SafeBoundary(string t, int i)
        {
            return !(i > 0 && i < t.Length && char.IsHighSurrogate(t[i - 1]) && char.IsLowSurrogate(t[i]));
        }
    }
}
