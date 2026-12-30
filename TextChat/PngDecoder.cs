using System;
using System.Collections.Generic;

namespace TextChat
{
    /// <summary>
    /// Pure-managed PNG decoder for the Twitch emote strip.
    ///
    /// Written from scratch (no System.IO.Compression, no Span/Memory) because the game's IL2CPP
    /// runtime is missing ReadOnlySpan&lt;T&gt;.GetPinnableReference() — ImageConversion.LoadImage throws
    /// MissingMethodException on it (see the "EmoteImage failed" warning). Everything here touches only
    /// byte[] and integer arithmetic, which is safe under BepInEx/IL2CPP.
    ///
    /// Supports 8-bit, non-interlaced PNG: color type 0 (gray), 2 (RGB), 3 (palette), 4 (gray+alpha),
    /// 6 (RGBA). Twitch emotes are mostly 8-bit RGB/RGBA; gray and palette variants are handled for
    /// robustness. Transparency is honored on every path: explicit alpha (types 4/6) and the tRNS
    /// chunk (one gray value for type 0, one RGB triple for type 2, a per-index alpha table for type 3) —
    /// e.g. Twitch's Kappa emote is a grayscale PNG whose white "background" is actually a tRNS
    /// transparent value, which must decode to A=0 or the emote shows a white box. 16-bit, interlaced,
    /// or corrupt data returns null → the emote stays as text (no crash, no hang).
    ///
    /// Output is the exact blob MakeRgbaSprite expects: int32 w + int32 h + w*h*4 bytes of R,G,B,A,
    /// with row 0 = bottom (matching SetPixels32).
    /// </summary>
    internal static class PngDecoder
    {
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A
        private static readonly byte[] Sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        // DEFLATE length/distance base + extra-bit tables.
        private static readonly int[] LenBase =
        {
            3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59,
            67, 83, 99, 115, 131, 163, 195, 227, 258
        };
        private static readonly int[] LenExtra =
        {
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3,
            4, 4, 4, 4, 5, 5, 5, 5, 0
        };
        private static readonly int[] DistBase =
        {
            1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769,
            1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577
        };
        private static readonly int[] DistExtra =
        {
            0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8,
            9, 9, 10, 10, 11, 11, 12, 12, 13, 13
        };

        // Fixed order of the 19 code-length alphabet symbols (deflate spec).
        private static readonly int[] ClcOrder =
        {
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15
        };

