using System;
using System.Collections.Generic;
using System.Text;
using Il2CppInterop.Runtime.Attributes;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace TextChat
{
    // Everything the mouse does in the open chat: scroll bar, drag-to-select + Ctrl+C, clickable links with a warning,
    // plus the Minecraft-style history of what you sent (Up / Down in an empty box).
    public partial class ChatBehaviour
    {
        private const float DialogW = 440f;
        private const float DialogMinH = 220f;
        private const int InputHistoryMax = 100;

        // ---------- selection ----------
        private Entry selAnchorE, selFocusE;
        private int selAnchorC, selFocusC;
        private bool hasSel;          // a real (dragged) selection exists
        private bool selecting;       // mouse button is down after a press inside the history
        private bool dragMoved;
        private Vector2 pressMp;
        private string pressUrl;
        private bool pressEmote;      // the press landed on an emote image: the name is selected, so keep it on release
        private float copyFlashUntil;

        // ---------- link warning dialog ----------
        private GameObject dialogGo;
        private RectTransform dialogRt;
        private float dialogH = DialogMinH;
        private TextMeshProUGUI dialogText;
        private Image dialogOpenImg, dialogCancelImg;
        private bool dialogOpen;
        private string dialogUrl;

        // ---------- sent-message history (Up / Down) ----------
        private readonly List<string> inputHistory = new List<string>();
        private int histIndex = -1;
        private string histShown = "";
        // Typed text saved before entering history recall (Discord-style): Down past the newest
        // entry restores it instead of an empty box.
        private bool hasDraft;
        private string draftText = "";
        private int draftCaret;

        // =====================================================================
        //  Mouse
        // =====================================================================

        [HideFromIl2Cpp]
        private void UpdateMouse()
        {
            var mouse = Mouse.current;
            if (mouse == null) return;

            bool pressed = mouse.leftButton.wasPressedThisFrame;
            bool held = mouse.leftButton.isPressed;
            bool released = mouse.leftButton.wasReleasedThisFrame;
            if (pressed) refocusAtFrame = Time.frameCount + 1; // clicking can steal focus from the box

            float s = Scale();
            Vector2 mp = mouse.position.ReadValue();
            PanelScreenRect(out float left, out float bottom, out float right, out float top);
            float px = (mp.x - left) / s;                       // mouse in panel units
            float py = (mp.y - bottom) / s;
            float vx = px;                                      // ...and relative to the history viewport
            float vy = py - (curBarH + Gap);
            bool hoverPanel = mp.x >= left && mp.x <= right && mp.y >= bottom && mp.y <= top;

            if (dialogOpen) { UpdateDialogMouse(pressed, px, py); return; }

            // ---- mouse wheel: over the input bar (while typing) scroll the input text; otherwise the history ----
            if (hoverPanel)
            {
                float dy = mouse.scroll.ReadValue().y;
                if (Mathf.Abs(dy) > 0.001f)
                {
                    if (Mathf.Abs(dy) >= 10f) dy /= 120f; // Windows reports 120 per notch
                    if (typing && py >= 0f && py <= curBarH)
                    {
                        if (multiLine)
                            targetInputScroll -= dy * WheelPixels; // wheel up = earlier lines (matches the history convention); clamped by UpdateInputScroll this frame
                        // single-line (MultiLineInput off): the bar has nothing to scroll — ignore the wheel
                        // here (do NOT fall through to history: that is reserved for the viewport)
                    }
                    else
                        targetScroll += dy * WheelPixels;
                }
            }

            // ---- scroll bar ----
            hoverBar = false;
            bool overTrack = false;
            if (lastMaxScroll > 0.5f)
            {
                float ty = vy - TrackPadV;                       // position along the track, from its bottom
                float trackH = ViewportH - 2f * TrackPadV;
                float handleH = HandleHeight(trackH, lastTotal);
                float travel = Mathf.Max(0f, trackH - handleH);
                float handleBottom = Mathf.Clamp01(scroll / lastMaxScroll) * travel;

                overTrack = vx >= TrackX - 8f && vx <= TrackX + TrackW + 8f && ty >= -4f && ty <= trackH + 4f;
                hoverBar = overTrack;

                if (pressed && overTrack)
                {
                    draggingBar = true;
                    dragOffset = (ty >= handleBottom && ty <= handleBottom + handleH) ? ty - handleBottom : handleH * 0.5f;
                }

                if (draggingBar)
                {
                    if (held)
                    {
                        float r = travel > 0.01f ? Mathf.Clamp01((ty - dragOffset) / travel) : 0f;
                        scroll = targetScroll = r * lastMaxScroll; // 1:1 drag — no glide
                    }
                    else draggingBar = false;
                }
            }
            else draggingBar = false;

            // ---- input-bar scroll bar (right-edge strip of the bar; only while typing) ----
            // Mirrors the history bar, but the handle is measured from the track TOP (inputScroll
            // is distance from the content top, so 0 = handle at top).
            hoverInputBar = false;
            if (typing && lastInputMaxScroll > 0.5f && py >= 0f && py <= curBarH)
            {
                float iTrackH = curBarH - 2f * InputTrackPad;
                float iAreaH = Mathf.Max(1f, lastInputContentH - lastInputMaxScroll);
                float iHandleH = iTrackH * iAreaH / Mathf.Max(lastInputContentH, 1f);
                if (iHandleH < 28f) iHandleH = 28f;
                if (iHandleH > iTrackH) iHandleH = iTrackH;
                float iTravel = Mathf.Max(0f, iTrackH - iHandleH);
                float tt = py - InputTrackPad;                                  // along the track, from its bottom
                float tu = iTrackH - tt;                                        // ...from its top
                float handleTop = Mathf.Clamp01(inputScroll / lastInputMaxScroll) * iTravel;

                bool overITrack = vx >= InputTrackX - 8f && vx <= InputTrackX + TrackW + 8f && tt >= -4f && tt <= iTrackH + 4f;
                hoverInputBar = overITrack;

                if (pressed && overITrack)
                {
                    draggingInputBar = true;
                    inputDragOffset = (tu >= handleTop && tu <= handleTop + iHandleH) ? tu - handleTop : iHandleH * 0.5f;
                }

                if (draggingInputBar)
                {
                    if (held)
                    {
                        float r = iTravel > 0.01f ? Mathf.Clamp01((tu - inputDragOffset) / iTravel) : 0f;
                        float v = r * lastInputMaxScroll;
                        inputScroll = targetInputScroll = v; // 1:1 drag — no glide
                    }
                    else draggingInputBar = false;
                }
            }
            else draggingInputBar = false;

            // ---- select text / click links ----
            bool inViewport = vx >= 0f && vx <= PanelWidth && vy >= 0f && vy <= ViewportH;

            if (pressed)
            {
                ClearSelection();
                selecting = false;
                pressUrl = null;
                pressEmote = false;

                if (inViewport && !overTrack && !draggingBar)
                {
                    Entry e; int c, elen; PoolLine pl;
                    if (PickChar(mp, vx, vy, false, out e, out c, out pl, out elen))
                    {
                        selAnchorE = selFocusE = e;
                        selAnchorC = c;
                        selFocusC = elen > 0 ? c + elen - 1 : c;   // a press on an emote selects its whole name
                        selecting = true;
                        dragMoved = false;
                        pressMp = mp;
                        pressEmote = elen > 0;
                        pressUrl = LinkAt(pl, mp);
                        if (pressEmote) hasSel = true;              // a click is a selection, not a clear
                    }
                }
            }
            else if (selecting && held)
            {
                if (!dragMoved && (mp - pressMp).sqrMagnitude > 25f) { dragMoved = true; hasSel = true; }
                if (dragMoved)
                {
                    Entry e; int c, elen; PoolLine pl;
                    if (PickChar(mp, vx, vy, true, out e, out c, out pl, out elen))
                    {
                        selFocusE = e;
                        if (elen > 0)
                        {
                            // Emote under the cursor: the boundary snaps to a name edge — expanding past it
                            // (reading order) includes the whole name, stopping before it excludes it.
                            int ia = EntryIndex(selAnchorE);
                            int i = EntryIndex(e);
                            bool past = ia >= 0 && (i > ia || (i == ia && c >= selAnchorC));
                            selFocusC = past ? c + elen - 1 : c;
                        }
                        else selFocusC = c;
                    }

                    // drag past the top / bottom edge to keep scrolling
                    float dt = Time.unscaledDeltaTime;
                    if (vy > ViewportH - 12f) targetScroll += 500f * dt;
                    else if (vy < 12f) targetScroll -= 500f * dt;
                }
            }

            if (released && selecting)
            {
                selecting = false;
                bool emotePress = pressEmote;
                pressEmote = false;
                if (!dragMoved && !emotePress)   // an emote click selects its name — a release without a drag must keep it
                {
                    hasSel = false;
                    selAnchorE = selFocusE = null;
                    if (pressUrl != null) { string u = pressUrl; pressUrl = null; RequestOpenLink(u); }
                }
            }

            scroll = Mathf.Clamp(scroll, 0f, lastMaxScroll);
            targetScroll = Mathf.Clamp(targetScroll, 0f, lastMaxScroll);
        }

        // Finds the history line (and the character in it) under the mouse. On a line with inline
        // emotes an emote IMAGE is a hit target too: then `ch` is the emote NAME's visible start
        // index and `emoteLen` its length (> 0); on a text hit `emoteLen == 0`.
        [HideFromIl2Cpp]
        private bool PickChar(Vector2 mp, float vx, float vy, bool allowOutside, out Entry entry, out int ch, out PoolLine line, out int emoteLen)
        {
            entry = null; ch = 0; line = null; emoteLen = 0;

            PoolLine best = null;
            float bestD = float.MaxValue;
            foreach (var pl in pool)
            {
                if (!pl.Active || pl.Shown == null) continue;
                float y0 = pl.Rt.anchoredPosition.y, y1 = y0 + pl.Shown.Height;
                float d = vy < y0 ? y0 - vy : (vy > y1 ? vy - y1 : 0f);
                if (d < bestD) { bestD = d; best = pl; }
            }
            if (best == null) return false;
            if (!allowOutside && (bestD > 0f || vx < LineX || vx > LineX + LineWidth)) return false;

            var e = best.Shown;
            Vector3 wp = new Vector3(mp.x, mp.y, 0f);

            // The timestamp is its own pickable position: `ch = -1`, before body char 0. The zone is
            // EXACTLY the stamp's extent — up to the body's left edge (2f margin + measured StampW +
            // the IconInset gap; icon lines' body starts further right still). Not Max(40f, StampW):
            // the stamp's layout rect is 40f wide, wider than a small measured stamp, and that zone
            // swallowed the first body char (the username's first letter became unselectable).
            // -1 sorts before 0 under ComputeSelection's (entry, char) ordering, so the anchor/focus
            // comparisons and the emote-snap `past` check keep working unchanged.
            if (e.Stamp != null && e.Stamp.Length > 0 && vx < LineX + 2f + e.StampW + IconInset)
            {
                entry = e;
                ch = -1;
                line = best;
                return true;
            }

            if (e.Seg != null)
            {
                // Inline layout: the text runs live in their own TMPs and the emotes in image
                // cells. The nearest feature (a text character or an emote center) wins; `ch`
                // is a global body index — the slots' VisLens sum to the body's plain length.
                int p = 0;
                int hitIdx = -1;
                float fd = float.MaxValue;
                int bestEmote = 0;
                for (int i = 0; i < e.Seg.Items.Count; i++)
                {
                    var it = e.Seg.Items[i];
                    float d;
                    int idx, len;
                    if (it.Kind == 0)
                    {
                        var t = best.SegTexts[it.Ref];
                        int ti = TMP_TextUtilities.FindNearestCharacter(t, wp, null, false);
                        d = CharDist(t, ti, wp);
                        idx = p + ti;
                        len = 0;
                    }
                    else
                    {
                        // cell pivot is (0,0.5), so local (0,0) is the image center
                        d = (best.EmoteCells[it.Ref].rectTransform.TransformPoint(Vector3.zero) - wp).magnitude;
                        idx = p;
                        len = it.VisLen;
                    }
                    if (d < fd) { fd = d; hitIdx = idx; bestEmote = len; }
                    p += it.VisLen;
                }
                if (hitIdx < 0) return false;
                entry = e;
                ch = hitIdx;
                emoteLen = bestEmote;
                line = best;
                return true;
            }

            // Icon lines render in TWO TMPs: the head (line 1) in Text and the tail (lines 2+)
            // in TailText. The nearest character wins across both; `ch` is a global body index
            // (head-local, or HeadPlainLen + tail-local) that maps 1:1 onto the visible body text.
            int gi = TMP_TextUtilities.FindNearestCharacter(best.Text, wp, null, false);
            float gd = CharDist(best.Text, gi, wp);
            int bestIdx = gi;

            if (e.Head != null)
            {
                int ti = TMP_TextUtilities.FindNearestCharacter(best.TailText, wp, null, false);
                float td = CharDist(best.TailText, ti, wp);
                if (ti >= 0 && td < gd) bestIdx = e.HeadPlainLen + ti;
            }

            if (bestIdx < 0) return false;
            entry = e;
            ch = bestIdx;
            line = best;
            return true;
        }

        // Distance from a world point to a character's origin (TMP origins are bottom-left local).
        [HideFromIl2Cpp]
        private static float CharDist(TextMeshProUGUI tmp, int idx, Vector3 wp)
        {
            var info = tmp.textInfo;
            if (idx < 0 || idx >= info.characterInfo.Length) return float.MaxValue;
            Vector3 p = tmp.transform.TransformPoint(new Vector3(info.characterInfo[idx].origin, 0f));
            return (p - wp).magnitude;
        }

        [HideFromIl2Cpp]
        private string LinkAt(PoolLine pl, Vector2 mp)
        {
            var e = pl.Shown;
            var urls = e != null ? e.Urls : null;
            if (urls == null || urls.Count == 0) return null;

            Vector3 wp = new Vector3(mp.x, mp.y, 0f);
            if (e.Seg != null)
            {
                // Inline layout: the text runs live in their own TMPs (Text/TailText are disabled
                // and hold STALE textInfo) — search each text slot, first hit wins.
                for (int i = 0; i < e.Seg.Items.Count; i++)
                {
                    var it = e.Seg.Items[i];
                    if (it.Kind != 0) continue;
                    string u = LinkIn(pl.SegTexts[it.Ref], wp, urls);
                    if (u != null) return u;
                }
                return null;
            }

            // A link never straddles the head/tail split (no spaces in URLs), so search each TMP.
            string url = LinkIn(pl.Text, wp, urls);
            if (url == null) url = LinkIn(pl.TailText, wp, urls);
            return url;
        }

        [HideFromIl2Cpp]
        private static string LinkIn(TextMeshProUGUI tmp, Vector3 wp, List<string> urls)
        {
            if (tmp == null) return null;
            int li = TMP_TextUtilities.FindIntersectingLink(tmp, wp, null);
            if (li < 0) return null;

            string id = tmp.textInfo.linkInfo[li].GetLinkID();
            int k;
            return int.TryParse(id, out k) && k >= 0 && k < urls.Count ? urls[k] : null;
        }

        // =====================================================================
        //  Selection data, copy, highlight rectangles
        // =====================================================================

        [HideFromIl2Cpp]
        private void ClearSelection()
        {
            hasSel = false;
            selAnchorE = selFocusE = null;
            selecting = false;
        }

        // Entry indexes and character indexes of the selection, ordered start -> end.
        [HideFromIl2Cpp]
        private bool ComputeSelection(out int si, out int sc, out int ei, out int ec)
        {
            si = sc = ei = ec = 0;
            if (!hasSel || selAnchorE == null || selFocusE == null) return false;

            int ia = EntryIndex(selAnchorE), ifo = EntryIndex(selFocusE);
            if (ia < 0 || ifo < 0) { ClearSelection(); return false; }   // the lines were trimmed away

            if (ia < ifo || (ia == ifo && selAnchorC <= selFocusC)) { si = ia; sc = selAnchorC; ei = ifo; ec = selFocusC; }
            else { si = ifo; sc = selFocusC; ei = ia; ec = selAnchorC; }
            return true;
        }

        // UTF-16 offset of every character (code point) of the visible text: emoji count as one, like TextMeshPro.
        [HideFromIl2Cpp]
        private static int[] Offsets(Entry e)
        {
            if (e.CpOffsets != null) return e.CpOffsets;
            var list = new List<int>(e.Plain.Length);
            for (int i = 0; i < e.Plain.Length; i++)
            {
                list.Add(i);
                if (char.IsHighSurrogate(e.Plain[i]) && i + 1 < e.Plain.Length && char.IsLowSurrogate(e.Plain[i + 1])) i++;
            }
            e.CpOffsets = list.ToArray();
            return e.CpOffsets;
        }

        [HideFromIl2Cpp]
        private string SelectedText()
        {
            int si, sc, ei, ec;
            if (!ComputeSelection(out si, out sc, out ei, out ec)) return "";

            var sb = new StringBuilder();
            for (int i = si; i <= ei; i++)
            {
                var e = entries[i];
                int[] offs = Offsets(e);
                if (offs.Length == 0) continue;

                // Rendered indices (sc/ec) map 1:1 onto the visible body text: the head/tail split
                // preserves character order and rich tags render no visible glyphs. The stamp lives
                // in a separate child TMP but IS part of e.Plain, so offset by its VISIBLE length —
                // e.Stamp is the rich string (<color name="...">[hh:mm]</color> , ~30 chars) while the
                // visible stamp is "[hh:mm] " (8 chars).
                int stampLen = (e.Stamp != null && e.Stamp.Length > 0) ? GlyphLen(TextRules.StripTags(e.Stamp)) : 0;
                // ONLY a drag anchored ON the timestamp (sc == -1) includes it: plain index 0 is
                // the start of the visible stamp text. Starting at the first body char (sc == 0)
                // copies FROM the first body char — the stamp is its own pickable position, not
                // part of char 0's selection. ec == -1 (a drag ending on a later line's stamp)
                // stops before that line's body: stampLen + (-1) = stampLen - 1. Non-start lines
                // (a == 0) are covered in full and keep the stamp.
                int a = i == si ? (sc <= -1 ? 0 : Mathf.Clamp(stampLen + sc, 0, offs.Length - 1)) : 0;
                int b = i == ei ? Mathf.Clamp(stampLen + ec, a, offs.Length - 1) : offs.Length - 1;

                int start = offs[a];
                int end = b + 1 < offs.Length ? offs[b + 1] : e.Plain.Length;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(e.Plain, start, end - start);
            }
            return sb.ToString();
        }

        // Ctrl+C. Runs in LateUpdate so it lands after the typing box handled its own copy.
        [HideFromIl2Cpp]
        private void HandleCopy()
        {
            if (!hasSel) return;
            var kb = Keyboard.current;
            if (kb == null) return;
            if (!kb.cKey.wasPressedThisFrame || !(kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed)) return;

            string text = SelectedText();
            if (text.Length == 0) return;
            try
            {
                GUIUtility.systemCopyBuffer = text;
                copyFlashUntil = Time.unscaledTime + 0.35f;
                Dbg("copied " + text.Length + " chars");
            }
            catch (Exception e) { LogOnce("Copy", e); }
        }

        // Draws the blue highlight on one visible line. `a..b` is the selected character range (inclusive),
        // in global body indexes: on icon lines the range is split at HeadPlainLen — head part into
        // BodyRt, tail part into TailRt (both use that rect's local character coords).
        [HideFromIl2Cpp]
        private void UpdateSelectionOverlay(PoolLine pl, bool selected, int a, int b)
        {
            int slot = 0;   // running slot: stamp + every body range allocate CONTIGUOUS slots -
                           // ShowSelRect reuses pl.SelRects[k], so two ranges starting at 0 clobber each other

            if (selected && pl.Fresh == 0)
            {
                var e = pl.Shown;

                // The timestamp lives in its own child TMP (pl.Ts) and is NOT part of the body ranges
                // above. a <= -1 means "this line's selection reaches its timestamp": the start line
                // only when the drag is anchored ON the stamp (sc == -1), and every non-start line
                // (the caller passes -1 for fully-covered lines) — exactly when SelectedText includes
                // the stamp in the copy, so highlight and copy agree on every line. a == 0 (start line
                // at the first body char) EXCLUDES it. The stamp is all-or-nothing, so one whole-area
                // rect is exact - drawn on the LINE rect (pl.Rt, pivot bottom-left like the Sel child
                // anchor), sized to the hit zone (up to the body's left edge). NOT per-character over
                // pl.Ts: Ts is pinned top-left (pivot (0,1)), so its pivot-origin characterInfo coords
                // would place the rect below the line, where the mask clips it (the 2026-12
                // no-highlight bug).
                if (e != null && a <= -1 && e.Stamp != null && e.Stamp.Length > 0)
                {
                    ShowSelRect(pl, slot, pl.Rt, 0f, 0f, 2f + e.StampW + IconInset, e.Height);
                    slot++;
                }

                // b < 0: the selection ends on this line's stamp — no body part to highlight here
                // (a is already clamped to 0 inside DrawSelRange, so -1 flows through safely).
                if (e != null && e.Seg != null && b >= 0)
                {
                    // Inline layout: one highlight per slot the range overlaps. Text slots take the
                    // usual character-rect pass (parented to their own TMP's rect); emote slots get
                    // a whole-slot rect on the line rect — the slot geometry is already computed.
                    int gi = 0;
                    for (int i = 0; i < e.Seg.Items.Count; i++)
                    {
                        var it = e.Seg.Items[i];
                        bool overlap = it.VisLen > 0 && a < gi + it.VisLen && b >= gi;
                        if (overlap)
                        {
                            if (it.Kind == 0)
                            {
                                var t = pl.SegTexts[it.Ref];
                                slot += DrawSelRange(pl, t, t.rectTransform, slot, a - gi, Math.Min(b, gi + it.VisLen - 1) - gi);
                            }
                            else
                            {
                                var row = e.Seg.Rows[it.Row];
                                ShowSelRect(pl, slot++, pl.Rt, it.X, e.Height - row.Top - row.H, it.W, row.H);
                            }
                        }
                        gi += it.VisLen;
                    }
                }
                else if (e != null && e.Head != null && b >= 0)
                {
                    int h = e.HeadPlainLen;
                    if (a < h) slot += DrawSelRange(pl, pl.Text, pl.BodyRt, slot, a, Math.Min(b, h - 1));
                    if (b >= h) slot += DrawSelRange(pl, pl.TailText, pl.TailRt, slot, Math.Max(a, h) - h, b - h);
                }
                else if (e != null && b >= 0)
                {
                    slot += DrawSelRange(pl, pl.Text, pl.BodyRt, slot, a, b);
                }
            }

            for (int k = slot; k < pl.SelRects.Count; k++)
                if (pl.SelRects[k].gameObject.activeSelf) pl.SelRects[k].gameObject.SetActive(false);
        }

        // One TMP's share of the highlight: merges consecutive selected characters into one rect per
        // rendered line, in the TMP's local coords, parented to parentRt. Slots start at baseSlot so
        // concurrent ranges on the same line never share a slot. Returns the slots used.
        [HideFromIl2Cpp]
        private int DrawSelRange(PoolLine pl, TextMeshProUGUI tmp, RectTransform parentRt, int baseSlot, int a, int b)
        {
            if (tmp == null) return 0;
            var ti = tmp.textInfo;
            int count = ti != null ? ti.characterCount : 0;
            if (count == 0) return 0;

            a = Mathf.Clamp(a, 0, count - 1);
            b = Mathf.Clamp(b, a, count - 1);

            int used = 0;
            int line = -1;
            float x0 = 0f, x1 = 0f, asc = 0f, desc = 0f;
            for (int i = a; i <= b + 1; i++)
            {
                bool end = i > b;
                TMP_CharacterInfo ci = default;
                if (!end) ci = ti.characterInfo[i];

                if (line >= 0 && (end || ci.lineNumber != line))
                {
                    ShowSelRect(pl, baseSlot + used++, parentRt, x0, desc, Mathf.Max(x1 - x0, 3f), asc - desc);
                    line = -1;
                }
                if (end) break;

                if (line < 0) { line = ci.lineNumber; x0 = ci.origin; x1 = ci.xAdvance; asc = ci.ascender; desc = ci.descender; }
                else
                {
                    if (ci.origin < x0) x0 = ci.origin;
                    if (ci.xAdvance > x1) x1 = ci.xAdvance;
                    if (ci.ascender > asc) asc = ci.ascender;
                    if (ci.descender < desc) desc = ci.descender;
                }
            }
            return used;
        }

        [HideFromIl2Cpp]
        private void ShowSelRect(PoolLine pl, int k, RectTransform parentRt, float x, float y, float w, float h)
        {
            if (k >= 256) return;  // safety cap; 256 covers the max slots/lines a 500-char message can hold
            while (pl.SelRects.Count <= k)
            {
                var rt = NewUi("Sel", parentRt);   // charInfo coords are local to the rect that holds this TMP
                rt.anchorMin = rt.anchorMax = rt.pivot = Vector2.zero;
                var img = rt.gameObject.AddComponent<Image>();
                img.raycastTarget = false;
                pl.SelRects.Add(rt);
                pl.SelImgs.Add(img);
            }

            var r = pl.SelRects[k];
            if (r.parent != parentRt) r.SetParent(parentRt, false);
            r.anchoredPosition = new Vector2(x, y);
            r.sizeDelta = new Vector2(w, h);
            pl.SelImgs[k].color = Time.unscaledTime < copyFlashUntil ? new Color(0.3f, 0.85f, 0.5f, 0.5f) : new Color(0.3f, 0.55f, 1f, 0.45f);
            if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
        }

        // =====================================================================
        //  Links: confirmation dialog
        // =====================================================================

        [HideFromIl2Cpp]
        private void RequestOpenLink(string url)
        {
            string clean, host;
            if (!TextRules.TryNormalizeUrl(url, out clean, out host))
            {
                AddLocal(LocalKind.Error, "That link doesn't look safe to open, so I didn't.");
                return;
            }

            if (!Settings.LinkWarning.Value) { OpenUrlNow(clean); return; }

            dialogUrl = clean;
            dialogOpen = true;
            draggingBar = false;
            ClearSelection();

            string shown = clean.Length > 70 ? clean.Substring(0, 69) + "\u2026" : clean;
            dialogText.text =
                "<b>Open this link in your browser?</b>\n" +
                "<color=#9AA0AA>Only open links from people you trust.</color>\n\n" +
                "<color=#6CB4FF>" + TextRules.Esc(host) + "</color>\n" +
                "<size=80%><color=#9AA0AA>" + TextRules.Esc(shown) + "</color></size>";

            // Size the box to its text: the text area ends above the buttons, so no line can run underneath them.
            float textH;
            try { textH = dialogText.GetPreferredValues(dialogText.text, DialogW - 40f, 0f).y; }
            catch { textH = 140f; }
            dialogH = Mathf.Clamp(textH + 106f, DialogMinH, ViewportH - 10f);
            dialogRt.sizeDelta = new Vector2(DialogW, dialogH);
            dialogRt.anchoredPosition = new Vector2((PanelWidth - DialogW) * 0.5f, curBarH + Gap + (ViewportH - dialogH) * 0.5f);

            try { input.DeactivateInputField(); } catch { }
            dialogGo.SetActive(true);
        }

        [HideFromIl2Cpp]
        private void CloseDialog(bool open)
        {
            if (!dialogOpen) return;
            dialogOpen = false;
            if (dialogGo != null) dialogGo.SetActive(false);

            string url = dialogUrl;
            dialogUrl = null;
            if (open && url != null) OpenUrlNow(url);

            refocusAtFrame = Time.frameCount + 1; // give the typing box focus back
        }

        [HideFromIl2Cpp]
        private void OpenUrlNow(string url)
        {
            try { Application.OpenURL(url); Dbg("opened " + url); }
            catch (Exception e)
            {
                LogOnce("OpenURL", e);
                AddLocal(LocalKind.Error, "Couldn't open the link.");
            }
        }

        // Enter / Y opens, Esc / N cancels.
        [HideFromIl2Cpp]
        private void HandleDialogKeys(Keyboard kb)
        {
            if (kb.escapeKey.wasPressedThisFrame || kb.nKey.wasPressedThisFrame) { CloseDialog(false); return; }
            if (kb.yKey.wasPressedThisFrame || kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame || Pressed(kb, Settings.SendKey.Value, "Enter"))
                CloseDialog(true);
        }

        [HideFromIl2Cpp]
        private void UpdateDialogMouse(bool pressed, float px, float py)
        {
            float dx = (PanelWidth - DialogW) * 0.5f;
            float dy = curBarH + Gap + (ViewportH - dialogH) * 0.5f;
            float lx = px - dx, ly = py - dy;

            bool overOpen = lx >= 30f && lx <= 210f && ly >= 18f && ly <= 64f;
            bool overCancel = lx >= 230f && lx <= 410f && ly >= 18f && ly <= 64f;

            dialogOpenImg.color = overOpen ? new Color(0.25f, 0.6f, 0.38f, 1f) : new Color(0.18f, 0.45f, 0.28f, 1f);
            dialogCancelImg.color = overCancel ? new Color(0.45f, 0.2f, 0.22f, 1f) : new Color(0.32f, 0.15f, 0.17f, 1f);

            if (!pressed) return;
            if (overOpen) CloseDialog(true);
            else if (overCancel) CloseDialog(false);
        }

        [HideFromIl2Cpp]
        private void BuildDialog(RectTransform panel)
        {
            var d = NewUi("LinkWarning", panel);
            d.anchorMin = d.anchorMax = d.pivot = Vector2.zero;
            dialogRt = d;
            dialogH = DialogMinH;
            d.sizeDelta = new Vector2(DialogW, dialogH);
            d.anchoredPosition = new Vector2((PanelWidth - DialogW) * 0.5f, curBarH + Gap + (ViewportH - dialogH) * 0.5f);

            var bg = d.gameObject.AddComponent<Image>();
            bg.sprite = roundedSprite;
            bg.type = Image.Type.Sliced;
            bg.raycastTarget = false;
            bg.color = new Color(0.06f, 0.06f, 0.09f, 1f);

            // above the suggestion popup and everything else
            var cv = d.gameObject.AddComponent<Canvas>();
            cv.overrideSorting = true;
            cv.sortingOrder = 5002;

            // text fills the space above the buttons (buttons occupy the bottom 84 units)
            var t = NewUi("Text", d);
            Stretch(t, 20f, 84f, 20f, 18f);
            dialogText = t.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(dialogText, 22f, TextAlignmentOptions.TopLeft, true);
            dialogText.color = Color.white;

            dialogOpenImg = MakeButton(d, "Open", "Open  (Enter)", 30f, new Color(0.18f, 0.45f, 0.28f, 1f));
            dialogCancelImg = MakeButton(d, "Cancel", "Cancel  (Esc)", 230f, new Color(0.32f, 0.15f, 0.17f, 1f));

            dialogGo = d.gameObject;
            dialogGo.SetActive(false);
        }

        [HideFromIl2Cpp]
        private Image MakeButton(RectTransform parent, string name, string label, float x, Color color)
        {
            var b = NewUi(name, parent);
            b.anchorMin = b.anchorMax = b.pivot = Vector2.zero;
            b.anchoredPosition = new Vector2(x, 18f);
            b.sizeDelta = new Vector2(180f, 46f);
            var img = b.gameObject.AddComponent<Image>();
            img.sprite = roundedSprite;
            img.type = Image.Type.Sliced;
            img.raycastTarget = false;
            img.color = color;

            var lt = NewUi("Label", b);
            Stretch(lt, 0f, 0f, 0f, 0f);
            var tmp = lt.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(tmp, 22f, TextAlignmentOptions.Center, false);
            tmp.text = label;
            tmp.color = Color.white;
            return img;
        }

        // =====================================================================
        //  Sent-message history: Up at the start of the text walks to older messages, Down walks
        //  back to newer ones and restores the in-progress draft past the newest entry
        // =====================================================================

        [HideFromIl2Cpp]
        private void PushHistory(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) return;
            if (inputHistory.Count > 0 && inputHistory[inputHistory.Count - 1] == text) return;
            inputHistory.Add(text);
            if (inputHistory.Count > InputHistoryMax) inputHistory.RemoveAt(0);
        }

        // Up = older, Down = newer. Entering history from typed text saves that text as a draft;
        // Down past the newest entry restores the draft (no draft = back to an empty box).
        [HideFromIl2Cpp]
        private void BrowseHistory(bool up, bool inHist)
        {
            if (up)
            {
                if (!inHist)
                {
                    if (!hasDraft && input != null && (input.text ?? "").Length > 0)
                    {
                        draftText = input.text ?? "";
                        draftCaret = Mathf.Clamp(input.caretPosition, 0, draftText.Length);
                        hasDraft = true;
                    }
                    histIndex = inputHistory.Count;
                }
                histIndex = Mathf.Max(0, histIndex - 1);
                ShowHistory();
            }
            else if (inHist)
            {
                histIndex++;
                if (histIndex >= inputHistory.Count)
                {
                    histIndex = -1;
                    histShown = "";
                    if (hasDraft)
                    {
                        SetInput(draftText, draftCaret);
                        navRestoreCaret = draftCaret;
                        hasDraft = false;
                        draftText = "";
                        draftCaret = 0;
                    }
                    else
                    {
                        SetInput("", 0);
                        navRestoreCaret = 0;
                    }
                    sugResult = null;
                    popupDirty = true;
                }
                else ShowHistory();
            }
        }

        [HideFromIl2Cpp]
        private void ShowHistory()
        {
            histShown = inputHistory[histIndex];
            cycling = false;
            sugResult = null;
            popupDirty = true;
            SetInput(histShown, histShown.Length);
            navRestoreCaret = histShown.Length;   // the arrow key also moved the caret inside the box; put it back at the end
        }
    }
}
