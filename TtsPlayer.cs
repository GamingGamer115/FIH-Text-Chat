using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TextChat
{
    /// <summary>
    /// Holds the speech that is waiting to go out through voice chat and hands it over one voice-chat frame at a
    /// time. While it has audio, that audio REPLACES whatever the microphone produced for the frame.
    /// No Unity types in here, so it can be tested on its own.
    /// </summary>
    internal sealed class TtsPlayer
    {
        public const int SampleRate = 24000;          // the game's voice chat runs at 24 kHz, 16 bit, mono
        private const int FadeSamples = 120;          // 5 ms ramp at both ends of an utterance: no clicks

        private readonly object gate = new object();
        private readonly Queue<float[]> queue = new Queue<float[]>();
        private float[] current;
        private int pos;
        private long framesDelivered;

        /// <summary>True while there is speech to send (so other code can tell TTS is in progress).</summary>
        public bool Active { get { lock (gate) return current != null || queue.Count > 0; } }

        /// <summary>Utterances waiting or being played.</summary>
        public int Pending { get { lock (gate) return queue.Count + (current != null ? 1 : 0); } }

        /// <summary>Total frames handed out so far (diagnostics).</summary>
        public long FramesDelivered { get { lock (gate) return framesDelivered; } }

        public void Enqueue(float[] samples)
        {
            if (samples == null || samples.Length == 0) return;
            lock (gate) queue.Enqueue(samples);
        }

        /// <summary>Drops everything that hasn't been sent yet.</summary>
        public void Cancel()
        {
            lock (gate)
            {
                queue.Clear();
                current = null;
                pos = 0;
            }
        }

        /// <summary>
        /// Fills `frame` with the next speech samples (padding with silence when the utterance ends mid-frame).
        /// Returns false, leaving `frame` alone, when there is nothing to say.
        /// </summary>
        public bool NextFrame(float[] frame)
        {
            if (frame == null || frame.Length == 0) return false;

            lock (gate)
            {
                if (current == null)
                {
                    if (queue.Count == 0) return false;
                    current = queue.Dequeue();
                    pos = 0;
                }

                for (int i = 0; i < frame.Length; i++)
                {
                    if (current != null && pos < current.Length)
                    {
                        float s = current[pos];
                        int fromEnd = current.Length - pos;
                        if (pos < FadeSamples) s *= pos / (float)FadeSamples;
                        if (fromEnd < FadeSamples) s *= fromEnd / (float)FadeSamples;
                        frame[i] = s;
                        pos++;
                        if (pos >= current.Length) { current = null; pos = 0; }
                    }
                    else frame[i] = 0f;
                }

                framesDelivered++;
                return true;
            }
        }
    }

    /// <summary>Turns chat text into something good to say out loud.</summary>
    internal static class TtsText
    {
        private static readonly Regex Masked = new Regex("#{2,}", RegexOptions.CultureInvariant);

        public static string Prepare(string raw, int maxChars, bool filterProfanity)
        {
            bool linkRemoved;
            string s = TextRules.Prepare(raw ?? "", maxChars, true, filterProfanity, out linkRemoved);   // links are never read out
            if (s.Length == 0) return s;

            s = s.Replace(TextRules.LinkReplacement, "link");   // "[link removed]" -> "link"
            s = Masked.Replace(s, "beep");                      // a masked bad word ("####") is read as a beep
            return s.Trim();
        }

        /// <summary>
        /// Splits text into pieces of at most maxChars each. Prefers to break right after a sentence
        /// end (. ! ?), then after a comma / colon / semicolon, then at a space — a word is only cut
        /// when a single word is longer than a whole piece.
        /// </summary>
        public static List<string> Split(string text, int maxChars)
        {
            var parts = new List<string>();
            string rest = (text ?? "").Trim();
            if (maxChars < 2) maxChars = 2;
            while (rest.Length > 0)
            {
                if (rest.Length <= maxChars) { parts.Add(rest); break; }

                int cut = -1;
                foreach (char sep in new[] { '.', '!', '?', ';', ':', ',', ' ' })
                {
                    cut = rest.LastIndexOf(sep, maxChars - 1);
                    if (cut > 0) break;
                }
                if (cut <= 0) cut = maxChars - 1;                       // a single word wider than a whole piece: cut mid-word
                if (cut > 0 && char.IsHighSurrogate(rest[cut - 1])) cut--;   // never split a surrogate pair

                string head = rest.Substring(0, cut).TrimEnd();
                if (head.Length == 0) { head = rest.Substring(0, maxChars); rest = rest.Substring(maxChars).Trim(); parts.Add(head); continue; }

                int next = cut;
                while (next < rest.Length && (char.IsPunctuation(rest[next]) || rest[next] == ' ')) next++;
                parts.Add(head);
                rest = rest.Substring(next).Trim();
            }
            return parts;
        }
    }
}