        public static byte[] ToRgbaBlob(byte[] png)
        {
            if (png == null || png.Length < 16) return null;
            for (int i = 0; i < 8; i++)
                if (png[i] != Sig[i]) return null;

            int width = 0, height = 0, bitDepth = 0, colorType = 0, interlace = 0;
            bool haveIhdr = false;
            var idat = new List<byte>();
            byte[] pal = null;  // PLTE: R,G,B triplets (color type 3)
            byte[] trns = null; // tRNS: 1 byte (gray), 3 bytes (RGB), or per-palette-entry alphas.
                                // Real-world CDN files (Twitch Kappa) ship a 2-byte gray tRNS; for
                                // gray the transparent value is the LAST byte (Kappa: 00 FB → gray 251).

            int pos = 8;
            while (pos + 8 <= png.Length)
            {
                int len = ReadU32Be(png, pos);
                string type = ChunkType(png, pos + 4);
                int dataStart = pos + 8;
                if (len < 0 || (long)dataStart + len > png.Length) return null; // truncated chunk, or a corrupt/overflowing length

                if (type == "IHDR")
                {
                    if (len != 13) return null;
                    width = ReadU32Be(png, dataStart);
                    height = ReadU32Be(png, dataStart + 4);
                    bitDepth = png[dataStart + 8];
                    colorType = png[dataStart + 9];
                    if (png[dataStart + 10] != 0) return null; // compression must be 0 (deflate)
                    if (png[dataStart + 11] != 0) return null; // filter must be 0 (adaptive)
                    interlace = png[dataStart + 12];
                    haveIhdr = true;
                }
                else if (type == "IDAT")
                {
                    for (int i = 0; i < len; i++) idat.Add(png[dataStart + i]);
                }
                else if (type == "IEND")
                {
                    pos = png.Length; // stop; IEND is always last
                    break;
                }
                else if (type == "PLTE")
                {
                    if (len < 3 || len % 3 != 0 || len > 255 * 3) return null; // 1..255 RGB triplets
                    pal = new byte[len];
                    for (int i = 0; i < len; i++) pal[i] = png[dataStart + i];
                }
                else if (type == "tRNS")
                {
                    // Valid lengths: 1 (gray), 3 (RGB), or 1..PLTE-entries (palette). The length is
                    // checked once colorType/PLTE are known, below.
                    trns = new byte[len];
                    for (int i = 0; i < len; i++) trns[i] = png[dataStart + i];
                }
                // all other chunks (gAMA, bKGD, pHYs, tEXt, ...) are skipped

                pos = dataStart + len + 4; // +4 = CRC, which we do not verify here
            }

            if (!haveIhdr || width <= 0 || height <= 0 || idat.Count == 0) return null;
            if (bitDepth != 8) return null;      // emotes are 8-bit; 1/2/4/16-bit not handled
            if (interlace != 0) return null;     // Adam7 interlacing not handled
            if ((long)width * height > 1_000_000L) return null; // emotes are tiny; reject corrupt IHDR before allocating

            int channels;
            switch (colorType)
            {
                case 0: channels = 1; break;  // gray
                case 2: channels = 3; break;  // rgb
                case 3: channels = 1; break;  // palette index (one byte per pixel)
                case 4: channels = 2; break;  // gray + alpha
                case 6: channels = 4; break;  // rgba
                default: return null;
            }

            if (colorType == 3 && (pal == null || pal.Length < 3)) return null; // palette images need PLTE
            // tRNS length is fixed by the color type (PNG spec): 1 byte for gray, 3 for RGB,
            // 1..palette-entries for palette. Types 4/6 already carry alpha; a stray tRNS is ignored.
            // Exception: real CDN gray PNGs (Twitch Kappa) ship a 2-byte tRNS (e.g. 00 FB) where
            // the LAST byte is the transparent gray — accept len 1 or 2 for color type 0.
            if (trns != null)
            {
                if (colorType == 0) { if (trns.Length != 1 && trns.Length != 2) return null; }
                else if (colorType == 2) { if (trns.Length != 3) return null; }
                else if (colorType == 3) { if (trns.Length > pal.Length / 3) return null; }
            }

            int bpp = channels;                    // 8-bit → bytes per sample == channels
            int rowBytes = width * bpp;
            long expected = (long)height * (rowBytes + 1); // +1 filter byte per row

            // Inflate with the exact expected size as a cap, so a corrupt/malicious deflate stream
            // can't expand to gigabytes before the post-check below runs.
            byte[] raw;
            try { raw = Inflate(idat.ToArray(), expected); }
            catch (Exception) { return null; }

            if (raw.Length < expected || raw.Length > expected) return null; // truncated, or over-inflated (decompression bomb)

            // Decode scanlines (unfilter), emitting RGBA in top-down order.
            var outTop = new byte[width * height * 4];
            var prev = new byte[rowBytes];         // reconstructed previous row
            var cur = new byte[rowBytes];          // reconstructed current row

            int p = 0;
            for (int y = 0; y < height; y++)
            {
                int filter = raw[p]; p++;
                for (int i = 0; i < rowBytes; i++) cur[i] = raw[p + i];
                p += rowBytes;

                for (int i = 0; i < rowBytes; i++)
                {
                    int a = (i >= bpp) ? cur[i - bpp] : 0;
                    int b = prev[i];
                    int c = (i >= bpp) ? prev[i - bpp] : 0;
                    byte r = cur[i];
                    byte v;
                    switch (filter)
                    {
                        case 0: v = r; break;                                   // None
                        case 1: v = (byte)(r + a); break;                       // Sub
                        case 2: v = (byte)(r + b); break;                       // Up
                        case 3: v = (byte)(r + ((a + b) >> 1)); break;          // Average
                        case 4: v = (byte)(r + Paeth(a, b, c)); break;          // Paeth
                        default: return null;
                    }
                    cur[i] = v;
                }

                int o = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int si = x * bpp;
                    byte R, G, B, A;
                    if (colorType == 3)
                    {
                        // Palette: sample is the palette index. Alpha comes from tRNS (A=255 when the
                        // index is outside the tRNS table — the PNG spec's "opaque" default).
                        int pi = cur[si];
                        if (pi * 3 + 2 >= pal.Length) return null; // index outside the palette: corrupt
                        R = pal[pi * 3]; G = pal[pi * 3 + 1]; B = pal[pi * 3 + 2];
                        A = (trns != null && pi < trns.Length) ? trns[pi] : (byte)255;
                    }
                    else
                    {
                        switch (colorType)
                        {
                            case 0: // gray; tRNS holds the transparent gray value (LAST byte —
                                //     CDN 2-byte tRNS like Kappa's 00 FB marks gray 251 transparent)
                                R = cur[si]; G = cur[si]; B = cur[si];
                                A = (trns != null && cur[si] == trns[trns.Length - 1]) ? (byte)0 : (byte)255; break;
                            case 2: // rgb; tRNS holds the transparent RGB triple
                                R = cur[si]; G = cur[si + 1]; B = cur[si + 2];
                                A = (trns != null && cur[si] == trns[0] && cur[si + 1] == trns[1] && cur[si + 2] == trns[2]) ? (byte)0 : (byte)255; break;
                            case 4: R = cur[si]; G = cur[si]; B = cur[si]; A = cur[si + 1]; break;
                            default: R = cur[si]; G = cur[si + 1]; B = cur[si + 2]; A = cur[si + 3]; break; // 6
                        }
                    }
                    outTop[o] = R; outTop[o + 1] = G; outTop[o + 2] = B; outTop[o + 3] = A;
                    o += 4;
                }

                for (int i = 0; i < rowBytes; i++) prev[i] = cur[i];
            }

