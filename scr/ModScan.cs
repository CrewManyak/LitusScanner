using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace LitusScanner
{
    // MOD KLASORU ANALIZI: hash dogrulama, hile stringleri, bypass/enjeksiyon, obfuscation
    public static class ModScan
    {
        static readonly string[] White = { "viafabricplus", "viafabricversion" };
        static readonly Encoding Latin = Encoding.GetEncoding(28591);

        public static List<string> FindModDirs(ScanContext ctx)
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = d => { if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) dirs.Add(d.TrimEnd('\\')); };
            string a = Util.AppData, u = Util.Profile;
            add(a + @"\.minecraft\mods");
            add(a + @"\.minecraft\.fabric\processedMods");
            foreach (var g in ctx.GameDirs.Keys) { add(g + @"\mods"); add(g + @"\.fabric\processedMods"); add(g + @"\.fabric\remappedJars"); }
            foreach (var d in ctx.ModDirs.Keys) add(d);
            var patterns = new[]
            {
                a + @"\ModrinthApp\profiles\*\mods", a + @"\com.modrinth.theseus\profiles\*\mods",
                a + @"\PrismLauncher\instances\*\.minecraft\mods", a + @"\PrismLauncher\instances\*\minecraft\mods",
                a + @"\MultiMC\instances\*\.minecraft\mods", u + @"\curseforge\minecraft\Instances\*\mods",
                a + @"\ATLauncher\instances\*\mods", a + @"\.minecraft\versions\*\mods",
                u + @"\.lunarclient\profiles\*\mods", u + @"\.lunarclient\offline\*\mods",
                a + @"\.feather\user-mods\*", a + @"\.tlauncher\legacy\Minecraft\game\mods"
            };
            foreach (var p in patterns)
            {
                int star = p.IndexOf('*');
                if (star < 0) { add(p); continue; }
                string root = p.Substring(0, star - 1), rest = p.Substring(star + 1).TrimStart('\\');
                if (!Directory.Exists(root)) continue;
                try { foreach (var sub in Directory.GetDirectories(root)) add(rest.Length > 0 ? Path.Combine(sub, rest) : sub); }
                catch (UnauthorizedAccessException) { }
            }
            return dirs.ToList();
        }

        class Verified { public string Name = "", Slug = "", By = ""; }

        public static void Run(ScanContext ctx)
        {
            var jars = new List<string>();
            foreach (var dir in FindModDirs(ctx))
            {
                foreach (var f in Walker.Files(dir, 3, null, ctx.Token))
                {
                    if (f.CloudOnly) continue;
                    string ext = Util.Ext(f.Name);
                    if (ext == ".jar" || ext == ".disabled") jars.Add(f.Path);
                    else if (ext == ".zip" || ext == ".tmp" || ext == ".dat" || ext.Length == 0)
                    {
                        if (f.Size > 20480 && Util.Magic(f.Path) == "PK" && !Sig.Heavy.IsMatch(f.Path)) jars.Add(f.Path);
                    }
                }
            }
            jars = jars.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (jars.Count == 0) { ctx.Note("Mod klasöründe incelenecek jar bulunamadı."); return; }

            ctx.Progress(0.02, jars.Count + " mod icin SHA1");
            var hashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            System.Threading.Tasks.Parallel.ForEach(jars, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Util.Threads }, j => hashes[j] = Util.Sha1(j));

            var verified = new Dictionary<string, Verified>(StringComparer.OrdinalIgnoreCase);
            bool net = ctx.Options.OnlineCheck;
            if (net)
            {
                ctx.Progress(0.05, "hash dogrulamasi (Modrinth/Megabase)");
                try { verified = Verify(ctx, hashes.Values.Where(h => h.Length > 0).Distinct().ToList()); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ctx.Note("Hash doğrulaması yapılamadı (ağ): " + ex.Message); net = false; }
            }
            var byHash = verified;
            ctx.Log("   " + jars.Count + " mod analiz ediliyor...");
            Util.Parallelize(ctx, jars, j =>
            {
                Verified v;
                if (!byHash.TryGetValue(hashes[j], out v)) v = new Verified();
                Analyze(ctx, j, hashes[j], v, net);
            }, j => Util.Leaf(j));
        }

        // Dosya analizi araci icin tek mod
        public static void AnalyzeFile(ScanContext ctx, string path)
        {
            string hash = Util.Sha1(path);
            var v = new Verified();
            bool net = ctx.Options.OnlineCheck;
            if (net && hash.Length > 0)
            {
                try
                {
                    Verified found;
                    if (Verify(ctx, new List<string> { hash }).TryGetValue(hash, out found)) v = found;
                }
                catch (WebException) { net = false; }
            }
            ctx.Note(v.By.Length > 0 ? "Hash doğrulandı: " + v.By + " — " + v.Name : net ? "Hash Modrinth/Megabase'de kayıtlı değil." : "Online hash kontrolü yapılmadı.");
            Analyze(ctx, path, hash, v, net);
        }

        // ---------------- hash dogrulama: sadece SHA1 gonderilir ----------------
        static string Http(string url, string body)
        {
            var rq = (HttpWebRequest)WebRequest.Create(url);
            rq.UserAgent = "LitusScanner/3.0";
            rq.Timeout = 8000;
            rq.ReadWriteTimeout = 8000;
            if (body != null)
            {
                rq.Method = "POST";
                rq.ContentType = "application/json";
                var b = Encoding.UTF8.GetBytes(body);
                using (var s = rq.GetRequestStream()) s.Write(b, 0, b.Length);
            }
            using (var rs = rq.GetResponse())
            using (var sr = new StreamReader(rs.GetResponseStream()))
                return sr.ReadToEnd();
        }

        static Dictionary<string, Verified> Verify(ScanContext ctx, List<string> hashes)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var res = new Dictionary<string, Verified>(StringComparer.OrdinalIgnoreCase);
            if (hashes.Count == 0) return res;
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string body = js.Serialize(new Dictionary<string, object> { { "hashes", hashes.ToArray() }, { "algorithm", "sha1" } });
            var map = js.Deserialize<Dictionary<string, object>>(Http("https://api.modrinth.com/v2/version_files", body));
            var projectOf = new Dictionary<string, string>();
            foreach (var kv in map)
            {
                var o = kv.Value as Dictionary<string, object>;
                if (o != null && o.ContainsKey("project_id")) projectOf[kv.Key] = Convert.ToString(o["project_id"]);
            }
            if (projectOf.Count > 0)
            {
                var ids = js.Serialize(projectOf.Values.Distinct().ToArray());
                var projects = js.Deserialize<object[]>(Http("https://api.modrinth.com/v2/projects?ids=" + Uri.EscapeDataString(ids), null));
                var info = projects.OfType<Dictionary<string, object>>().ToDictionary(p => Convert.ToString(p["id"]), p => p);
                foreach (var kv in projectOf)
                {
                    Dictionary<string, object> p;
                    if (info.TryGetValue(kv.Value, out p))
                        res[kv.Key] = new Verified { By = "Modrinth", Name = Convert.ToString(p["title"]), Slug = Convert.ToString(p["slug"]) };
                }
            }
            int fails = 0, n = 0;
            var rest = hashes.Where(h => !res.ContainsKey(h)).Take(200).ToList();
            foreach (var h in rest)
            {
                ctx.Token.ThrowIfCancellationRequested();
                ctx.Progress(0.05, "Megabase " + (++n) + "/" + rest.Count);
                try
                {
                    var o = js.Deserialize<Dictionary<string, object>>(Http("https://megabase.vercel.app/api/query?hash=" + h.ToUpperInvariant(), null));
                    if (o != null && !(o.ContainsKey("error") && o["error"] != null) && o.ContainsKey("data"))
                    {
                        var d = o["data"] as Dictionary<string, object>;
                        if (d != null && d.ContainsKey("name") && d["name"] != null) res[h] = new Verified { By = "Megabase", Name = Convert.ToString(d["name"]) };
                    }
                    fails = 0;
                }
                catch (WebException ex)
                {
                    var rs = ex.Response as HttpWebResponse;
                    if (rs != null && ((int)rs.StatusCode == 404 || (int)rs.StatusCode == 400)) continue;
                    if (++fails >= 4) break;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            return res;
        }

        // ---------------- tek gecisli mod analizi ----------------
        class ModInfo
        {
            public HashSet<string> Hits = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> Fw = new HashSet<string>(StringComparer.Ordinal);
            public List<string> ClassHits = new List<string>();
            public List<string> Bypass = new List<string>();
            public List<string> Obf = new List<string>();
            public HashSet<string> Cluster = new HashSet<string>(StringComparer.Ordinal);
            public bool ClusterStruct;
            public HashSet<string> Custom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        static byte[] Read(ZipArchiveEntry e, int max)
        {
            if (e.Length > max) return null;
            try
            {
                using (var s = e.Open())
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            catch (InvalidDataException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        static readonly Regex StructRx = new Regex(@"(^|/)(modules?|features?|hacks?|cheats?)/(combat|movement|render|player|misc|world|exploit|visual|ghost|legit|rage)/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static readonly string[,] CheatObfuscators =
        {
            { "Skidfuscator", "dev/skidfuscator|Skidfuscator|skidfuscator.dev" }, { "Paramorphism", "Paramorphism|paramorphism-|dev/paramorphism" },
            { "Radon", "ItzSomebody/Radon|me/itzsomebody/radon|Radon Obfuscator" }, { "Caesium", "sim0n/Caesium|Caesium Obfuscator|dev/sim0n/caesium" },
            { "Bozar", "vimasig/Bozar|Bozar Obfuscator|com/bozar" }, { "Branchlock", "Branchlock|branchlock.dev" }, { "Binscure", "Binscure|com/binscure" },
            { "SuperBlaubeere", "superblaubeere|superblaubeere27" }, { "Qprotect", "Qprotect|QProtect|mdma.dev/qprotect" }, { "Zelix", "ZKMFLOW|ZelixKlassMaster|com/zelix" },
            { "Stringer", "StringerJavaObfuscator|com/licel/stringer" }, { "JNIC", "jnic.obf|jnic-obfuscator" }, { "Scuti", "ScutiObf|scuti.obf" }, { "Smoke", "SmokeObf|smoke.obf" }
        };

        static bool HasFullwidth(byte[] b)
        {
            for (int i = Array.IndexOf(b, (byte)0xEF); i >= 0 && i + 1 < b.Length; i = Array.IndexOf(b, (byte)0xEF, i + 1))
                if (b[i + 1] == 0xBC || b[i + 1] == 0xBD) return true;
            return false;
        }

        static ModInfo Inspect(ScanContext ctx, string path)
        {
            var r = new ModInfo();
            using (var fs = Util.Open(path))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var all = new List<ZipArchiveEntry>(zip.Entries);
                var nested = zip.Entries.Where(e => e.FullName.StartsWith("META-INF/jars/", StringComparison.Ordinal) && e.FullName.EndsWith(".jar", StringComparison.Ordinal)).ToList();
                var inner = new List<ZipArchive>();
                try
                {
                    foreach (var n in nested)
                    {
                        if (n.Length <= 0 || n.Length >= 31457280) continue;
                        var b = Read(n, 31457280);
                        if (b == null) continue;
                        try
                        {
                            var z = new ZipArchive(new MemoryStream(b), ZipArchiveMode.Read);
                            inner.Add(z);
                            all.AddRange(z.Entries);
                        }
                        catch (InvalidDataException) { }
                    }

                    int total = 0, num = 0, uni = 0, fullw = 0, jp = 0, s1 = 0, s2 = 0, gib = 0, nov = 0, conf = 0, singlePkg = 0, obfPath = 0;
                    bool exec = false, download = false, exfil = false;
                    var sample = new StringBuilder();
                    string modId = "";

                    foreach (var e in all)
                    {
                        ctx.Token.ThrowIfCancellationRequested();
                        string n = e.FullName;
                        bool isClass = n.EndsWith(".class", StringComparison.Ordinal);
                        var here = new HashSet<string>();
                        ModMatcher.Collect(Encoding.UTF8.GetBytes(n), here);
                        r.Hits.UnionWith(here);
                        if (here.Count > 0 && r.ClassHits.Count < 80) r.ClassHits.Add(n + " <- DOSYA ADINDA: " + Fmt.Join(here, 10));
                        if (isClass)
                        {
                            total++;
                            string cn = Util.BaseName(n);
                            string simple = cn.Split('$')[0];
                            if (Sig.ClusterNames.Contains(simple)) r.Cluster.Add(simple);
                            if (StructRx.IsMatch(n)) r.ClusterStruct = true;
                            if (Regex.IsMatch(cn, @"^\d+$")) num++;
                            if (Regex.IsMatch(cn, @"[^\x00-\x7F]")) uni++;
                            if (Regex.IsMatch(cn, "[Ａ-Ｚａ-ｚ０-９]")) fullw++;
                            if (Regex.IsMatch(cn, "[぀-ゟ゠-ヿ]")) jp++;
                            if (cn.Length == 1 && char.IsLetter(cn[0])) s1++;
                            if (Regex.IsMatch(cn, "^[a-zA-Z]{2}$")) s2++;
                            if (Regex.IsMatch(cn, "^[Il1O0]+$|^_+$")) conf++;
                            if (cn.Length >= 3 && cn.Length <= 8 && Regex.IsMatch(cn, "^[a-zA-Z]+$"))
                            {
                                int vow = Regex.Matches(cn, "[aeiouAEIOU]").Count;
                                if (vow == 0) nov++;
                                if (Regex.IsMatch(cn, "[bcdfghjklmnpqrstvwxyzBCDFGHJKLMNPQRSTVWXYZ]{3,}") && vow / (double)cn.Length < 0.3) gib++;
                            }
                            var segs = n.Substring(0, n.Length - 6).Split('/');
                            int run = 0, max = 0;
                            for (int i = 0; i < segs.Length; i++)
                            {
                                if (segs[i].Length == 1) { run++; if (run > max) max = run; if (i < segs.Length - 1) singlePkg++; }
                                else run = 0;
                            }
                            if (max >= 3) obfPath++;
                        }
                        if (!(isClass || n.EndsWith(".json", StringComparison.Ordinal) || n.EndsWith("MANIFEST.MF", StringComparison.Ordinal))) continue;
                        var bytes = Read(e, 3145728);
                        if (bytes == null) continue;
                        CustomSearch.Find(bytes, bytes.Length, r.Custom);
                        here.Clear();
                        ModMatcher.Collect(bytes, here);
                        r.Hits.UnionWith(here);
                        // tam genislikli karakterler UTF-8'de EF BC / EF BD ile baslar: yoksa metne cevirmeye gerek yok
                        if (HasFullwidth(bytes))
                            foreach (Match fm in Sig.Fullwidth.Matches(Encoding.UTF8.GetString(bytes))) r.Fw.Add(fm.Value);
                        if (here.Count > 0 && r.ClassHits.Count < 80) r.ClassHits.Add(n + " <- ICERIKTE: " + Fmt.Join(here, 12));
                        if (n == "fabric.mod.json" && modId.Length == 0)
                        {
                            var m = Regex.Match(Encoding.UTF8.GetString(bytes), "\"id\"\\s*:\\s*\"([^\"]+)\"");
                            if (m.Success) modId = m.Groups[1].Value;
                        }
                        if (isClass)
                        {
                            string ct = Latin.GetString(bytes);
                            if (!exec && ct.Contains("java/lang/Runtime") && ct.Contains("getRuntime") && ct.Contains("exec")) exec = true;
                            if (!download && ct.Contains("openConnection") && ct.Contains("HttpURLConnection") && ct.Contains("FileOutputStream")) download = true;
                            if (!exfil && ct.Contains("openConnection") && ct.Contains("setDoOutput") && ct.Contains("getOutputStream") && ct.Contains("getProperty")) exfil = true;
                            if (sample.Length < 150000 && bytes.Length > 100 && bytes.Length < 100000) sample.Append(ct);
                        }
                    }

                    // fullwidth dizilerini bilinen kelimelere cevir
                    var resolved = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var fw in r.Fw)
                    {
                        if (fw.Length < 3) continue;
                        var best = Sig.FullwidthPool.Where(c => c.Contains(fw)).OrderBy(c => c.Length).FirstOrDefault();
                        if (best != null) resolved.Add(best);
                        else if (fw.Length >= 6) resolved.Add(fw);
                    }
                    r.Fw = new HashSet<string>(resolved.Where(a => !resolved.Any(o => a.Length < o.Length && o.Contains(a))), StringComparer.Ordinal);

                    // bypass / enjeksiyon
                    int outer = zip.Entries.Count(e => e.FullName.EndsWith(".class", StringComparison.Ordinal));
                    foreach (var n in nested)
                    {
                        string b = Util.BaseName(n.FullName);
                        if (!Regex.IsMatch(b, @"\d") && b.Length <= 20 && !Regex.IsMatch(b, "(?i)^(com|org|net|io|dev|gs|xyz|app|me|tv|uk|be|fr|de)_"))
                            r.Bypass.Add("Suspicious nested JAR - no version, unknown dependency: " + Util.Leaf(n.FullName));
                    }
                    if (nested.Count == 1 && outer < 3) r.Bypass.Add("Hollow shell - only " + outer + " own class(es), wraps: " + Util.Leaf(nested[0].FullName));
                    Func<int, int> pct = x => total == 0 ? 0 : (int)Math.Round(x * 100.0 / total);
                    int obfPct = total >= 10 ? pct(obfPath) : 0;
                    if (exec && obfPct >= 25) r.Bypass.Add("Runtime.exec() in obfuscated code - can run arbitrary OS commands");
                    if (download) r.Bypass.Add("HTTP file download - fetches and writes files from a remote server at runtime");
                    if (exfil) r.Bypass.Add("HTTP POST exfiltration - sends system data to an external server");
                    if (total >= 10 && obfPct >= 25) r.Bypass.Add("Heavy obfuscation - " + obfPct + "% of classes use single-letter path segments (a/b/c style)");
                    var legit = new[] { "vmp-fabric", "vmp", "lithium", "sodium", "iris", "fabric-api", "modmenu", "ferrite-core", "lazydfu", "starlight", "entityculling", "memoryleakfix", "krypton", "c2me-fabric", "smoothboot-fabric", "immediatelyfast", "noisium", "threadtweak" };
                    if (legit.Contains(modId) && r.Bypass.Any(f => Regex.IsMatch(f, "Runtime\\.exec|HTTP file download|HTTP POST|Heavy obfuscation|Suspicious nested JAR")))
                        r.Bypass.Add("Fake mod identity - claims to be '" + modId + "' but contains dangerous code");

                    // obfuscation
                    // kucuk jar'larda tek bir sinif bile yuksek yuzde yapar: istatistik icin yeterli sinif gerekir
                    if (total >= 25)
                    {
                        if (pct(num) >= 20) r.Obf.Add("Numeric class names - " + pct(num) + "% of classes have numeric-only names");
                        if (pct(uni) >= 10) r.Obf.Add("Unicode class names - " + pct(uni) + "% of classes use non-ASCII characters");
                        if (fullw > 0) r.Obf.Add("Fullwidth Unicode class names - " + fullw + " classes");
                        if (jp > 0) r.Obf.Add("Japanese obfuscation - " + jp + " classes");
                        if (pct(s1) >= 15) r.Obf.Add("Single-letter class names - " + pct(s1) + "% (" + s1 + " classes)");
                        if (pct(s2) >= 20) r.Obf.Add("Two-letter class names - " + pct(s2) + "% (" + s2 + " classes)");
                        if (pct(gib) >= 5) r.Obf.Add("Gibberish class names - " + pct(gib) + "% (" + gib + " classes)");
                        if (pct(nov) >= 8) r.Obf.Add("No-vowel class names - " + pct(nov) + "% (" + nov + " classes)");
                        if (pct(conf) >= 3) r.Obf.Add("Confusion-char names (Il1O0/_) - " + pct(conf) + "% (" + conf + " classes)");
                        if (singlePkg >= 6) r.Obf.Add("Single-char package paths - " + singlePkg + " path segments like a/b/c");
                        string s = sample.ToString();
                        for (int i = 0; i < CheatObfuscators.GetLength(0); i++)
                        {
                            var hit = CheatObfuscators[i, 1].Split('|').FirstOrDefault(p => s.Contains(p));
                            if (hit != null) r.Obf.Add("Known cheat obfuscator detected - " + CheatObfuscators[i, 0] + " (matched: " + hit + ")");
                        }
                    }
                }
                finally { foreach (var z in inner) z.Dispose(); }
            }
            return r;
        }

        static int FlagScore(string f)
        {
            if (f.StartsWith("Fake mod identity", StringComparison.Ordinal)) return 70;
            if (f.StartsWith("Runtime.exec", StringComparison.Ordinal) || f.StartsWith("HTTP POST", StringComparison.Ordinal)) return 50;
            if (f.StartsWith("HTTP file download", StringComparison.Ordinal)) return 40;
            if (f.StartsWith("Hollow shell", StringComparison.Ordinal) || f.StartsWith("Known cheat obfuscator", StringComparison.Ordinal) || f.StartsWith("Fullwidth", StringComparison.Ordinal) || f.StartsWith("Japanese", StringComparison.Ordinal)) return 45;
            if (f.StartsWith("Suspicious nested JAR", StringComparison.Ordinal) || f.StartsWith("Heavy obfuscation", StringComparison.Ordinal)) return 35;
            return 30;
        }

        static void Analyze(ScanContext ctx, string path, string hash, Verified ver, bool net)
        {
            var fi = new FileInfo(Native.Long(path));
            if (!fi.Exists || Self.Is(path, null)) return;
            string name = fi.Name.ToLowerInvariant();
            bool isVer = ver.By.Length > 0;
            string ext = fi.Extension.ToLowerInvariant();
            if (ext != ".jar" && ext != ".disabled")
                ctx.Add("Mod klasoru analizi", "mod klasorunde jar olmayan uzantili arsiv: " + name, path, 30, "uzantisi degistirilmis olabilir (icerigi arsiv)", fi.LastWriteTime, "Evet", fi.CreationTime);
            if (isVer && White.Contains(ver.Slug.ToLowerInvariant())) return;
            if (fi.Length > 629145600)
            {
                ctx.Add("Mod klasoru analizi", "mod: " + name, path, 12, "mod 600 MB ustu, derin tarama atlandi", fi.LastWriteTime, "Evet", fi.CreationTime);
                return;
            }
            ModInfo m;
            try { m = Inspect(ctx, path); }
            catch (InvalidDataException)
            {
                ctx.Add("Mod klasoru analizi", "mod: " + name, path, 35, "mod dosyasi acilamiyor (sifreli/bozuk arsiv)", fi.LastWriteTime, "Evet", fi.CreationTime);
                return;
            }

            if (m.Custom.Count > 0) CustomSearch.Report(ctx, "mod icerigi", "mod: " + name, path, m.Custom, fi.LastWriteTime);
            int hits = m.Hits.Count, fw = m.Fw.Count;
            int sc1 = hits >= 6 ? 70 : hits >= 4 ? 55 : hits == 3 ? 45 : hits == 2 ? 35 : hits == 1 ? 20 : 0;
            if (fw > 0) { sc1 = Math.Max(sc1, 50); if (fw >= 2) sc1 += 10; }
            var certain = m.Hits.Where(h => Sig.Certain.Contains(h) && Sig.HardCertain(h)).ToList();
            // genel modul adlari: tek basina kanit degil, cesitlilik arttikca guclenir
            var soft = m.Hits.Where(h => Sig.Certain.Contains(h) && !Sig.HardCertain(h)).ToList();
            if (soft.Count >= 4) certain.AddRange(soft);
            else if (soft.Count == 3) sc1 = Math.Max(sc1, 70);
            else if (soft.Count == 2) sc1 = Math.Max(sc1, 55);
            else if (soft.Count == 1) sc1 = Math.Max(sc1, 25);
            string cluster = "";
            if (!isVer)
            {
                int cn = m.Cluster.Count;
                string txt = Fmt.Join(m.Cluster, 12) + (m.ClusterStruct ? " + modules/combat-movement dizilimi" : "");
                if (cn >= 6 || (m.ClusterStruct && cn >= 3)) certain.Add("MODUL KUMESI: " + txt);
                else if (cn >= 4 || (m.ClusterStruct && cn >= 1)) { cluster = "olasi hile modul siniflari (" + cn + "): " + txt; sc1 = Math.Max(sc1, 70); }
                else if (cn >= 2 && hits > 0) { cluster = "olasi hile modul siniflari (" + cn + "): " + txt; sc1 = Math.Max(sc1, 45); }
            }
            // Bircok FARKLI istemci adi yalnizca metin olarak geciyorsa (paket yolu yoksa) bu genelde bir kara listedir
            // (anti-hile kontrolu yapan mesru istemciler). Elle bakilmasi icin "kontrol et" seviyesinde birakilir.
            var clientNames = m.Hits.Select(x => Sig.ClientNames.Match(x)).Where(x => x.Success).Select(x => x.Value.ToLowerInvariant().Replace("-", "")).Distinct().ToList();
            bool nameList = clientNames.Count >= 4 && !certain.Any(c => c.Contains("/") || c.StartsWith("MODUL", StringComparison.Ordinal));
            if (nameList)
            {
                certain.Clear();
                sc1 = 45;
            }
            if (certain.Count > 0) sc1 = 100;
            // obfuscation ve indirme/komut calistirma mesru modlarda da gorulur: hile stringi yoksa puan sinirli
            int sc2 = m.Bypass.Count == 0 ? 0 : m.Bypass.Max(f => FlagScore(f)) + 5 * (m.Bypass.Count - 1);
            int sc3 = m.Obf.Count == 0 ? 0 : m.Obf.Max(f => FlagScore(f)) + 3 * (m.Obf.Count - 1);
            if (sc1 < 35 && !m.Bypass.Any(f => f.StartsWith("Fake mod identity", StringComparison.Ordinal)))
            {
                sc2 = Math.Min(sc2, 35);
                sc3 = Math.Min(sc3, 35);
            }
            int cats = (sc1 > 0 ? 1 : 0) + (sc2 > 0 ? 1 : 0) + (sc3 > 0 ? 1 : 0);

            var why = new List<string>();
            if (certain.Count > 0) why.Add("KESIN HILE IZI (%100): " + Fmt.Join(certain, 15));
            if (cluster.Length > 0) why.Add(cluster);
            if (isVer) why.Add(ver.By + " hash eslesmesi: " + ver.Name);
            if (hits > 0) why.Add("hile stringleri/desenleri (" + hits + "): " + Fmt.Join(m.Hits, 15));
            if (fw > 0) why.Add("tam genislikli (fullwidth) unicode stringler: " + Fmt.Join(m.Fw, 10));
            if (m.Bypass.Count > 0) why.Add("BYPASS/ENJEKSIYON: " + string.Join(" | ", m.Bypass));
            if (m.Obf.Count > 0) why.Add("OBFUSCATION: " + string.Join(" | ", m.Obf));

            string src = Util.DownloadSource(path);
            string host, refer;
            Util.ZoneIdentifier(path, out host, out refer);
            string site = Sig.CheatSite(host + " " + refer + " " + src);
            if (site.Length > 0)
            {
                certain.Add("hile sitesinden indirilmis");
                why.Add("KESIN: hile sitesinden indirilmis (" + site + ")");
                if (cats < 1) cats = 1;
            }

            if (cats == 0)
            {
                if (isVer) return;
                int usc = Regex.IsMatch(src, @"\[(Discord|MediaFire|MEGA|Dropbox|Google Drive|anydesk\.com)\]") ? 27 : 12;
                string note = net ? "Modrinth/Megabase te hash eslesmesi yok (ozel/eski/degistirilmis mod olabilir)" : "hash dogrulamasi yapilmadi (online kontrol kapali/erisilemedi)";
                ctx.Add("Mod klasoru analizi", "mod: " + name, path, usc, note + (src.Length > 0 ? " | " + src : "") + " | SHA1: " + hash, fi.LastWriteTime, "Evet", fi.CreationTime);
                return;
            }
            int total = Math.Max(sc1, Math.Max(sc2, sc3)) + (sc1 >= 35 ? 8 * (cats - 1) : 0);
            if (certain.Count > 0) total = 100;
            if (nameList) { total = 45; why.Add("COK SAYIDA istemci adi listesi (" + Fmt.Join(clientNames, 8) + "): anti-hile kara listesi olabilir, dogrula"); }
            // Listeye girmek icin somut dayanak gerekir. Yalnizca indirme/obfuscation/tek kelime olan modlar "dusuk guvenli".
            if (certain.Count == 0 && !nameList && sc1 < 55 && !m.Bypass.Any(f => f.StartsWith("Fake mod identity", StringComparison.Ordinal)) && !m.Obf.Any(f => f.StartsWith("Known cheat obfuscator", StringComparison.Ordinal)))
                total = Math.Min(total, 29);
            total = Math.Max(10, Math.Min(100, total));
            // Modrinth/Megabase'de birebir kayitli dosya degistirilmemis resmi surumdur:
            // yalnizca acik istemci izi (paket/marka/indirme sitesi) varsa one cikar
            if (isVer && certain.Count == 0)
            {
                total = Math.Min(total, 20);
                why.Add("(hash dogrulanmis resmi mod: puan dusuruldu)");
            }
            if (src.Length > 0) why.Add(src);
            if (m.ClassHits.Count > 0) why.Add("HILE IZI BULUNAN CLASS/DOSYALAR (" + m.ClassHits.Count + "): " + string.Join(" ;; ", m.ClassHits.Take(25)));
            ctx.Add("Mod klasoru analizi", "mod: " + name, path, total, string.Join(" ; ", why) + " | SHA1: " + hash, fi.LastWriteTime, "Evet", fi.CreationTime);
        }
    }
}
