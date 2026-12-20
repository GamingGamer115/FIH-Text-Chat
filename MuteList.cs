using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TextChat
{
    /// <summary>Muted players, saved to a text file (one "steamid64|name" per line) so mutes survive restarts.</summary>
    internal sealed class MuteList
    {
        private readonly string path;
        private readonly Dictionary<ulong, string> muted = new Dictionary<ulong, string>();
        private readonly Action<string> warn;

        public MuteList(string path, Action<string> warn)
        {
            this.path = path;
            this.warn = warn;
            Load();
        }

        public int Count => muted.Count;
        public IEnumerable<KeyValuePair<ulong, string>> Entries => muted;
        public bool IsMuted(ulong id) => muted.ContainsKey(id);

        public string NameOf(ulong id)
        {
            string n;
            return muted.TryGetValue(id, out n) ? n : null;
        }

        public bool Add(ulong id, string name)
        {
            name = Clean(name);
            bool had = muted.ContainsKey(id);
            muted[id] = name;
            Save();
            return !had;
        }

        // Keeps the saved name current when a muted player changes their Steam name.
        public void UpdateName(ulong id, string name)
        {
            string old;
            if (!muted.TryGetValue(id, out old)) return;
            string n = Clean(name);
            if (old == n) return;
            muted[id] = n;
            Save();
        }

        public bool Remove(ulong id)
        {
            bool removed = muted.Remove(id);
            if (removed) Save();
            return removed;
        }

        public int Clear()
        {
            int n = muted.Count;
            muted.Clear();
            Save();
            return n;
        }

        private static string Clean(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Player";
            return name.Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ')
                .Replace('\u2028', ' ').Replace('\u2029', ' ').Trim();
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    int bar = line.IndexOf('|');
                    if (bar <= 0) continue;
                    ulong id;
                    if (!ulong.TryParse(line.Substring(0, bar), out id) || id == 0) continue;
                    muted[id] = Clean(line.Substring(bar + 1));
                }
            }
            catch (Exception e) { if (warn != null) warn("Could not read mute list: " + e.Message); }
        }

        private void Save()
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var kv in muted) sb.Append(kv.Key).Append('|').Append(kv.Value).Append('\n');
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception e) { if (warn != null) warn("Could not save mute list: " + e.Message); }
        }
    }
}