            // Assemble the MakeRgbaSprite blob: header + pixels, flipped so row 0 = bottom.
            var blob = new byte[8 + width * height * 4];
            WriteI32Le(blob, 0, width);
            WriteI32Le(blob, 4, height);
            int rowBytes4 = width * 4;
            for (int y = 0; y < height; y++)
            {
                int srcRow = (height - 1 - y) * rowBytes4;
                int dstRow = 8 + y * rowBytes4;
                for (int i = 0; i < rowBytes4; i++) blob[dstRow + i] = outTop[srcRow + i];
            }
            return blob;
        }

        // Scale a MakeRgbaSprite blob so the result's height is exactly targetH (width follows the
        // aspect ratio). Bilinear sampling in premultiplied-alpha space (no dark fringes on
        // transparent edges). No-op (returns the input) when already at target height. Returns null
        // on a malformed blob or non-positive target. Same pure-managed constraints as above.
        public static byte[] ScaleToHeight(byte[] blob, int targetH)
        {
            if (blob == null || blob.Length < 8 || targetH <= 0) return null;
            int w = ReadI32Le(blob, 0);
            int h = ReadI32Le(blob, 4);
            if (w <= 0 || h <= 0 || (long)blob.Length != 8L + (long)w * h * 4) return null; // long: w*h*4 overflows int on a corrupt header
            if (h == targetH) return blob;

            int tw = (int)Math.Max(1.0, Math.Round((double)w * targetH / h));
            var outp = new byte[8 + tw * targetH * 4];
            WriteI32Le(outp, 0, tw);
            WriteI32Le(outp, 4, targetH);

            double sxScale = (double)w / tw;
            double syScale = (double)h / targetH;
            for (int r = 0; r < targetH; r++)
            {
                // Both blobs store row 0 = bottom, so blob row r samples source row r scaled the
                // same way — no flip.
                int dst = 8 + r * tw * 4;
                for (int x = 0; x < tw; x++)
                {
                    double sx = (x + 0.5) * sxScale - 0.5;
                    double sy = (r + 0.5) * syScale - 0.5;
                    if (sx < 0) sx = 0; if (sx > w - 1) sx = w - 1;
                    if (sy < 0) sy = 0; if (sy > h - 1) sy = h - 1;
                    // Clamp so x0+1 / y0+1 stay in range; zero-weight taps are skipped below
                    // (this also covers w==1 / h==1, where w-2 < 0).
                    int x0 = (int)sx, y0 = (int)sy;
                    if (x0 > w - 2) x0 = w - 2;
                    if (y0 > h - 2) y0 = h - 2;
                    if (x0 < 0) x0 = 0;
                    if (y0 < 0) y0 = 0;
                    double fx = sx - x0, fy = sy - y0;

                    // Accumulate premultiplied (R*A/255, G*A/255, B*A/255, A) bilinearly.
                    double pr = 0, pg = 0, pb = 0, pa = 0;
                    for (int dy = 0; dy <= 1; dy++)
                    {
                        double wy = (dy == 0) ? (1 - fy) : fy;
                        if (wy == 0.0) continue;
                        for (int dx = 0; dx <= 1; dx++)
                        {
                            double wt = wy * (dx == 0 ? 1 - fx : fx);
                            if (wt == 0.0) continue; // zero-weight edge tap: never read (may be OOB)
                            int co = 8 + (y0 + dy) * w * 4 + (x0 + dx) * 4;
                            double A = blob[co + 3];
                            if (A <= 0) continue;
                            double s = A * wt / 255.0;
                            pr += blob[co] * s;
                            pg += blob[co + 1] * s;
                            pb += blob[co + 2] * s;
                            pa += A * wt;
                        }
                    }

                    int Aout = (int)Math.Round(pa);
                    if (Aout < 0) Aout = 0; if (Aout > 255) Aout = 255;
                    int R, G, B;
                    if (Aout == 0) { R = 0; G = 0; B = 0; }
                    else
                    {
                        double inv = 255.0 / Aout;
                        R = ClampRound(pr * inv);
                        G = ClampRound(pg * inv);
                        B = ClampRound(pb * inv);
                    }

                    int o = dst + x * 4;
                    outp[o] = (byte)R;
                    outp[o + 1] = (byte)G;
                    outp[o + 2] = (byte)B;
                    outp[o + 3] = (byte)Aout;
                }
            }
            return outp;
        }

