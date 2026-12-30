using System;
using Il2CppInterop.Runtime.Attributes;
using System.Collections.Generic;
using System.Text;
using TMPro;
using UnityEngine.TextCore;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace TextChat
{
    // Canvas construction, history layout (virtualized list), mouse / scroll bar, suggestion popup, ping sound.
    public partial class ChatBehaviour
    {
        // ---------- layout constants (canvas units, reference 1920x1080) ----------
        private const float PanelWidth = 560f;
        private const float ViewportH = 440f;
        private const float InputH = 44f;        // min input bar height (1 line); the box grows with the text (Discord-style), 4 lines max, then scrolls
        private const float InputLineStep = 28f; // FALLBACK per-line pitch at 24f; CalibratePitch() measures the font's real pitch at build time
        private float InputPitch = InputLineStep; // real per-line pitch at 24f (calibrated at build time). TMP renders its OWN font pitch, and the
                                                  // old MidlineLeft + lines×28f model centered a taller block → top line clipped,
                                                  // offset growing with line count. Bar/content/caret/scroll all rebase on this.
        private float counterMargin = 118f;     // right margin kept free of typed text while the counter is on — measured at build time on the ACTIVE measure TMP (probing the counter's own TMP while the bar is inactive returns garbage in this build); 118f stays if the probe fails
        private const float Gap = 8f;
        private const float PanelH = ViewportH + Gap + InputH;   // initial panel height (grows with the input bar)
        private const float LineX = 12f;
        private const float LineWidth = PanelWidth - 12f - 32f; // room on the right for the scroll bar
        private const float LineSpacing = 2f;
        private const float MinLineHeight = 30f;
        private const float EdgePad = 8f;
        private const float TrackW = 10f;
        private const float TrackX = PanelWidth - TrackW - 10f;
        private const float TrackPadV = 10f;
        private const float InputTrackPad = 6f;                   // vertical padding of the input-bar scrollbar inside the bar
        private const float InputTrackX = PanelWidth - TrackW - 4f; // input-bar scrollbar strip (text right margin is ≥ 16f; counter glyphs end ~17f short of the bar edge)
        private const float WheelPixels = 70f;
        private const float FadeSeconds = 1.5f;
        private const int MaxPool = 48;
        private const int PopupRows = 8;
        private const float IconSize = 22f;       // platform icon size in canvas units
        private const float IconInset = 6f;       // gap between the icon and the text
        private const float EmotePad = 4f;        // padding around an inline emote image

        private sealed class Entry
        {
            public string Stamp;          // rich timestamp prefix "[12:34] " ("" = no timestamp)
            public float StampW;          // measured preferred width of Stamp (px)
            public string Rich;
            public string Plain;          // the visible text (no tags): used for selecting / copying
            public List<string> Urls;     // links in this line, by index (the <link> tags carry the index)
            public int[] CpOffsets;       // cached by Offsets()
            public string Head;           // icon lines: line-1 text, rendered right of the icon (null = not split yet)
            public string Tail;           // icon lines: lines 2+, rendered flush with the icon's left edge
            public int HeadPlainLen;      // visible glyphs in Head (rendered-index offset into the tail)
            public float HeadH;           // measured height of Head at the head width
            public float Born;
            public float Height;
            public int Dirty = 3;
            public StreamPlatform? Platform; // the stream platform for this line (null = no icon)
            public string Badge;            // this platform's badge rich string (null = non-stream line); the active badge is spliced at Rich's start
            public List<string> EmoteIds;    // Twitch emote ids, first-use order (null = none); names stay in Rich
            public List<EmoteOcc> Emotes;    // emote name occurrences in Rich coordinates (null = none)
            public SegLayout Seg;            // inline layout once an emote image is loaded (null = classic head/tail)
        }

        // One emote name occurrence in an entry's Rich string (coordinates in Rich).
        private sealed class EmoteOcc
        {
            public string Id;
            public string Name;
            public int Start;
            public int End;
        }

        // One row of an inline (emote) layout.
        private sealed class SegRow
        {
            public float Top;    // distance from the entry's top edge
            public float H;      // row height (>= MinLineHeight)
        }

        // One slot of an inline layout, in visual (= Rich) order.
        private sealed class SegItem
        {
            public int Kind;     // 0 = text run, 1 = emote image
            public int Ref;      // index into the SegLayout's parallel list (Texts / Emotes)
            public string Text;  // Kind 0: the run's rich text with its open tags balanced
            public int VisLen;   // visible glyphs (the emote NAME length for Kind 1)
            public float X, W, H;
            public int Row;      // index into SegLayout.Rows
        }

        // The inline layout of one entry: text runs interleaved with emote images, wrapping
        // at the line width like an image inline with the text.
        private sealed class SegLayout
        {
            public readonly List<string> Texts = new List<string>();     // run rich texts, visual order
            public readonly List<EmoteOcc> Emotes = new List<EmoteOcc>(); // image slots, visual order
            public readonly List<SegRow> Rows = new List<SegRow>();
            public readonly List<SegItem> Items = new List<SegItem>();
        }

        private sealed class PoolLine
        {
            public GameObject Go;
            public RectTransform Rt;
            public CanvasGroup Group;
            public RectTransform BodyRt;      // child rect holding the body text (the head, on icon lines)
            public TextMeshProUGUI Text;
            public RectTransform TailRt;      // child rect for lines 2+ on icon lines (flush with the icon edge)
            public TextMeshProUGUI TailText;
            public TextMeshProUGUI Ts;         // timestamp child (left of the icon)
            public Image Icon;                 // platform icon (child of Rt) for stream messages
            public RectTransform IconRt;       // the icon's RectTransform
            public Entry Shown;
            public bool Active;
            public int Fresh;                                        // frames until TextMeshPro has laid out the new text
            public readonly List<RectTransform> SelRects = new List<RectTransform>();
            public readonly List<Image> SelImgs = new List<Image>();
            public readonly List<Image> EmoteCells = new List<Image>(); // inline emote cells (on demand, hidden until used)
            public readonly List<TextMeshProUGUI> SegTexts = new List<TextMeshProUGUI>(); // text runs between inline emotes
        }

        private readonly List<Entry> entries = new List<Entry>();
        // Parallel index map so selection lookups (drag, copy) are O(1) instead of an O(n) entries.IndexOf scan.
        // Keep it in sync at EVERY mutation of `entries` (AddEntry, TrimHistory, the two Clears).
        private readonly Dictionary<Entry, int> entryIdx = new Dictionary<Entry, int>();

        [HideFromIl2Cpp]
        private int EntryIndex(Entry e)
        {
            if (e == null) return -1;
            return entryIdx.TryGetValue(e, out int i) ? i : -1;
        }

        private readonly List<PoolLine> pool = new List<PoolLine>();

        private GameObject root;
        private Canvas canvas;
        private RectTransform panelRt;
        private RectTransform maskRt;
        private Image bgImg;
        private RectTransform bgRt;
        private Image barImg;
        private GameObject trackGo;
        private Image handleImg;
        private RectTransform handleRt;
        private GameObject inputBar;
        private TMP_InputField input;
        private TextMeshProUGUI measure;
        private TextMeshProUGUI ghost;
        private bool ghostShown;
        private GameObject popupGo;
        private RectTransform popupRt;
        // Custom caret (the built-in TMP caret misbehaves in this IL2CPP build —
        // it drifts mid-line in multi-line text; we draw our own 2px bar instead).
        private RectTransform caretRt;
        private bool caretDiagnosed;         // one-shot placement diagnostic already logged
        private string caretSeenText;        // input settled 2 frames after a text change
        private int caretSeenCaret = -1;     // blink restarts on caret moves too (arrow keys)
        private long caretGateFrame;         // frameCount until which placement is stale
        private float caretBlinkAt = -10f;   // last time input changed; restarts the blink
        // Cached pen-walk result (keyed on text + caret + counter margin) so the caret only
        // re-walks the wrap algorithm when something actually changes.
        private string penText;
        private int penCaret = -1;
        private bool penMargin;
        private int penLine;                 // caret's visible line, 0-based from the top
        private float penX;                  // caret x within that line (text-node local space)
        private int penTotal;                // total visible lines of the text
        private float spaceW = -1f;          // calibrated space advance (px at 24pt), cached
        private bool probeCountsTrailingSpace; // does GetPreferredValues count a TRAILING space?
        // MultiLineInput (live-applied): off = legacy single-line box (newlines blocked, no scroll).
        private bool multiLine = true;
        // Input selection highlight: the native TMP selection quads are hidden (selectionColor
        // alpha 0) because this build renders them from the same broken line metrics as the
        // caret. Instead we draw one rect per visible line the selection spans, positioned by
        // the InputSel pen walk (same geometry as the caret). Same change-detect + 2-frame
        // settle gate as the caret, so highlight and caret stay in lockstep.
        private readonly List<RectTransform> selRects = new List<RectTransform>();  // pool, children of the text node
        private string selSeenText;           // last (text, lo, hi, margin) UpdateSelection saw
        private int selSeenLo = -1;
        private int selSeenHi = -1;
        private bool selSeenMargin;
        private long selGateFrame;            // frameCount until which the selection is stale
        private string selCacheText;          // last walked (text, lo, hi, margin)
        private int selCacheLo = -2;
        private int selCacheHi = -2;
        private bool selCacheMargin;
        private int selLoLine, selHiLine;
        private float selLoX, selHiX;
        private float[] selLineEnds = new float[0]; // right-edge x of finalized lines (from the hi walk)
        private TextMeshProUGUI popupText;   // single TMP with the whole popup (v1.4.0 style)
        private TextMeshProUGUI countText;   // Discord-style live "typed / limit" counter in the input bar
        private int countLen = -1;           // cached input length; only touch the TMP when it changes
        private RectTransform areaRt;        // the input text area (stretched with/without the counter margin)
        private bool counterShown;           // last applied ShowCharCounter state
        private RectTransform barRt;         // input bar rect (resized as the typed text grows / shrinks)
        private RectTransform viewportRt;    // history viewport (repositioned when the bar grows)
        private float curBarH = InputH;      // current input bar height (InputH..InputH+3×InputPitch)
        private int heightCacheLen = -1;     // cache key so the text is re-measured only when it changes
        private int heightCacheHash;
        private bool heightCacheMargin = true; // counter-margin state at last measure (changing it re-wraps the text)
        private bool heightCacheMulti = true;  // MultiLineInput state at last measure (changing it re-measures)
        private int curInputLines = 1;
        // Input scroll (items 2/3): the text/ghost nodes are top-anchored and as tall as the
        // FULL text (curInputLines × InputPitch); inputScroll (px from the content top) is
        // applied to them every frame, so the RectMask2D area window shows a slice of them.
        // Auto-scroll brings the caret's line back into view on every text/caret change; a wheel
        // scroll over the bar moves inputScroll freely until the next keystroke, which re-asserts
        // auto-scroll (the caret is where the user is typing).
        private float inputScroll = 0f;
        private long inputTick = -1;          // bumped on any text/caret change (re-arms auto-scroll)
        private long scrollTick = -1;         // inputTick last processed by the scroll pass
        private RectTransform inputTextRt;    // the input text node (the content-height rect we scroll)
        private RectTransform inputGhostRt;   // the tab-completion ghost node (same rect as the text)
        private float targetInputScroll = 0f; // wheel target; inputScroll eases toward it (Damp in LateUpdate)
        private float lastInputMaxScroll;     // last UpdateInputScroll maxScroll (input scrollbar hit-test + render)
        private float lastInputContentH;      // content height from the same pass (handle size)
        // Single-line horizontal follow (MultiLineInput off): the text/ghost nodes are as WIDE as
        // the full text (curInputW, at least the area window) and inputScrollX (px from the
        // content left) is applied every frame — a positive x shifts the content right, revealing
        // later text. Same keystroke-wins rule as the vertical scroll: the caret stays in the
        // window on every text/caret change.
        private float inputScrollX = 0f;
        private float targetInputScrollX = 0f;
        // Right-edge padding (px) so the caret, sitting at the END of overflowing text, rests just
        // INSIDE the clipped area window instead of exactly on its right edge — at the edge its
        // 2px width would be entirely clipped by the area's RectMask2D and the caret would vanish.
        private const float InputCaretEdgeMargin = 10f;
        private float curInputW;              // full single-line text width (>= areaW); 0 = not measured yet
        private int inputWCacheLen = -1;      // width cache key (same shape as the height cache)
        private int inputWCacheHash;
        private bool inputWCacheMargin = true;
        private bool draggingInputBar;
        private float inputDragOffset;
        private bool hoverInputBar;
        private GameObject inputTrackGo;
        private RectTransform inputTrackRt;
        private RectTransform inputHandleRt;
        private Image inputHandleImg;
        private TMP_FontAsset chatFont;
        private Sprite roundedSprite;
        private Sprite pillSprite;
        private Sprite twitchSprite;         // Twitch logo (null = use the [Twitch] text badge)
        private Sprite youtubeSprite;        // YouTube logo (null = use the [YouTube] text badge)
        private bool iconsTried;
        private bool lastIconsOn;              // "Show icons" setting at last layout pass (toggle detection)
        private bool lastEmotesOn;             // "Show emotes" setting at last layout pass (toggle detection)
        private bool uiBuilt;
        private bool uiVisible;
        private int uiFailures;
        private float nextUiAttempt;
        private float lastOffX = float.NaN, lastOffY = float.NaN, lastHud = float.NaN;

        private float scroll;          // distance (canvas units) scrolled up from the newest line
        private float targetScroll;    // wheel target; scroll eases toward it (Damp in LateUpdate)
        private float lastTotal;
        private float lastMaxScroll;
        private bool draggingBar;
        private float dragOffset;
        private bool hoverBar;

        private AudioSource audioSrc;
        private AudioClip pingClip;
        private float nextPing;

        // =====================================================================
        //  Geometry helpers (the mouse code lives in ChatBehaviour.Interact.cs)
        // =====================================================================

        // Screen pixels per canvas unit (from the 1920x1080 canvas scaler).
        [HideFromIl2Cpp]
        private float CanvasScale()
        {
            float s = canvas != null ? canvas.scaleFactor : 1f;
            return s > 0.01f ? s : 1f;
        }

        private static float Hud() => Mathf.Clamp(Settings.HudScale.Value, 0.1f, 4f);

        // Screen pixels per panel unit: canvas scale x HUD scale.
        [HideFromIl2Cpp]
        private float Scale() => CanvasScale() * Hud();

        // Screen-pixel rectangle of the whole chat panel (right edge, vertically centered).
        // The offsets are not affected by HudScale, the panel's size is.
        [HideFromIl2Cpp]
        private void PanelScreenRect(out float left, out float bottom, out float right, out float top)
        {
            float cs = CanvasScale();
            float s = cs * Hud();
            right = Screen.width - Settings.OffsetX.Value * cs;
            float cy = Screen.height * 0.5f + Settings.OffsetY.Value * cs;
            float panelH = ViewportH + Gap + curBarH;
            bottom = cy - panelH * 0.5f * s;
            top = bottom + panelH * s;
            left = right - PanelWidth * s;
        }

        private static float HandleHeight(float trackH, float total)
        {
            return Mathf.Clamp(trackH * ViewportH / Mathf.Max(total, 1f), 36f, trackH);
        }

        // =====================================================================
        //  Layout (virtualized list)
        // =====================================================================

        [HideFromIl2Cpp]
        private void UpdatePanelPosition()
        {
            float ox = Settings.OffsetX.Value, oy = Settings.OffsetY.Value, hud = Hud();
            if (ox == lastOffX && oy == lastOffY && hud == lastHud) return;
            lastOffX = ox;
            lastOffY = oy;
            lastHud = hud;
            if (panelRt == null) return;
            panelRt.anchoredPosition = new Vector2(-ox, oy);
            panelRt.localScale = new Vector3(hud, hud, 1f);   // the pivot is the right-middle, so it grows / shrinks toward the left
        }

        [HideFromIl2Cpp]
        private float Measure(string rich, float width)
        {
            try { return Mathf.Max(MinLineHeight, measure.GetPreferredValues(rich, Mathf.Max(40f, width), 0f).y); }
            catch { return MinLineHeight; }
        }

        [HideFromIl2Cpp]
        private float MeasureWidth(string text)
        {
            try { return measure.GetPreferredValues(text, 10000f, 0f).x; }
            catch { return TextRules.StripTags(text).Length * 12f; }   // estimate on the VISIBLE text only — the input may carry rich tags
        }

        // The input's real per-line pitch at 24f, measured once on the ACTIVE measure TMP (the
        // trusted probe surface — inactive hierarchies return garbage in this build). TMP lays
        // its text out at the font's own pitch, NOT the 28f the old model assumed; sized to
        // lines×28f with MidlineLeft, the taller rendered block was centered and overflowed the
        // area window — clipping the top line by L×(pitch−28)/2. The bar height, content height,
        // caret y and auto-scroll bands all rebase on InputPitch so the model matches the render.
        [HideFromIl2Cpp]
        private void CalibratePitch()
        {
            try
            {
                float p1 = measure.GetPreferredValues("a", 10000f, 0f).y;
                float p2 = measure.GetPreferredValues("a\nb", 10000f, 0f).y;
                float p = p2 - p1;   // line pitch of the built-in font
                if (p > 16f && p < 48f) InputPitch = p;
                LogOnceMsg("Pitch", "1line=" + p1.ToString("F2") + " 2lines=" + p2.ToString("F2")
                    + " pitch=" + InputPitch.ToString("F2")
                    + (Mathf.Abs(InputPitch - InputLineStep) < 0.01f ? " (fallback)" : " (calibrated)"));
            }
            catch
            {
                InputPitch = InputLineStep;
                LogOnceMsg("Pitch", "probe failed, using " + InputLineStep.ToString("F1") + " fallback");
            }
        }

        // Calibrated space width. A lone " " probe is unreliable in this TMP/IL2CPP build
        // (it can come back 0, so the old 4px guard made the caret lag every space), so the
        // advance is derived from an INTERIOR space — "a a" minus two "a"s — which the same
        // width-probe path that sizes the bar handles correctly. Cached for the life of the mod.
        [HideFromIl2Cpp]
        private void CalibrateSpace()
        {
            if (spaceW >= 0f) return;
            try
            {
                float wa = MeasureWidth("a");
                float s = MeasureWidth("a a") - 2f * wa;
                if (s <= 0.5f) s = MeasureWidth(" ");
                if (s <= 0.5f) s = 6f;   // ~0.25em at 24pt — sane last resort
                spaceW = s;
                probeCountsTrailingSpace = (MeasureWidth("a ") - wa) > 0.5f;
            }
            catch { if (spaceW < 0f) spaceW = 6f; }
        }

        // x of a single-line (NoWrap) caret/selection end after character c. The raw width
        // probe drops a TRAILING space on this build (probeCountsTrailingSpace = false), so a
        // prefix ending in a space measures short by the space run — the caret lags a space
        // behind and appears to sit on the previous glyph. Charge the trailing space run at
        // the calibrated space width, exactly as the multi-line pen walk does; when the probe
        // does count trailing spaces the correction is skipped (no double-charge).
        [HideFromIl2Cpp]
        private float MeasurePrefixX(string plain, int c)
        {
            if (c <= 0) return 0f;
            if (c > plain.Length) c = plain.Length;
            CalibrateSpace();
            float x = MeasureWidth(plain.Substring(0, c));
            if (!probeCountsTrailingSpace)
            {
                int r = c;
                while (r > 0 && plain[r - 1] == ' ') r--;
                x += (c - r) * spaceW;
            }
            return x;
        }

        // Height of a single body line, used to center the icon on the first line of a
        // (possibly wrapped) message. Probed once with the same TMP API as MeasureWidth,
        // then cached for the life of the mod.
        private float line1H = -1f;
        [HideFromIl2Cpp]
        private float Line1H()
        {
            if (line1H > 0f) return line1H;
            try { line1H = Mathf.Max(IconSize, measure.GetPreferredValues(((char)120).ToString(), 10000f, 0f).y); }
            catch { line1H = MinLineHeight; }
            return line1H;
        }

        // One text line's height (the body's single-line height), so the emote strip matches it.
        // Same measure TMP and MinLineHeight floor the body uses, so it equals BodyHeight for one line.
        // Font size is fixed per session, so the result is constant — cached after the first call.
        // Safe before measure exists (falls back to MinLineHeight).
        private float emoteH = -1f;
        [HideFromIl2Cpp]
        private float EmoteH()
        {
            if (emoteH > 0f) return emoteH;
            try { emoteH = Mathf.Max(MinLineHeight, measure.GetPreferredValues(((char)120).ToString(), 10000f, 0f).y); }
            catch { emoteH = MinLineHeight; }
            return emoteH;
        }

        // The baked sprite for this line's platform, or null (icons off / no platform / no sprite).
        [HideFromIl2Cpp]
        private Sprite LineIcon(Entry e)
        {
            if (e.Platform == null || !Settings.StreamLinkIcons.Value) return null;
            if (e.Platform == StreamPlatform.Twitch) return twitchSprite;
            if (e.Platform == StreamPlatform.YouTube) return youtubeSprite;
            return null;
        }

        // Left inset for the body text: timestamp + icon (if present).
        [HideFromIl2Cpp]
        private float BodyInset(Entry e)
        {
            float w = 2f;
            if (e.Stamp != null && e.Stamp.Length > 0) w += e.StampW + IconInset;
            if (LineIcon(e) != null) w += IconSize + IconInset;
            return w;
        }

        // Preferred (unclamped) height of a rich string at a given width.
        [HideFromIl2Cpp]
        private float PrefH(string rich, float width)
        {
            try { return measure.GetPreferredValues(rich, Mathf.Max(40f, width), 0f).y; }
            catch { return float.MaxValue; }
        }

        private struct TagRec { public string Name; public string Full; }

        // The tags left open at the end of `s` (the split point sits after a visible space, so
        // `s` never ends inside a tag): `closers` closes them, in order, to append to the head;
        // `reopen` reopens them, in order, to prepend to the tail.
        [HideFromIl2Cpp]
        private static void TagStateAt(string s, out string closers, out string reopen)
        {
            closers = "";
            reopen = "";
            var open = new List<TagRec>();
            int i = 0;
            while (i < s.Length)
            {
                int lt = s.IndexOf('<', i);
                if (lt < 0) break;
                int gt = s.IndexOf('>', lt + 1);
                if (gt < 0) break;
                string body = s.Substring(lt + 1, gt - lt - 1);
                bool isClose = body.StartsWith("/");
                if (isClose) body = body.Substring(1);
                int eq = body.IndexOf('=');
                string name = eq < 0 ? body : body.Substring(0, eq);
                if (isClose)
                {
                    for (int j = open.Count - 1; j >= 0; j--)
                        if (open[j].Name == name) { open.RemoveAt(j); break; }
                }
                else
                {
                    open.Add(new TagRec { Name = name, Full = s.Substring(lt, gt - lt + 1) });
                }
                i = gt + 1;
            }
            for (int j = open.Count - 1; j >= 0; j--)
                closers = "</" + open[j].Name + ">" + closers;
            for (int j = 0; j < open.Count; j++)
                reopen = reopen + open[j].Full;
        }

        // How many visible glyphs a string has (a surrogate pair counts once, like TextMeshPro).
        [HideFromIl2Cpp]
        private static int GlyphLen(string s)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (i > 0 && char.IsHighSurrogate(s[i - 1]) && char.IsLowSurrogate(s[i])) continue;
                n++;
            }
            return n;
        }

        // Splits the body of an icon line at a word boundary: the head is the longest visible
        // prefix that fits on ONE line at the head width (line 1, right of the icon); the tail
        // (lines 2+) wraps at the full width from the icon edge. No split at all when the whole
        // text fits one line (checked first with the width probe, whose output is the same one
        // that correctly sizes the timestamp). Otherwise boundaries are scanned from the right,
        // so the first one that fits is the longest head. Tag-safe: open tags are closed at the
        // end of the head and reopened at the start of the tail. Links never split — a link's
        // visible text has no spaces, so a boundary (after a space) never falls inside one.
        // Fallback (first word wider than line 1): head = whole text, tail empty — that one
        // line keeps the all-lines-indented look.
        [HideFromIl2Cpp]
        private void SplitBody(Entry e, float w1)
        {
            if (e.Head != null) return;
            string rich = e.Rich;
            if (MeasureWidth(rich) <= w1)                       // fits line 1 in full: no split
            {
                e.Head = rich;
                e.Tail = "";
                e.HeadPlainLen = GlyphLen(TextRules.StripTags(rich));
                e.HeadH = Measure(rich, w1);
                return;
            }
            string head = null, tail = null;
            for (int p = rich.Length - 1; p >= 1; p--)
            {
                if (rich[p - 1] != ' ') continue;               // spaces in our rich text are always visible
                string h = rich.Substring(0, p);
                if (MeasureWidth(h) > w1) continue;             // still too wide: try a shorter head
                TagStateAt(h, out string closers, out string reopen);
                head = closers.Length > 0 ? h + closers : h;
                tail = reopen + rich.Substring(p);
                break;
            }
            if (head == null) { head = rich; tail = ""; }
            e.Head = head;
            e.Tail = tail;
            e.HeadPlainLen = GlyphLen(TextRules.StripTags(head));
            e.HeadH = Measure(head, w1);
        }

        // Measured height of a line's body. Non-icon lines wrap the whole text at the stamp
        // inset. Icon lines split into a head (line 1, next to the icon, narrow width) and a
        // tail (lines 2+, full width from the icon edge) — geometry, not text: this TMP build
        // drops leading spaces before a rich tag and its margin indents EVERY line, so an
        // in-text indent is impossible.
        [HideFromIl2Cpp]
        private float BodyHeight(Entry e)
        {
            EnsureSeg(e);
            if (e.Seg != null)
            {
                float h = 0f;
                for (int i = 0; i < e.Seg.Rows.Count; i++) h += e.Seg.Rows[i].H;
                return h;
            }
            float body;
            if (LineIcon(e) == null) body = Measure(e.Rich, LineWidth - BodyInset(e));
            else
            {
                if (e.Head == null) SplitBody(e, LineWidth - BodyInset(e));
                float iconX = BodyInset(e) - IconSize - IconInset;
                body = e.HeadH + (e.Tail.Length > 0 ? Measure(e.Tail, LineWidth - iconX) : 0f);
            }
            return body;
        }

        // Builds the line's inline emote layout once at least one of its emotes has a loaded
        // sprite (before that the names are just text — no empty gap). Idempotent; the caller
        // (PollEmotes / the "show emotes" toggle) sets Seg back to null when it goes stale.
        [HideFromIl2Cpp]
        private void EnsureSeg(Entry e)
        {
            if (e.Seg != null) return;
            if (!Settings.StreamLinkShowEmotes.Value || e.Emotes == null || e.Emotes.Count == 0) return;
            for (int i = 0; i < e.Emotes.Count; i++)
            {
                if (emoteSprites.ContainsKey(e.Emotes[i].Id))
                {
                    e.Seg = BuildSegLayout(e);
                    return;
                }
            }
        }

        // Rich text of the run rich[a..b) with the tags open at `a` reopened and the tags
        // open at `b` closed — the same TagStateAt idiom SplitBody uses. Run boundaries sit
        // at emote name edges ([A-Za-z0-9_-] runs), never inside a tag, so the reopen keeps
        // the full tag text (a <link>'s id survives into the run it belongs to).
        [HideFromIl2Cpp]
        private static string RunText(string rich, int a, int b)
        {
            TagStateAt(rich.Substring(0, a), out _, out string reopen);
            TagStateAt(rich.Substring(0, b), out string closers, out _);
            string t = rich.Substring(a, b - a);
            if (reopen.Length > 0) t = reopen + t;
            if (closers.Length > 0) t = t + closers;
            return t;
        }

        // Width of an emote image slot: the sprite's aspect at one body line's height,
        // plus the padding that keeps it clear of the surrounding text.
        [HideFromIl2Cpp]
        private float EmoteSlotW(Sprite sp)
        {
            float h = sp.rect.height > 0f ? sp.rect.height : 1f;
            return EmoteH() * (sp.rect.width / h) + EmotePad * 2f;
        }

        // The inline layout: emote images replace their names in place and the line wraps
        // around them. Slots are built in Rich order ([text][emote][text]...); an emote
        // without a loaded sprite is NOT a slot — its name stays in the surrounding text.
        // There is no per-line emote cap (Twitch has none — the 500-char message length is
        // the natural bound). Rows start at the body inset; on icon lines row 2+ starts at
        // the icon's left edge, like the classic tail.
        [HideFromIl2Cpp]
        private SegLayout BuildSegLayout(Entry e)
        {
            string rich = e.Rich;
            float emH = EmoteH();

            // Slot sequence in Rich order: k = 0 text (range a..b), 1 emote (occ).
            var k = new List<int>();
            var oc = new List<EmoteOcc>();
            var a = new List<int>();
            var b = new List<int>();
            int cursor = 0;
            for (int i = 0; i < e.Emotes.Count; i++)
            {
                var o = e.Emotes[i];
                if (o.Start < cursor) continue; // stale overlap: stays text
                Sprite sp;
                if (!emoteSprites.TryGetValue(o.Id, out sp)) continue; // no sprite: name stays in the text
                if (o.Start > cursor) { k.Add(0); a.Add(cursor); b.Add(o.Start); cursor = o.Start; }
                k.Add(1); oc.Add(o);
                cursor = o.End;
            }
            if (cursor < rich.Length) { k.Add(0); a.Add(cursor); b.Add(rich.Length); }

            float x0row0 = BodyInset(e);
            float x0row1 = x0row0 - (LineIcon(e) != null ? IconSize + IconInset : 0f);

            var seg = new SegLayout();
            float rowTop = 0f, rowH = 0f, usedW = 0f;
            float curX0 = x0row0;
            int ti = 0, ei = 0;   // a/b index TEXT slots, oc indexes EMOte slots — not parallel with s
            for (int s = 0; s < k.Count; s++)
            {
                bool isOcc = k[s] == 1;
                string run = isOcc ? null : RunText(rich, a[ti], b[ti]);
                float estW = isOcc ? EmoteSlotW(emoteSprites[oc[ei].Id])
                                   : Mathf.Min(MeasureWidth(run), LineWidth - curX0);

                if (usedW > 0f && estW > (LineWidth - curX0) - usedW)
                {
                    seg.Rows.Add(new SegRow { Top = rowTop, H = rowH });
                    rowTop += rowH;
                    rowH = 0f;
                    usedW = 0f;
                    curX0 = x0row1; // row 2+ starts at the icon's left edge (wider or equal)
                }

                float slotW, slotH;
                if (isOcc)
                {
                    slotW = estW;
                    slotH = emH;
                }
                else
                {
                    slotW = Mathf.Min(MeasureWidth(run), LineWidth - curX0);
                    slotH = Measure(run, slotW);
                }

                var it = new SegItem { Kind = isOcc ? 1 : 0, X = curX0 + usedW, W = slotW, H = slotH, Row = seg.Rows.Count };
                if (isOcc)
                {
                    it.Ref = seg.Emotes.Count;
                    seg.Emotes.Add(oc[ei]);
                    it.VisLen = GlyphLen(oc[ei].Name);
                    ei++;
                }
                else
                {
                    it.Ref = seg.Texts.Count;
                    seg.Texts.Add(run);
                    it.Text = run;
                    it.VisLen = GlyphLen(TextRules.StripTags(run));
                    ti++;
                }
                seg.Items.Add(it);
                usedW += slotW;
                if (slotH > rowH) rowH = slotH;
            }
            seg.Rows.Add(new SegRow { Top = rowTop, H = rowH });
            return seg;
        }

        // Grows a pool line's inline-slot lists to what an entry needs. Twitch has no
        // per-message emote cap, so cells/texts are created on demand (bounded only by the
        // 500-char message length) instead of pre-allocating a fixed pool. Leftovers from a
        // previous, larger line are kept (cheaper than destroying) — RenderSeg disables the
        // unused tail every frame.
        [HideFromIl2Cpp]
        private void EnsureSegCapacity(PoolLine pl, int emotes, int texts)
        {
            while (pl.EmoteCells.Count < emotes)
            {
                var cellRt = NewUi("Emote" + pl.EmoteCells.Count, pl.Rt);
                cellRt.anchorMin = cellRt.anchorMax = new Vector2(0f, 0f);
                cellRt.pivot = new Vector2(0f, 0.5f);
                cellRt.sizeDelta = new Vector2(EmoteH(), EmoteH());
                cellRt.anchoredPosition = new Vector2(0f, EmoteH() * 0.5f);
                var cell = cellRt.gameObject.AddComponent<Image>();
                cell.raycastTarget = false;
                cell.enabled = false;
                pl.EmoteCells.Add(cell);
            }
            while (pl.SegTexts.Count < texts)
            {
                var stRt = NewUi("SegText" + pl.SegTexts.Count, pl.Rt);
                stRt.anchorMin = stRt.anchorMax = stRt.pivot = Vector2.zero;
                stRt.sizeDelta = new Vector2(LineWidth, MinLineHeight);
                var st = stRt.gameObject.AddComponent<TextMeshProUGUI>();
                StyleText(st, 24f, TextAlignmentOptions.TopLeft, true);
                st.color = Color.white;
                st.enabled = false;
                pl.SegTexts.Add(st);
            }
        }

        // Renders the inline layout into one pool line: each text run in its own TMP at its
        // slot rect, each emote in its cell (pivot (0,0.5), so the position is the center).
        // Unused slots stay disabled (a recycled line may have used more runs/cells). The
        // classic TMPs are off in this mode — the classic branch re-enables them.
        [HideFromIl2Cpp]
        private void RenderSeg(PoolLine pl, Entry e)
        {
            var seg = e.Seg;
            EnsureSegCapacity(pl, seg.Emotes.Count, seg.Texts.Count);
            if (pl.Text.enabled) pl.Text.enabled = false;
            if (pl.TailRt.gameObject.activeSelf) pl.TailRt.gameObject.SetActive(false);

            for (int i = 0; i < seg.Items.Count; i++)
            {
                var it = seg.Items[i];
                float rowH = seg.Rows[it.Row].H;
                float rowY = e.Height - seg.Rows[it.Row].Top - rowH;
                if (it.Kind == 0)
                {
                    var t = pl.SegTexts[it.Ref];
                    if (!t.enabled) t.enabled = true;
                    t.rectTransform.anchoredPosition = new Vector2(it.X, rowY);
                    t.rectTransform.sizeDelta = new Vector2(it.W, rowH);
                    if (t.text != it.Text) { t.text = it.Text; pl.Fresh = 2; }
                    t.margin = Vector4.zero; // TMP margin indents EVERY line — must stay zero
                }
                else
                {
                    var cell = pl.EmoteCells[it.Ref];
                    if (!cell.enabled) cell.enabled = true;
                    cell.rectTransform.anchoredPosition = new Vector2(it.X + EmotePad, rowY + rowH * 0.5f);
                    cell.rectTransform.sizeDelta = new Vector2(it.W - EmotePad * 2f, EmoteH());
                    Sprite sp;
                    if (emoteSprites.TryGetValue(seg.Emotes[it.Ref].Id, out sp) && cell.sprite != sp) cell.sprite = sp;
                }
            }
            for (int j = seg.Texts.Count; j < pl.SegTexts.Count; j++)
                if (pl.SegTexts[j].enabled) pl.SegTexts[j].enabled = false;
            for (int j = seg.Emotes.Count; j < pl.EmoteCells.Count; j++)
                if (pl.EmoteCells[j].enabled) pl.EmoteCells[j].enabled = false;
        }

        [HideFromIl2Cpp]
        private void LayoutLines()
        {
            float now = Time.unscaledTime;
            float visibleFor = Mathf.Max(2f, Settings.MessageVisibleSeconds.Value);
            TrimHistory();
            int count = entries.Count;

            // "Show icons" was toggled: line widths change (badge in/out), so re-measure everything.
            bool iconsOn = Settings.StreamLinkIcons.Value;
            if (iconsOn != lastIconsOn)
            {
                lastIconsOn = iconsOn;
                for (int t = 0; t < count; t++) { Rebadge(entries[t]); entries[t].Dirty = 3; }
            }

            // "Show emotes" was toggled: the inline emote images appear/disappear, so
            // rebuild every layout. Turning it on also starts loading the images of the
            // lines already on screen (AddEntry only requests while the setting is on,
            // so they may be pending).
            bool emotesOn = Settings.StreamLinkShowEmotes.Value;
            if (emotesOn != lastEmotesOn)
            {
                lastEmotesOn = emotesOn;
                for (int t = 0; t < count; t++)
                {
                    entries[t].Seg = null;
                    entries[t].Dirty = 3;
                    if (emotesOn) EmoteLoader.Request(entries[t].EmoteIds); // null-safe
                }
            }

            // Re-measure lines that were added in the last frames (dynamic font glyphs may not have been ready).
            float total = EdgePad * 2f;
            for (int i = 0; i < count; i++)
            {
                var e = entries[i];
                if (e.Dirty > 0) { e.Dirty--; e.Height = BodyHeight(e); }
                total += e.Height + (i > 0 ? LineSpacing : 0f);
            }

            lastTotal = total;
            lastMaxScroll = typing ? Mathf.Max(0f, total - ViewportH) : 0f;
            if (!typing) scroll = 0f;
            scroll = Mathf.Clamp(scroll, 0f, lastMaxScroll);
            targetScroll = Mathf.Clamp(targetScroll, 0f, lastMaxScroll);

            int si, sc, ei, ec;
            bool selValid = ComputeSelection(out si, out sc, out ei, out ec);

            // place the visible lines, newest at the bottom
            float cursor = EdgePad;
            int used = 0;
            float shownTop = 0f;
            float maxAlpha = 0f;

            for (int i = count - 1; i >= 0; i--)
            {
                var e = entries[i];

                float a = 1f;
                if (!typing)
                {
                    float age = now - e.Born;
                    if (age >= visibleFor + FadeSeconds) break; // everything older is gone too
                    a = age < visibleFor ? 1f : 1f - (age - visibleFor) / FadeSeconds;
                }

                float disp = cursor - scroll;
                if (disp >= ViewportH) break;

                if (disp + e.Height > 0f)
                {
                    var pl = GetPoolLine(used);
                    if (pl == null) break;
                    used++;

                    if (!pl.Active) { pl.Go.SetActive(true); pl.Active = true; }
                    if (!ReferenceEquals(pl.Shown, e))
                    {
                        pl.Shown = e;
                        pl.Ts.text = e.Stamp ?? "";
                        pl.Fresh = 1;
                    }
                    pl.Rt.sizeDelta = new Vector2(LineWidth, e.Height);
                    pl.Rt.anchoredPosition = new Vector2(LineX, disp);
                    pl.Group.alpha = a;

                    // Per-frame layout: timestamp, then icon, then the body text.
                    // Non-icon lines: the body is one TMP filling the line from the stamp edge.
                    // Icon lines split into a head (line 1, right of the icon, narrow width)
                    // and a tail (lines 2+, full width from the icon edge) — geometry, not text:
                    // this TMP build drops leading spaces before a rich tag and its margin indents
                    // EVERY line, so an in-text indent is impossible (see BodyHeight).
                    bool hasTs = e.Stamp != null && e.Stamp.Length > 0;
                    pl.Ts.gameObject.SetActive(hasTs);
                    if (hasTs)
                        pl.Ts.rectTransform.sizeDelta = new Vector2(Mathf.Max(40f, e.StampW), e.Height);
                    Sprite spr = LineIcon(e);
                    pl.Icon.sprite = spr;
                    pl.Icon.enabled = spr != null;
                    float iconX = 2f + (hasTs ? e.StampW + IconInset : 0f);
                    pl.IconRt.anchoredPosition = new Vector2(iconX, -Line1H() * 0.5f - 2f);
                    pl.Text.margin = Vector4.zero;

                    if (e.Seg != null)
                    {
                        RenderSeg(pl, e);
                    }
                    else
                    {
                        // Classic path. A recycled line may be coming from a seg line, so
                        // re-enable the classic TMPs and make sure no emote cells or stale
                        // seg text runs are on.
                        if (!pl.Text.enabled) pl.Text.enabled = true;
                        if (spr != null)
                        {
                            if (e.Head == null) SplitBody(e, LineWidth - BodyInset(e));   // defensive: BodyHeight already did this
                            float headX = iconX + IconSize + IconInset;
                            pl.BodyRt.anchoredPosition = new Vector2(headX, e.Height - e.HeadH);
                            pl.BodyRt.sizeDelta = new Vector2(LineWidth - headX, e.HeadH);
                            if (pl.Text.text != e.Head) { pl.Text.text = e.Head; pl.Fresh = 2; }

                            bool hasTail = e.Tail.Length > 0;
                            if (pl.TailRt.gameObject.activeSelf != hasTail) pl.TailRt.gameObject.SetActive(hasTail);
                            if (hasTail)
                            {
                                pl.TailRt.anchoredPosition = new Vector2(iconX, 0f);
                                pl.TailRt.sizeDelta = new Vector2(LineWidth - iconX, e.Height - e.HeadH);
                                if (pl.TailText.text != e.Tail) { pl.TailText.text = e.Tail; pl.Fresh = 2; }
                            }
                        }
                        else
                        {
                            pl.BodyRt.anchoredPosition = new Vector2(iconX, 0f);
                            pl.BodyRt.sizeDelta = new Vector2(LineWidth - iconX, e.Height);
                            if (pl.Text.text != e.Rich) { pl.Text.text = e.Rich; pl.Fresh = 2; }
                            if (pl.TailRt.gameObject.activeSelf) pl.TailRt.gameObject.SetActive(false);
                        }

                        for (int c = 0; c < pl.EmoteCells.Count; c++)
                        {
                            if (pl.EmoteCells[c].enabled) pl.EmoteCells[c].enabled = false;
                        }
                        for (int c = 0; c < pl.SegTexts.Count; c++)
                        {
                            if (pl.SegTexts[c].enabled) pl.SegTexts[c].enabled = false;
                        }
                    }

                    bool lineSel = selValid && i >= si && i <= ei;
                    // a: -1 for fully-covered lines = "selection reaches the line start" (stamp
                    // included); a raw 0 would mean "starts at body char 0" (stamp excluded).
                    UpdateSelectionOverlay(pl, lineSel, i == si ? sc : -1, i == ei ? ec : int.MaxValue);
                    if (pl.Fresh > 0) pl.Fresh--;

                    if (a > maxAlpha) maxAlpha = a;
                    if (disp + e.Height > shownTop) shownTop = disp + e.Height;
                }

                cursor += e.Height + LineSpacing;
            }

            for (int k = used; k < pool.Count; k++)
            {
                var pl = pool[k];
                if (pl.Active) { pl.Go.SetActive(false); pl.Active = false; pl.Shown = null; }
            }

            // background
            float bgH, bgA;
            if (typing) { bgH = ViewportH; bgA = Settings.OpacityChat.Value; }
            else if (used > 0) { bgH = Mathf.Min(ViewportH, shownTop + EdgePad); bgA = Settings.OpacityChat.Value * maxAlpha; }
            else { bgH = 0f; bgA = 0f; }
            bgRt.sizeDelta = new Vector2(PanelWidth, bgH);
            bgImg.color = new Color(0.04f, 0.04f, 0.06f, bgA);
            barImg.color = new Color(0.08f, 0.08f, 0.11f, Settings.OpacityInput.Value);

            // scroll bar
            bool showBar = typing && lastMaxScroll > 0.5f;
            if (trackGo.activeSelf != showBar) trackGo.SetActive(showBar);
            if (showBar)
            {
                float trackH = ViewportH - 2f * TrackPadV;
                float handleH = HandleHeight(trackH, total);
                float travel = Mathf.Max(0f, trackH - handleH);
                float ratio = Mathf.Clamp01(scroll / lastMaxScroll);
                handleRt.sizeDelta = new Vector2(TrackW, handleH);
                handleRt.anchoredPosition = new Vector2(0f, ratio * travel);
                handleImg.color = draggingBar ? new Color(1f, 1f, 1f, 0.85f)
                                : hoverBar ? new Color(1f, 1f, 1f, 0.65f)
                                : new Color(1f, 1f, 1f, 0.40f);
            }

            // input-bar scroll bar (same style; right-edge strip of the bar). The bar height
            // changes with the text, so the track size/position are set here every frame.
            if (inputTrackGo != null)
            {
                bool showIn = typing && lastInputMaxScroll > 0.5f;
                if (inputTrackGo.activeSelf != showIn) inputTrackGo.SetActive(showIn);
                if (showIn)
                {
                    float trackH = curBarH - 2f * InputTrackPad;
                    inputTrackRt.anchoredPosition = new Vector2(InputTrackX, InputTrackPad);
                    inputTrackRt.sizeDelta = new Vector2(TrackW, trackH);

                    float areaH2 = Mathf.Max(1f, lastInputContentH - lastInputMaxScroll);
                    float hH = trackH * areaH2 / Mathf.Max(lastInputContentH, 1f);
                    if (hH < 28f) hH = 28f;
                    if (hH > trackH) hH = trackH;
                    float travel = Mathf.Max(0f, trackH - hH);
                    float ratio = Mathf.Clamp01(inputScroll / lastInputMaxScroll);
                    inputHandleRt.sizeDelta = new Vector2(TrackW, hH);
                    inputHandleRt.anchoredPosition = new Vector2(0f, trackH - ratio * travel - hH); // from track TOP
                    inputHandleImg.color = draggingInputBar ? new Color(1f, 1f, 1f, 0.85f)
                                    : hoverInputBar ? new Color(1f, 1f, 1f, 0.65f)
                                    : new Color(1f, 1f, 1f, 0.40f);
                }
            }
        }

        [HideFromIl2Cpp]
        private PoolLine GetPoolLine(int index)
        {
            if (index < pool.Count) return pool[index];
            if (pool.Count >= MaxPool) return null;

            var rt = NewUi("Line", maskRt);
            rt.anchorMin = rt.anchorMax = rt.pivot = Vector2.zero;
            rt.sizeDelta = new Vector2(LineWidth, MinLineHeight);

            var group = rt.gameObject.AddComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            group.interactable = false;

            // Body child: the message text lives in its own rect, sized per-frame in LayoutLines.
            // On icon lines it holds the HEAD (line 1, right of the icon); the tail (lines 2+)
            // goes in the Tail child below, flush with the icon's left edge.
            var bodyRt = NewUi("Body", rt);
            bodyRt.anchorMin = bodyRt.anchorMax = bodyRt.pivot = Vector2.zero;
            bodyRt.sizeDelta = new Vector2(LineWidth, MinLineHeight);
            var tmp = bodyRt.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(tmp, 24f, TextAlignmentOptions.TopLeft, true);
            tmp.color = Color.white;

            // Tail child: lines 2+ of an icon line, anchored to the icon's left edge.
            // Hidden unless the line is split (set per-frame in LayoutLines).
            var tailRt = NewUi("Tail", rt);
            tailRt.anchorMin = tailRt.anchorMax = tailRt.pivot = Vector2.zero;
            tailRt.sizeDelta = new Vector2(LineWidth, MinLineHeight);
            var tailTmp = tailRt.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(tailTmp, 24f, TextAlignmentOptions.TopLeft, true);
            tailTmp.color = Color.white;
            tailRt.gameObject.SetActive(false);

            // Timestamp child: "[12:34]" floated at the left edge, vertically filling the line.
            // Hidden when the line has no stamp.
            var tsRt = NewUi("Ts", rt);
            tsRt.anchorMin = tsRt.anchorMax = tsRt.pivot = new Vector2(0f, 1f);
            var ts = tsRt.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(ts, 24f, TextAlignmentOptions.TopLeft, false);
            ts.color = new Color(0.5f, 0.53f, 0.58f);
            tsRt.gameObject.SetActive(false);

            // Platform icon: a small Image on the left edge, vertically centered on the first line.
            // It is a child of the line so it inherits the CanvasGroup alpha and mask clipping.
            var iconRt = NewUi("Icon", rt);
            iconRt.anchorMin = new Vector2(0f, 1f);
            iconRt.anchorMax = new Vector2(0f, 1f);
            iconRt.pivot = new Vector2(0f, 0.5f);
            iconRt.sizeDelta = new Vector2(IconSize, IconSize);
            iconRt.anchoredPosition = new Vector2(2f, 0f);
            var icon = iconRt.gameObject.AddComponent<Image>();
            icon.raycastTarget = false;
            icon.enabled = false;

            // Inline emote cells and seg-text runs are NOT pre-allocated here: Twitch has no
            // per-message emote cap, so EnsureSegCapacity creates them on demand (bounded
            // only by the 500-char message length). Sized/positioned per-frame in RenderSeg;
            // disabled until a line uses them.

            rt.gameObject.SetActive(false);
            var pl = new PoolLine { Go = rt.gameObject, Rt = rt, Group = group, BodyRt = bodyRt, Text = tmp, TailRt = tailRt, TailText = tailTmp, Ts = ts, Icon = icon, IconRt = iconRt };
            pool.Add(pl);
            return pl;
        }

        [HideFromIl2Cpp]
        private void SetVisible(bool visible)
        {
            if (uiVisible == visible || root == null) return;
            uiVisible = visible;
            root.SetActive(visible);
        }

        // =====================================================================
        //  Suggestion popup + ghost text (Minecraft-style tab completion)
        // =====================================================================

        [HideFromIl2Cpp]
        private void UpdateSuggestUi()
        {
            // TMP rich color openers (assembled from chars so no stray tags land in the source)
            string cUsage = "<color" + "=" + "#8FA3FF" + ">";
            string cSel = "<color" + "=" + "#FFFF55" + ">";
            string cItem = "<color" + "=" + "#C8CCD4" + ">";
            string cDim = "<color" + "=" + "#6F7785" + ">";

            bool show = typing && sugResult != null && sugResult.Active &&
                        (sugResult.Items.Count > 0 || !string.IsNullOrEmpty(sugResult.Usage));

            if (!show)
            {
                if (popupGo.activeSelf) popupGo.SetActive(false);
                if (ghostShown) { ghost.text = ""; ghostShown = false; }
                popupDirty = false;
                return;
            }

            if (!popupDirty && popupGo.activeSelf) return;
            popupDirty = false;

            var r = sugResult;
            int n = r.Items.Count;
            var sb = new StringBuilder();

            float maxW = PanelWidth - 30f;
            if (!string.IsNullOrEmpty(r.Usage))
                sb.Append(cUsage).Append(TextRules.Esc(FitText(r.Usage, maxW))).Append("</color>");

            if (n > 0)
            {
                int first = selected < PopupRows ? 0 : selected - PopupRows + 1;
                first = Mathf.Clamp(first, 0, Mathf.Max(0, n - PopupRows));
                int last = Mathf.Min(n, first + PopupRows);

                for (int i = first; i < last; i++)
                {
                    var it = r.Items[i];
                    if (sb.Length > 0) sb.Append('\n');

                    string disp = FitText(it.Display ?? it.Text.TrimEnd(), maxW);
                    sb.Append(i == selected ? cSel : cItem).Append(TextRules.Esc(disp)).Append("</color>");

                    // the description only gets the room that is left, so a row never runs past the popup
                    if (!string.IsNullOrEmpty(it.Desc))
                    {
                        float avail = maxW - TextW(disp) - TextW("  ");
                        if (avail >= 50f)
                            sb.Append("  ").Append(cDim).Append(TextRules.Esc(FitText(it.Desc, avail))).Append("</color>");
                    }
                }
                if (n > PopupRows)
                    sb.Append("\n").Append(cDim).Append(selected + 1).Append('/').Append(n).Append("  (Up/Down, Tab)</color>");
                else if (n > 1)
                    sb.Append("\n").Append(cDim).Append("Tab to complete</color>");
            }

            string text = sb.ToString();
            popupText.text = text;
            Vector2 size = popupText.GetPreferredValues(text, 10000f, 0f);
            float w = Mathf.Min(PanelWidth, size.x + 26f);
            float h = size.y + 14f;

            // line the popup up with the word being completed
            float x = 4f;
            if (sugText != null && r.Start > 0 && r.Start <= sugText.Length)
            {
                float bx = measure.GetPreferredValues(Fixed(sugText.Substring(0, r.Start)), 10000f, 0f).x;
                x = 16f + bx - 12f;
            }
            x = Mathf.Clamp(x, 0f, Mathf.Max(0f, PanelWidth - w));

            popupRt.sizeDelta = new Vector2(w, h);
            popupRt.anchoredPosition = new Vector2(x, curBarH + 6f);
            if (!popupGo.activeSelf) popupGo.SetActive(true);

            UpdateGhost();
        }

        // Gray "ghost" completion after the cursor, like Minecraft shows for the first suggestion.
        [HideFromIl2Cpp]
        private void UpdateGhost()
        {
            string suffix = null;
            var r = sugResult;
            if (!cycling && r.Items.Count > 0 && sugText != null && sugCaret == sugText.Length)
            {
                var it = r.Items[Mathf.Clamp(selected, 0, r.Items.Count - 1)];
                if (it.Text.StartsWith(r.Partial, StringComparison.OrdinalIgnoreCase))
                    suffix = it.Text.Substring(r.Partial.Length);
            }

            if (string.IsNullOrEmpty(suffix))
            {
                if (ghostShown) { ghost.text = ""; ghostShown = false; }
                return;
            }

            string typed = Fixed(sugText);
            float areaW = PanelWidth - 32f;
            float w = measure.GetPreferredValues(typed + Fixed(suffix), 10000f, 0f).x;
            if (w > areaW - 8f)
            {
                if (ghostShown) { ghost.text = ""; ghostShown = false; }
                return;
            }

            ghost.text = "<alpha=#00>" + typed + "<alpha=#77>" + Fixed(suffix);
            ghostShown = true;
        }

        // Pick up live changes to ShowCharCounter (/config): when on, the counter is shown and the
        // text area loses a right margin so typed text can never wrap under it; when off, full width.
        [HideFromIl2Cpp]
        private void ApplyCounterLayout()
        {
            if (areaRt == null || countText == null) return;
            bool on = Settings.ShowCharCounter.Value;
            if (on == counterShown) return;
            counterShown = on;
            Stretch(areaRt, 16f, 6f, on ? counterMargin : 16f, 6f);
            countText.gameObject.SetActive(on);
            if (input != null)
            {
                try { input.text = input.text; } catch { }   // force the input field to re-measure against the new viewport
            }
        }

        // Pick up live changes to MultiLineInput (/config): off = legacy single-line box —
        // lineType SingleLine natively blocks newline entry (Shift+Enter, pastes), lineLimit 1
        // caps the native render to one line, and the scroll is zeroed so the bar and its
        // scrollbar stay at rest. On = multi-line (the bar grows, the wheel scrolls).
        [HideFromIl2Cpp]
        private void ApplyMultiLine()
        {
            if (input == null) return;
            bool want = Settings.MultiLineInput.Value;
            if (want == multiLine) return;
            multiLine = want;
            try { input.lineType = want ? TMP_InputField.LineType.MultiLineNewline : TMP_InputField.LineType.SingleLine; }
            catch { }
            try { input.lineLimit = want ? -1 : 1; }   // -1 = unlimited (TMP's default)
            catch { }
            inputScrollX = 0f;             // mode switch: horizontal follow restarts at the left edge
            targetInputScrollX = 0f;
            if (!want)
            {
                inputScroll = 0f;
                targetInputScroll = 0f;
                inputTick++;             // re-run the scroll pass (clamps, re-hides the handle)
            }
        }

        // Discord-style live counter: "typed / limit" (e.g. 123/450).
        // Cheap to call every frame: it only writes to the TMP when the length actually changed.
        [HideFromIl2Cpp]
        private void UpdateCount()
        {
            if (input == null) return;
            ApplyCounterLayout();
            if (countText == null) return;
            if (!counterShown) return;

            int len = (input.text ?? "").Length;
            if (len == countLen) return;
            countLen = len;

            int max = TextRules.MaxInputChars;
            int left = max - len;
            countText.text = len + "/" + max;
            if (left <= 0) countText.color = new Color(1f, 0.4f, 0.4f, 0.9f);
            else if (left <= max / 5) countText.color = new Color(1f, 0.85f, 0.4f, 0.8f);
            else countText.color = new Color(1f, 1f, 1f, 0.4f);
        }

        // Custom caret: the built-in TMP caret misbehaves in this IL2CPP build (it drifts to
        // mid-line in multi-line text), so it is disabled and we draw a 2px bar of our own
        // (caretRt, a child of the text node so it scrolls with the viewport). Placement comes
        // from a measurement-based pen walk (InputPen) that mirrors CountInputLines — the
        // input's textInfo/characterInfo are stale/garbage in this build, while width probes
        // on the active measure TMP are reliable. The pen re-walks only when the text /
        // caret / counter margin changes (penText cache); on any exception the caret hides.
        [HideFromIl2Cpp]
        private void UpdateCaret()
        {
            if (caretRt == null || input == null) return;
            if (!typing)
            {
                caretRt.gameObject.SetActive(false);
                caretSeenText = null;
                return;
            }
            string t = input.text; if (t == null) t = "";
            if (t.Length == 0)
            {
                caretRt.gameObject.SetActive(false);   // no caret on an empty box
                penText = null;
                return;
            }
            int caret = Mathf.Clamp(input.caretPosition, 0, t.Length);
            if (t != caretSeenText || caret != caretSeenCaret)
            {
                caretSeenText = t;
                caretSeenCaret = caret;
                caretBlinkAt = Time.unscaledTime;   // input happened (typing or caret move) → restart the blink
                caretGateFrame = Time.frameCount + 2;
                inputTick++;                // caret/text changed → re-arm auto-focus-to-caret
                return;
            }
            if (Time.frameCount < caretGateFrame) return;
            float phase = Time.unscaledTime - caretBlinkAt;
            bool on = Mathf.Repeat(phase, 1.0f) < 0.72f;   // ~72% on / 28% off (was ~50% off) — more visible, still blinks
            if (!on) { caretRt.gameObject.SetActive(false); return; }
            try
            {
                // Caret (line, x) from the cached pen walk — textInfo/characterInfo on the
                // input are garbage here (proven: origin == xAdvance == -227 for 8 glyphs);
                // the walk uses the same width probes that size the bar, so its line count
                // always matches the bar height (UpdateInputHeight runs before this).
                if (t != penText || caret != penCaret || counterShown != penMargin)
                {
                    penText = t;
                    penCaret = caret;
                    penMargin = counterShown;
                    InputPen(t, caret, out penLine, out penX, out penTotal);
                }
                int line = penLine;
                float x = penX;
                int totalLines = penTotal;

                // The caret's parent (the text node) is top-pinned and sized to EXACTLY
                // totalLines × InputPitch (or at least the area window), and the text is
                // TopLeft-aligned — so line N's band is [N×InputPitch, (N+1)×InputPitch]
                // from the rect's TOP, and the caret centers in that band.
                float rectH = 32f;
                try { var pr = caretRt.parent as RectTransform; if (pr != null && pr.rect.height > 4f) rectH = pr.rect.height; } catch { }
                float hLine = InputPitch;
                float h = Mathf.Min(24f, hLine * 0.8f);
                if (h < 4f) h = 4f;
                float y = rectH - hLine * (line + 1f) + (hLine - h) * 0.5f;   // centered in line `line`, counted from the top
                if (y < 0f) y = 0f;
                if (y > rectH - h) y = rectH - h;

                if (!caretDiagnosed)
                {
                    caretDiagnosed = true;
                    float areaW = PanelWidth - 16f - (counterShown ? counterMargin : 16f);
                    string plain = TextRules.StripTags(t);
                    LogOnceMsg("Caret", "caretPos=" + caret + " -> line=" + line + " x=" + x.ToString("F1")
                        + " y=" + y.ToString("F1") + " h=" + h.ToString("F1")
                        + " totalLines=" + totalLines + " areaW=" + areaW.ToString("F1")
                        + " rectH=" + rectH.ToString("F1")
                        + " spaceW=" + spaceW.ToString("F2")
                        + " probeTrailingSpace=" + (probeCountsTrailingSpace ? "yes" : "no")
                        + " text=[" + plain.Substring(0, Mathf.Min(24, plain.Length)) + "]");
                }
                caretRt.sizeDelta = new Vector2(2f, h);
                caretRt.anchoredPosition = new Vector2(x, y);
                caretRt.gameObject.SetActive(true);
            }
            catch (Exception e) { LogOnce("Caret", e); caretRt.gameObject.SetActive(false); }
        }

        // Input selection highlight (native quads hidden — selectionColor alpha 0): one rect per
        // visible line the selection spans, in the text node's local space (anchor/pivot (0,0),
        // the same convention as the caret) so the rects scroll with the viewport. Positions come
        // from InputSel — the same pen walk as the caret, plus each finalized line's right edge.
        // Same change-detect + 2-frame settle gate as UpdateCaret: the walk only runs once the
        // measure TMP has settled, and highlight and caret are placed in lockstep.
        [HideFromIl2Cpp]
        private void UpdateSelection()
        {
            if (inputTextRt == null) return;
            if (!typing || input == null)
            {
                HideSelRects();
                selSeenText = null;
                return;
            }
            string t = input.text; if (t == null) t = "";
            int a = -1, f = -1;
            try { a = input.selectionAnchorPosition; } catch { }
            try { f = input.selectionFocusPosition; } catch { }
            int lo = Mathf.Min(a, f);
            int hi = Mathf.Max(a, f);
            bool want = lo >= 0 && hi > lo;   // collapsed / no selection → nothing to draw
            if (t != selSeenText || lo != selSeenLo || hi != selSeenHi || counterShown != selSeenMargin)
            {
                selSeenText = t;
                selSeenLo = lo;
                selSeenHi = hi;
                selSeenMargin = counterShown;
                selGateFrame = Time.frameCount + 2;   // settle, as the caret
                if (!want) HideSelRects();
                return;
            }
            if (Time.frameCount < selGateFrame) return;
            if (!want) { HideSelRects(); return; }

            if (t != selCacheText || lo != selCacheLo || hi != selCacheHi || counterShown != selCacheMargin)
            {
                selCacheText = t;
                selCacheLo = lo;
                selCacheHi = hi;
                selCacheMargin = counterShown;
                try
                {
                    // The hi walk finalizes every line before hi's, so its lineEnds cover every
                    // rect we need; the lo walk only gives us lo's (line, x).
                    InputSel(t, hi, out int hiLine, out float hiX, out float[] le);
                    InputSel(t, lo, out int loLine, out float loX, out float[] _le);
                    selHiLine = hiLine;
                    selHiX = hiX;
                    selLineEnds = le;
                    selLoLine = loLine;
                    selLoX = loX;
                }
                catch (Exception e) { LogOnce("InputSel", e); HideSelRects(); return; }
            }

            int l0 = selLoLine, l1 = selHiLine;
            if (l0 > l1) { int sw = l0; l0 = l1; l1 = sw; }
            while (selRects.Count < l1 + 1) selRects.Add(MakeSelRect());

            float rectH = 32f;
            try
            {
                var pr = selRects[0].parent as RectTransform;
                if (pr != null && pr.rect.height > 4f) rectH = pr.rect.height;
            }
            catch { }

            for (int L = 0; L < selRects.Count; L++)
            {
                RectTransform r = selRects[L];
                if (L < l0 || L > l1) { r.gameObject.SetActive(false); continue; }
                float x0, x1;
                if (L == l0 && L == l1) { x0 = selLoX; x1 = selHiX; }
                else if (L == l0) { x0 = selLoX; x1 = L < selLineEnds.Length ? selLineEnds[L] : selLoX; }
                else if (L == l1) { x0 = 0f; x1 = selHiX; }
                else { x0 = 0f; x1 = L < selLineEnds.Length ? selLineEnds[L] : 0f; }
                if (x1 - x0 < 0.5f) { r.gameObject.SetActive(false); continue; }   // zero-width: skip
                float y = rectH - InputPitch * (L + 1f);
                if (y < 0f) y = 0f;
                r.anchoredPosition = new Vector2(x0, y);
                r.sizeDelta = new Vector2(x1 - x0, InputPitch);
                r.gameObject.SetActive(true);
            }
        }

        [HideFromIl2Cpp]
        private void HideSelRects()
        {
            for (int i = 0; i < selRects.Count; i++)
            {
                var r = selRects[i];
                if (r == null || r.gameObject == null) continue;   // orphaned by a rebuild — skip, don't NRE
                r.gameObject.SetActive(false);
            }
        }

        [HideFromIl2Cpp]
        private RectTransform MakeSelRect()
        {
            var r = NewUi("Sel", inputTextRt);
            r.anchorMin = new Vector2(0f, 0f);
            r.anchorMax = new Vector2(0f, 0f);
            r.pivot = new Vector2(0f, 0f);
            r.sizeDelta = new Vector2(0f, InputPitch);
            var img = r.gameObject.AddComponent<Image>();
            img.color = new Color(0.3f, 0.5f, 1f, 0.45f);
            img.raycastTarget = false;
            // NOTE: renders OVER the glyphs (child of the text node) — that is this mod's
            // established selection look (ShowSelRect: later sibling over the text, alpha 0.45).
            r.gameObject.SetActive(false);
            return r;
        }

        // Discord-style growing input: the bar starts at one line (InputH) and grows with the
        // typed text up to 4 lines (InputH + 3×InputPitch), then scrolls; it shrinks back as you delete.
        // Re-measures only when the text (or the counter margin) actually changes.
        [HideFromIl2Cpp]
        private void UpdateInputHeight()
        {
            if (input == null || barRt == null) return;

            string text = input.text ?? "";
            int len = text.Length;
            int hash = len == 0 ? 0 : text.GetHashCode();
            bool margin = counterShown;
            bool multi = multiLine;
            bool changed = len != heightCacheLen || hash != heightCacheHash || margin != heightCacheMargin || multi != heightCacheMulti;
            if (changed)
            {
                heightCacheLen = len;
                heightCacheHash = hash;
                heightCacheMargin = margin;
                heightCacheMulti = multi;
                curInputLines = multi ? CountInputLines(text) : 1;   // MultiLineInput off: the bar stays one line
                inputTick++;                // text changed → re-arm auto-focus-to-caret
            }

            float newH = Mathf.Clamp(InputH + (curInputLines - 1) * InputPitch, InputH, InputH + 3f * InputPitch);
            if (Mathf.Abs(newH - curBarH) < 0.01f) return;
            curBarH = newH;
            barRt.sizeDelta = new Vector2(PanelWidth, curBarH);
            if (panelRt != null) panelRt.sizeDelta = new Vector2(PanelWidth, ViewportH + Gap + curBarH);
            if (viewportRt != null) viewportRt.anchoredPosition = new Vector2(0f, curBarH + Gap);
            if (popupGo != null && popupGo.activeSelf && popupRt != null)
                popupRt.anchoredPosition = new Vector2(popupRt.anchoredPosition.x, curBarH + 6f);
        }

        // Per-frame input scroll (items 2/3): size the top-anchored text/ghost nodes to the FULL
        // text (curInputLines × InputPitch, at least the area window) and offset them by
        // inputScroll so the RectMask2D area window shows a slice. A positive offset moves the
        // content UP, revealing its bottom — the caret (a child of the text node) scrolls with it.
        // On a text/caret change, re-assert auto-scroll: nudge inputScroll minimally so the
        // caret's line is back in view (a keystroke always wins over a prior manual wheel position).
        // A pure wheel frame (no change) leaves inputScroll alone, so the wheel view persists.
        [HideFromIl2Cpp]
        private void UpdateInputScroll()
        {
            if (input == null || inputTextRt == null || areaRt == null) return;
            if (!typing) return;   // bar hidden; nothing to scroll

            string text = input.text ?? "";
            int caret = Mathf.Clamp(input.caretPosition, 0, text.Length);

            float areaH = areaRt.rect.height; if (areaH < 1f) areaH = 1f;
            float areaW = areaRt.rect.width;  if (areaW < 1f) areaW = 1f;
            float contentH = Mathf.Max(areaH, curInputLines * InputPitch);
            float maxScroll = Mathf.Max(0f, contentH - areaH);
            lastInputMaxScroll = maxScroll;   // input scrollbar hit-test + render
            lastInputContentH = contentH;

            // Recompute the caret line from the CURRENT text+caret (UpdateCaret returns early on
            // the change frame, so its cached penLine is one line stale — trust a fresh walk).
            // Nudge the WHEEL TARGET: the damped inputScroll glides to it (the ~60ms slide IS
            // the smoothing), so a keystroke re-asserts auto-scroll smoothly.
            if (inputTick != scrollTick && text.Length > 0 && maxScroll > 0.5f)
            {
                int line; float _px; int _pt;
                InputPen(text, caret, out line, out _px, out _pt);
                float lineTop = line * InputPitch;
                float lineBottom = (line + 1) * InputPitch;
                if (targetInputScroll > lineTop) targetInputScroll = lineTop;                          // line above window → align to top
                else if (targetInputScroll < lineBottom - areaH) targetInputScroll = lineBottom - areaH; // line below window → align to bottom
            }
            // Single-line horizontal follow (MultiLineInput off): nudge the X target minimally so
            // the caret stays inside the window; a keystroke always wins, same rule as vertical.
            if (!multiLine && inputTick != scrollTick && text.Length > 0)
            {
                int whash = text.GetHashCode();
                if (text.Length != inputWCacheLen || whash != inputWCacheHash || counterShown != inputWCacheMargin)
                {
                    inputWCacheLen = text.Length;
                    inputWCacheHash = whash;
                    inputWCacheMargin = counterShown;
                    string fullPlain = TextRules.StripTags(text);
                    curInputW = Mathf.Max(areaW, MeasurePrefixX(fullPlain, fullPlain.Length));
                }
                float maxScrollX = Mathf.Max(0f, curInputW - areaW);
                if (maxScrollX > 0.5f)
                {
                    string plain = TextRules.StripTags(text);
                    int c = Mathf.Clamp(caret, 0, plain.Length);
                    float caretX = MeasurePrefixX(plain, c);
                    if (caretX > targetInputScrollX + areaW - InputCaretEdgeMargin) targetInputScrollX = caretX - (areaW - InputCaretEdgeMargin);  // caret within margin of right edge
                    else if (caretX < targetInputScrollX) targetInputScrollX = caretX;             // caret left of window
                }
                else curInputW = areaW;
                float maxScrollXAllowed = Mathf.Max(0f, curInputW - areaW + InputCaretEdgeMargin);   // allow the caret to rest at the margin
                inputScrollX = Mathf.Clamp(inputScrollX, 0f, maxScrollXAllowed);
                targetInputScrollX = Mathf.Clamp(targetInputScrollX, 0f, maxScrollXAllowed);
            }
            if (!multiLine && text.Length == 0) { inputScrollX = 0f; targetInputScrollX = 0f; }   // empty box starts at the left edge
            scrollTick = inputTick;
            inputScroll = Mathf.Clamp(inputScroll, 0f, maxScroll);
            targetInputScroll = Mathf.Clamp(targetInputScroll, 0f, maxScroll);

            float contentW = multiLine ? areaW : Mathf.Max(areaW, curInputW);
            Vector2 size = new Vector2(contentW, contentH);
            Vector2 pos = new Vector2(multiLine ? 0f : -inputScrollX, inputScroll);
            inputTextRt.sizeDelta = size;
            inputTextRt.anchoredPosition = pos;
            if (inputGhostRt != null)
            {
                inputGhostRt.sizeDelta = size;
                inputGhostRt.anchoredPosition = pos;
            }
        }

        // Hard-wrap breakpoints of a word WIDER than `areaW`: the character offsets (into the
        // word) where each NEXT line begins, found by greedy longest-prefix width probes. TMP
        // really breaks long words at character boundaries (next glyph would overflow), NOT at
        // areaW multiples — the old Ceil(o/areaW) model gave negative x and miscounted lines.
        // Prefix width is monotone in length, so a binary search per chunk is exact. Words are
        // capped at MaxInputChars (450), so at most a dozen chunks. Returns null if unsplittable.
        [HideFromIl2Cpp]
        private int[] HardWrapBreaks(string word, float areaW)
        {
            int n = word.Length;
            if (n <= 1) return null;
            var br = new List<int>();
            int pos = 0;
            while (pos < n && MeasureWidth(word.Substring(pos)) > areaW)
            {
                string rest = word.Substring(pos);
                int a;
                if (MeasureWidth(rest.Substring(0, 1)) > areaW) a = 1;   // one char wider than the line: it takes a line alone
                else
                {
                    a = 1;                 // width(prefix a) <= areaW (checked above)
                    int b = rest.Length;   // width(prefix b) > areaW (checked in the loop)
                    while (a < b)
                    {
                        int m = (a + b + 1) / 2;
                        if (MeasureWidth(rest.Substring(0, m)) <= areaW) a = m; else b = m - 1;
                    }
                }
                br.Add(pos + a);
                pos += a;
            }
            return br.Count == 0 ? null : br.ToArray();
        }

        // Visible line count of the input text: explicit newlines + word-wrap at the text area width.
        // Built entirely from WIDTH probes (proven reliable in-game; the preferred-HEIGHT probe is
        // not). A word wider than the whole line hard-wraps at character boundaries (HardWrapBreaks)
        // — the old space-split version treated any space-less token as one line, so URLs / long
        // words never grew the box and were clipped under the RectMask2D (only the first line was
        // visible), and the old Ceil(w/areaW) model overcounted lines and poisoned the row width.
        [HideFromIl2Cpp]
        private int CountInputLines(string text)
        {
            string plain = TextRules.StripTags(text);
            if (plain.Length == 0) return 1;
            // Usable width of the text area: the bar is PanelWidth wide, the text area is inset
            // 16px on the left and (counter on ? counterMargin : 16px) on the right — the same
            // insets Stretch() applies at build time.
            float areaW = PanelWidth - 16f - (counterShown ? counterMargin : 16f);
            if (areaW <= 1f) areaW = 1f;
            CalibrateSpace();   // calibrated space advance — see CalibrateSpace

            int lines = 0;       // lines finished by prior paragraphs
            int paraLines = 1;   // visible lines in the current paragraph (a blank one = 1)
            float rowW = 0f;     // width already used on the current visible line (words + spaces)

            int i = 0;
            int n = plain.Length;
            while (i < n)
            {
                char ch = plain[i];
                if (ch == '\r' || ch == '\n')
                {
                    if (ch == '\r' && i + 1 < n && plain[i + 1] == '\n') i++;   // treat \r\n as one break
                    lines += paraLines;
                    paraLines = 1;
                    rowW = 0f;
                    i++;
                    continue;
                }
                if (ch == ' ') { i++; continue; }   // separator; its width is charged when the next word lands

                int start = i;
                while (i < n && plain[i] != ' ' && plain[i] != '\r' && plain[i] != '\n') i++;
                string word = plain.Substring(start, i - start);
                float ww = MeasureWidth(word);

                if (ww > areaW)
                {
                    // Wider than a full line: hard-wraps at character boundaries (TMP's real
                    // model — NOT areaW multiples). The word spans 1 + breaks lines; if it
                    // starts on an empty line (rowW == 0) the first chunk lands on the line
                    // already counted. The line it ends on holds only the LAST chunk, so rowW
                    // must be that chunk's width — the old `rowW = ww` (> areaW) forced every
                    // following word onto its own line.
                    int[] br = HardWrapBreaks(word, areaW);
                    int segs = br == null ? 1 : br.Length + 1;
                    paraLines += rowW == 0f ? Mathf.Max(0, segs - 1) : segs;
                    rowW = br == null ? ww : MeasureWidth(word.Substring(br[br.Length - 1]));
                }
                else if (rowW > 0f && rowW + spaceW + ww > areaW)
                {
                    // fits on its own, but not on the current line → it starts a new line
                    paraLines += 1;
                    rowW = ww;
                }
                else
                {
                    rowW = rowW > 0f ? rowW + spaceW + ww : ww;
                }
            }
            lines += paraLines;
            return lines;
        }

        // Caret (line, x) via a pen walk that mirrors CountInputLines exactly — same width
        // probes, same wrap / hard-wrap / newline decisions — so the caret's line always
        // matches the line count that sizes the bar. totalLines is CountInputLines' result
        // (the full text, not just up to the caret) because the MidlineLeft block is centered
        // over ALL its lines. Caret x is the pen position after the rendered prefix: words are
        // measured by TMP, each rendered space in a run advances by the calibrated space width
        // (a space whose run leads a line, or whose following word wraps / hard-wraps / hits a
        // newline, is dropped by the render and must NOT be charged).
        [HideFromIl2Cpp]
        private void InputPen(string text, int caret, out int line, out float x, out int totalLines)
        {
            line = 0; x = 0f; totalLines = 1;
            string plain = TextRules.StripTags(text);
            int n = plain.Length;
            if (n == 0) return;
            if (!multiLine)
            {
                // Single-line (NoWrap): the text never wraps, so the caret is always on line 0
                // and its x is the measured prefix width — the same formula the horizontal
                // follow-scroll uses (UpdateInputScroll). The wrap walk below only models the
                // multi-line layout, so it must not run here (it would report phantom lines).
                int c = Mathf.Clamp(caret, 0, n);
                line = 0;
                x = MeasurePrefixX(plain, c);
                totalLines = 1;
                return;
            }
            totalLines = CountInputLines(text);
            float areaW = PanelWidth - 16f - (counterShown ? counterMargin : 16f);
            if (areaW <= 1f) areaW = 1f;
            CalibrateSpace();   // calibrated space advance — see CalibrateSpace

            float rowW = 0f;           // width already used on the current visible line
            int penLine = 0;           // line (0-based from the top) of the pen's current position
            float penX = 0f;           // pen x on that line (after the last finished word)
            bool spacePending = false; // a space was seen; only the TRAILING run (end of text) still charges it

            int i = 0;
            while (i < n)
            {
                char ch = plain[i];
                if (ch == '\r' || ch == '\n')
                {
                    if (caret == i) { line = penLine; x = penX; return; }   // a space before the break isn't rendered
                    if (ch == '\r' && i + 1 < n && plain[i + 1] == '\n') i++;   // \r\n = one break, as in CountInputLines
                    if (caret == i + 1) { line = penLine + 1; x = 0f; return; }
                    rowW = 0f;
                    spacePending = false;
                    penLine += 1;
                    penX = 0f;
                    i++;
                    continue;
                }
                if (ch == ' ')
                {
                    if (caret == i)
                    {
                        // Caret inside a space run: each rendered space before the caret
                        // advances the pen by the calibrated width. If the run is DROPPED by
                        // the render — it leads the line, or the word after it wraps /
                        // hard-wraps / hits a newline — none of it renders, so the caret sits
                        // at the previous word's end (penX).
                        int r = i;
                        while (r > 0 && plain[r - 1] == ' ') r--;
                        int s = i - r;
                        int j = i;
                        while (j < n && plain[j] == ' ') j++;
                        bool dropped;
                        if (j >= n) dropped = false;   // trailing run: renders, caret after it
                        else if (plain[j] == '\r' || plain[j] == '\n') dropped = true;
                        else
                        {
                            int k = j;
                            while (k < n && plain[k] != ' ' && plain[k] != '\r' && plain[k] != '\n') k++;
                            float wwNext = MeasureWidth(plain.Substring(j, k - j));
                            dropped = (rowW == 0f) || (wwNext > areaW) || (rowW + spaceW + wwNext > areaW);
                        }
                        line = penLine;
                        x = dropped ? penX : penX + s * spaceW;
                        return;
                    }
                    i++;
                    spacePending = true;
                    continue;
                }

                int start = i;
                while (i < n && plain[i] != ' ' && plain[i] != '\r' && plain[i] != '\n') i++;
                string word = plain.Substring(start, i - start);
                float ww = MeasureWidth(word);

                if (ww > areaW)
                {
                    // Wider than a full line: hard-wraps at the SAME character-boundary
                    // breakpoints CountInputLines uses (HardWrapBreaks — lockstep, so the
                    // caret's line always matches the bar height). The caret's line/x come
                    // from the ACTUAL break offsets (the old Ceil(o/areaW) could go negative
                    // and was off by whole chunks); rowW becomes the last chunk's width.
                    int[] br = HardWrapBreaks(word, areaW);
                    int head = (rowW > 0f) ? 1 : 0;   // rowW > 0: the word starts on a NEW line (its space is dropped)
                    if (caret >= start && caret <= i)
                    {
                        int o = caret - start;        // chars into the word
                        int idx = 0;
                        if (br != null) while (idx < br.Length && br[idx] <= o) idx++;
                        int lineStart = (idx > 0) ? br[idx - 1] : 0;   // char where the caret's line begins
                        line = penLine + head + idx;
                        x = (o > lineStart) ? MeasureWidth(word.Substring(lineStart, o - lineStart)) : 0f;
                        return;
                    }
                    rowW = br == null ? ww : MeasureWidth(word.Substring(br[br.Length - 1]));
                    spacePending = false;
                    penLine += head + (br == null ? 0 : br.Length);
                    penX = rowW;
                }
                else if (rowW > 0f && rowW + spaceW + ww > areaW)
                {
                    // fits on its own, but not on the current line → starts a new line; the
                    // space before it is dropped (same as CountInputLines)
                    if (caret >= start && caret <= i)
                    {
                        float o = (caret > start) ? MeasureWidth(word.Substring(0, caret - start)) : 0f;
                        line = penLine + 1;
                        x = o;
                        return;
                    }
                    rowW = ww;
                    spacePending = false;
                    penLine += 1;
                    penX = ww;
                }
                else
                {
                    // fits on the current line — charge the whole space run before this word
                    // at the calibrated width (0 when it leads the line, as the render does)
                    int r = start;
                    while (r > 0 && plain[r - 1] == ' ') r--;
                    float sp = (rowW > 0f) ? (start - r) * spaceW : 0f;
                    if (caret >= start && caret <= i)
                    {
                        float o = (caret > start) ? MeasureWidth(word.Substring(0, caret - start)) : 0f;
                        line = penLine;
                        x = penX + sp + o;
                        return;
                    }
                    rowW += sp + ww;
                    spacePending = false;
                    penX += sp + ww;
                }
            }
            // caret == n: end of text (a trailing space run charges its width, as it renders)
            line = penLine;
            x = penX;
            if (spacePending)
            {
                int r = n - 1;
                while (r >= 0 && plain[r] == ' ') r--;
                x += (n - 1 - r) * spaceW;
            }
        }

        // Selection variant of InputPen: walks the SAME way (same case order, same dropped-space
        // rules) so its (line, x) is identical to the caret's, and EARLY-RETURNS once the target
        // index is passed. While walking it records each finalized line's right edge in
        // lineEnds — a line is finalized the moment the walk leaves it (newline → penX, since a
        // space before the break isn't rendered; soft-wrap → penX before the wrapping word;
        // hard-wrap → each finished chunk's width; end of text → penX + the trailing run).
        // The caller walks hi first: its lineEnds cover every line before hi's, which is all
        // the rects need (a line's own endpoint is always the selection's x, never lineEnds).
        [HideFromIl2Cpp]
        private void InputSel(string text, int caret, out int line, out float x, out float[] lineEnds)
        {
            line = 0; x = 0f; lineEnds = new float[0];
            string plain = TextRules.StripTags(text);
            int n = plain.Length;
            if (n == 0) return;
            if (!multiLine)
            {
                // Single-line (NoWrap): the whole selection lives on line 0 — the same measured
                // prefix width as the InputPen fast path. lineEnds only feeds intermediate
                // lines, which cannot exist here; the full text width is the safe entry.
                int c = Mathf.Clamp(caret, 0, n);
                line = 0;
                x = MeasurePrefixX(plain, c);
                lineEnds = new float[] { MeasurePrefixX(plain, n) };
                return;
            }
            float areaW = PanelWidth - 16f - (counterShown ? counterMargin : 16f);
            if (areaW <= 1f) areaW = 1f;
            CalibrateSpace();   // calibrated space advance — see CalibrateSpace

            float rowW = 0f;
            int penLine = 0;
            float penX = 0f;
            bool spacePending = false;
            var ends = new List<float>();
            void EndLine(int L, float w) { while (ends.Count <= L) ends.Add(0f); ends[L] = w; }

            int i = 0;
            while (i < n)
            {
                char ch = plain[i];
                if (ch == '\r' || ch == '\n')
                {
                    if (caret == i) { line = penLine; x = penX; lineEnds = ends.ToArray(); return; }
                    if (ch == '\r' && i + 1 < n && plain[i + 1] == '\n') i++;   // \r\n = one break, as in InputPen
                    EndLine(penLine, penX);   // a space before the break isn't rendered (record BEFORE the i+1 early return)
                    if (caret == i + 1) { line = penLine + 1; x = 0f; lineEnds = ends.ToArray(); return; }
                    rowW = 0f;
                    spacePending = false;
                    penLine += 1;
                    penX = 0f;
                    i++;
                    continue;
                }
                if (ch == ' ')
                {
                    if (caret == i)
                    {
                        int r = i;
                        while (r > 0 && plain[r - 1] == ' ') r--;
                        int s = i - r;
                        int j = i;
                        while (j < n && plain[j] == ' ') j++;
                        bool dropped;
                        if (j >= n) dropped = false;   // trailing run: renders, caret after it
                        else if (plain[j] == '\r' || plain[j] == '\n') dropped = true;
                        else
                        {
                            int k = j;
                            while (k < n && plain[k] != ' ' && plain[k] != '\r' && plain[k] != '\n') k++;
                            float wwNext = MeasureWidth(plain.Substring(j, k - j));
                            dropped = (rowW == 0f) || (wwNext > areaW) || (rowW + spaceW + wwNext > areaW);
                        }
                        line = penLine;
                        x = dropped ? penX : penX + s * spaceW;
                        lineEnds = ends.ToArray();
                        return;
                    }
                    i++;
                    spacePending = true;
                    continue;
                }

                int start = i;
                while (i < n && plain[i] != ' ' && plain[i] != '\r' && plain[i] != '\n') i++;
                string word = plain.Substring(start, i - start);
                float ww = MeasureWidth(word);

                if (ww > areaW)
                {
                    int[] br = HardWrapBreaks(word, areaW);
                    int head = (rowW > 0f) ? 1 : 0;   // rowW > 0: the word starts on a NEW line (its space is dropped)
                    if (head == 1) EndLine(penLine, penX);
                    int cs = 0;
                    // Record the end of every hard-wrapped piece; the final piece
                    // (word.Substring(br[br.Length - 1])) is a CONTINUING line — its width is
                    // carried in rowW/penX below and its end is finalized by the next transition
                    // or at end-of-text. (Recording all leading pieces is what lets a selection
                    // spanning the token's middle lines draw them — the second-to-last piece is
                    // included here, not dropped.)
                    if (br != null)
                        for (int b = 0; b < br.Length; b++)
                        {
                            EndLine(penLine + head + b, MeasureWidth(word.Substring(cs, br[b] - cs)));
                            cs = br[b];
                        }
                    if (caret >= start && caret <= i)
                    {
                        int o = caret - start;        // chars into the word
                        int idx = 0;
                        if (br != null) while (idx < br.Length && br[idx] <= o) idx++;
                        int lineStart = (idx > 0) ? br[idx - 1] : 0;
                        line = penLine + head + idx;
                        x = (o > lineStart) ? MeasureWidth(word.Substring(lineStart, o - lineStart)) : 0f;
                        lineEnds = ends.ToArray();
                        return;
                    }
                    rowW = br == null ? ww : MeasureWidth(word.Substring(br[br.Length - 1]));
                    spacePending = false;
                    penLine += head + (br == null ? 0 : br.Length);
                    penX = rowW;
                }
                else if (rowW > 0f && rowW + spaceW + ww > areaW)
                {
                    EndLine(penLine, penX);   // record BEFORE the early return: lo may sit on this line
                    if (caret >= start && caret <= i)
                    {
                        float o = (caret > start) ? MeasureWidth(word.Substring(0, caret - start)) : 0f;
                        line = penLine + 1;
                        x = o;
                        lineEnds = ends.ToArray();
                        return;
                    }
                    rowW = ww;
                    spacePending = false;
                    penLine += 1;
                    penX = ww;
                }
                else
                {
                    int r = start;
                    while (r > 0 && plain[r - 1] == ' ') r--;
                    float sp = (rowW > 0f) ? (start - r) * spaceW : 0f;
                    if (caret >= start && caret <= i)
                    {
                        float o = (caret > start) ? MeasureWidth(word.Substring(0, caret - start)) : 0f;
                        line = penLine;
                        x = penX + sp + o;
                        lineEnds = ends.ToArray();
                        return;
                    }
                    rowW += sp + ww;
                    spacePending = false;
                    penX += sp + ww;
                }
            }
            // caret == n: end of text (a trailing space run charges its width, as it renders)
            line = penLine;
            x = penX;
            if (spacePending)
            {
                int r = n - 1;
                while (r >= 0 && plain[r] == ' ') r--;
                x += (n - 1 - r) * spaceW;
            }
            EndLine(penLine, x);
            lineEnds = ends.ToArray();
        }

        // Width of text in the popup (22 pt) using the 24 pt measuring helper.
        [HideFromIl2Cpp]
        private float TextW(string s)
        {
            try { return measure.GetPreferredValues(Fixed(s), 10000f, 0f).x * (22f / 24f); }
            catch { return s.Length * 11f; }
        }

        // Shortens `s` with an ellipsis until it fits in `max` width.
        [HideFromIl2Cpp]
        private string FitText(string s, float max)
        {
            if (string.IsNullOrEmpty(s) || TextW(s) <= max) return s;
            int lo = 0, hi = s.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (TextW(s.Substring(0, mid) + "\u2026") <= max) lo = mid; else hi = mid - 1;
            }
            return lo > 0 ? s.Substring(0, lo).TrimEnd() + "\u2026" : "\u2026";
        }

        // Make arbitrary text safe for TMP rich text without changing how wide it draws.
        private static string Fixed(string s) => (s ?? "").Replace('<', '\u2039');

        // =====================================================================
        //  Ping sound
        // =====================================================================

        [HideFromIl2Cpp]
        private void PlayPing()
        {
            if (!Settings.MentionSound.Value || Time.unscaledTime < nextPing) return;
            nextPing = Time.unscaledTime + 0.5f;

            try
            {
                if (pingClip == null)
                {
                    const int rate = 44100;
                    int n = (int)(rate * 0.30f);
                    var data = new float[n];
                    for (int i = 0; i < n; i++)
                    {
                        float t = i / (float)rate;
                        bool second = t >= 0.11f;
                        float f = second ? 1318.5f : 880f;
                        float local = second ? t - 0.11f : t;
                        float env = Mathf.Exp(-local * 16f) * Mathf.Min(1f, local * 400f);
                        data[i] = Mathf.Sin(2f * Mathf.PI * f * t) * env * 0.5f;
                    }
                    pingClip = AudioClip.Create("TextChatPing", n, 1, rate, false);
                    pingClip.SetData(data, 0);

                    audioSrc = gameObject.AddComponent<AudioSource>();
                    audioSrc.playOnAwake = false;
                    audioSrc.spatialBlend = 0f;
                }
                audioSrc.PlayOneShot(pingClip, Mathf.Clamp01(Settings.PingVolume.Value));
            }
            catch (Exception e) { LogOnce("Ping", e); }
        }

        // =====================================================================
        //  UI construction
        // =====================================================================

        [HideFromIl2Cpp]
        private void EnsureUi()
        {
            if (uiBuilt || uiFailures >= 3 || Time.unscaledTime < nextUiAttempt) return;
            try
            {
                if (cmdCtx == null) cmdCtx = new CmdContext(this);
                if (chatFont == null) BuildFont();
                if (roundedSprite == null) roundedSprite = BuildSprite(32, 11f, 13f);
                if (pillSprite == null) pillSprite = BuildSprite(8, 4f, 4f);
                if (!iconsTried) BuildIcons();
                BuildCanvas();
                uiBuilt = true;
                uiVisible = true;
            }
            catch (Exception e)
            {
                LogOnce("BuildUi", e);
                uiFailures++;
                nextUiAttempt = Time.unscaledTime + 5f;
                if (root != null) { try { UnityEngine.Object.Destroy(root); } catch { } root = null; }
                pool.Clear();
            }
        }

        [HideFromIl2Cpp]
        private void BuildFont()
        {
            // Latin first, then CJK / Thai / Indic / symbols as fallbacks. Missing fonts are skipped.
            string[] families =
            {
                "Segoe UI", "Microsoft YaHei", "Microsoft JhengHei", "Malgun Gothic", "Yu Gothic",
                "Nirmala UI", "Leelawadee UI", "Segoe UI Symbol", "Arial Unicode MS"
            };

            TMP_FontAsset primary = null;
            var fallbacks = new Il2CppSystem.Collections.Generic.List<TMP_FontAsset>();

            foreach (var fam in families)
            {
                try
                {
                    var fa = TMP_FontAsset.CreateFontAsset(fam, "Regular", 48);
                    if (fa == null) continue;
                    fa.name = "TextChat_" + fam;
                    fa.hideFlags = HideFlags.DontUnloadUnusedAsset;
                    try { fa.isMultiAtlasTexturesEnabled = true; } catch { }

                    if (primary == null) primary = fa;
                    else fallbacks.Add(fa);
                }
                catch (Exception e) { LogOnce("Font " + fam, e); }
            }

            if (primary == null) primary = TMP_Settings.defaultFontAsset;
            else primary.fallbackFontAssetTable = fallbacks;

            chatFont = primary;
        }

        private static Sprite BuildSprite(int size, float radius, float border)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.hideFlags = HideFlags.HideAndDontSave;

            float half = size * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float px = Mathf.Abs(x + 0.5f - half) - (half - radius);
                    float py = Mathf.Abs(y + 0.5f - half) - (half - radius);
                    float ox = Mathf.Max(px, 0f);
                    float oy = Mathf.Max(py, 0f);
                    float sd = Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(px, py), 0f) - radius;
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(0.5f - sd)));
                }
            }
            tex.Apply();

            var sprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0,
                SpriteMeshType.FullRect, new Vector4(border, border, border, border));
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        [HideFromIl2Cpp]
        private void BuildCanvas()
        {
            root = new GameObject("TextChat_Canvas");
            UnityEngine.Object.DontDestroyOnLoad(root);

            canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 5000;

            var scaler = root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            var rootRt = root.GetComponent<RectTransform>();

            // --- panel: docked right, vertically centered ---
            panelRt = NewUi("Panel", rootRt);
            panelRt.anchorMin = panelRt.anchorMax = panelRt.pivot = new Vector2(1f, 0.5f);
            panelRt.sizeDelta = new Vector2(PanelWidth, PanelH);
            lastOffX = lastOffY = lastHud = float.NaN;
            UpdatePanelPosition();

            // --- viewport (message history) ---
            viewportRt = NewUi("Viewport", panelRt);
            var viewport = viewportRt;
            viewport.anchorMin = viewport.anchorMax = viewport.pivot = Vector2.zero;
            viewport.anchoredPosition = new Vector2(0f, curBarH + Gap);
            viewport.sizeDelta = new Vector2(PanelWidth, ViewportH);

            bgRt = NewUi("Background", viewport);
            bgRt.anchorMin = bgRt.anchorMax = bgRt.pivot = Vector2.zero;
            bgRt.anchoredPosition = Vector2.zero;
            bgRt.sizeDelta = new Vector2(PanelWidth, 0f);
            bgImg = bgRt.gameObject.AddComponent<Image>();
            bgImg.sprite = roundedSprite;
            bgImg.type = Image.Type.Sliced;
            bgImg.raycastTarget = false;
            bgImg.color = new Color(0.04f, 0.04f, 0.06f, 0f);

            maskRt = NewUi("Lines", viewport);
            Stretch(maskRt, 0f, 0f, 0f, 0f);
            maskRt.gameObject.AddComponent<RectMask2D>();

            // --- scroll bar ---
            float trackH = ViewportH - 2f * TrackPadV;
            var track = NewUi("ScrollTrack", viewport);
            track.anchorMin = track.anchorMax = track.pivot = Vector2.zero;
            track.anchoredPosition = new Vector2(TrackX, TrackPadV);
            track.sizeDelta = new Vector2(TrackW, trackH);
            var trackImg = track.gameObject.AddComponent<Image>();
            trackImg.sprite = pillSprite;
            trackImg.type = Image.Type.Sliced;
            trackImg.raycastTarget = false;
            trackImg.color = new Color(1f, 1f, 1f, 0.10f);

            handleRt = NewUi("ScrollHandle", track);
            handleRt.anchorMin = handleRt.anchorMax = handleRt.pivot = Vector2.zero;
            handleRt.anchoredPosition = Vector2.zero;
            handleRt.sizeDelta = new Vector2(TrackW, 60f);
            handleImg = handleRt.gameObject.AddComponent<Image>();
            handleImg.sprite = pillSprite;
            handleImg.type = Image.Type.Sliced;
            handleImg.raycastTarget = false;
            handleImg.color = new Color(1f, 1f, 1f, 0.4f);

            trackGo = track.gameObject;
            trackGo.SetActive(false);

            // --- text measuring helper (never shows text) ---
            var meas = NewUi("Measure", rootRt);
            meas.anchorMin = meas.anchorMax = meas.pivot = Vector2.zero;
            meas.sizeDelta = new Vector2(LineWidth, MinLineHeight);
            measure = meas.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(measure, 24f, TextAlignmentOptions.TopLeft, true);
            CalibratePitch();   // measure the font's real 24f line pitch while the probe TMP is fresh

            // --- input bar ---
            barRt = NewUi("InputBar", panelRt);
            var bar = barRt;
            bar.gameObject.SetActive(false); // stay inactive until fully set up
            bar.anchorMin = bar.anchorMax = bar.pivot = Vector2.zero;
            bar.anchoredPosition = Vector2.zero;
            bar.sizeDelta = new Vector2(PanelWidth, curBarH);

            barImg = bar.gameObject.AddComponent<Image>();
            barImg.sprite = roundedSprite;
            barImg.type = Image.Type.Sliced;
            barImg.color = new Color(0.08f, 0.08f, 0.11f, 0.92f);
            barImg.raycastTarget = true; // clicking the bar keeps focus on the text box

            areaRt = NewUi("TextArea", bar);
            var area = areaRt;
            Stretch(areaRt, 16f, 6f, Settings.ShowCharCounter.Value ? counterMargin : 16f, 6f);
            areaRt.gameObject.AddComponent<RectMask2D>();

            // drawn first = behind the real text. Top-anchored with an explicit content height
            // (UpdateInputScroll sizes + moves it every frame) — a stretched node can't be scrolled.
            var gh = NewUi("Ghost", area);
            TopLeftPin(gh);
            inputGhostRt = gh;
            ghost = gh.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(ghost, 24f, TextAlignmentOptions.TopLeft, true); // TopLeft + Normal: the text node is top-pinned and content-sized — centering/NoWrap were part of the multi-line misalignment
            ghost.color = Color.white;

            var ph = NewUi("Placeholder", area);
            Stretch(ph, 0f, 0f, 0f, 0f);
            var phText = ph.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(phText, 24f, TextAlignmentOptions.TopLeft, false); // TopLeft: the typed text node is TopLeft in the SAME rect —
                                                                          // matching the alignment removes the first-character vs placeholder vertical drift
            phText.overflowMode = TextOverflowModes.Ellipsis;
            phText.text = "Type a message…";
            phText.color = new Color(1f, 1f, 1f, 0.35f);

            var txt = NewUi("Text", area);
            TopLeftPin(txt);
            inputTextRt = txt;
            var txtText = txt.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(txtText, 24f, TextAlignmentOptions.TopLeft, true); // TopLeft + Normal: block top = rect top (no centering drift); explicit Normal so wrapping can't silently break in a future build
            txtText.color = Color.white;

            // Custom caret: a 2px bar child of the text node (stretches with it and scrolls with the viewport).
            // Positioned every frame from textInfo; the built-in TMP caret is disabled below.
            var cr = NewUi("Caret", txt);
            // anchor (0,0) + pivot (0,0): anchoredPosition is then directly in the text node's
            // charInfo space (bottom-left origin) — the same convention as the working
            // selection rects (DrawSelRange/ShowSelRect position children this way).
            cr.anchorMin = new Vector2(0f, 0f);
            cr.anchorMax = new Vector2(0f, 0f);
            cr.pivot = new Vector2(0f, 0f);
            cr.sizeDelta = new Vector2(2f, 24f);
            cr.anchoredPosition = Vector2.zero;
            var crImg = cr.gameObject.AddComponent<Image>();
            crImg.color = Color.white;
            crImg.raycastTarget = false;
            cr.gameObject.SetActive(false);
            caretRt = cr;

            input = bar.gameObject.AddComponent<TMP_InputField>();
            input.textViewport = null;   // UpdateInputScroll owns the text node's rect (content height,
                                        // top-anchored, scrolled); letting TMP fit it to a viewport would
                                        // squash it back to the area and undo the scroll
            input.textComponent = txtText;
            input.placeholder = phText;
            input.targetGraphic = barImg;
            input.transition = Selectable.Transition.None;
            try { input.lineType = TMP_InputField.LineType.MultiLineNewline; }
            catch { try { input.lineType = TMP_InputField.LineType.SingleLine; } catch { } }
            multiLine = Settings.MultiLineInput.Value;
            if (!multiLine)
            {
                try { input.lineType = TMP_InputField.LineType.SingleLine; } catch { }
                try { input.lineLimit = 1; } catch { }
            }
            input.contentType = TMP_InputField.ContentType.Standard;
            input.characterLimit = TextRules.MaxInputChars;
            input.richText = false;
            input.onFocusSelectAll = false;
            input.resetOnDeActivation = false;
            input.restoreOriginalTextOnEscape = false;
            input.shouldHideMobileInput = true;
            input.customCaretColor = true;
            input.caretColor = Color.white;
            input.caretWidth = 0;   // built-in TMP caret disabled — we draw our own (caretRt)
            input.selectionColor = new Color(0.3f, 0.5f, 1f, 0f);   // native selection quads hidden — we draw our own (selRects) from pen-walk geometry

            // Arrow keys must not move the UI selection to some other button in the scene.
            try
            {
                var nav = input.navigation;
                nav.mode = Navigation.Mode.None;
                input.navigation = nav;
            }
            catch (Exception e) { LogOnce("Navigation", e); }

            // Live character counter (Discord-style): "typed / limit", plain text bottom-right of the bar
            // (no background pill — the text area keeps a right margin so typed text never wraps under it).
            var cnt = NewUi("Count", bar);
            cnt.anchorMin = new Vector2(1f, 0f);
            cnt.anchorMax = new Vector2(1f, 0f);
            cnt.pivot = new Vector2(1f, 0f);
            cnt.anchoredPosition = new Vector2(-12f, 8f);
            cnt.sizeDelta = new Vector2(96f, 24f);
            var cntText = NewUi("Text", cnt);
            Stretch(cntText, 5f, 0f, 5f, 0f);
            countText = cntText.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(countText, 16f, TextAlignmentOptions.MidlineRight, false);
            countText.raycastTarget = false; // never intercept clicks meant for the input bar
            countText.gameObject.SetActive(Settings.ShowCharCounter.Value);
            counterShown = Settings.ShowCharCounter.Value;
            UpdateCount();

            // Counter margin: measure the counter's real text width on the ACTIVE `measure` TMP
            // (a child of the panel root) — the counter's OWN TMP can't be probed here, because
            // the bar hierarchy is still inactive and this TMP/IL2CPP build returns garbage from
            // GetPreferredValues on an inactive hierarchy (runtime log: cw=5.8f -> margin 50.8f,
            // which let typed text wrap under the counter). The counter font is 16f, so the probe
            // temporarily borrows that size from the measure TMP (24f) and restores it.
            try
            {
                float savedFs = measure.fontSize;
                measure.fontSize = 16f;
                float cw = MeasureWidth("999/999");
                measure.fontSize = savedFs;
                if (cw > 20f && cw < 400f)
                {
                    // The counter text ends at barW-17 (12f block inset + 5f text inset); the
                    // +32f keeps the typed text's right edge ~15f clear of it at full width.
                    counterMargin = Mathf.CeilToInt(cw) + 32f;
                    if (Settings.ShowCharCounter.Value) Stretch(areaRt, 16f, 6f, counterMargin, 6f);
                }
                LogOnceMsg("Counter", "measured cw=" + cw.ToString("F1") + " margin=" + counterMargin.ToString("F0"));
            }
            catch (Exception e) { LogOnce("Counter", e); }

            // --- input-bar scroll bar: track + handle in the bar's right-edge strip (outside the
            // text's wrap width and the counter). Sized/positioned every frame in LayoutLines —
            // the bar height grows with the text, unlike the fixed history viewport. ---
            var itr = NewUi("InputTrack", bar);
            itr.anchorMin = itr.anchorMax = itr.pivot = Vector2.zero;
            itr.anchoredPosition = new Vector2(InputTrackX, InputTrackPad);
            itr.sizeDelta = new Vector2(TrackW, 32f);
            var itrImg = itr.gameObject.AddComponent<Image>();
            itrImg.sprite = pillSprite;
            itrImg.type = Image.Type.Sliced;
            itrImg.raycastTarget = false;
            itrImg.color = new Color(1f, 1f, 1f, 0.10f);

            var ih = NewUi("InputHandle", itr);
            ih.anchorMin = ih.anchorMax = ih.pivot = Vector2.zero;
            ih.anchoredPosition = Vector2.zero;
            ih.sizeDelta = new Vector2(TrackW, 28f);
            inputHandleImg = ih.gameObject.AddComponent<Image>();
            inputHandleImg.sprite = pillSprite;
            inputHandleImg.type = Image.Type.Sliced;
            inputHandleImg.raycastTarget = false;
            inputHandleImg.color = new Color(1f, 1f, 1f, 0.40f);

            inputTrackRt = itr;
            inputHandleRt = ih;
            inputTrackGo = itr.gameObject;
            inputTrackGo.SetActive(false); // LayoutLines shows it when 5+ lines overflow

            inputBar = bar.gameObject;

            // --- suggestion popup (above the input bar) ---
            popupRt = NewUi("Suggestions", panelRt);
            popupRt.anchorMin = popupRt.anchorMax = popupRt.pivot = Vector2.zero;
            popupRt.sizeDelta = new Vector2(200f, 60f);
            var popImg = popupRt.gameObject.AddComponent<Image>();
            popImg.sprite = roundedSprite;
            popImg.type = Image.Type.Sliced;
            popImg.raycastTarget = false;
            popImg.color = new Color(0.05f, 0.05f, 0.08f, 1f);   // fully opaque so the history never shows through

            // its own canvas = always drawn above the chat history lines
            var popCanvas = popupRt.gameObject.AddComponent<Canvas>();
            popCanvas.overrideSorting = true;
            popCanvas.sortingOrder = 5001;

            // single TMP holds the whole popup (v1.4.0 look): usage line, rows, footer
            var pt = NewUi("PopupText", popupRt);
            Stretch(pt, 13, 7, 13, 7);
            popupText = pt.gameObject.AddComponent<TextMeshProUGUI>();
            StyleText(popupText, 22f, TextAlignmentOptions.TopLeft, false);
            popupText.color = Color.white; // the rich tags set the actual colors

            popupGo = popupRt.gameObject;
            popupGo.SetActive(false);

            BuildDialog(panelRt);
        }

        [HideFromIl2Cpp]
        private void StyleText(TextMeshProUGUI t, float size, TextAlignmentOptions align, bool wrap)
        {
            if (chatFont != null) t.font = chatFont;
            t.fontSize = size;
            t.alignment = align;
            t.richText = true;
            t.raycastTarget = false;
            t.textWrappingMode = wrap ? TextWrappingModes.Normal : TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Overflow;
        }

        // The icon (or text badge) shown before a stream viewer's name. The badge appears when the
        // "Show icons" setting is off, or when the sprite failed to build.
        [HideFromIl2Cpp]
        private string PlatformIcon(StreamPlatform p)
        {
            string b = BadgeFor(p);
            if (Settings.StreamLinkIcons.Value && (p == StreamPlatform.Twitch ? twitchSprite != null : youtubeSprite != null)) return "";
            return b;
        }

        // The platform's constant text badge (Twitch purple, YouTube red).
        [HideFromIl2Cpp]
        private string BadgeFor(StreamPlatform? p)
        {
            if (p == null) return null;
            return p == StreamPlatform.Twitch ? "<color=#9146FF><b>[Twitch]</b></color> " : "<color=#FF4040><b>[YouTube]</b></color> ";
        }

        // "Show icons" was toggled: swap the badge in/out of each stream line's Rich (it always
        // sits at Rich's start) so the icon and the badge are never both shown.
        [HideFromIl2Cpp]
        private void Rebadge(Entry e)
        {
            if (e.Badge == null) return;
            bool hasSprite = e.Platform == StreamPlatform.Twitch ? twitchSprite != null : youtubeSprite != null;
            bool wantBadge = !Settings.StreamLinkIcons.Value || !hasSprite;
            bool hasBadge = e.Rich != null && e.Rich.StartsWith(e.Badge);
            if (wantBadge == hasBadge) return;

            string body = hasBadge ? e.Rich.Substring(e.Badge.Length) : e.Rich;
            string next = wantBadge ? e.Badge + body : body;
            int delta = next.Length - e.Rich.Length;
            e.Rich = next;
            if (e.Emotes != null)
                for (int i = 0; i < e.Emotes.Count; i++) { e.Emotes[i].Start += delta; e.Emotes[i].End += delta; }
            e.Plain = TextRules.StripTags(e.Stamp + e.Rich);
            e.CpOffsets = null;
            e.Head = null;
            e.Seg = null;
            e.Dirty = 3;
        }

        // Builds the Twitch / YouTube icons: the real logos baked into the DLL (raw RGBA) first, then the
        // code-drawn fallback atlas if one is missing. If all else fails, the text badges are used.
        [HideFromIl2Cpp]
        private void BuildIcons()
        {
            iconsTried = true;

            try
            {
                twitchSprite = MakeRgbaSprite(StreamIcons.GetTwitchIcon());
                youtubeSprite = MakeRgbaSprite(StreamIcons.GetYouTubeIcon());
            }
            catch (Exception e)
            {
                twitchSprite = null;
                youtubeSprite = null;
                LogOnce("Icons", e);
            }

            Sprite[] atlas = null;
            if (twitchSprite == null || youtubeSprite == null)
            {
                Plugin.Instance.Log.LogWarning("[TextChat] Baked stream icons unavailable (Twitch=" + (twitchSprite != null)
                    + ", YouTube=" + (youtubeSprite != null) + "); falling back to the code-drawn atlas.");
                try { atlas = MakeAtlasSprites(); }
                catch (Exception e) { atlas = null; LogOnce("Icons", e); }
            }
            if (twitchSprite == null && atlas != null) twitchSprite = atlas[0];
            if (youtubeSprite == null && atlas != null) youtubeSprite = atlas[1];
            if (twitchSprite == null || youtubeSprite == null)
                Plugin.Instance.Log.LogWarning("[TextChat] Stream icons are completely unavailable; using [Twitch]/[YouTube] text badges instead.");
        }

        // The pixel half of MakeRgbaSprite: a blob (int32 w + int32 h + w*h*4 RGBA, row 0 = bottom)
        // to a Color32[] ready for SetPixels32. Per-pixel assignment — Buffer.BlockCopy into a
        // Color32[] throws under BepInEx/IL2CPP ("Object must be an array of primitives").
        // Returns null when the blob is missing or malformed.
        [HideFromIl2Cpp]
        private static Color32[] RgbaToColor32(byte[] rgba)
        {
            if (rgba == null || rgba.Length < 8) return null;
            int w = BitConverter.ToInt32(rgba, 0);
            int h = BitConverter.ToInt32(rgba, 4);
            if (w <= 0 || h <= 0 || rgba.Length != 8 + w * h * 4) return null;
            var px = new Color32[w * h];
            int o = 8;
            for (int i = 0; i < w * h; i++)
            {
                px[i] = new Color32(rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]);
                o += 4;
            }
            return px;
        }

        // Builds a sprite from a baked RGBA blob (see StreamIcons): int32 width + int32 height, then w*h*4 bytes of RGBA.
        // Returns null when the blob is missing or malformed.
        private static Sprite MakeRgbaSprite(byte[] rgba)
        {
            if (rgba == null || rgba.Length < 8) return null;
            int w = BitConverter.ToInt32(rgba, 0);
            int h = BitConverter.ToInt32(rgba, 4);
            if (w <= 0 || h <= 0 || rgba.Length != 8 + w * h * 4) return null;

            var px = RgbaToColor32(rgba);
            if (px == null) return null;

            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.SetPixels32(px);
            tex.Apply();

            var sprite = Sprite.Create(tex, new Rect(0f, 0f, w, h), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(4f, 4f, 4f, 4f));
            if (sprite != null) sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        // The no-PNG fallback: draws the two icons into one 128x64 texture and cuts out a sprite for each half.
        private static Sprite[] MakeAtlasSprites()
        {
            byte[] px = StreamIcons.RenderAtlas();
            int w = StreamIcons.AtlasWidth, h = StreamIcons.AtlasHeight;
            if (px == null || px.Length < w * h * 4) throw new InvalidOperationException("atlas pixel buffer is the wrong size");
            var cols = new Color32[w * h];   // one SetPixels32 instead of w*h SetPixel calls (same per-pixel rule as MakeRgbaSprite)
            for (int i = 0, o = 0; i < w * h; i++, o += 4)
                cols[i] = new Color32(px[o], px[o + 1], px[o + 2], px[o + 3]);

            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.SetPixels32(cols);
            tex.Apply();

            var twitch = Sprite.Create(tex, new Rect(0f, 0f, StreamIcons.Size, StreamIcons.Size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(4f, 4f, 4f, 4f));
            var youtube = Sprite.Create(tex, new Rect(StreamIcons.Size, 0f, StreamIcons.Size, StreamIcons.Size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(4f, 4f, 4f, 4f));
            if (twitch != null) twitch.hideFlags = HideFlags.HideAndDontSave;
            if (youtube != null) youtube.hideFlags = HideFlags.HideAndDontSave;
            return new Sprite[] { twitch, youtube };
        }

        private static RectTransform NewUi(string name, Transform parent)
        {
            var go = new GameObject(name);
            var rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            return rt;
        }

        private static void Stretch(RectTransform rt, float left, float bottom, float right, float top)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = new Vector2(left, bottom);
            rt.offsetMax = new Vector2(-right, -top);
        }

        // Pin a node to the parent's TOP-LEFT corner (anchor (0,1), pivot (0,1)) so its
        // sizeDelta is the content size and anchoredPosition.y can move it — used for the
        // scrollable input text/ghost nodes (stretched nodes can't be moved).
        private static void TopLeftPin(RectTransform rt)
        {
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = Vector2.zero;
        }
    }
}

