using System;
using System.Collections.Generic;

namespace TextChat
{
    /// <summary>
    /// Pure-managed GIF decoder for animated Twitch emotes.
    ///
    /// Same constraints as PngDecoder: no Span/Memory, byte[] + integer arithmetic only
    /// (the game's IL2CPP runtime is missing ReadOnlySpan&lt;T&gt;.GetPinnableReference).
    ///
    /// STILL: ToRgbaBlob renders the first NON-BLANK frame (fully-transparent leading frames,
    /// which some emotes use, are skipped; capped at ~500 frames). ANIMATED: ToFrames decodes
    /// every frame, composited on the full-screen canvas with the GIF disposal methods applied
    /// in between (frame N shows the canvas exactly as the GIF spec renders it).
    ///
    /// Supports: GIF87a/89a, global + local color palettes, GCE transparency + disposal,
    /// interlaced (4-pass) images, LZW with clear/EOF codes and code growth up to 12 bits.
    /// Malformed data returns null → the emote stays as text (no crash, no hang).
    ///
    /// Output is the exact blob MakeRgbaSprite expects: int32 w + int32 h + w*h*4 bytes of
    /// R,G,B,A, with row 0 = bottom (matching SetPixels32).
    /// </summary>
    internal static class GifDecoder
    {
        private const int MaxFrames = 500;          // skip past blank leading frames, but not forever
        private const int MaxPixels = 4_000_000;    // emotes are tiny; reject corrupt dimensions before allocating
        private const int MaxTable = 4096;          // GIF LZW table cap (12-bit codes)
        private const int MaxCanvasSide = 512;      // animated: screen size cap
        private const int MaxAnimFrames = 256;      // animated: frame count cap
        private const int MaxAnimPixels = 2_000_000; // animated: sum over frames of (w*h) — bounds the output memory

        public static byte[] ToRgbaBlob(byte[] gif)
        {
            if (gif == null || gif.Length < 13) return null;
            if (!(gif[0] == 'G' && gif[1] == 'I' && gif[2] == 'F' && gif[3] == '8' &&
                  (gif[4] == '7' || gif[4] == '9'))) return null;

            // Header: magic(6) + screen width(2) + screen height(2) + packed(1) + bg(1) + aspect(1).
            int sw = ReadU16Le(gif, 6);
            int sh = ReadU16Le(gif, 8);
            if (sw <= 0 || sh <= 0 || (long)sw * sh > MaxPixels) return null;

            // Global color table (optional), at offset 13 when present.
            byte[] gct = null;
            int p = 13;
            if ((gif[10] & 0x80) != 0)
            {
                int n = 3 * (1 << (1 + (gif[10] & 0x07)));
                if (p + n > gif.Length) return null;
                gct = new byte[n];
                for (int i = 0; i < n; i++) gct[i] = gif[p + i];
                p += n;
            }

            int tIndex = -1; // current frame's transparent index (set by the GCE, -1 = opaque frame)

            // Walk the block list; decode each image block and return the first non-blank frame.
            for (int frames = 0; p < gif.Length && frames < MaxFrames; frames++)
            {
                int b = gif[p];
                if (b == 0x3B) break; // trailer
                else if (b == 0x21) // extension
                {
                    if (p + 1 >= gif.Length) return null;
                    int label = gif[p + 1];
                    p += 2;
                    if (label == 0xF9) // GCE: blockSize + packed + delay(2) + tIndex + 0x00 terminator
                    {
                        if (p + 6 > gif.Length) return null; // p is at the blockSize byte
                        int packed = gif[p + 1];
                        tIndex = (packed & 0x01) != 0 ? gif[p + 4] : -1;
                        p += 6; // payload (size + packed + delay + tIndex) + terminator
                    }
                    else // comment / application / unknown: skip sub-blocks until the 0x00 terminator
                    {
                        p = SkipSubBlocks(gif, p);
                        if (p < 0) return null;
                    }
                }
                else if (b == 0x2C) // image block
                {
                    byte[] blob = DecodeImage(gif, ref p, gct, tIndex);
                    tIndex = -1; // the GCE applies to one image block
                    if (blob == null) return null;
                    if (!FullyTransparent(blob)) return blob;
                }
                else return null; // unexpected block separator
            }
            return null; // no frame, or every frame fully transparent: the emote stays as text
        }