        private static int ClampRound(double v)
        {
            int n = (int)Math.Round(v);
            if (n < 0) return 0;
            if (n > 255) return 255;
            return n;
        }

        private static int ReadI32Le(byte[] p, int o)
        {
            return p[o] | (p[o + 1] << 8) | (p[o + 2] << 16) | (p[o + 3] << 24);
        }

        // ---- helpers ----

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a);
            int pb = Math.Abs(p - b);
            int pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            if (pb <= pc) return b;
            return c;
        }

        private static int ReadU32Be(byte[] p, int o)
        {
            return (p[o] << 24) | (p[o + 1] << 16) | (p[o + 2] << 8) | p[o + 3];
        }

        private static void WriteI32Le(byte[] p, int o, int v)
        {
            p[o] = (byte)v;
            p[o + 1] = (byte)(v >> 8);
            p[o + 2] = (byte)(v >> 16);
            p[o + 3] = (byte)(v >> 24);
        }

        private static string ChunkType(byte[] p, int o)
        {
            return new string(new char[] { (char)p[o], (char)p[o + 1], (char)p[o + 2], (char)p[o + 3] });
        }

        // ---- zlib / deflate (pure managed) ----

        // Inflate a full zlib stream (2-byte header + deflate + adler32 trailer). Throws on malformed input.
        // maxRaw caps the expanded output (the caller knows the exact expected size from the IHDR)
        // so a decompression bomb can't allocate before the caller's size check.
        private static byte[] Inflate(byte[] z, long maxRaw)
        {
            if (z == null || z.Length < 2) throw new Exception("zlib stream too short");
            int cmf = z[0];
            int flg = z[1];
            if ((cmf & 0x0F) != 8) throw new Exception("not a deflate stream");
            if (((cmf * 256 + flg) % 31) != 0) throw new Exception("bad zlib header");

            int start = 2;
            if ((flg & 0x20) != 0) // FDICT present
            {
                if (z.Length < start + 4) throw new Exception("truncated dict header");
                start += 4;
            }

            var bit = new BitReader(z);
            bit.Pos = start << 3;
            var outp = new List<byte>();

            bool last = false;
            while (!last)
            {
                last = bit.ReadBits(1) == 1;
                int btype = bit.ReadBits(2);

                if (btype == 0)
                {
                    // stored block: align to byte, read LEN/NLEN, copy LEN raw bytes
                    bit.AlignToByte();
                    int bytePos = bit.BytePos;
                    if (bytePos + 4 > z.Length) throw new Exception("truncated stored block");
                    int len = z[bytePos] | (z[bytePos + 1] << 8);
                    int nlen = z[bytePos + 2] | (z[bytePos + 3] << 8);
                    if (len != (~nlen & 0xFFFF)) throw new Exception("bad stored block length");
                    bytePos += 4;
                    if (bytePos + len > z.Length) throw new Exception("truncated stored data");
                    for (int i = 0; i < len; i++) outp.Add(z[bytePos++]);
                    if (outp.Count > maxRaw) throw new Exception("inflated output exceeds expected size");
                    bit.Pos = bytePos << 3;
                }
                else if (btype == 1 || btype == 2)
                {
                    int[] litLens, distLens;
                    if (btype == 1)
                    {
                        litLens = FixedLitLens();
                        distLens = FixedDistLens();
                    }
                    else
                    {
                        var dyn = ReadDynamicCodes(bit);
                        litLens = dyn.lit;
                        distLens = dyn.dist;
                    }

                    var lit = new Huff(litLens);
                    var dist = new Huff(distLens);

                    while (true)
                    {
                        int sym = lit.Decode(bit);
                        if (sym == 256) break; // end of block
                        if (sym < 256)
                        {
                            outp.Add((byte)sym);
                        }
                        else
                        {
                            int li = sym - 257;
                            if (li < 0 || li > 28) throw new Exception("bad length code");
                            int len = LenBase[li] + bit.ReadBits(LenExtra[li]);

                            int dSym = dist.Decode(bit);
                            if (dSym < 0 || dSym > 29) throw new Exception("bad distance code");
                            int distN = DistBase[dSym] + bit.ReadBits(DistExtra[dSym]);
                            if (distN > outp.Count) throw new Exception("distance too far back");

                            int startIdx = outp.Count - distN;
                            for (int i = 0; i < len; i++) outp.Add(outp[startIdx + i]);
                            if (outp.Count > maxRaw) throw new Exception("inflated output exceeds expected size");
                        }
                    }
                }
                else
                {
                    throw new Exception("reserved block type");
                }
            }

            return outp.ToArray();
        }

        private static int[] FixedLitLens()
        {
            var l = new int[288];
            for (int i = 0; i < 144; i++) l[i] = 8;
            for (int i = 144; i < 256; i++) l[i] = 9;
            for (int i = 256; i < 280; i++) l[i] = 7;
            for (int i = 280; i < 288; i++) l[i] = 8;
            return l;
        }

        private static int[] FixedDistLens()
        {
            var l = new int[32];
            for (int i = 0; i < 32; i++) l[i] = 5;
            return l;
        }

        private struct DynCodes
        {
            public int[] lit;
            public int[] dist;
        }

        // Read the code-length counts + lengths for a dynamic block, returning the lit/length and distance code-length arrays.
        private static DynCodes ReadDynamicCodes(BitReader bit)
        {
            int hlit = bit.ReadBits(5) + 257;   // RFC 1951: HLIT = literal/length codes minus 257
            int hdist = bit.ReadBits(5) + 1;   // RFC 1951: HDIST = distance codes minus 1
            int hclen = bit.ReadBits(4) + 4;

            var clens = new int[19];
            for (int i = 0; i < hclen; i++) clens[ClcOrder[i]] = bit.ReadBits(3);
            var clc = new Huff(clens);

            int total = hlit + hdist;
            var lens = new int[total];
            int idx = 0;
            while (idx < total)
            {
                int sym = clc.Decode(bit);
                if (sym < 16)
                {
                    lens[idx++] = sym;
                }
                else
                {
                    int rep;
                    int val;
                    if (sym == 16)
                    {
                        if (idx == 0) throw new Exception("16 with no previous length");
                        rep = bit.ReadBits(2) + 3;
                        val = lens[idx - 1];
                    }
                    else if (sym == 17)
                    {
                        rep = bit.ReadBits(3) + 3;
                        val = 0;
                    }
                    else // sym == 18
                    {
                        rep = bit.ReadBits(7) + 11;
                        val = 0;
                    }
                    if (idx + rep > total) throw new Exception("code-length run overflow");
                    for (int i = 0; i < rep; i++) lens[idx++] = val;
                }
            }

            return new DynCodes { lit = new System.ArraySegment<int>(lens, 0, hlit).ToArray(), dist = new System.ArraySegment<int>(lens, hlit, hdist).ToArray() };
        }

        // Reads bits LSB-first from a byte buffer (deflate convention).
        private sealed class BitReader
        {
            public byte[] Data;
            public int Pos; // absolute bit offset
            public BitReader(byte[] data) { Data = data; }
            public int BytePos { get { return Pos >> 3; } }

            public int ReadBits(int n)
            {
                int code = 0;
                for (int i = 0; i < n; i++)
                {
                    int byteIdx = Pos >> 3;
                    if (byteIdx >= Data.Length) throw new Exception("ran past end of stream");
                    int bit = (Data[byteIdx] >> (Pos & 7)) & 1;
                    code |= bit << i;
                    Pos++;
                }
                return code;
            }

            public void AlignToByte() { Pos = (Pos + 7) & ~7; }
        }

        // Canonical Huffman code built from a symbol→code-length array.
        private sealed class Huff
        {
            private readonly int[] minCode;   // minCode[bits] = lowest canonical code of that length
            private readonly int[] count;     // count[bits]  = number of codes of that length
            private readonly int[] symbol;    // symbol[codeValue] = symbol (for valid codes)

            public Huff(int[] lens)
            {
                count = new int[16];
                for (int s = 0; s < lens.Length; s++)
                {
                    int len = lens[s];
                    if (len > 0 && len < 16) count[len]++;
                }

                minCode = new int[16];
                int code = 0;
                for (int bits = 1; bits <= 15; bits++)
                {
                    code = (code + count[bits - 1]) << 1;
                    minCode[bits] = code;
                }

                symbol = new int[1 << 15];
                for (int i = 0; i < symbol.Length; i++) symbol[i] = -1;
                var cursor = new int[16];
                for (int bits = 1; bits <= 15; bits++) cursor[bits] = minCode[bits];
                for (int s = 0; s < lens.Length; s++)
                {
                    int len = lens[s];
                    if (len == 0) continue;
                    symbol[cursor[len]] = s;
                    cursor[len]++;
                }
            }

            public int Decode(BitReader bit)
            {
                int code = 0;
                for (int len = 1; len <= 15; len++)
                {
                    code = (code << 1) | bit.ReadBits(1);
                    if (code >= minCode[len] && code < minCode[len] + count[len])
                        return symbol[code];
                }
                throw new Exception("invalid Huffman code");
            }
        }
    }
}
