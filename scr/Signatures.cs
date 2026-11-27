using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace LitusScanner
{
    public class NameHit
    {
        public string Name;
        public bool Weak;
    }

    // Imza listeleri derleme sirasinda motor\HileKiran.ps1 icinden cikarilip exe'ye sikistirilmis olarak gomulur.
    // Exe'nin yanina "imzalar_ek.txt" (her satirda bir isim) konursa o isimler de guclu imza sayilir.
    public static class Sig
    {
        const RegexOptions CI = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
        const RegexOptions CS = RegexOptions.CultureInvariant | RegexOptions.Compiled;

        static readonly Dictionary<string, List<string>> sections = new Dictionary<string, List<string>>();

        public static Regex Strong, Weak, Client, Camel, Sub, Extra, ClassName, Brand, ModTerm, Pkg, Benign, Launcher, Heavy;
        public static List<KeyValuePair<string, Regex>> Sites = new List<KeyValuePair<string, Regex>>();
        public static HashSet<string> Certain, ClusterNames;
        public static Regex Fullwidth;
        public static List<string> FullwidthPool;
        public static int ExtraCount;

        static readonly ConcurrentDictionary<string, NameHit> nameCache = new ConcurrentDictionary<string, NameHit>(StringComparer.Ordinal);
        static readonly NameHit none = new NameHit { Name = "", Weak = true };

        public static Stream Resource(string name)
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        }

        public static byte[] Gunzip(string resource)
        {
            using (var s = Resource(resource))
            using (var gz = new GZipStream(s, CompressionMode.Decompress))
            using (var ms = new MemoryStream())
            {
                gz.CopyTo(ms);
                return ms.ToArray();
            }
        }

        static List<string> Sec(string name)
        {
            List<string> l;
            if (!sections.TryGetValue(name, out l) || l.Count == 0) throw new InvalidDataException("Imza bolumu eksik: " + name);
            return l;
        }

        public static void Load()
        {
            string text = Encoding.UTF8.GetString(Gunzip("imza.bin"));
            List<string> current = null;
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                if (line.StartsWith("##", StringComparison.Ordinal))
                {
                    current = new List<string>();
                    sections[line.Substring(2)] = current;
                }
                else if (current != null) current.Add(line);
            }

            var strong = new List<string>(Sec("StrongNames"));
            try
            {
                string extra = Path.Combine(Path.GetDirectoryName(Self.ExePath), "imzalar_ek.txt");
                if (File.Exists(extra))
                    foreach (var l in File.ReadAllLines(extra))
                    {
                        string n = l.Trim().ToLowerInvariant();
                        if (n.Length >= 3 && !n.StartsWith("#", StringComparison.Ordinal)) { strong.Add(n); ExtraCount++; }
                    }
            }
            catch { }

            Strong = WordList(strong);
            Weak = WordList(Sec("WeakNames"));
            Client = new Regex(Sec("ClientRx")[0], CS);
            Camel = new Regex(Sec("CamelRx")[0], CS);
            Sub = new Regex(Sec("SubRx")[0], CS);
            Extra = new Regex(Sec("ExtraRx")[0], CI);
            ClassName = new Regex(Sec("ClassNameRx")[0], CS);
            Brand = new Regex(Sec("BrandRx")[0], CI);
            ModTerm = new Regex(Sec("ModTermPat")[0], CI);
            Pkg = new Regex(Sec("PkgRx")[0], CS);
            Benign = new Regex(Sec("BenignRx")[0], CS);
            Launcher = new Regex(Sec("LauncherRx")[0], CS);
            Heavy = new Regex(Sec("HeavyRx")[0], CS);

            var sites = Sec("CheatSites");
            for (int i = 0; i + 1 < sites.Count; i += 2)
                Sites.Add(new KeyValuePair<string, Regex>(sites[i], new Regex("(?<![a-z0-9])(?:" + sites[i + 1] + ")", CI)));

            Certain = new HashSet<string>(Sec("mmCertain"), StringComparer.Ordinal);
            ClusterNames = new HashSet<string>(Sec("mmClusterNames"), StringComparer.Ordinal);

            var pats = new HashSet<string>(Sec("mmPatList"), StringComparer.Ordinal);
            foreach (int cp in new[] { 0x3058, 0x3075, 0x3076, 0x3077, 0x305F, 0x306D, 0x305D, 0x306A, 0x3069, 0x3050, 0x305A, 0x3067, 0x3064, 0x3079, 0x305B, 0x3068, 0x307F, 0x3073, 0x3059, 0x306E })
                pats.Add((char)cp + ".class");

            var strs = new HashSet<string>(Certain, StringComparer.Ordinal);
            foreach (var s in Sec("mmBoth")) { strs.Add(s); strs.Add(ToFullwidth(s)); }
            foreach (var s in Sec("mmFwOnly")) strs.Add(ToFullwidth(s));
            foreach (var s in Sec("mmPlainExtra")) strs.Add(s);
            ModMatcher.Build(pats, strs);
            TermMatcher.Build(Sec("ModTermPat")[0], Sec("BrandRx")[0]);
            Fullwidth = new Regex("[\\uFF21-\\uFF3A\\uFF41-\\uFF5A\\uFF10-\\uFF19]{2,}", CS);
            FullwidthPool = strs.Where(s => s.Any(c => c >= 0xFF10 && c <= 0xFF5A)).ToList();
        }

        // Tek basina bir modu "kesin hile" yapabilecek kadar ayirt edici mi? Paket yolu, marka, enjektor metni.
        // Geri kalanlar genel modul/degisken adlaridir (wasBlocked, Criticals...) ve sayiyla degerlendirilir.
        // "uninject"/"injector" mesru modlarda da gecer (or. ViaVersion): yalnizca enjektor arayuz cumleleri sayilir
        static readonly Regex HardRx = new Regex(@"/|\.krypton|doomsday|rusherhack|liquidbounce|novoware|bleachhack|salhack|betterhitreg|successfully injected|advanced inject|self destruct|\[client\]|selfdestructmixin|hideinmodlist|antiss|found minecraft", CI);
        public static readonly Regex ClientNames = new Regex(@"rusherhack|liquidbounce|bleachhack|salhack|meteor-?client|aristois|inertia|impactclient|wurst|novoware|doomsday|astolfo|exhibition|pandaware|konas|vapeclient|vapelite|futureclient", CI);
        public static bool HardCertain(string s) { return HardRx.IsMatch(s); }

        static Regex WordList(IEnumerable<string> names)
        {
            return new Regex("(?<![a-z0-9])(" + Alternation(names) + ")(?![a-z0-9])", CI);
        }

        static string Alternation(IEnumerable<string> items)
        {
            return string.Join("|", items.OrderByDescending(s => s.Length).Select(Regex.Escape).ToArray());
        }

        static string ToFullwidth(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '-' || c == ',') sb.Append((char)(c + 0xFEE0));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        public static NameHit Hit(string text, bool weak)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (text.Length <= 260)
            {
                var r = nameCache.GetOrAdd((weak ? "w|" : "s|") + text, k => HitRaw(text, weak) ?? none);
                return r == none ? null : r;
            }
            return HitRaw(text, weak);
        }

        static NameHit HitRaw(string text, bool weak)
        {
            var m = Sub.Match(text);
            if (m.Success) return new NameHit { Name = m.Groups[1].Value.ToLowerInvariant() };
            m = Strong.Match(text);
            if (m.Success) return new NameHit { Name = m.Groups[1].Value.ToLowerInvariant() };
            m = Client.Match(text);
            if (m.Success) return new NameHit { Name = m.Value.ToLowerInvariant().Trim() };
            m = Extra.Match(text);
            if (m.Success) return new NameHit { Name = m.Value.ToLowerInvariant().Trim() };
            m = Camel.Match(text);
            if (m.Success) return new NameHit { Name = m.Value.ToLowerInvariant().Trim() };
            if (weak)
            {
                m = Weak.Match(text);
                if (m.Success) return new NameHit { Name = m.Groups[1].Value.ToLowerInvariant(), Weak = true };
            }
            return null;
        }

        public static int Score(NameHit h, bool leaf)
        {
            if (h == null) return 0;
            if (!h.Weak) return leaf ? 60 : 40;
            return leaf ? 25 : 0;
        }

        public static string CheatSite(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            foreach (var kv in Sites) if (kv.Value.IsMatch(url)) return kv.Key;
            return "";
        }

        public static void Collect(Regex rx, string text, ICollection<string> set)
        {
            for (var m = rx.Match(text); m.Success; m = m.NextMatch())
            {
                string v = m.Value.ToLowerInvariant().Replace(" ", "");
                if (!set.Contains(v)) set.Add(v);
            }
        }

        public static bool Gibberish(string baseName)
        {
            if (string.IsNullOrWhiteSpace(baseName)) return false;
            string b = baseName.ToLowerInvariant();
            if (Regex.IsMatch(b, @"^[0-9a-f\-_\{\}\.]{8,}$")) return false;
            string letters = Regex.Replace(b, "[^a-zçğıöşü]", "");
            if (letters.Length < 5) return false;
            if (Regex.IsMatch(letters, "(asd|sdf|dfg|fgh|ghj|hjk|jkl|qwe|zxc|xcv|cvb)")) return true;
            double ratio = Regex.Matches(letters, "[aeiouıöü]").Count / (double)letters.Length;
            if (letters.Length >= 6 && ratio < 0.15) return true;
            return letters.Length >= 6 && ratio < 0.25 && Regex.IsMatch(letters, "[^aeiouıöü]{5,}");
        }

        public static bool MixedRandom(string baseName)
        {
            if (string.IsNullOrWhiteSpace(baseName)) return false;
            string b = baseName.ToLowerInvariant();
            if (!Regex.IsMatch(b, "^[a-z0-9]{6,14}$")) return false;
            if (Regex.IsMatch(b, "^[0-9a-f]{8,}$")) return false;
            if (Regex.IsMatch(b, "(x64|x86|win32|win64|mp3|mp4|utf8|sha\\d|md5|h264|h265|k2|3d|v\\d)")) return false;
            if (!Regex.IsMatch(b, "[a-z]\\d+[a-z]")) return false;
            string letters = Regex.Replace(b, "[^a-z]", "");
            if (letters.Length < 3) return false;
            return Regex.Matches(letters, "[aeiou]").Count / (double)letters.Length < 0.34;
        }
    }
}
