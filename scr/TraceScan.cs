using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LitusScanner
{
    // Minecraft loglari
    public static class LogScan
    {
        public static string Read(string p)
        {
            using (var fs = Util.Open(p))
            {
                Stream s = fs;
                if (p.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) s = new GZipStream(fs, CompressionMode.Decompress);
                using (var sr = new StreamReader(s))
                {
                    var buf = new char[8 * 1024 * 1024];
                    int n = sr.ReadBlock(buf, 0, buf.Length);
                    return new string(buf, 0, n);
                }
            }
        }

        class Agg { public int Files; public DateTime Last, First = DateTime.MaxValue; public string Path = "", Sample = ""; }

        public static void Run(ScanContext ctx, bool deep)
        {
            var files = new HashSet<string>(ctx.LogCandidates.Keys, StringComparer.OrdinalIgnoreCase);
            var dirs = new List<string> { Util.AppData + @"\.minecraft\logs", Util.AppData + @"\.minecraft\crash-reports", Util.Profile + @"\.lunarclient\logs", Util.Profile + @"\.lunarclient\offline\multiver\logs" };
            dirs.AddRange(ctx.GameDirs.Keys.Select(g => g + @"\logs"));
            dirs.AddRange(ModScan.FindModDirs(ctx).Select(m => Path.Combine(Path.GetDirectoryName(m), "logs")));
            foreach (var d in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
                if (Directory.Exists(d))
                    foreach (var f in Walker.Files(d, 2, null, ctx.Token))
                        if (Regex.IsMatch(f.Name, @"(?i)\.(log|gz|txt)$")) files.Add(f.Path);

            string main = Util.AppData + @"\.minecraft";
            if (Directory.Exists(main) && (!Directory.Exists(main + @"\logs") || Directory.GetFiles(main + @"\logs").Length == 0))
                ctx.AddSys(".minecraft\\logs klasörü boş/yok", 25, "Oyun logları silinmiş olabilir (normalde her oturumda log oluşur).");

            var list = files.Where(File.Exists).Select(f => new FileInfo(f)).Where(f => f.Length < 31457280).OrderByDescending(f => f.LastWriteTime).ToList();
            if (!deep) list = list.Take(60).ToList();
            var agg = new ConcurrentDictionary<string, Agg>();
            Util.Parallelize(ctx, list, fi =>
            {
                string text = Read(fi.FullName);
                var seenHere = new HashSet<string>();
                var found = new List<Tuple<string, string>>();
                foreach (var rx in new[] { Sig.Sub, Sig.Strong, Sig.Client, Sig.Extra, Sig.Camel })
                {
                    int got = 0, tries = 0;
                    for (var m = rx.Match(text); m.Success && got < 3 && tries < 300; m = m.NextMatch(), tries++)
                    {
                        int a = m.Index > 0 ? text.LastIndexOf('\n', m.Index - 1) + 1 : 0;
                        int b = text.IndexOf('\n', m.Index);
                        if (b < 0) b = text.Length;
                        string line = text.Substring(a, Math.Min(400, b - a));
                        // sohbet satirlari (oyuncu mesajlari) kanit degildir
                        if (line.IndexOf("[CHAT]", StringComparison.Ordinal) >= 0) continue;
                        var h = Sig.Hit(line, false);
                        if (h == null) continue;
                        got++;
                        if (seenHere.Add(h.Name)) found.Add(Tuple.Create(h.Name, line.Trim()));
                    }
                }
                foreach (var x in found)
                {
                    var g = agg.GetOrAdd(x.Item1, k => new Agg());
                    lock (g)
                    {
                        g.Files++;
                        if (fi.LastWriteTime > g.Last) { g.Last = fi.LastWriteTime; g.Path = fi.FullName; g.Sample = x.Item2.Length > 170 ? x.Item2.Substring(0, 170) + "..." : x.Item2; }
                        if (fi.CreationTime < g.First) g.First = fi.CreationTime;
                    }
                }
            }, fi => fi.Name);
            foreach (var kv in agg)
                ctx.Add("Minecraft logu", "log: " + kv.Key + " | " + kv.Value.Files + " log dosyasinda (en yeni: " + Util.Leaf(kv.Value.Path).ToLowerInvariant() + ")", kv.Value.Path, 40,
                    "satir: " + kv.Value.Sample + " | sohbet satirlari haric tutuldu", kv.Value.Last, "Evet", kv.Value.First);
            ctx.Log("   " + list.Count + " log dosyasi incelendi.");
        }
    }

    // Tarayici indirme + ziyaret gecmisi (Chrome, Edge, Brave, Opera, Firefox)
    public static class Browser
    {
        public static readonly ConcurrentDictionary<string, string> DownloadIndex = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static IEnumerable<Tuple<string, string, bool>> Databases()
        {
            var bases = new[]
            {
                Tuple.Create("Chrome", Util.LocalAppData + @"\Google\Chrome\User Data"),
                Tuple.Create("Edge", Util.LocalAppData + @"\Microsoft\Edge\User Data"),
                Tuple.Create("Brave", Util.LocalAppData + @"\BraveSoftware\Brave-Browser\User Data"),
                Tuple.Create("Opera", Util.AppData + @"\Opera Software\Opera Stable"),
                Tuple.Create("Opera GX", Util.AppData + @"\Opera Software\Opera GX Stable")
            };
            foreach (var b in bases)
            {
                if (!Directory.Exists(b.Item2)) continue;
                var cands = new List<string> { Path.Combine(b.Item2, "History") };
                foreach (var d in Directory.GetDirectories(b.Item2))
                {
                    string n = Path.GetFileName(d);
                    if (n == "Default" || n.StartsWith("Profile ", StringComparison.Ordinal)) cands.Add(Path.Combine(d, "History"));
                }
                foreach (var c in cands.Where(File.Exists)) yield return Tuple.Create(b.Item1, c, false);
            }
            string ff = Util.AppData + @"\Mozilla\Firefox\Profiles";
            if (Directory.Exists(ff))
                foreach (var d in Directory.GetDirectories(ff))
                {
                    string p = Path.Combine(d, "places.sqlite");
                    if (File.Exists(p)) yield return Tuple.Create("Firefox", p, true);
                }
        }

        // tarayici dosyayi kilitli tutar: gecici kopya uzerinden okunur, sonra silinir
        static string Copy(string src)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "hk_db_" + Guid.NewGuid().ToString("N") + ".db");
            foreach (var sfx in new[] { "", "-wal", "-shm" })
            {
                if (!File.Exists(src + sfx)) continue;
                try
                {
                    using (var i = new FileStream(src + sfx, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var o = File.Create(tmp + sfx)) i.CopyTo(o);
                }
                catch (IOException) { if (sfx.Length == 0) throw; }
            }
            return tmp;
        }

        public class Download
        {
            public string Browser = "", Target = "", Url = "", Page = "";
            public DateTime? Time;
        }

        static IEnumerable<Download> Downloads(string browser, string db, bool firefox)
        {
            var rows = firefox
                ? Native.Query(db, "SELECT a.content, p.url, '', a.dateAdded FROM moz_annos a JOIN moz_anno_attributes n ON n.id = a.anno_attribute_id JOIN moz_places p ON p.id = a.place_id WHERE n.name = 'downloads/destinationFileURI'", 20000)
                : Native.Query(db, "SELECT d.target_path, (SELECT c.url FROM downloads_url_chains c WHERE c.id = d.id ORDER BY c.chain_index DESC LIMIT 1), d.tab_url, d.start_time FROM downloads d ORDER BY d.start_time DESC", 20000);
            foreach (var r in rows)
            {
                string target = r[0];
                if (target.Length == 0) continue;
                if (firefox) target = Uri.UnescapeDataString(Regex.Replace(target, "^file:///", "")).Replace('/', '\\');
                yield return new Download { Browser = browser, Target = target, Url = r[1], Page = r[2], Time = Time(r[3], firefox) };
            }
        }

        static void DeleteCopy(string tmp)
        {
            if (tmp == null) return;
            foreach (var sfx in new[] { "", "-wal", "-shm", "-journal" })
                try { File.Delete(tmp + sfx); }
                catch (IOException) { }
        }

        public static List<Download> History(System.Threading.CancellationToken token)
        {
            var res = new List<Download>();
            foreach (var d in Databases())
            {
                token.ThrowIfCancellationRequested();
                string tmp = null;
                try
                {
                    tmp = Copy(d.Item2);
                    res.AddRange(Downloads(d.Item1, tmp, d.Item3));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                finally { DeleteCopy(tmp); }
            }
            return res;
        }

        public static void Run(ScanContext ctx)
        {
            DownloadIndex.Clear();
            var dbs = Databases().ToList();
            for (int i = 0; i < dbs.Count; i++)
            {
                ctx.Token.ThrowIfCancellationRequested();
                ctx.Progress(i / (double)dbs.Count, dbs[i].Item1);
                string tmp = null;
                try
                {
                    tmp = Copy(dbs[i].Item2);
                    Read(ctx, dbs[i].Item1, tmp, dbs[i].Item3);
                }
                catch (Exception ex) { ctx.Log("   (" + dbs[i].Item1 + " gecmisi okunamadi: " + ex.Message + ")"); }
                finally { DeleteCopy(tmp); }
            }
        }

        static void Read(ScanContext ctx, string browser, string db, bool firefox)
        {
            foreach (var d in Downloads(browser, db, firefox))
            {
                string target = d.Target, url = d.Url, tab = d.Page;
                var time = d.Time;
                string info = browser + " indirme kaydi: " + url + (tab.Length > 0 ? " (sayfa: " + tab + ")" : "") + (time.HasValue ? " | " + Fmt.Date(time) : "");
                DownloadIndex.TryAdd(target, info);
                string leaf = Util.Leaf(target);
                string site = Sig.CheatSite(url + " " + tab);
                var hit = Sig.Hit(leaf, false);
                if (site.Length == 0 && hit == null) continue;
                bool exists = File.Exists(target);
                ctx.Add("Tarayici indirme gecmisi", leaf.ToLowerInvariant(), target, site.Length > 0 ? 100 : 55,
                    (site.Length > 0 ? "KESIN: hile sitesinden indirilmis (" + site + ") | " : "isim eslesmesi: " + hit.Name + " | ") + info, time, exists ? "Evet" : "Hayir", time);
            }
            var visits = firefox
                ? Native.Query(db, "SELECT url, title, last_visit_date FROM moz_places WHERE last_visit_date IS NOT NULL ORDER BY last_visit_date DESC", 40000)
                : Native.Query(db, "SELECT url, title, last_visit_time FROM urls ORDER BY last_visit_time DESC", 40000);
            var bySite = new Dictionary<string, Tuple<int, DateTime?, string>>();
            foreach (var r in visits)
            {
                // arama sorgusu parametreleri degil, adresin kendisi
                string url = r[0];
                int q = url.IndexOf('?');
                string site = Sig.CheatSite(q > 0 ? url.Substring(0, q) : url);
                if (site.Length == 0) continue;
                Tuple<int, DateTime?, string> cur;
                bySite[site] = bySite.TryGetValue(site, out cur) ? Tuple.Create(cur.Item1 + 1, cur.Item2, cur.Item3) : Tuple.Create(1, Time(r[2], firefox), url);
            }
            foreach (var kv in bySite)
                ctx.Add("Tarayici ziyaret gecmisi", "site: " + kv.Key + " (" + browser + ")", kv.Value.Item3, 45,
                    "hile sitesi ziyaret edilmis, " + kv.Value.Item1 + " kayit (ziyaret tek basina kanit degil)", kv.Value.Item2, "Bilinmiyor");
        }

        static DateTime? Time(string raw, bool firefox)
        {
            long v;
            if (!long.TryParse(raw, out v) || v <= 0) return null;
            try
            {
                return firefox
                    ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(v / 1000.0).ToLocalTime()
                    : DateTime.FromFileTimeUtc(v * 10).ToLocalTime();
            }
            catch (ArgumentOutOfRangeException) { return null; }
        }
    }

    // Defender tespit gecmisi, USB gecmisi, kalicilik (baslangic, Run anahtarlari, gorevler, IFEO)
    public static class TraceScan
    {
        public static void Defender(ScanContext ctx)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in SystemScan.Query("Microsoft-Windows-Windows Defender/Operational", "*[System[(EventID=1116 or EventID=1117)]]", 600))
            {
                string msg;
                try { msg = string.Join("\n", e.Properties.Select(p => Convert.ToString(p.Value))); }
                catch { continue; }
                var threat = Regex.Match(msg, @"^[A-Za-z]+:[A-Za-z0-9]+/[^\n]+$", RegexOptions.Multiline).Value.Trim();
                foreach (Match m in Regex.Matches(msg, @"file:_([^;\n]+)"))
                {
                    string p = m.Groups[1].Value.Trim();
                    if (!seen.Add(p + "|" + threat)) continue;
                    int score = Regex.IsMatch(threat, "(?i)hacktool|cheat|inject|gamehack|exploit|trojan|backdoor|pua|riskware") ? 55 : 40;
                    ctx.Add("Defender tespiti", Util.Leaf(p).ToLowerInvariant(), p, score, "Defender tespit etti: " + threat, e.TimeCreated, File.Exists(p) ? "Evet" : "Hayir", e.TimeCreated);
                }
            }
        }

        public static void Usb(ScanContext ctx)
        {
            using (var k = SystemScan.Hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USBSTOR"))
            {
                if (k == null) return;
                foreach (var dev in k.GetSubKeyNames())
                    using (var d = k.OpenSubKey(dev))
                        foreach (var inst in d.GetSubKeyNames())
                            using (var i = d.OpenSubKey(inst))
                            {
                                if (i == null) continue;
                                string name = Convert.ToString(i.GetValue("FriendlyName", dev));
                                var last = Native.KeyTime(i);
                                lock (ctx.Usb) ctx.Usb.Add(name + "  (son: " + Fmt.Date(last) + ")");
                            }
            }
            ctx.Log("   " + ctx.Usb.Count + " USB depolama kaydi.");
        }

        static void Command(ScanContext ctx, string source, string name, string command, DateTime? time)
        {
            if (string.IsNullOrEmpty(command)) return;
            var m = Regex.Match(command, "^\\s*\"([^\"]+)\"|^\\s*(.+?\\.(exe|bat|cmd|ps1|vbs|jar|scr|dll))", RegexOptions.IgnoreCase);
            string path = m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : command;
            path = Environment.ExpandEnvironmentVariables(path);
            var hit = Sig.Hit(name + " " + Util.Leaf(path), false);
            string z = Util.Zone(path);
            int score = 0;
            var why = new List<string>();
            if (hit != null) { score += 65; why.Add("isim eslesmesi: " + hit.Name); }
            if ((z == "user" || z == "temp" || z == "shared") && File.Exists(path) && !Util.Signed(path)) { score += 35; why.Add("kullanici/temp/ortak klasorden imzasiz otomatik baslatma"); }
            if (Regex.IsMatch(command, @"(?i)javaw?(\.exe)?""?\s.*-jar|-enc(odedcommand)?\s|DownloadString|-w(indowstyle)?\s+hidden")) { score += 30; why.Add("supheli komut satiri"); }
            if (score >= 30) ctx.Add(source, name.ToLowerInvariant(), path, score, string.Join("; ", why) + " | komut: " + command, time, File.Exists(path) ? "Evet" : "Bilinmiyor");
        }

        public static void Persistence(ScanContext ctx)
        {
            var roots = new[] { SystemScan.Hklm, SystemScan.Hkcu };
            foreach (var root in roots)
                foreach (var sub in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" })
                    using (var k = root.OpenSubKey(sub))
                        if (k != null)
                            foreach (var v in k.GetValueNames())
                                Command(ctx, "Baslangic kaydi (Run)", v, Convert.ToString(k.GetValue(v)), Native.KeyTime(k));

            foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) })
                if (Directory.Exists(folder))
                    foreach (var f in Directory.GetFiles(folder))
                        if (!f.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                            Command(ctx, "Baslangic klasoru", Util.Leaf(f), "\"" + f + "\"", File.GetLastWriteTime(f));

            // IFEO Debugger: bir programi baska programa yonlendirme
            using (var k = SystemScan.Hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options"))
                if (k != null)
                    foreach (var s in k.GetSubKeyNames())
                    {
                        try
                        {
                            using (var sk = k.OpenSubKey(s))
                            {
                                var dbg = sk == null ? null : sk.GetValue("Debugger") as string;
                                if (!string.IsNullOrEmpty(dbg))
                                    ctx.AddSys("IFEO Debugger yönlendirmesi: " + s, 45, "Bu program açılırken başka bir program çalıştırılıyor (engelleme/ele geçirme yöntemi).", null, dbg, Native.KeyTime(sk));
                            }
                        }
                        // korumali alt anahtarlar adimi durdurmasin
                        catch (System.Security.SecurityException) { }
                    }

            foreach (var f in Walker.Files(Path.Combine(Util.Windows, @"System32\Tasks"), 8, d => d.EndsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase), ctx.Token))
            {
                if (f.Size > 262144) continue;
                try
                {
                    string xml = File.ReadAllText(f.Path);
                    var cmd = Regex.Match(xml, "<Command>(.*?)</Command>", RegexOptions.Singleline);
                    if (!cmd.Success) continue;
                    var args = Regex.Match(xml, "<Arguments>(.*?)</Arguments>", RegexOptions.Singleline);
                    Command(ctx, "Zamanlanmis gorev", f.Name, "\"" + cmd.Groups[1].Value.Trim('"') + "\" " + System.Net.WebUtility.HtmlDecode(args.Groups[1].Value), f.WriteTime);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            // PowerShell komut gecmisi
            string hist = Util.AppData + @"\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt";
            if (File.Exists(hist))
            {
                var rx = new Regex(@"(?i)wevtutil\s+(cl|clear-log)|usn\s+deletejournal|Remove-Item.*Prefetch|del\s+.*\\Prefetch|Clear-EventLog|Stop-Service.*(DPS|PcaSvc|SysMain|EventLog|bam)|sc(\.exe)?\s+(stop|config)\s+(DPS|PcaSvc|SysMain|EventLog|bam)|java(w)?\s+(-\S+\s+)*-jar\s");
                var lines = File.ReadAllLines(hist).Where(l => rx.IsMatch(l) || Sig.Hit(l, false) != null).Where(l => l.IndexOf("HileKiran", StringComparison.OrdinalIgnoreCase) < 0).Take(10).ToList();
                if (lines.Count > 0)
                    ctx.Add("PowerShell gecmisi", "powershell gecmisinde supheli komut", hist, lines.Any(l => Sig.Hit(l, false) != null) ? 55 : 50, string.Join(" ;; ", lines), File.GetLastWriteTime(hist), "Evet");
            }
        }
    }
}