        // Animated decode: one full-canvas blob per frame (same blob contract as ToRgbaBlob) plus
        // the per-frame delays in centiseconds (GIF delays; a zero delay becomes the 10 cs default).
        // Each frame is the canvas AFTER the frame is composited and BEFORE its disposal is
        // applied, which is exactly how GIF viewers render it. Disposal semantics:
        //   0/1 = leave the canvas as-is (the transparent pixels of the frame were skipped, so
        //         what showed through is what stays);
        //   2   = clear the frame's sub-rectangle to transparent;
        //   3   = restore the canvas snapshot taken before the frame.
        // Transparent (GCE index) pixels are never drawn over the canvas. Returns null when the
        // data isn't a valid animated GIF or exceeds the caps → the caller falls back to the
        // still ToRgbaBlob path (or text).
        public static byte[][] ToFrames(byte[] gif, out int[] delays)
        {
            delays = null;
            if (gif == null || gif.Length < 13) return null;
            if (!(gif[0] == 'G' && gif[1] == 'I' && gif[2] == 'F' && gif[3] == '8' &&
                  (gif[4] == '7' || gif[4] == '9'))) return null;

            int sw = ReadU16Le(gif, 6);
            int sh = ReadU16Le(gif, 8);
            if (sw <= 0 || sh <= 0 || sw > MaxCanvasSide || sh > MaxCanvasSide) return null;
            int canvasPx = sw * sh; // sw, sh <= 512: fits int

            byte[] gct = null;
            int p = 13;
            if ((gif[10] & 0x80) != 0)
            {
                int n = 3 * (1 << (1 + (gif[10] & 0x07)));
                if (p + n > gif.Length) return null;
                gct = new byte[n];
                for (int i = 0; i < n; i++) gct[i] = gif[p + i];
                p += n;
            }

            // GIF background colour (the screen descriptor's packed byte carries the index): disposal 2
            // restores a sub-rect to THIS, not to transparent, per the spec.
            bool haveBg = (gif[10] & 0x10) != 0 && gct != null && gif[11] * 3 + 2 < gct.Length;
            byte bgR = 0, bgG = 0, bgB = 0;
            if (haveBg)
            {
                int bi = gif[11] * 3;
                bgR = gct[bi]; bgG = gct[bi + 1]; bgB = gct[bi + 2];
            }

            // Canvas: raw RGBA, row 0 = bottom (the blob contract). Snapshots only exist while a
            // disposal-3 frame needs them.
            byte[] canvas = new byte[canvasPx * 4];
            var frames = new List<byte[]>();
            var frameDelays = new List<int>();

            int gceDelay = 0, gceDisp = 0, gceT = -1;
            bool haveGce = false;

            for (int f = 0; p < gif.Length && f < MaxAnimFrames; f++)
            {
                int b = gif[p];
                if (b == 0x3B) break; // trailer
                else if (b == 0x21) // extension
                {
                    if (p + 1 >= gif.Length) return null;
                    int label = gif[p + 1];
                    p += 2;
                    if (label == 0xF9) // GCE: size + packed + delay(2) + tIndex + terminator
                    {
                        if (p + 6 > gif.Length) return null; // p is at the size byte
                        int packed = gif[p + 1];
                        gceDelay = gif[p + 2] | (gif[p + 3] << 8);
                        gceDisp = (packed >> 2) & 0x07;
                        gceT = (packed & 0x01) != 0 ? gif[p + 4] : -1;
                        haveGce = true;
                        p += 6;
                    }
                    else // comment / application / unknown: skip sub-blocks until the terminator
                    {
                        p = SkipSubBlocks(gif, p);
                        if (p < 0) return null;
                    }
                }
                else if (b == 0x2C) // image block
                {
                    if (p + 10 > gif.Length) return null;
                    int left = ReadU16Le(gif, p + 1);
                    int top = ReadU16Le(gif, p + 3);
                    int w = ReadU16Le(gif, p + 5);
                    int h = ReadU16Le(gif, p + 7);
                    if (w <= 0 || h <= 0 || left + w > sw || top + h > sh) return null; // outside the screen: corrupt for us

                    int delay = haveGce ? gceDelay : 0;
                    int disp = haveGce ? gceDisp : 0;
                    int tIndex = haveGce ? gceT : -1;
                    haveGce = false; // a GCE applies to the next image block only

                    byte[] snap = null;
                    if (disp == 3)
                    {
                        snap = new byte[canvas.Length];
                        for (int i = 0; i < canvas.Length; i++) snap[i] = canvas[i];
                    }

                    byte[] sub = DecodeImage(gif, ref p, gct, tIndex);
                    if (sub == null) return null;

                    // Composite the sub-rectangle onto the canvas. The sub blob's row 0 is the
                    // BOTTOM row of the image, so sub row k lands on canvas array row
                    // (sh - top - h) + k (canvas row 0 = bottom of the screen as well).
                    int baseRow = sh - top - h;
                    int rowBytes = w * 4;
                    int canvasStride = sw * 4;
                    for (int k = 0; k < h; k++)
                    {
                        int src = 8 + k * rowBytes;
                        int dst = (baseRow + k) * canvasStride + left * 4;
                        for (int x = 0; x < w; x++)
                        {
                            if (sub[src + x * 4 + 3] == 0) continue; // transparent: leave the canvas untouched
                            canvas[dst + x * 4] = sub[src + x * 4];
                            canvas[dst + x * 4 + 1] = sub[src + x * 4 + 1];
                            canvas[dst + x * 4 + 2] = sub[src + x * 4 + 2];
                            canvas[dst + x * 4 + 3] = 255;
                        }
                    }

                    // Emit the frame (with the w/h header), THEN apply this frame's disposal.
                    if ((long)(frames.Count + 1) * canvasPx > MaxAnimPixels) return null; // memory cap
                    var frame = new byte[8 + canvas.Length];
                    WriteI32Le(frame, 0, sw);
                    WriteI32Le(frame, 4, sh);
                    for (int i = 0; i < canvas.Length; i++) frame[8 + i] = canvas[i];
                    frames.Add(frame);
                    frameDelays.Add(delay);

                    if (disp == 2) // restore the sub-rectangle to the GIF background colour (transparent fallback when the GIF has none)
                    {
                        byte fr = haveBg ? bgR : (byte)0;
                        byte fg = haveBg ? bgG : (byte)0;
                        byte fb = haveBg ? bgB : (byte)0;
                        byte fa = haveBg ? (byte)255 : (byte)0;
                        for (int k = 0; k < h; k++)
                        {
                            int dst = (baseRow + k) * canvasStride + left * 4;
                            for (int x = 0; x < w; x++)
                            {
                                canvas[dst + x * 4] = fr;
                                canvas[dst + x * 4 + 1] = fg;
                                canvas[dst + x * 4 + 2] = fb;
                                canvas[dst + x * 4 + 3] = fa;
                            }
                        }
                    }
                    else if (disp == 3) // restore the pre-frame snapshot
                    {
                        for (int i = 0; i < canvas.Length; i++) canvas[i] = snap[i];
                    }
                    // 0 / 1: leave the canvas as composited
                }
                else return null; // unexpected block separator
            }

            if (frames.Count == 0) return null;
            var outDelays = new int[frames.Count];
            for (int i = 0; i < frames.Count; i++) outDelays[i] = (frameDelays[i] == 0) ? 10 : frameDelays[i];
            delays = outDelays;
            return frames.ToArray();
        }

