using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;

namespace TextChat
{
    // Optional outbound-text cleanup, OFF by default (/config Autocorrect). Runs on the RAW
    // text before TextRules.Prepare, for BOTH plain messages and /me, so the corrected text
    // is what gets sent and what the local info line refers to.
    //
    // Three stages, each records only the changes it made:
    //   1. Polish        - standalone "i" -> "I", collapse 2+ spaces, trim.
    //                      (sentence-start capitalisation was deliberately removed: it rewrote
    //                      user text people did not ask to change)
    //   2. Corrections   - curated common-typos table (Corrections.cs), whole-word match,
    //                      original leading case preserved (recieve -> Receive when capped).
    //   3. Dictionary    - spellcheck against wordlist.txt; an a-z token (len 3-20) is
    //                      replaced ONLY on a unique real-word candidate: first a word
    //                      one edit away (delete / insert / substitute / transpose); if
    //                      none, tokens 6+ chars also get a two-edit pass (same-length
    //                      candidates preferred). Ambiguous or no unique hit -> untouched.
    //                      The two-edit pass scans the FULL wordlist (~370k words), so a
    //                      message gets only Tier2Budget such scans - pathological
    //                      messages full of unknown words would otherwise cost tens of ms.
    //
    // Deliberately conservative: all-caps words, digits, URLs and @mentions never match
    // (token filter), and stage 3 only fires on a UNIQUE candidate. There is no channel
    // emote-name registry to consult (the Twitch client learns names per message), so a
    // custom emote that is exactly one edit away from a dictionary word could get replaced;
    // the a-z + unique-candidate rules keep that risk very small. Accept and document.
    public static class Autocorrect
    {
        public const int MinLen = 3;
        public const int MaxLen = 20;
        public const int Tier2Budget = 3;   // max full-wordlist (two-edit) scans per message

        static readonly char[] Letters = "abcdefghijklmnopqrstuvwxyz".ToCharArray();

        [ThreadStatic] static HashSet<string> wordSet;
        [ThreadStatic] static string[] wordList;
        [ThreadStatic] static bool wordSetTried;

        // Full pipeline. `changes` gets one human-readable record per word correction,
        // e.g. "recieve -> receive". Stage 1 polish (spacing / standalone "i") runs
        // silently and is never recorded, so the info line only surfaces real corrections.
        public static string Fix(string raw, out List<string> changes)
        {
            changes = new List<string>();
            if (string.IsNullOrEmpty(raw)) return raw ?? "";

            string text = Polish(raw);

            text = ApplyCorrections(text, changes);
            text = Spellcheck(text, changes);
            return text;
        }

        // ---------------------------------------------------------------- stage 1: polish

        static string Polish(string s)
        {
            StringBuilder b = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\n' || c == '\r') { b.Append(' '); continue; }
                if (c == '\t') { b.Append(' '); continue; }
                if (c == ' ')
                {
                    if (b.Length == 0) continue;                 // no leading spaces
                    if (b[b.Length - 1] == ' ') continue;        // collapse runs
                    b.Append(' ');
                }
                else b.Append(c);
            }
            string t = b.ToString().TrimEnd();
            if (t.Length == 0) return "";

