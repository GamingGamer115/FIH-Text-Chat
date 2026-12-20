using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TextChat
{
    /// <summary>
    /// Replaces bad words with '#' (one # per character). Pure logic, no Unity / BepInEx dependencies.
    ///
    /// - Latin-script words (English, Spanish, French, German, Portuguese, Italian, Dutch, Polish, Turkish...) match
    ///   WHOLE words only (so "class" is safe), ignoring accents (cabrón = cabron), with simple leetspeak (sh1t, f@ck),
    ///   stretched letters (fuuuck), common endings (-ing, -er, -s...) and near-misspellings
    ///   one edit away (fock -> fuck); a whitelist keeps ordinary words like cook / like / shirt.
    /// - A few strong stems also match inside longer words (motherfucker).
    /// - Words in other scripts (Chinese, Japanese, Korean, Russian...) match anywhere in the text, because those
    ///   languages don't separate words with spaces.
    /// </summary>
    internal static class ProfanityFilter
    {
        public static Func<bool> Enabled = () => true;

        private static readonly HashSet<string> Words = new HashSet<string>();      // whole word, exact (after folding + leetspeak)
        private static readonly HashSet<string> WordsC = new HashSet<string>();     // whole word, stretched-letters form (4+ letters)
        private static readonly List<string> Stems = new List<string>();            // match inside words (exact form)
        private static readonly List<string> StemsC = new List<string>();           // same, stretched-letters form (only stems without doubled letters)
        private static readonly List<string> Anywhere = new List<string>();         // non-Latin scripts, plain substring

        private static readonly HashSet<string> Safe = new HashSet<string>
        {
            "scunthorpe", "shiitake", "shitake", "cocktail", "peacock", "hancock", "dickens", "assassin",
            "assume", "assist", "class", "classic", "glass", "grass", "pass", "mass", "bass", "brass", "analysis",
            "niger", "nigeria", "night", "knight",
            "dicky", "dicker", "craps", "assess",
            // near-neighbors of bad words (one edit away) that are perfectly ordinary words
            // ("cook" vs "cock"):
            "cook", "cork", "look", "dock", "hock", "mock", "sock", "rock", "jock", "pock",
            "deck", "duck", "lick", "kick", "pick", "sick", "wick", "tick", "nick", "rich", "rick", "mick",
            "shut", "shot", "shin", "shift", "shirt",
            "batch", "ditch", "hitch", "pitch", "witch",
            "count", "hunt", "punt", "bunt",
            "slat", "where", "brick", "price",
            "damp", "dank", "dame",
            "crab", "crop", "wander", "flock",
            "miss", "kiss", "swat", "pushy", "pita", "cone",
            "like", "bike", "pike", "spec", "spit",
            "that", "lock",
            // one-edit-away ordinary words (whole vs whore, dice vs dick, dawn vs damn, ...)
            "whole", "dice", "dawn", "funk", "slit", "slot", "cant", "mitch", "mussy", "zorro"
        };

        private static readonly string[] Suffixes = { "s", "es", "ed", "er", "ers", "ing", "in", "y", "ys" };

        private static readonly string[] Latin =
        {
            // English
            "fuck", "shit", "bitch", "bastard", "asshole", "ass", "dick", "dickhead", "cock", "pussy", "cunt",
            "slut", "whore", "piss", "damn", "crap", "wanker", "twat", "prick", "douche", "douchebag",
            "sex",
            "nigger", "nigga", "faggot", "fag", "retard", "retarded", "tranny", "kike", "spic", "chink",
            "motherfucker", "bullshit", "dumbass", "jackass", "dipshit", "goddamn",
            // Spanish
            "puta", "puto", "putas", "mierda", "cabron", "pendejo", "pendeja", "joder", "culero", "verga",
            "chingar", "chingada", "chingado", "chinga", "marica", "maricon", "zorra", "gilipollas", "hijueputa",
            "coño", "mamon", "culiao", "boludo", "pelotudo", "hdp",
            // French
            "merde", "putain", "connard", "connasse", "salope", "encule", "enculer", "bordel", "nique", "niquer",
            "pute", "fdp", "ntm", "batard",
            // German
            "scheisse", "scheiße", "arschloch", "arsch", "fotze", "hurensohn", "wichser", "schlampe", "miststück",
            "kacke", "verdammt",
            // Portuguese
            "porra", "caralho", "merda", "foda", "foder", "fodase", "buceta", "viado", "babaca", "cuzao", "vsf",
            // Italian
            "cazzo", "stronzo", "vaffanculo", "puttana", "troia", "coglione", "minchia",
            // Dutch
            "klootzak", "hoer", "tering",
            // Polish
            "kurwa", "chuj", "pierdol", "pierdolić", "jebac", "skurwysyn", "pizda",
            // Turkish
            "orospu", "siktir", "sikerim", "yarrak", "pezevenk"
        };

        // These also match when buried inside longer words.
        private static readonly string[] LatinStems = { "fuck", "nigg", "bitch", "shit", "cunt", "faggot", "hijueputa", "motherfuck" };

        private static readonly string[] OtherScripts =
        {
            // Chinese
            "操你妈", "草你妈", "草泥马", "他妈的", "妈的", "妈逼", "傻逼", "傻屄", "煞笔", "婊子", "王八蛋", "日你妈", "狗娘养",
            "幹你娘", "干你娘", "他媽的", "媽的", "傻B", "你妈逼",
            // Korean
            "씨발", "시발", "씹", "병신", "개새끼", "지랄", "좆", "좃", "존나", "느금마", "ㅅㅂ", "ㅂㅅ", "ㅈㄹ",
            // Japanese
            "死ね", "くたばれ", "クソ野郎", "ちんこ", "まんこ", "ばかやろう", "バカヤロウ",
            // Russian / Cyrillic
            "блять", "блядь", "сука", "пизд", "хуй", "хуе", "ебан", "ебат", "ебал", "пидор", "пидар", "мудак", "залупа", "гандон"
        };

        private const string FileName = "TextChat.BadWords.txt";

        public static void Load(string configDir, Action<string> warn)
        {
            Words.Clear(); WordsC.Clear(); Stems.Clear(); StemsC.Clear(); Anywhere.Clear();

            foreach (var w in Latin) AddEntry(w, false);
            foreach (var w in LatinStems) AddEntry(w, true);
            foreach (var w in OtherScripts) AddEntry(w, false);

            try
            {
                string path = Path.Combine(configDir, FileName);
                if (!File.Exists(path))
                {
                    File.WriteAllText(path,
                        "# Text Chat - extra bad words, one per line. Lines starting with # are ignored.\n" +
                        "# Plain Latin-script word  -> matched as a whole word (fuuuck, f@ck, fucking all count; accents ignored).\n" +
                        "# Word starting with *     -> matched even inside longer words (e.g. *badword).\n" +
                        "# Chinese / Japanese / Korean / Russian / other scripts -> matched anywhere in the text.\n" +
                        "# Built in: English, Spanish, French, German, Portuguese, Italian, Dutch, Polish, Turkish,\n" +
                        "# Chinese, Japanese, Korean and Russian. Add anything that is missing here.\n",
                        new UTF8Encoding(false));
                    return;
                }

                foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;

                    bool stem = line[0] == '*';
                    if (stem) line = line.Substring(1).Trim();
                    if (line.Length > 0) AddEntry(line, stem);
                }
            }
            catch (Exception e)
            {
                if (warn != null) warn("Could not read bad word list: " + e.Message);
            }
        }

        private static void AddEntry(string entry, bool stem)
        {
            string lower = entry.ToLowerInvariant();
            string folded = Fold(lower);

            if (!IsLatin(folded))
            {
                if (!Anywhere.Contains(lower)) Anywhere.Add(lower);
                return;
            }

            string norm = Leet(folded);
            if (stem)
            {
                if (!Stems.Contains(norm)) Stems.Add(norm);
                string c = Collapse(norm);
                if (c.Length == norm.Length && !StemsC.Contains(c)) StemsC.Add(c);   // "fuck" yes, "nigg" no (would become "nig")
                return;
            }

            Words.Add(norm);
            if (norm.Length >= 4) WordsC.Add(Collapse(norm));
        }

        public static string Clean(string input)
        {
            if (string.IsNullOrEmpty(input) || !Enabled()) return input;

            var chars = input.ToCharArray();

            // 1) Non-Latin entries: plain case-insensitive substring replace.
            if (Anywhere.Count > 0)
            {
                var lower = new char[input.Length];
                for (int j = 0; j < input.Length; j++) lower[j] = char.ToLowerInvariant(input[j]);
                foreach (var w in Anywhere)
                {
                    int idx = 0;
                    while ((idx = IndexOf(lower, w, idx)) >= 0)
                    {
                        for (int k = 0; k < w.Length; k++) chars[idx + k] = '#';
                        idx += w.Length;
                    }
                }
            }

            // 2) Whole-word matching for Latin-script words.
            int i = 0;
            while (i < chars.Length)
            {
                if (!IsWordCharAt(chars, i)) { i++; continue; }
                int start = i;
                while (i < chars.Length && IsWordCharAt(chars, i)) i++;

                var sb = new StringBuilder(i - start);
                bool alreadyMasked = true;
                for (int k = start; k < i; k++)
                {
                    if (chars[k] != '#') alreadyMasked = false;
                    sb.Append(chars[k]);
                }
                if (alreadyMasked) continue;

                if (WordBad(Fold(sb.ToString().ToLowerInvariant())))
                    for (int k = start; k < i; k++) chars[k] = '#';
            }

            // 3) Spaced-out spelling: f u c k / f-u-c-k / f u ck / f!u!c!k. Bridges consecutive
            //    short cells (1-2 chars) separated by bridgeable separators (soft ones, or hard
            //    punctuation like ! @ # $ % ^ & * ~) and masks a span when the cells' letters join
            //    into a bad word. Every starting cell is tried so a bad word can sit in the middle
            //    (i f u ck); only the shortest bad join from each start is masked, so ordinary
            //    neighbors are not swallowed. Routes through WordBad, so the Safe whitelist still
            //    guards spaced forms (s l o t -> slot whitelisted, s l u t -> slut).
            var cells = new List<int[]>();
            {
                int r = 0;
                while (r < chars.Length)
                {
                    if (!IsWordChar(chars[r])) { r++; continue; }
                    int s = r;
                    while (r < chars.Length && IsWordChar(chars[r])) r++;
                    cells.Add(new[] { s, r });
                }
            }
            var bad = new List<int[]>();
            for (int a = 0; a < cells.Count; a++)
            {
                int[] ca = cells[a];
                if (ca[1] - ca[0] > 2) continue;                      // seed cell must be 1-2 chars
                if (chars[ca[0]] == '#') continue;                    // don't seed from an already-masked char
                var texts = new List<string>(4);
                var starts = new List<int>(4);
                var ends = new List<int>(4);
                texts.Add(new string(chars, ca[0], ca[1] - ca[0]));
                starts.Add(ca[0]);
                ends.Add(ca[1]);
                int lastEnd = ca[1];
                int b = a + 1;
                while (b < cells.Count)
                {
                    int[] cb = cells[b];
                    if (cb[1] - cb[0] > 2) break;                     // next cell must be 1-2 chars too
                    if (chars[cb[0]] == '#') break;                   // don't bridge across an already-masked char
                    bool sep = true;
                    for (int k = lastEnd; k < cb[0]; k++) if (!BridgeSep(chars[k])) { sep = false; break; }
                    if (!sep) break;
                    texts.Add(new string(chars, cb[0], cb[1] - cb[0]));
                    starts.Add(cb[0]);
                    ends.Add(cb[1]);
                    lastEnd = cb[1];
                    b++;
                }
                if (texts.Count < 2) continue;                        // a single cell is step 2's job
                for (int x = 0; x + 1 < texts.Count; x++)
                {
                    var join = new StringBuilder(8);
                    for (int y = x; y < texts.Count; y++)
                    {
                        join.Append(texts[y]);
                        if (y > x && WordBad(Fold(join.ToString().ToLowerInvariant())))
                        {
                            bad.Add(new[] { starts[x], ends[y] });
                            break;                                     // shortest bad join from this start is enough
                        }
                    }
                }
            }

            // A bad span that fully contains a shorter bad span is the same word with
            // neighboring letters attached (ifuck vs fuck) - mask the inner word, not the outer.
            if (bad.Count > 0)
            {
                var keep = new List<int[]>();
                foreach (var s in bad)
                {
                    bool containsOther = false;
                    foreach (var t in bad)
                    {
                        if (ReferenceEquals(t, s)) continue;
                        if (s[0] <= t[0] && s[1] >= t[1] && (s[0] < t[0] || s[1] > t[1])) { containsOther = true; break; }
                    }
                    if (!containsOther) keep.Add(s);
                }
                foreach (var s in keep)
                    for (int k = s[0]; k < s[1]; k++) chars[k] = '#';
            }

            return new string(chars);
        }

        private static bool IsBad(string norm, string collapsed)
        {
            if (norm.Length < 2 || Safe.Contains(norm)) return false;
            if (Words.Contains(norm) || WordsC.Contains(collapsed)) return true;

            foreach (var suf in Suffixes)
            {
                if (norm.Length > suf.Length + 2 && norm.EndsWith(suf, StringComparison.Ordinal))
                {
                    string stem = norm.Substring(0, norm.Length - suf.Length);
                    if (Words.Contains(stem) || WordsC.Contains(Collapse(stem))) return true;
                }
            }

            foreach (var st in Stems)
                if (norm.Length >= st.Length && norm.Contains(st)) return true;
            foreach (var st in StemsC)
                if (collapsed.Length >= st.Length && collapsed.Contains(st)) return true;

            if (FuzzyBad(norm) || FuzzyBad(collapsed)) return true;
            return false;
        }

        // Catch near-misspellings one edit away (fock -> fuck, sh1t's sibling "sh1t" already works).
        // Both sides must be 4+ chars so that short ordinary words stay untouched, and the Safe
        // set guards the legitimate words that ARE one edit away (cook vs cock, like vs kike...).
        private static bool FuzzyBad(string s)
        {
            if (s.Length < 4 || Safe.Contains(s)) return false;
            foreach (var w in Words)
            {
                if (w.Length < 4) continue;
                if (Math.Abs(w.Length - s.Length) > 1) continue;
                if (OneEditAway(s, w)) return true;
            }
            return false;
        }

        // True when a and b differ by exactly one substitution, insertion, or deletion (early exit).
        private static bool OneEditAway(string a, string b)
        {
            int n = Math.Min(a.Length, b.Length);
            int i = 0;
            while (i < n && a[i] == b[i]) i++;
            if (i == n) return a.Length != b.Length;          // one char added at the end
            if (a.Length == b.Length)
            {
                int diff = 0;
                for (int k = i; k < a.Length; k++)
                    if (a[k] != b[k] && ++diff > 1) return false;
                return true;                                   // exactly one substitution after the shared prefix
            }
            string longer = a.Length > b.Length ? a : b;
            string shorter = a.Length > b.Length ? b : a;
            return longer.Substring(i + 1) == shorter.Substring(i);   // one char inserted/deleted, rest aligned
        }

        // Ordinal search of a string inside a char array (string.ToLowerInvariant can change
        // length, e.g. Turkish I -> i + dot, so the Anywhere pass works on char arrays instead).
        private static int IndexOf(char[] source, string value, int start)
        {
            if (value.Length == 0) return -1;
            int limit = source.Length - value.Length;
            for (int i = start; i <= limit; i++)
            {
                bool ok = true;
                for (int k = 0; k < value.Length; k++)
                    if (source[i + k] != value[k]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }

        // '#' acts as a single-character wildcard (f#ck -> f?ck still matches): the word is one
        // IsWordChar run, so without this the normal exact/stem checks never see it.
        private static bool WildcardBad(string norm)
        {
            if (norm.IndexOf('#') < 0 || Safe.Contains(norm)) return false;
            if (WildcardMatchesAny(norm, Words)) return true;
            foreach (var suf in Suffixes)
            {
                if (norm.Length > suf.Length + 2 && norm.EndsWith(suf, StringComparison.Ordinal))
                {
                    string stem = norm.Substring(0, norm.Length - suf.Length);
                    if (WildcardMatchesAny(stem, Words)) return true;
                }
            }
            foreach (var st in Stems)
                if (norm.Length >= st.Length && WildcardContains(norm, st)) return true;
            return false;
        }

        private static bool WildcardMatchesAny(string pattern, System.Collections.Generic.ICollection<string> set)
        {
            foreach (var w in set)
                if (w.Length == pattern.Length && WildcardEquals(pattern, w)) return true;
            return false;
        }

        private static bool WildcardEquals(string pattern, string word)
        {
            for (int k = 0; k < word.Length; k++)
            {
                char p = pattern[k];
                if (p == '#') continue;
                if (p != word[k]) return false;
            }
            return true;
        }

        private static bool WildcardContains(string pattern, string word)
        {
            int limit = pattern.Length - word.Length;
            for (int i = 0; i <= limit; i++)
            {
                bool ok = true;
                for (int k = 0; k < word.Length; k++)
                {
                    char p = pattern[i + k];
                    if (p == '#') continue;
                    if (p != word[k]) { ok = false; break; }
                }
                if (ok) return true;
            }
            return false;
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '@' || c == '$' || c == '#';

        // '!' only counts when it sits between two letters (sh!t), so "wow!" is untouched.
        private static bool IsWordCharAt(char[] chars, int i)
        {
            char c = chars[i];
            if (c == '!') return i > 0 && i < chars.Length - 1 && char.IsLetter(chars[i - 1]) && char.IsLetter(chars[i + 1]);
            return IsWordChar(c);
        }

        // Soft separators that may sit between letters in spaced-out spelling (f u c k, f-u-c-k).
        private static bool IsSoftSep(char c) => c == ' ' || c == '\t' || c == '-' || c == '.' || c == '_' || c == '/';

        // Any separator allowed between 1-2 char cells in a bridge: the soft ones, plus hard
        // punctuation so symbol-stuffed spellings like f!u!c!k bridge too. The joined letters
        // still have to be a bad word (WordBad, Safe-guarded), so normal text like a.m. / e.g. /
        // wow! never triggers it.
        private static bool BridgeSep(char c) =>
            IsSoftSep(c) || c == '!' || c == '@' || c == '#' || c == '$' || c == '%' || c == '^' || c == '&' || c == '*' || c == '~';

        private static bool IsLatin(string s)
        {
            foreach (var c in s) if (c > 0x024F) return false;
            return true;
        }

        // Lower-cased text without accents (cabrón -> cabron, scheiße -> scheisse). Chars we don't know stay as they are.
        private static string Fold(string s)
        {
            var sb = new StringBuilder(s.Length + 2);
            foreach (var ch in s)
            {
                char c = char.ToLowerInvariant(ch);
                if (c < 0x80) { sb.Append(c); continue; }
                switch (c)
                {
                    case 'à': case 'á': case 'â': case 'ã': case 'ä': case 'å': case 'ā': case 'ă': case 'ą': sb.Append('a'); break;
                    case 'ç': case 'ć': case 'č': sb.Append('c'); break;
                    case 'ď': case 'đ': case 'ð': sb.Append('d'); break;
                    case 'è': case 'é': case 'ê': case 'ë': case 'ē': case 'ė': case 'ę': case 'ě': sb.Append('e'); break;
                    case 'ğ': sb.Append('g'); break;
                    case 'ì': case 'í': case 'î': case 'ï': case 'ī': case 'ı': case 'į': sb.Append('i'); break;
                    case 'ł': sb.Append('l'); break;
                    case 'ñ': case 'ń': case 'ň': sb.Append('n'); break;
                    case 'ò': case 'ó': case 'ô': case 'õ': case 'ö': case 'ø': case 'ō': case 'ő': sb.Append('o'); break;
                    case 'ř': sb.Append('r'); break;
                    case 'ś': case 'š': case 'ş': sb.Append('s'); break;
                    case 'ß': sb.Append("ss"); break;
                    case 'ť': case 'ţ': sb.Append('t'); break;
                    case 'ù': case 'ú': case 'û': case 'ü': case 'ū': case 'ů': case 'ű': sb.Append('u'); break;
                    case 'ý': case 'ÿ': sb.Append('y'); break;
                    case 'ź': case 'ż': case 'ž': sb.Append('z'); break;
                    case 'æ': sb.Append("ae"); break;
                    case 'œ': sb.Append("oe"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // Leet char -> candidate letters, first candidate = the canonical dictionary form.
        // Ambiguous chars expand to several: @ is "a" in "m@n" but "u" in "f@ck"; 1 is "i" in
        // "sh1t" but "l" in "f1re"; 9 is "q" in "9uick" but "g" in "9oogle". Every candidate of
        // a typed word is tested, so f@ck / f4ck / sh1t / m@n all behave sensibly.
        private static readonly char[][] LeetVals =
        {
            new char[] { 'a', 'e', 'u', 'o' }, // @ (a vowel)
            new char[] { 'a' },        // 4
            new char[] { 'i' },        // !
            new char[] { 'o' },        // 0
            new char[] { 'i', 'l' },   // 1
            new char[] { 'e' },        // 3
            new char[] { 's' },        // $
            new char[] { 's' },        // 5
            new char[] { 't' },        // 7
            new char[] { 'z' },        // 2
            new char[] { 'g' },        // 6
            new char[] { 'b' },        // 8
            new char[] { 'q', 'g' }    // 9
        };

        // Index into LeetVals for a leet char, -1 if the char has no leet meaning.
        private static int LeetIdx(char c)
        {
            switch (c)
            {
                case '@': return 0;
                case '4': return 1;
                case '!': return 2;
                case '0': return 3;
                case '1': return 4;
                case '3': return 5;
                case '$': return 6;
                case '5': return 7;
                case '7': return 8;
                case '2': return 9;
                case '6': return 10;
                case '8': return 11;
                case '9': return 12;
                default: return -1;
            }
        }

        // Canonical single form of a folded word (first candidate per leet char). Used for the
        // dictionary side (AddEntry), where one stable spelling per entry is what we want.
        private static string Leet(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                int idx = LeetIdx(c);
                sb.Append(idx < 0 ? c : LeetVals[idx][0]);
            }
            return sb.ToString();
        }

        private const int MaxLeetCombos = 1024;

        // All candidate spellings of a folded word (one per leet-char expansion). null when the
        // word has so many ambiguous chars the product blows up — caller falls back to Leet().
        private static List<string> LeetCandidates(string folded)
        {
            var res = new List<string>(2) { "" };
            for (int k = 0; k < folded.Length; k++)
            {
                int idx = LeetIdx(folded[k]);
                if (idx < 0)
                {
                    char c = folded[k];
                    for (int i = res.Count - 1; i >= 0; i--) res[i] += c;
                }
                else
                {
                    char[] v = LeetVals[idx];
                    if (v.Length == 1)
                    {
                        char c = v[0];
                        for (int i = res.Count - 1; i >= 0; i--) res[i] += c;
                    }
                    else
                    {
                        var added = new List<string>(res.Count * v.Length);
                        foreach (var s in res)
                            foreach (var ch in v) added.Add(s + ch);
                        res = added;
                    }
                }
                if (res.Count > MaxLeetCombos) return null;
            }
            return res;
        }

        // Is any candidate spelling of this word a bad word (exact / suffix / stem / wildcard)?
        private static bool WordBad(string folded)
        {
            var cands = LeetCandidates(folded);
            if (cands == null) cands = new List<string>(1) { Leet(folded) };
            foreach (var n in cands)
            {
                if (IsBad(n, Collapse(n)) || WildcardBad(n)) return true;
            }
            return false;
        }

        // "fuuuck" -> "fuck"
        private static string Collapse(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (sb.Length > 0 && sb[sb.Length - 1] == c) continue;
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