        // Decode one image block (descriptor + palette + LZW data) into the MakeRgbaSprite blob.
        private static byte[] DecodeImage(byte[] gif, ref int p, byte[] gct, int tIndex)
        {
            // Image descriptor: 0x2C + left(2) + top(2) + width(2) + height(2) + packed(1).
            if (p + 10 > gif.Length) return null;
            int w = ReadU16Le(gif, p + 5);
            int h = ReadU16Le(gif, p + 7);
            int packed = gif[p + 9];
            p += 10;
            if (w <= 0 || h <= 0 || (long)w * h > MaxPixels) return null;

            // Local color table, if present, replaces the global one for this frame.
            byte[] pal = gct;
            if ((packed & 0x80) != 0)
            {
                int n = 3 * (1 << (1 + (packed & 0x07)));
                if (p + n > gif.Length) return null;
                pal = new byte[n];
                for (int i = 0; i < n; i++) pal[i] = gif[p + i];
                p += n;
            }
            if (pal == null || pal.Length < 3) return null;

            bool interlaced = (packed & 0x40) != 0;
            if (p >= gif.Length) return null;
            int minSize = gif[p]; p++;
            if (minSize < 2 || minSize > 11) return null;

            // Collect the LZW data sub-blocks into one buffer (block boundaries are not bit-aligned).
            var data = new List<byte>();
            while (true)
            {
                if (p >= gif.Length) return null;
                int blen = gif[p]; p++;
                if (p + blen > gif.Length) return null;
                for (int i = 0; i < blen; i++) data.Add(gif[p + i]);
                p += blen;
                if (blen == 0) break; // terminator sub-block
            }

            byte[] idx = LzwDecode(data, w * h, minSize);
            if (idx == null) return null;

            // Interlace row order (GIF passes): 0,8,16,... / 4,12,20,... / 2,6,10,... / 1,3,5,...
            int[] seq = null;
            if (interlaced)
            {
                seq = new int[h];
                int n = 0;
                for (int y = 0; y < h; y += 8) seq[n++] = y;
                for (int y = 4; y < h; y += 8) seq[n++] = y;
                for (int y = 2; y < h; y += 4) seq[n++] = y; // spec pass 3 step is 4
                for (int y = 1; y < h; y += 2) seq[n++] = y;
                if (n != h) return null; // cannot happen for h > 0, but be safe
            }

            // Assemble the blob: header + rows, top-down LZW order → row 0 = bottom.
            int rowBytes = w * 4;
            var blob = new byte[8 + w * h * 4];
            WriteI32Le(blob, 0, w);
            WriteI32Le(blob, 4, h);
            for (int k = 0; k < h; k++)
            {
                int row = interlaced ? seq[k] : k;
                int dst = 8 + (h - 1 - row) * rowBytes; // flip: top-down row k → bottom-up
                int s = k * w;
                for (int x = 0; x < w; x++)
                {
                    int pi = idx[s + x];
                    if (pi * 3 + 2 >= pal.Length) return null; // index outside the palette: corrupt
                    int o = dst + x * 4;
                    int s3 = pi * 3;
                    if (tIndex >= 0 && pi == tIndex)
                    {
                        blob[o] = 0; blob[o + 1] = 0; blob[o + 2] = 0; blob[o + 3] = 0;
                    }
                    else
                    {
                        blob[o] = pal[s3]; blob[o + 1] = pal[s3 + 1]; blob[o + 2] = pal[s3 + 2]; blob[o + 3] = 255;
                    }
                }
            }
            return blob;
        }

