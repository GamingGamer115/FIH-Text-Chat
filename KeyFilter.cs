using System.Collections.Generic;

namespace TextChat
{
    /// <summary>
    /// Decides what other mods are allowed to see of a key / button while the chat is open. Pure logic (no Unity types).
    ///
    /// While "blocking" is true everything reads as not pressed. A key that was down while blocking is remembered
    /// ("latched") and keeps reading as not pressed after the chat closes until it has been physically released.
    /// Without that, a mod that detects presses by comparing "was it down last frame?" would see a brand-new press
    /// the moment the chat closes, even though the key was pressed while you were typing.
    /// </summary>
    internal sealed class KeyFilter
    {
        private readonly HashSet<long> latched = new HashSet<long>();
        private readonly Dictionary<long, int> releasedAt = new Dictionary<long, int>();
        private readonly Dictionary<long, int> touched = new Dictionary<long, int>();   // frame the key was last asked about

        // A latch nobody has asked about for this many frames (~2 s) is stale, e.g. the key was released and never polled again.
        private const int StaleFrames = 120;

        // Called now and then by the plugin so a latch can't outlive its key even if no mod ever asks about it again.
        public void Sweep(int frame)
        {
            if (latched.Count == 0) return;
            List<long> stale = null;
            foreach (var key in latched)
            {
                int t;
                if (touched.TryGetValue(key, out t) && frame - t > StaleFrames)
                    (stale ?? (stale = new List<long>())).Add(key);
            }
            if (stale != null) foreach (var key in stale) Forget(key);
        }

        private void Refresh(long key, int frame)
        {
            int t;
            if (latched.Contains(key) && touched.TryGetValue(key, out t) && frame - t > StaleFrames) Forget(key);
        }

        public int Count => latched.Count;

        /// <summary>Drop every latch (the plugin calls this on unload; the new load starts clean).</summary>
        public void Clear()
        {
            latched.Clear();
            releasedAt.Clear();
            touched.Clear();
        }

        // "Is it held?"  (GetKey / isPressed)
        public bool Held(long key, bool real, bool blocking, int frame)
        {
            Refresh(key, frame);
            if (blocking)
            {
                if (real) Latch(key, frame);
                return false;
            }

            if (!latched.Contains(key)) return real;
            touched[key] = frame;

            if (real)
            {
                if (releasedAt.ContainsKey(key)) { Forget(key); return true; }   // released and pressed again: a genuine new press
                return false;                                                     // still the same physical press we hid
            }

            // released: keep hiding through the release frame (mods may read the release edge), forget on the next one
            if (!releasedAt.ContainsKey(key)) { releasedAt[key] = frame; return false; }
            if (frame > releasedAt[key]) Forget(key);
            return false;
        }

        // "Was it pressed this frame?"  (GetKeyDown / wasPressedThisFrame)
        public bool Down(long key, bool real, bool blocking, int frame)
        {
            Refresh(key, frame);
            if (blocking)
            {
                if (real) Latch(key, frame);
                return false;
            }

            if (real && latched.Contains(key)) Forget(key);   // a new press, the old latch is stale
            return real;
        }

        // "Was it released this frame?"  (GetKeyUp / wasReleasedThisFrame)
        public bool Up(long key, bool real, bool blocking, int frame)
        {
            Refresh(key, frame);
            if (blocking) return false;

            if (real && latched.Contains(key))
            {
                Forget(key);        // the release of a press we hid: mods never saw the press, so they don't see this either
                return false;
            }
            return real;
        }

        private void Latch(long key, int frame)
        {
            latched.Add(key);
            releasedAt.Remove(key);
            touched[key] = frame;
        }

        private void Forget(long key)
        {
            latched.Remove(key);
            releasedAt.Remove(key);
            touched.Remove(key);
        }
    }
}
