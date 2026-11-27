using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LitusScanner
{
    // Aho-Corasick: yuzlerce deseni veri uzerinden TEK gecişte arar (bayt basina tek tablo okumasi)
    public sealed class ByteAutomaton
    {
        readonly bool foldCase;
        readonly List<byte[]> patterns = new List<byte[]>();
        int[] table;
        int[][] output;

        public ByteAutomaton(bool foldCase) { this.foldCase = foldCase; }

        public int Length(int id) { return patterns[id].Length; }

        public int Add(byte[] pattern)
        {
            var p = (byte[])pattern.Clone();
            if (foldCase)
                for (int i = 0; i < p.Length; i++)
                    if (p[i] >= 'A' && p[i] <= 'Z') p[i] += 32;
            patterns.Add(p);
            return patterns.Count - 1;
        }

        public void Build()
        {
            var next = new List<int[]> { NewState() };
            var outs = new List<List<int>> { null };
            for (int id = 0; id < patterns.Count; id++)
            {
                int s = 0;
                foreach (byte b in patterns[id])
                {
                    if (next[s][b] < 0)
                    {
                        next[s][b] = next.Count;
                        next.Add(NewState());
                        outs.Add(null);
                    }
                    s = next[s][b];
                }
                if (outs[s] == null) outs[s] = new List<int>();
                outs[s].Add(id);
            }
            var fail = new int[next.Count];
            var queue = new Queue<int>();
            for (int c = 0; c < 256; c++)
            {
                int t = next[0][c];
                if (t < 0) next[0][c] = 0;
                else queue.Enqueue(t);
            }
            while (queue.Count > 0)
            {
                int s = queue.Dequeue();
                if (outs[fail[s]] != null)
                {
                    if (outs[s] == null) outs[s] = new List<int>();
                    outs[s].AddRange(outs[fail[s]]);
                }
                for (int c = 0; c < 256; c++)
                {
                    int t = next[s][c];
                    if (t < 0) next[s][c] = next[fail[s]][c];
                    else
                    {
                        fail[t] = next[fail[s]][c];
                        queue.Enqueue(t);
                    }
                }
            }
            table = new int[next.Count * 256];
            output = new int[next.Count][];
            for (int s = 0; s < next.Count; s++)
            {
                if (foldCase)
                    for (int c = 'A'; c <= 'Z'; c++) next[s][c] = next[s][c + 32];
                for (int c = 0; c < 256; c++) table[(s << 8) | c] = next[s][c] << 8;
                output[s] = outs[s] == null ? null : outs[s].ToArray();
            }
        }

        static int[] NewState()
        {
            var a = new int[256];
            for (int i = 0; i < 256; i++) a[i] = -1;
            return a;
        }

        // hit(desen no, baslangic konumu)
        public void Scan(byte[] data, int length, Action<int, int> hit)
        {
            var t = table;
            var o = output;
            int s = 0;
            for (int i = 0; i < length; i++)
            {
                s = t[s | data[i]];
                var found = o[s >> 8];
                if (found == null) continue;
                for (int k = 0; k < found.Length; k++) hit(found[k], i - patterns[found[k]].Length + 1);
            }
        }
    }

    // Modul adlari ve istemci markalari (orijinal regex'ler) icin hizli tarayici:
    // once duz metin on ekleri otomatla bulunur, sonra yalnizca o noktada gercek regex dogrulanir. ASCII + UTF-16.
    public static class TermMatcher
    {
        public const int Term = 0, Brand = 1;

        class Entry { public int Kind; public bool Wide; public Regex Rx; }

        static ByteAutomaton automaton;
        static readonly List<Entry> entries = new List<Entry>();
        static readonly Encoding Latin = Encoding.GetEncoding(28591);

        public static void Build(string termPattern, string brandPattern)
        {
            automaton = new ByteAutomaton(true);
            entries.Clear();
            AddPattern(termPattern, Term);
            AddPattern(brandPattern, Brand);
            automaton.Build();
        }

        static void AddPattern(string pattern, int kind)
        {
            foreach (var alt in Alternatives(pattern))
            {
                var rx = new Regex(@"\A(?:" + alt + ")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
                foreach (var prefix in Prefixes(alt))
                {
                    if (prefix.Length < 3) throw new InvalidOperationException("Imza deseni cok kisa: " + alt);
                    automaton.Add(Encoding.ASCII.GetBytes(prefix));
                    entries.Add(new Entry { Kind = kind, Rx = rx });
                    automaton.Add(Encoding.Unicode.GetBytes(prefix));
                    entries.Add(new Entry { Kind = kind, Rx = rx, Wide = true });
                }
            }
        }

        // en ust seviyedeki '|' ile bolme
        static IEnumerable<string> Alternatives(string p)
        {
            int depth = 0, start = 0;
            bool cls = false;
            for (int i = 0; i < p.Length; i++)
            {
                char c = p[i];
                if (c == '\\') { i++; continue; }
                if (cls) { if (c == ']') cls = false; continue; }
                if (c == '[') cls = true;
                else if (c == '(') depth++;
                else if (c == ')') depth--;
                else if (c == '|' && depth == 0) { yield return p.Substring(start, i - start); start = i + 1; }
            }
            yield return p.Substring(start);
        }

        // "kill ?aura" -> "killaura", "kill aura"
        static IEnumerable<string> Prefixes(string alt)
        {
            var list = new List<string> { "" };
            for (int i = 0; i < alt.Length && list.Min(s => s.Length) < 9; i++)
            {
                char c = alt[i];
                if (!(char.IsLetterOrDigit(c) || c == ' ' || c == '_' || c == '-')) break;
                char q = i + 1 < alt.Length ? alt[i + 1] : '\0';
                if (q == '*' || q == '{') break;
                if (q == '?')
                {
                    if (list.Count >= 4) break;
                    list = list.Concat(list.Select(s => s + c)).ToList();
                    i++;
                }
                else list = list.Select(s => s + c).ToList();
            }
            return list.Distinct();
        }

        // found(tur, deger, bayt konumu, utf16 mi)
        public static void Scan(byte[] data, int length, Action<int, string, int, bool> found)
        {
            automaton.Scan(data, length, (id, start) =>
            {
                var e = entries[id];
                int max = Math.Min(length - start, e.Wide ? 96 : 48);
                string window = e.Wide ? Encoding.Unicode.GetString(data, start, max & ~1) : Latin.GetString(data, start, max);
                var m = e.Rx.Match(window);
                if (m.Success) found(e.Kind, m.Value.ToLowerInvariant().Replace(" ", ""), start, e.Wide);
            });
        }

        public static void Collect(byte[] data, int length, ICollection<string> terms, ICollection<string> brands)
        {
            Scan(data, length, (kind, value, pos, wide) =>
            {
                var set = kind == Term ? terms : brands;
                if (!set.Contains(value)) set.Add(value);
            });
        }
    }

    // Mod analizi imzalari (700+ desen) icin tek otomat
    public static class ModMatcher
    {
        static ByteAutomaton automaton;
        static readonly List<string> words = new List<string>();
        static readonly List<bool> needBoundary = new List<bool>();

        public static void Build(IEnumerable<string> patternNames, IEnumerable<string> strings)
        {
            automaton = new ByteAutomaton(false);
            words.Clear();
            needBoundary.Clear();
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var s in strings) Add(seen, s, false);
            foreach (var s in patternNames) Add(seen, s, true);
            automaton.Build();
        }

        static void Add(Dictionary<string, int> seen, string s, bool boundary)
        {
            if (s.Length == 0 || seen.ContainsKey(s)) return;
            seen[s] = words.Count;
            automaton.Add(Encoding.UTF8.GetBytes(s));
            words.Add(s);
            needBoundary.Add(boundary || IsPlainWord(s));
        }

        // tek kelimelik genel adlar (KillAura, Criticals...) baska bir kelimenin parcasi sayilmasin
        static bool IsPlainWord(string s) { return s.All(c => c < 128 && char.IsLetter(c)); }

        static bool Letter(byte b) { return (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z'); }

        public static void Collect(byte[] data, ICollection<string> hits)
        {
            List<KeyValuePair<int, int>> found = null;
            automaton.Scan(data, data.Length, (id, start) =>
            {
                if (needBoundary[id])
                {
                    int end = start + automaton.Length(id);
                    if (start > 0 && Letter(data[start - 1])) return;
                    if (end < data.Length && Letter(data[end])) return;
                }
                if (found == null) found = new List<KeyValuePair<int, int>>();
                found.Add(new KeyValuePair<int, int>(start, id));
            });
            if (found == null) return;
            // ayni yerde ic ice eslesmelerden yalnizca en uzunu
            int lastEnd = 0;
            foreach (var f in found.OrderBy(x => x.Key).ThenByDescending(x => automaton.Length(x.Value)))
            {
                if (f.Key < lastEnd) continue;
                lastEnd = f.Key + automaton.Length(f.Value);
                if (!hits.Contains(words[f.Value])) hits.Add(words[f.Value]);
            }
        }
    }
}