        // LZW decode (GIF): LSB-first codes, clear/EOF markers, code width grows to 12 bits when
        // the table fills at the current width (the giflib "late change" convention). Returns the
        // pixel-index stream, or null on malformed input.
        private static byte[] LzwDecode(List<byte> data, int pixelCount, int minSize)
        {
            if (pixelCount <= 0 || pixelCount > MaxPixels) return null;
            int clearCode = 1 << minSize;
            int eofCode = clearCode + 1;

            var outIdx = new byte[pixelCount];
            int outCount = 0;

            // Table entry = (first pixel, previous entry, length). Materialized on demand —
            // cheap for emote-sized images and avoids per-entry allocations.
            var first = new byte[MaxTable];
            var prevCode = new int[MaxTable];
            var len = new int[MaxTable];

            int next = clearCode + 2;
            int codeSize = minSize + 1;
            int maxCode = (1 << codeSize) - 1;
            int prev = -1;

            int bitPos = 0;
            int totalBits = data.Count * 8;

            while (true)
            {
                if (bitPos + codeSize > totalBits) return null; // ran past the end of the data
                int code = 0;
                for (int i = 0; i < codeSize; i++)
                {
                    int byteIdx = bitPos >> 3;
                    code |= ((data[byteIdx] >> (bitPos & 7)) & 1) << i;
                    bitPos++;
                }

                if (code == clearCode)
                {
                    next = clearCode + 2;
                    codeSize = minSize + 1;
                    maxCode = (1 << codeSize) - 1;
                    prev = -1;
                    continue;
                }
                if (code == eofCode) break;

                byte[] entry;
                if (code < clearCode)
                {
                    entry = new byte[] { (byte)code }; // a literal; the first code of a stream must be one
                }
                else if (code == next)
                {
                    // KwKwK special case: the code is not in the table yet; entry = prev + prev[0].
                    if (prev < 0) return null; // a KwKwK before any code is malformed
                    byte[] baseEntry = Materialize(prev, first, prevCode, len, clearCode);
                    entry = new byte[baseEntry.Length + 1];
                    for (int i = 0; i < baseEntry.Length; i++) entry[i] = baseEntry[i];
                    entry[baseEntry.Length] = baseEntry[0];
                }
                else if (code < next)
                {
                    entry = Materialize(code, first, prevCode, len, clearCode);
                }
                else return null;

                // Longer than the image: take what fits and stop - a corrupt tail must not kill the frame.
                int emit = Math.Min(entry.Length, pixelCount - outCount);
                for (int i = 0; i < emit; i++) outIdx[outCount++] = entry[i];
                if (outCount >= pixelCount) break;

                if (prev != -1 && next < MaxTable)
                {
                    int c = next++;
                    first[c] = entry[0];
                    prevCode[c] = prev;
                    int prevLen = (prev < clearCode) ? 1 : len[prev]; // a literal is one pixel long
                    len[c] = prevLen + 1;
                }
                if (next > maxCode && codeSize < 12) { codeSize++; maxCode = (1 << codeSize) - 1; }
                prev = code;
            }

            // Truncated stream (EOF before the image was filled): fill the rest with palette index 0
            // instead of failing the whole GIF - the frame still shows, the way browsers render a
            // truncated LZW image. outIdx is zero-initialized, so nothing to do when it is already full.
            return outIdx;
        }