            // Standalone "i" -> "I" (single-letter word, letter/digit neighbours count as
            // part of a word, so "i'm" -> "I'm" but "1i1" is untouched).
            char[] a = t.ToCharArray();
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == 'i'
                    && (i == 0 || !char.IsLetterOrDigit(a[i - 1]))
                    && (i + 1 == a.Length || !char.IsLetterOrDigit(a[i + 1])))
                    a[i] = 'I';
            }
            return new string(a);
        }

        // ------------------------------------------------- stage 2: curated corrections

        static string ApplyCorrections(string text, List<string> changes)
        {
            var recorded = new HashSet<string>();   // change records (dedup), same as stage 3
            foreach (KeyValuePair<string, string> kv in Corrections.Table)
            {
                string from = kv.Key;       // lowercase
                string to = kv.Value;       // lowercase
                int fromLen = from.Length;
                int idx = 0;
                while (true)
                {
                    int p = text.IndexOf(from, idx, StringComparison.OrdinalIgnoreCase);
                    if (p < 0) break;
                    bool leftOk = p == 0 || OkBoundary(text[p - 1]);
                    int end = p + fromLen;
                    bool rightOk = end >= text.Length || OkBoundary(text[end]);
                    if (leftOk && rightOk)
                    {
                        string matched = text.Substring(p, fromLen);   // actual case in text
                        string fixedWord = MatchCase(matched, to);
                        text = text.Substring(0, p) + fixedWord + text.Substring(end);
                        if (from != to && recorded.Add(from + " -> " + to)) changes.Add(from + " -> " + to);
                        idx = p + fixedWord.Length + 1;   // continue past the replacement
                        if (idx > text.Length) idx = text.Length;   // typo at the very end: clamp (IndexOf throws past the end)
                    }
                    else
                    {
                        idx = p + 1;                       // match sits inside a longer word
                    }
                }
            }
            return text;
        }

        // Preserve the original leading case of the typo: all-lower -> as-is,
        // all-caps -> UPPER, otherwise -> Title case (Recieve -> Receive).
        static string MatchCase(string original, string replacement)
        {
            bool anyUpper = false, anyLower = false;
            foreach (char c in original)
            {
                if (char.IsUpper(c)) anyUpper = true;
                if (char.IsLower(c)) anyLower = true;
            }
            if (replacement.Length == 0) return "";   // delete-style entry: nothing to case-match
            if (anyUpper && !anyLower) return replacement.ToUpperInvariant();
            if (anyLower && !anyUpper) return replacement.ToLowerInvariant();
            return char.ToUpperInvariant(replacement[0]) + replacement.Substring(1).ToLowerInvariant();
        }

        // ----------------------------------------------------- stage 3: dictionary check

        static HashSet<string> WordSet()
        {
            if (wordSetTried) return wordSet;
            wordSetTried = true;
            try
            {
                string root = Path.GetDirectoryName(Paths.ConfigPath);
                string file = Path.Combine(root, "plugins", "TextChat", "wordlist.txt");
                if (File.Exists(file))
                {
                    var set = new HashSet<string>();
                    var list = new List<string>();
                    using (var reader = new StreamReader(file))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            line = line.Trim().ToLowerInvariant();
                            if (line.Length >= 2) { set.Add(line); list.Add(line); }
                        }
                    }
                    wordSet = set;
                    wordList = list.ToArray();
                }
            }
            catch { wordSet = null; }
            return wordSet;
        }

        // A token boundary is OK when the neighbour is a space / plain punctuation -
        // NOT a letter, digit, or one of . / : _ - @ # & (URL, domain, @mention,
        // identifier) characters. That keeps URLs, @mentions, kebab-case slugs
        // (my-site-name) and all-caps intact.
        static bool OkBoundary(char c)
        {
            if (c == '\0' || c == ' ') return true;
            if (char.IsLetterOrDigit(c)) return false;
            return ".:/_-@#&\\?".IndexOf(c) < 0;
        }

        static string Spellcheck(string text, List<string> changes)
        {
            var set = WordSet();
            if (set == null) return text;

            // Collect (start, len, replacement) pairs, then apply in reverse so the
            // earlier indices stay valid even when replacements change length.
            var fixes = new List<int>();    // start
            var lens = new List<int>();     // token length
            var reps = new List<string>();  // replacement
            var recorded = new HashSet<string>(); // change records (dedup)

            int tier2Left = Tier2Budget;      // bounds the expensive full-wordlist scans per message
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                int start = i;
                bool hasCap = false;
                if (c >= 'A' && c <= 'Z')
                {
                    // One leading capital + a lowercase body ("Mesage", "Hellp"): treat the WHOLE
                    // word as the token, look it up lowercased, and re-apply the capital on
                    // replacement (Mesage -> Message). All-caps words (no lowercase body) skip.
                    if (i + 1 >= text.Length || text[i + 1] < 'a' || text[i + 1] > 'z') { i++; continue; }
                    hasCap = true;
                }
                else if (c < 'a' || c > 'z') { i++; continue; }
                int bodyStart = hasCap ? start + 1 : start;   // lowercase body begins after the cap
                int j = bodyStart;
                while (j < text.Length && text[j] >= 'a' && text[j] <= 'z') j++;
                int tokenLen = j - start;
                if (tokenLen >= MinLen && tokenLen <= MaxLen
                    && OkBoundary(start > 0 ? text[start - 1] : '\0')
                    && OkBoundary(j < text.Length ? text[j] : '\0'))
                {
                    string lower = text.Substring(start, tokenLen).ToLowerInvariant();
                    string fix = FindFix(lower, set, wordList, ref tier2Left);
                    if (fix != null)
                    {
                        string rep = hasCap
                            ? char.ToUpperInvariant(fix[0]).ToString() + fix.Substring(1).ToLowerInvariant()
                            : fix;
                        fixes.Add(start);
                        lens.Add(tokenLen);
                        reps.Add(rep);
                        if (recorded.Add(lower + " -> " + fix))
                            changes.Add(lower + " -> " + fix);
                    }
                }
                i = j;
            }

            for (int k = fixes.Count - 1; k >= 0; k--)
                text = text.Substring(0, fixes[k]) + reps[k] + text.Substring(fixes[k] + lens[k]);
            return text;
        }

        // All one-edit-away variants (delete / insert / substitute / transpose),
        // de-duplicated. Caller checks set membership and requires a UNIQUE hit.
        static IEnumerable<string> Candidates(string s)
        {
            var seen = new HashSet<string>();
            for (int i = 0; i < s.Length; i++)
            {
                // delete
                Add(seen, s.Remove(i, 1));
                // transpose
                if (i + 1 < s.Length)
                {
                    char a = s[i], b = s[i + 1];
                    if (a != b) Add(seen, s.Substring(0, i) + b + a + s.Substring(i + 2));
                }
                // substitute + insert
                foreach (char l in Letters)
                {
                    if (l != s[i]) Add(seen, s.Substring(0, i) + l + s.Substring(i + 1));
                    Add(seen, s.Substring(0, i) + l + s.Substring(i));
                }
            }
            // trailing insert
            foreach (char l in Letters) Add(seen, s + l);
            foreach (string c in seen) yield return c;
        }

        // Tiered candidate search; replaces ONLY on a unique real word, never a guess:
        //   tier 1 - exactly one wordlist word one edit away (any allowed token length).
        //   tier 2 - only when tier 1 found NOTHING and the token is 6+ chars: exactly
        //            one word two edits away. Same-length (substitution) candidates are
        //            preferred over length-changing ones; two or more candidates at any
        //            level -> untouched. `tier2Left` (per-message budget) decrements on
        //            each full-list scan; when exhausted the token stays untouched.
        static string FindFix(string tok, HashSet<string> set, string[] words, ref int tier2Left)
        {
            if (set.Contains(tok)) return null;   // already a real word: never touch it
            int count = 0;
            string best = null;
            foreach (string cand in Candidates(tok))
            {
                if (set.Contains(cand)) { best = cand; count++; if (count > 1) break; }
            }
            if (count == 1) return best;
            if (count > 1 || tok.Length < 6 || words == null) return null;
            if (tier2Left <= 0) return null;      // budget spent: skip the expensive pass
            tier2Left--;

            int sameCount = 0, otherCount = 0;
            string same = null, other = null;
            int[] rowA = new int[25];
            int[] rowB = new int[25];
            for (int w = 0; w < words.Length; w++)
            {
                string cand = words[w];
                if (cand.Length < tok.Length - 2 || cand.Length > tok.Length + 2) continue;
                if (LevCapped(tok, cand, 2, rowA, rowB) > 2) continue;
                if (cand.Length == tok.Length)
                {
                    if (sameCount == 0) same = cand;
                    sameCount++;
                }
                else
                {
                    if (otherCount == 0) other = cand;
                    otherCount++;
                }
                if (sameCount > 1 && otherCount > 1) break;
            }
            if (sameCount == 1) return same;
            if (sameCount == 0 && otherCount == 1) return other;   // never guess when the same-length candidates are ambiguous
            return null;
        }

        // Levenshtein distance, capped: true value if <= cap, otherwise cap + 1.
        // `a` is swapped to be the shorter string; scratch rows are reused by the caller
        // (candidates here are within +-2 of a <= 20-char token, so a 25-wide row
        // always suffices).
        static int LevCapped(string a, string b, int cap, int[] rowA, int[] rowB)
        {
            int n = a.Length, m = b.Length;
            if (n > m) { string ts = a; a = b; b = ts; int ti = n; n = m; m = ti; }
            if (m - n > cap) return cap + 1;

            for (int j = 0; j <= m; j++) rowA[j] = j;
            for (int i = 1; i <= n; i++)
            {
                int best = rowB[0] = i;
                char ca = a[i - 1];
                for (int j = 1; j <= m; j++)
                {
                    int v = rowA[j] + 1;                    // deletion
                    int sub = rowA[j - 1] + (ca == b[j - 1] ? 0 : 1);
                    if (sub < v) v = sub;
                    int ins = rowB[j - 1] + 1;              // insertion
                    if (ins < v) v = ins;
                    rowB[j] = v;
                    if (v < best) best = v;
                }
                if (best > cap) return cap + 1;             // row minimum only grows
                int[] tt = rowA; rowA = rowB; rowB = tt;
            }
            return rowA[m];
        }

        static void Add(HashSet<string> set, string value)
        {
            if (value.Length >= 2 && value.Length <= 24) set.Add(value);
        }
    }
}
