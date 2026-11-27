using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace LitusScanner
{
    // Kontrol edenin yazdigi ozel dizeler: dosya adlari, jar icerigi, ayarlar ve Java belleginde aranir
    public static class CustomSearch
    {
        class Set
        {
            public ByteAutomaton Automaton = new ByteAutomaton(true);
            public List<string> Words = new List<string>();
        }

        static volatile Set current;

        public static bool Active { get { return current != null; } }

        public static List<string> Parse(string text)
        {
            return (text ?? "").Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length >= 3 && s.Length <= 80).Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
        }

        public static void Set_(IList<string> words)
        {
            if (words == null || words.Count == 0) { current = null; return; }
            var s = new Set();
            foreach (var w in words)
            {
                s.Automaton.Add(Encoding.UTF8.GetBytes(w));
                s.Words.Add(w);
                s.Automaton.Add(Encoding.Unicode.GetBytes(w));
                s.Words.Add(w);
            }
            s.Automaton.Build();
            current = s;
        }

        public static void Find(byte[] data, int length, ICollection<string> hits)
        {
            var s = current;
            if (s == null) return;
            s.Automaton.Scan(data, length, (id, start) =>
            {
                var w = s.Words[id];
                if (!hits.Contains(w)) hits.Add(w);
            });
        }

        public static List<string> InText(string text)
        {
            var hits = new List<string>();
            if (current == null || string.IsNullOrEmpty(text)) return hits;
            var b = Encoding.UTF8.GetBytes(text);
            Find(b, b.Length, hits);
            return hits;
        }

        public static void Report(ScanContext ctx, string where, string name, string path, IEnumerable<string> hits, DateTime? time)
        {
            ctx.Add("Ozel dize aramasi", name, path, 70, "ozel dize (" + where + "): " + Fmt.Join(hits, 10) + " | kontrol edenin yazdigi dize, tek basina kanit degildir", time, "Evet");
        }
    }

    // ---------------- fare / klavye makrolari ----------------
    public class MacroEntry
    {
        public string Software = "", Name = "", File = "";
        public DateTime? Changed;
        public bool Clicky;
    }

    public static class Macros
    {
        static readonly Regex Clicky = new Regex(@"auto.?click|jitter|butterfly|double.?click|drag.?click|\bcps\b|left.?click|sol.?t[iı]k|reach|crystal|anchor|totem|w.?tap|jump.?reset|triggerbot|pvp|clicker", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        static string Env(Environment.SpecialFolder f) { return Environment.GetFolderPath(f); }

        public static List<MacroEntry> Scan(CancellationToken token)
        {
            return Scan(Env(Environment.SpecialFolder.LocalApplicationData), Env(Environment.SpecialFolder.ApplicationData),
                Env(Environment.SpecialFolder.CommonApplicationData), Env(Environment.SpecialFolder.ProgramFilesX86), Util.Profile, token);
        }

        public static List<MacroEntry> Scan(string local, string roaming, string common, string programs, string profile, CancellationToken token)
        {
            var res = new List<MacroEntry>();
            Action<Action> safe = a =>
            {
                try { a(); }
                catch (OperationCanceledException) { throw; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            };
            safe(() => Ghub(res, Path.Combine(local, @"LGHUB\settings.db")));
            safe(() => LogitechOld(res, Path.Combine(local, @"Logitech\Logitech Gaming Software\profiles")));
            safe(() => Files(res, "Razer Synapse", Path.Combine(common, @"Razer\Synapse\Accounts"), @"\\Macros\\.*\.xml$", token));
            safe(() => Files(res, "Razer Synapse 3", Path.Combine(local, @"Razer\Synapse3"), @"macro[^\\]*\.(xml|json|synapse\d?)$", token));
            safe(() => Files(res, "Bloody / A4Tech", Path.Combine(programs, "Bloody7"), @"\.(amc|amc2|mgn|bmc)$", token));
            safe(() => Files(res, "Bloody / A4Tech", Path.Combine(roaming, "Bloody7"), @"\.(amc|amc2|mgn|bmc|ini)$", token));
            safe(() => Files(res, "X-Mouse Button Control", Path.Combine(roaming, @"Highresolution Enterprises\XMouseButtonControl"), @"\.(xml|xmbcp)$", token));
            safe(() => Files(res, "Glorious", Path.Combine(roaming, "Glorious Core"), @"macro[^\\]*\.json$", token));
            safe(() => Files(res, "SteelSeries", Path.Combine(common, @"SteelSeries\SteelSeries Engine 3\db"), @"database\.db$", token));
            safe(() => Files(res, "Corsair iCUE", Path.Combine(roaming, "Corsair"), @"macro[^\\]*\.(xml|json|cueprofile)$|\.cueprofile$", token));
            foreach (var d in new[] { "Desktop", "Downloads", "Documents" })
                safe(() => Files(res, "AutoHotkey script", Path.Combine(profile, d), @"\.ahk$", token));
            return res.OrderByDescending(m => m.Clicky).ThenByDescending(m => m.Changed).ToList();
        }

        static void Add(List<MacroEntry> res, string software, string name, string file, string content)
        {
            if (res.Count >= 500) return;
            res.Add(new MacroEntry { Software = software, Name = name, File = file, Changed = File.GetLastWriteTime(file), Clicky = Clicky.IsMatch(name) || (content != null && Clicky.IsMatch(content)) });
        }

        static void Files(List<MacroEntry> res, string software, string root, string pattern, CancellationToken token)
        {
            if (!Directory.Exists(root)) return;
            var rx = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var f in Walker.Files(root, 6, null, token).Where(f => rx.IsMatch(f.Path)).Take(150))
            {
                string content = null;
                // AutoHotkey: tiklama + dongu iceren scriptler
                if (f.Name.EndsWith(".ahk", StringComparison.OrdinalIgnoreCase) && f.Size < 262144)
                {
                    string text = File.ReadAllText(f.Path);
                    if (Regex.IsMatch(text, @"(?i)\b(Click|Send\s*,?\s*\{LButton|MouseClick)\b") && Regex.IsMatch(text, @"(?i)\b(Loop|While|SetTimer)\b")) content = "autoclick";
                }
                Add(res, software, f.Name, f.Path, content);
            }
        }

        static void LogitechOld(List<MacroEntry> res, string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.GetFiles(dir, "*.xml"))
                foreach (Match m in Regex.Matches(File.ReadAllText(f), "<macro[^>]*\\bname=\"([^\"]{1,80})\""))
                    Add(res, "Logitech Gaming Software", m.Groups[1].Value, f, null);
        }

        // G HUB ayarlari SQLite icinde tek bir JSON'dur
        static void Ghub(List<MacroEntry> res, string db)
        {
            if (!File.Exists(db)) return;
            string tmp = Path.Combine(Path.GetTempPath(), "hk_db_" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                foreach (var sfx in new[] { "", "-wal", "-shm" })
                    if (File.Exists(db + sfx))
                        using (var i = new FileStream(db + sfx, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var o = File.Create(tmp + sfx)) i.CopyTo(o);
                var rows = Native.Query(tmp, "SELECT file FROM data ORDER BY _id DESC", 1);
                if (rows.Count == 0) return;
                var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 200 }.DeserializeObject(rows[0][0]);
                var names = new HashSet<string>();
                Walk(root, names, 0);
                foreach (var n in names) Add(res, "Logitech G HUB", n, db, null);
            }
            finally
            {
                foreach (var sfx in new[] { "", "-wal", "-shm", "-journal" })
                    try { File.Delete(tmp + sfx); }
                    catch (IOException) { }
            }
        }

        static void Walk(object node, HashSet<string> names, int depth)
        {
            if (depth > 60) return;
            var d = node as IDictionary<string, object>;
            if (d != null)
            {
                if (d.ContainsKey("macro") && d.ContainsKey("name")) names.Add(Convert.ToString(d["name"]));
                foreach (var v in d.Values) Walk(v, names, depth + 1);
                return;
            }
            var list = node as object[];
            if (list != null) foreach (var v in list) Walk(v, names, depth + 1);
        }

        public static void Run(ScanContext ctx)
        {
            var boot = DateTime.Now - TimeSpan.FromMilliseconds(Native.TickCount());
            var all = Scan(ctx.Token);
            foreach (var m in all.Where(x => x.Clicky))
                ctx.Add("Makro kontrolu", "makro: " + m.Name.ToLowerInvariant(), m.File, 55, "makro ismi/icerigi tiklama-PvP makrosuna benziyor (" + m.Software + ") | makroyu yazilimdan acip kontrol et", m.Changed, "Evet");
            var changed = all.Where(x => x.Changed > boot).GroupBy(x => x.Software).ToList();
            foreach (var g in changed)
                ctx.AddSys("Makro ayarı bu açılıştan sonra değişmiş: " + g.Key, 30, "Fare/klavye makro dosyaları bilgisayar açıldıktan sonra değiştirilmiş. SS öncesi makro silinmiş veya düzenlenmiş olabilir.", g.Max(x => x.Changed), Fmt.Join(g.Select(x => x.Name), 5));
            if (all.Count > 0) ctx.Note(all.Count + " makro / makro dosyası bulundu (fare belleğine kayıtlı makrolar görülemez).");
        }
    }

    // ---------------- launcher hesap adlari ----------------
    public class Account
    {
        public string Name = "", Source = "";
        public DateTime? LastSeen;
    }

    public static class Accounts
    {
        // yalnizca Minecraft oyuncu adi bicimindeki degerler alinir: e-posta ve oturum anahtarlari hic okunmaz/yazilmaz
        static readonly Regex PlayerName = new Regex(@"^[A-Za-z0-9_]{2,16}$", RegexOptions.CultureInvariant);

        public static List<Account> Find(CancellationToken token)
        {
            var res = new Dictionary<string, Account>(StringComparer.OrdinalIgnoreCase);
            Action<string, string, DateTime?> add = (name, source, seen) =>
            {
                if (string.IsNullOrEmpty(name) || !PlayerName.IsMatch(name)) return;
                string key = name + "|" + source;
                Account a;
                if (!res.TryGetValue(key, out a)) res[key] = new Account { Name = name, Source = source, LastSeen = seen };
                else if (seen > a.LastSeen) a.LastSeen = seen;
            };
            string app = Util.AppData, user = Util.Profile;
            var files = new[]
            {
                Tuple.Create("Minecraft Launcher", app + @"\.minecraft\launcher_accounts.json"),
                Tuple.Create("Microsoft Store Launcher", app + @"\.minecraft\launcher_accounts_microsoft_store.json"),
                Tuple.Create("Lunar", user + @"\.lunarclient\settings\game\accounts.json"),
                Tuple.Create("Prism", app + @"\PrismLauncher\accounts.json"),
                Tuple.Create("MultiMC", app + @"\MultiMC\accounts.json"),
                Tuple.Create("TLauncher", app + @"\.minecraft\TlauncherProfiles.json"),
                Tuple.Create("LabyMod", app + @"\.minecraft\labymod-neo\accounts.json")
            };
            foreach (var f in files)
            {
                if (!File.Exists(f.Item2)) continue;
                try { Parse(File.ReadAllText(f.Item2), f.Item1, File.GetLastWriteTime(f.Item2), add); }
                catch (IOException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            // loglardaki "Setting user: <ad>" satirlari
            var ctx = new ScanContext(new ScanOptions(), token);
            var dirs = new List<string> { app + @"\.minecraft\logs", user + @"\.lunarclient\logs" };
            // acik oyunun kendi klasoru (ozel launcher'lar loglarini orada tutar)
            foreach (var p in ProcessScan.List().Where(x => x.IsJava))
            {
                var gd = Regex.Match(p.CommandLine ?? "", "--gameDir\\s+(?:\"([^\"]+)\"|(\\S+))");
                if (!gd.Success) continue;
                string g = gd.Groups[1].Success ? gd.Groups[1].Value : gd.Groups[2].Value;
                ctx.GameDirs[g] = true;
                dirs.Add(Path.Combine(g, "logs"));
            }
            dirs.AddRange(ModScan.FindModDirs(ctx).Select(m => Path.Combine(Path.GetDirectoryName(m), "logs")));
            var logs = dirs.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists)
                .SelectMany(d => new DirectoryInfo(d).GetFiles().Where(f => f.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f => f.LastWriteTime).Take(150);
            foreach (var f in logs)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    foreach (Match m in Regex.Matches(LogScan.Read(f.FullName), @"Setting user: ([A-Za-z0-9_]{2,16})\b"))
                        add(m.Groups[1].Value, "Oyun logu", f.LastWriteTime);
                }
                catch (IOException) { }
                catch (InvalidDataException) { }
            }
            return res.Values.OrderByDescending(a => a.LastSeen).ToList();
        }

        public static void Parse(string json, string source, DateTime? time, Action<string, string, DateTime?> add)
        {
            var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 100 }.DeserializeObject(json) as IDictionary<string, object>;
            object accounts;
            if (root == null || !root.TryGetValue("accounts", out accounts)) return;
            var map = accounts as IDictionary<string, object>;
            IEnumerable entries = map != null ? (IEnumerable)map.Values : accounts as IEnumerable;
            if (entries == null) return;
            foreach (var e in entries)
            {
                var d = e as IDictionary<string, object>;
                if (d == null) continue;
                bool found = false;
                foreach (var profileKey in new[] { "minecraftProfile", "profile" })
                {
                    object p;
                    var pd = d.TryGetValue(profileKey, out p) ? p as IDictionary<string, object> : null;
                    if (pd != null && pd.ContainsKey("name")) { add(Convert.ToString(pd["name"]), source, time); found = true; }
                }
                if (found) continue;
                foreach (var k in new[] { "displayName", "username", "name" })
                    if (d.ContainsKey(k)) { add(Convert.ToString(d[k]), source, time); break; }
            }
        }

        public static void Run(ScanContext ctx)
        {
            var list = Find(ctx.Token);
            lock (ctx.Accounts)
            {
                ctx.Accounts.Clear();
                ctx.Accounts.AddRange(list);
            }
            int names = list.Select(a => a.Name.ToLowerInvariant()).Distinct().Count();
            if (names > 0) ctx.Note(names + " farklı Minecraft hesap adı bulundu.");
        }
    }

    // ---------------- ortam: yeniden baslatilan servisler, sanal makine, ag, yeni acilmis sistem ----------------
    public class EnvironmentCheck
    {
        public string Name = "", Value = "", Note = "";
        public int Score;
    }

    public static class Environment_
    {
        static readonly Regex VmRx = new Regex(@"vmware|virtualbox|innotek|qemu|\bxen\b|\bkvm\b|parallels|virtual machine|bochs", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static string Wmi(string query, params string[] fields)
        {
            try
            {
                using (var s = new ManagementObjectSearcher(query))
                using (var col = s.Get())
                    foreach (ManagementObject o in col) return string.Join(" ", fields.Select(f => Convert.ToString(o[f])));
            }
            catch (ManagementException) { }
            return "";
        }

        public static DateTime Boot { get { return DateTime.Now - TimeSpan.FromMilliseconds(Native.TickCount()); } }

        // iz tutan servis, bilgisayar acildiktan cok sonra (yeniden) baslamis mi
        public static List<Tuple<string, DateTime, int>> RestartedServices()
        {
            var res = new List<Tuple<string, DateTime, int>>();
            var wanted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "EventLog", 50 }, { "SysMain", 40 }, { "DPS", 40 }, { "PcaSvc", 40 }, { "Dnscache", 25 } };
            var pids = new Dictionary<int, List<string>>();
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, ProcessId FROM Win32_Service"))
                using (var col = s.Get())
                    foreach (ManagementObject o in col)
                    {
                        int pid = Convert.ToInt32(o["ProcessId"]);
                        if (pid <= 4) continue;
                        List<string> l;
                        if (!pids.TryGetValue(pid, out l)) pids[pid] = l = new List<string>();
                        l.Add((string)o["Name"]);
                    }
            }
            catch (ManagementException) { return res; }
            var started = ProcessScan.List().Where(p => p.Started.HasValue).ToDictionary(p => p.Id, p => p.Started.Value);
            var boot = Boot;
            foreach (var kv in pids)
            {
                // paylasimli svchost'ta process zamani tek servisi temsil etmez
                if (kv.Value.Count != 1 || !wanted.ContainsKey(kv.Value[0])) continue;
                DateTime t;
                if (started.TryGetValue(kv.Key, out t) && t > boot.AddMinutes(10)) res.Add(Tuple.Create(kv.Value[0], t, wanted[kv.Value[0]]));
            }
            return res;
        }

        public static List<EnvironmentCheck> Checks()
        {
            var res = new List<EnvironmentCheck>();
            Action<string, string, string, int> add = (n, v, note, score) => res.Add(new EnvironmentCheck { Name = n, Value = v, Note = note, Score = score });

            string system = Wmi("SELECT Manufacturer, Model FROM Win32_ComputerSystem", "Manufacturer", "Model");
            string bios = Wmi("SELECT Manufacturer, SMBIOSBIOSVersion FROM Win32_BIOS", "Manufacturer", "SMBIOSBIOSVersion");
            bool vm = VmRx.IsMatch(system + " " + bios);
            add("Sanal makine", vm ? "EVET: " + system : "Hayır (" + system + ")", vm ? "SS sanal makinede yapılıyor olabilir; asıl sistemdeki hileler görünmez." : "", vm ? 60 : 0);

            var boot = Boot;
            bool freshBoot = DateTime.Now - boot < TimeSpan.FromMinutes(10);
            add("Bilgisayar açılışı", Fmt.Date(boot), freshBoot ? "Bilgisayar taramadan hemen önce yeniden başlatılmış: bellek izleri sıfırlanmış olabilir." : "", freshBoot ? 30 : 0);

            var install = SystemScan.InstallDate();
            bool freshInstall = install > DateTime.Now.AddDays(-7);
            add("Windows kurulumu", Fmt.Date(install), freshInstall ? "Windows son 7 günde kurulmuş veya büyük güncelleme almış: geçmiş izler eksik olabilir." : "", freshInstall ? 20 : 0);

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = ni.GetIPProperties();
                    var own = props.UnicastAddresses.Select(a => a.Address.ToString()).ToList();
                    if (Util.Has(ni.Description, "Wi-Fi Direct Virtual") && own.Any(a => a.StartsWith("192.168.137.", StringComparison.Ordinal)))
                        add("Mobil etkin nokta", "Bu bilgisayar internet paylaşıyor", "Başka bir cihaz bu bilgisayara bağlı olabilir.", 25);
                    foreach (var gw in props.GatewayAddresses.Select(g => g.Address.ToString()).Where(g => g.Contains(".")))
                    {
                        bool phone = gw.StartsWith("192.168.43.", StringComparison.Ordinal) || gw.StartsWith("172.20.10.", StringComparison.Ordinal) || gw.StartsWith("192.168.137.", StringComparison.Ordinal);
                        add("Ağ: " + ni.Name, "Ağ geçidi " + gw, phone ? "Ağ geçidi telefon/etkin nokta adresine benziyor (tek başına şüphe değil)." : "", phone ? 10 : 0);
                    }
                }
            }
            catch (NetworkInformationException) { }
            return res;
        }

        public static void Run(ScanContext ctx)
        {
            foreach (var s in RestartedServices())
                ctx.AddSys("Servis açılıştan sonra yeniden başlatılmış: " + s.Item1, s.Item3, "İz tutan servis bilgisayar açıldıktan sonra tekrar başlamış: durdurup açma (iz silme) olabilir; Windows güncellemesi de yapabilir.", s.Item2, "servis başlangıcı " + Fmt.Date(s.Item2) + " | açılış " + Fmt.Date(Boot));
            foreach (var c in Checks().Where(c => c.Score >= 10))
                ctx.AddSys(c.Name + ": " + c.Value, c.Score, c.Note);
        }
    }

    // ---------------- System32 / SysWOW64 icinde imzasiz dosyalar ----------------
    public static class SystemFiles
    {
        public static List<FileInfo> Unsigned(CancellationToken token, Action<int, int> progress)
        {
            var files = new List<FileInfo>();
            var dirs = new[] { Environment.SystemDirectory, Path.Combine(Util.Windows, "SysWOW64"), Path.Combine(Environment.SystemDirectory, "drivers") };
            foreach (var d in dirs.Where(Directory.Exists))
            {
                try { files.AddRange(new DirectoryInfo(d).GetFiles().Where(f => Regex.IsMatch(f.Extension, @"(?i)^\.(exe|dll|sys)$"))); }
                catch (UnauthorizedAccessException) { }
            }
            var bad = new List<FileInfo>();
            int done = 0;
            System.Threading.Tasks.Parallel.ForEach(files, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Util.Threads, CancellationToken = token }, f =>
            {
                bool signed = true;
                try
                {
                    using (Util.Open(f.FullName)) { }
                    signed = Util.Signed(f.FullName);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (!signed) lock (bad) bad.Add(f);
                int n = Interlocked.Increment(ref done);
                if (progress != null && (n & 63) == 0) progress(n, files.Count);
            });
            return bad.OrderByDescending(f => f.CreationTime).ToList();
        }

        public static void Run(ScanContext ctx)
        {
            var bad = Unsigned(ctx.Token, (n, total) => ctx.Progress(n / (double)total, "System32 imzalari " + n + "/" + total));
            // cok sayida cikarsa imza dogrulama servisi sorunludur: tek tek alarm verme
            if (bad.Count > 60)
            {
                ctx.Note("System32'de " + bad.Count + " dosyanın imzası doğrulanamadı (imza kataloğu sorunu olabilir); tek tek listelenmedi.");
                return;
            }
            foreach (var f in bad)
            {
                bool recent = f.CreationTime > DateTime.Now.AddDays(-30);
                var hit = Sig.Hit(f.Name, false);
                ctx.Add("Sistem klasorunde imzasiz dosya", f.Name.ToLowerInvariant(), f.FullName, hit != null ? 85 : recent ? 40 : 18,
                    (hit != null ? "isim eslesmesi: " + hit.Name + " | " : "") + "System32/SysWOW64 icinde imzasiz program" + (recent ? " (son 30 gunde eklenmis)" : ""), f.LastWriteTime, "Evet", f.CreationTime);
            }
        }
    }

    // ---------------- hard link: ayni dosyanin birden fazla adi ----------------
    public static class HardLinks
    {
        [StructLayout(LayoutKind.Sequential)]
        struct ByHandleInfo { public uint Attributes; public long Creation, Access, Write; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle h, out ByHandleInfo info);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr FindFirstFileNameW(string file, uint flags, ref uint length, StringBuilder name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool FindNextFileNameW(IntPtr h, ref uint length, StringBuilder name);

        public static List<string> Names(string path)
        {
            var res = new List<string>();
            using (var h = Native.CreateFile(Native.Long(path), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                ByHandleInfo info;
                if (h.IsInvalid || !GetFileInformationByHandle(h, out info) || info.Links < 2) return res;
            }
            uint len = 1024;
            var sb = new StringBuilder(1024);
            IntPtr find = FindFirstFileNameW(Native.Long(path), 0, ref len, sb);
            if (find == new IntPtr(-1)) return res;
            string drive = path.Substring(0, 2);
            do
            {
                res.Add(drive + sb);
                len = 1024;
                sb.Length = 0;
            } while (res.Count < 20 && FindNextFileNameW(find, ref len, sb));
            Native.FindClose(find);
            return res;
        }

        // paket yoneticileri hard link'i olagan kullanir
        static readonly Regex Skip = new Regex(@"\\(node_modules|\.git|\.gradle|\.m2|\.pnpm-store|pnpm|WinSxS|Packages|site-packages|\.cargo|uv|conda)(\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static List<List<string>> Find(CancellationToken token)
        {
            var res = new List<List<string>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Walker.Files(Util.Profile, 12, d => Skip.IsMatch(d), token))
            {
                if (f.CloudOnly || !Regex.IsMatch(f.Name, @"(?i)\.(jar|exe|dll)$") || seen.Contains(f.Path)) continue;
                var names = Names(f.Path);
                if (names.Count < 2) continue;
                foreach (var n in names) seen.Add(n);
                res.Add(names);
                if (res.Count >= 300) break;
            }
            return res;
        }

        public static void Run(ScanContext ctx)
        {
            foreach (var names in Find(ctx.Token))
            {
                var leaves = names.Select(Util.Leaf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var hit = leaves.Select(l => Sig.Hit(l, false)).FirstOrDefault(h => h != null);
                bool mods = names.Any(n => Util.Has(n, @"\mods\"));
                if (hit == null && !(mods && leaves.Count > 1)) continue;
                ctx.Add("Hard link kontrolu", leaves[0].ToLowerInvariant(), names[0], hit != null ? 65 : 40,
                    (hit != null ? "isim eslesmesi: " + hit.Name + " | " : "") + "ayni dosyanin farkli adlari (hard link): " + string.Join(" ;; ", names), null, "Evet");
            }
        }
    }

    // ---------------- Windows servis belleginde calistirilan dosya izleri ----------------
    public static class ServiceTraces
    {
        static readonly Regex FileRx = new Regex(@"[A-Za-z]:\\[^\x00-\x1f""<>|*?:]{2,200}?\.(exe|jar|bat|cmd|ps1|scr)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        static readonly Regex DomainRx = new Regex(@"(?<![A-Za-z0-9\-])(?:[a-z0-9\-]{2,40}\.){1,3}(?:com|net|org|cc|gg|xyz|wtf|club|lol|dev|store|vip|ru|pw|today)(?![A-Za-z0-9\-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        static List<Tuple<int, string>> Targets()
        {
            var res = new List<Tuple<int, string>>();
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name, ProcessId FROM Win32_Service WHERE Name='PcaSvc' OR Name='DPS' OR Name='Dnscache'"))
                using (var col = s.Get())
                    foreach (ManagementObject o in col)
                        if (Convert.ToInt32(o["ProcessId"]) > 4) res.Add(Tuple.Create(Convert.ToInt32(o["ProcessId"]), (string)o["Name"]));
            }
            catch (ManagementException) { }
            foreach (var p in Process.GetProcessesByName("explorer"))
                using (p) res.Add(Tuple.Create(p.Id, "explorer"));
            return res;
        }

        public static void Run(ScanContext ctx)
        {
            Native.EnableDebugPrivilege();
            var targets = Targets();
            int unreadable = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                ctx.Progress(i / (double)targets.Count, t.Item2 + " belleği");
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var sites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool dns = t.Item2 == "Dnscache";
                bool ok = Memory.ForEachChunk(ctx.Token, t.Item1, 400L << 20, (data, length) =>
                {
                    // ASCII ve UTF-16 (iki hizalama)
                    foreach (var text in new[] { Encoding.GetEncoding(28591).GetString(data, 0, length), Encoding.Unicode.GetString(data, 0, length & ~1), Encoding.Unicode.GetString(data, 1, (length - 1) & ~1) })
                    {
                        if (dns)
                        {
                            foreach (Match m in DomainRx.Matches(text))
                                if (Sig.CheatSite(m.Value).Length > 0) sites.Add(m.Value.ToLowerInvariant());
                        }
                        else
                            foreach (Match m in FileRx.Matches(text))
                                if (paths.Count < 20000) paths.Add(m.Value);
                    }
                });
                if (!ok) { unreadable++; continue; }
                foreach (var p in paths)
                {
                    string leaf = Util.Leaf(p);
                    var hit = Sig.Hit(leaf, false);
                    if (hit == null || Self.Is(p, leaf)) continue;
                    bool exists = false;
                    try { exists = File.Exists(p); }
                    catch (ArgumentException) { }
                    ctx.Add("Servis bellegi izi (" + t.Item2 + ")", leaf.ToLowerInvariant(), p, 55, "isim eslesmesi: " + hit.Name + " | " + t.Item2 + " belleginde bu dosyanin yolu var (calistirilmis veya goruntulenmis)", null, exists ? "Evet" : "Hayir");
                }
                foreach (var s in sites)
                    ctx.Add("Servis bellegi izi (Dnscache)", "site: " + s, s, 50, "hile sitesi DNS onbelleginde (" + Sig.CheatSite(s) + ") | hile sitesi adi sorgulanmis", null, "Bilinmiyor");
            }
            if (unreadable > 0) ctx.Note(unreadable + " Windows servis belleği okunamadı (yönetici izni gerekir).");
        }
    }

    // Basit, sirali bellek okuyucu (servis izleri ve dize arama araci icin)
    public static class Memory
    {
        public static bool ForEachChunk(CancellationToken token, int pid, long maxBytes, Action<byte[], int> chunk)
        {
            IntPtr h = Native.OpenProcess(0x0410, false, pid);
            if (h == IntPtr.Zero) h = Native.OpenProcess(0x1010, false, pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                var buf = new byte[2 * 1024 * 1024];
                var mbiSize = new IntPtr(Marshal.SizeOf(typeof(Native.MBI)));
                long addr = 0, total = 0;
                while (total < maxBytes)
                {
                    token.ThrowIfCancellationRequested();
                    Native.MBI m;
                    if (Native.VirtualQueryEx(h, new IntPtr(addr), out m, mbiSize) == IntPtr.Zero) break;
                    long size = m.RegionSize.ToInt64(), start = m.BaseAddress.ToInt64();
                    if (size <= 0) break;
                    if (m.State == 0x1000 && m.Protect != 0 && (m.Protect & 0x101) == 0 && (m.Type == 0x20000 || m.Type == 0x40000))
                    {
                        long off = 0;
                        while (off < size && total < maxBytes)
                        {
                            int want = (int)Math.Min(buf.Length, size - off);
                            IntPtr read;
                            if (!Native.ReadProcessMemory(h, new IntPtr(start + off), buf, new IntPtr(want), out read) || read.ToInt64() <= 1) break;
                            int n = read.ToInt32();
                            total += n;
                            chunk(buf, n);
                            off += off + n < size && n > 1024 ? n - 256 : n;
                        }
                    }
                    addr = start + size;
                    if (addr < 0) break;
                }
            }
            finally { Native.CloseHandle(h); }
            return true;
        }
    }
}