        // Materialize a table entry as its pixel sequence: entry = first[c], first[prevCode[c]], ...
        // walking the chain backwards until a literal (code < clearCode), which terminates it.
        private static byte[] Materialize(int code, byte[] first, int[] prevCode, int[] len, int clearCode)
        {
            if (code < clearCode) return new byte[] { (byte)code }; // a literal entry is one pixel
            int l = len[code];
            var e = new byte[l];
            int c = code;
            for (int i = l - 1; i >= 0; i--)
            {
                if (c < clearCode) { e[i] = (byte)c; break; }
                e[i] = first[c];
                c = prevCode[c];
            }
            return e;
        }

        // Skip extension sub-blocks (comment / application / unknown) until the 0x00 terminator.
        private static int SkipSubBlocks(byte[] gif, int p)
        {
            while (true)
            {
                if (p >= gif.Length) return -1;
                int blen = gif[p]; p++;
                if (p + blen > gif.Length) return -1;
                p += blen;
                if (blen == 0) return p;
            }
        }

        // Fully transparent (every alpha byte 0) — such leading frames are skipped.
        // Pixels start at offset 8 (w + h header); the alpha byte is every 4th from 8+3.
        private static bool FullyTransparent(byte[] blob)
        {
            for (int i = 11; i < blob.Length; i += 4)
                if (blob[i] != 0) return false;
            return true;
        }

        private static int ReadU16Le(byte[] p, int o)
        {
            return p[o] | (p[o + 1] << 8);
        }

        private static void WriteI32Le(byte[] p, int o, int v)
        {
            p[o] = (byte)v;
            p[o + 1] = (byte)(v >> 8);
            p[o + 2] = (byte)(v >> 16);
            p[o + 3] = (byte)(v >> 24);
        }
    }
}
