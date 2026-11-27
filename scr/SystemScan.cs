using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LitusScanner
{
    // BYPASS TESPITI: iz saklama/temizleme, servis ve ayar durumlari
    public static class SystemScan
    {
        public static RegistryKey Hklm { get { return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64); } }
        public static RegistryKey Hkcu { get { return Registry.CurrentUser; } }

        static void Try(ScanContext ctx, string what, Action a)
        {
            ctx.Token.ThrowIfCancellationRequested();
            try { a(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { ctx.Log("   (" + what + " okunamadi: " + ex.Message + ")"); }
        }

        public static void Run(ScanContext ctx)
        {
            Try(ctx, "Prefetch", () => Prefetch(ctx));
            ctx.Progress(0.15, "servisler");
            Try(ctx, "servisler", () => Services(ctx));
            ctx.Progress(0.4, "kayit defteri ayarlari");
            Try(ctx, "kayit defteri", () => RegistryFlags(ctx));
            Try(ctx, "Defender dislamalari", () => DefenderExclusions(ctx));
            Try(ctx, "hosts", () => Hosts(ctx));
            ctx.Progress(0.6, "zamanlanmis gorevler");
            Try(ctx, "gorevler", () => CleanerTasks(ctx));
            ctx.Progress(0.75, "olay gunlukleri");
            Try(ctx, "olay gunlukleri", () => Events(ctx));
            Try(ctx, "makro yazilimlari", () => MacroSoftware(ctx));
        }

        static void Prefetch(ScanContext ctx)
        {
            string dir = Path.Combine(Util.Windows, "Prefetch");
            // yetki yoksa "bos" demek yanlis alarm olur
            FileInfo[] files = new DirectoryInfo(dir).GetFiles("*.pf");
            if (files.Length == 0) ctx.AddSys("Prefetch klasorü boş veya okunamadı", 40, "Normalde yüzlerce .pf dosyası olur. Boş ise temizlenmiş olabilir.");
            else if (files.Length < 20) ctx.AddSys("Prefetch klasöründe sadece " + files.Length + " kayıt var", 35, "Normalde çok daha fazla olur; yakın zamanda temizlenmiş olabilir.");
            else
            {
                var oldest = files.Min(f => f.CreationTime);
                var install = InstallDate();
                if (install.HasValue && install < DateTime.Now.AddDays(-20) && oldest > DateTime.Now.AddDays(-3))
                    ctx.AddSys("Prefetch kayıtlarının tamamı son 3 günden", 35, "Windows uzun süredir kurulu ama en eski Prefetch kaydı çok yeni: klasör yakın zamanda toplu silinmiş olabilir.", oldest);
            }
            var bad = files.Where(f => (f.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden)) != 0).ToList();
            if (bad.Count > 0)
                ctx.AddSys("Prefetch dosyalarında Salt Okunur/Gizli nitelik (" + bad.Count + " dosya)", 45, "Prefetch dosyası salt okunur/gizli yapılarak Windows'un yeni kayıt yazması engellenebilir.", null, bad[0].Name + " (" + bad[0].Attributes + ")");
        }

        public static DateTime? InstallDate()
        {
            try
            {
                using (var k = Hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    var v = k.GetValue("InstallDate");
                    if (v == null) return null;
                    return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Convert.ToInt64(v)).ToLocalTime();
                }
            }
            catch { return null; }
        }

        static void Services(ScanContext ctx)
        {
            // ad, aciklama, devre disi skoru, durmus skoru
            var list = new[]
            {
                Tuple.Create("SysMain", "Superfetch; Prefetch verisiyle ilişkilidir, kapatılması iz saklama girişimi olabilir.", 40, 30),
                Tuple.Create("PcaSvc", "Program Compatibility Assistant, çalıştırılan programlar için ek kayıt tutar.", 35, 15),
                Tuple.Create("DPS", "Diagnostic Policy Service; tanılama ve bazı kayıt mekanizmaları buna bağlıdır.", 35, 20),
                Tuple.Create("EventLog", "Windows Olay Günlüğü; kapalıysa hiçbir olay kaydedilmez.", 60, 50),
                Tuple.Create("bam", "BAM; programların son çalıştırma zamanını tutar.", 45, 30),
                Tuple.Create("WinDefend", "Windows Defender antivirüs motoru.", 45, 35),
                Tuple.Create("WdNisSvc", "Windows Defender ağ denetimi.", 25, 15),
                Tuple.Create("wscsvc", "Windows Güvenlik Merkezi.", 30, 20),
                Tuple.Create("Appinfo", "Uygulama Bilgisi servisi.", 25, 15),
                Tuple.Create("mpssvc", "Windows Güvenlik Duvarı.", 35, 25),
                Tuple.Create("Dnscache", "DNS istemcisi; bağlanılan sitelerin önbelleğini tutar.", 25, 15),
                Tuple.Create("BFE", "Taban Filtre Motoru; güvenlik duvarı kurallarını uygular.", 40, 30),
                Tuple.Create("DiagTrack", "Telemetri servisi.", 15, 10),
                Tuple.Create("WSearch", "Windows Arama; dosya dizini ve arama geçmişi tutar.", 20, 12)
            };
            foreach (var s in list)
            {
                using (var k = Hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + s.Item1))
                {
                    if (k == null) continue;
                    var start = k.GetValue("Start");
                    if (start == null) continue;
                    int mode = Convert.ToInt32(start);
                    var written = Native.KeyTime(k);
                    bool recent = written.HasValue && written > DateTime.Now.AddDays(-14);
                    string state = "?";
                    bool running = true;
                    // bam bir surucudur: ServiceController hem servisleri hem suruculeri okur
                    try
                    {
                        using (var sc = new ServiceController(s.Item1))
                        {
                            state = sc.Status.ToString();
                            running = sc.Status == ServiceControllerStatus.Running;
                        }
                    }
                    catch { }
                    string durum = s.Item1 + ": başlatma=" + mode + ", durum=" + state + (written.HasValue ? " | anahtar son yazılma: " + Fmt.Date(written) : "");
                    if (mode == 4) ctx.AddSys("Servis DEVRE DIŞI: " + s.Item1, s.Item3, s.Item2, null, durum, written);
                    else if (!running && mode <= 2) ctx.AddSys("Servis durdurulmuş: " + s.Item1, s.Item4, s.Item2, null, durum, written);
                    else if (recent && s.Item1 != "bam") ctx.AddSys("Servis ayarı yakın zamanda değişmiş: " + s.Item1, 15, s.Item2 + " (14 gün içinde değişmiş, normal olabilir)", null, durum, written);
                }
            }
        }

        static void CheckFlag(ScanContext ctx, string path, string name, int expected, string title, string text, int score)
        {
            using (var k = Hklm.OpenSubKey(path))
            {
                if (k == null) return;
                var v = k.GetValue(name);
                if (!(v is int)) return;
                if ((int)v != expected) ctx.AddSys(title, score, text, null, name + "=" + v + " (beklenen: " + expected + ")", Native.KeyTime(k));
            }
        }

        static void RegistryFlags(ScanContext ctx)
        {
            const string pf = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
            CheckFlag(ctx, pf, "EnablePrefetcher", 3, "Prefetch ayarı değiştirilmiş (EnablePrefetcher)", "Program çalıştırma kaydı ayarı değiştirilmiş (normal: 2 veya 3).", 40);
            CheckFlag(ctx, pf, "EnableSuperfetch", 3, "Superfetch ayarı değiştirilmiş", "Superfetch/SysMain önbellek ayarı değiştirilmiş.", 25);
            CheckFlag(ctx, @"SOFTWARE\Policies\Microsoft\Windows\PowerShell\ScriptBlockLogging", "EnableScriptBlockLogging", 1, "PowerShell ScriptBlock kaydı KAPALI", "PowerShell komutlarının kaydı tutulmuyor.", 20);
            CheckFlag(ctx, @"SOFTWARE\Policies\Microsoft\Windows Defender", "DisableAntiSpyware", 0, "Windows Defender grup ilkesiyle KAPATILMIŞ", "Antivirüs registry üzerinden devre dışı bırakılmış.", 55);
            CheckFlag(ctx, @"SOFTWARE\Microsoft\Windows Defender\Real-Time Protection", "DisableRealtimeMonitoring", 0, "Defender anlık koruma KAPALI", "Gerçek zamanlı tarama registry üzerinden kapatılmış.", 45);

            foreach (var root in new[] { Hklm, Hkcu })
                using (var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Command Processor"))
                {
                    var ar = k == null ? null : k.GetValue("AutoRun") as string;
                    if (!string.IsNullOrEmpty(ar))
                        ctx.AddSys("CMD AutoRun tanımlı", Regex.IsMatch(ar, @"(?i)taskkill|cmd\.exe.*\/f|cmd\.exe.*kill") ? 50 : 25, "CMD her açıldığında otomatik çalışan komut var; CMD'yi kapatmak için kullanılmış olabilir.", null, ar);
                }

            using (var k = Hkcu.OpenSubKey("Console"))
            {
                if (k != null)
                {
                    var colors = k.GetValue("ScreenColors");
                    if (colors is int && ((int)colors & 0x0F) == (((int)colors & 0xF0) >> 4))
                        ctx.AddSys("CMD yazı rengi arka planla AYNI", 40, "Komut istemine yazılanlar görünmüyor olabilir (renk gizleme).", null, "ScreenColors=" + colors);
                }
            }

            using (var k = Hkcu.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings\ZoneMap\EscDomains"))
            {
                if (k != null && k.SubKeyCount > 0)
                    ctx.AddSys("Yasaklı Siteler listesinde " + k.SubKeyCount + " adres", 25, "Anticheat/takip sitelerini engellemek için kullanılabilir; listeyi elle kontrol et.", null, Fmt.Join(k.GetSubKeyNames(), 5));
            }
        }

        static void DefenderExclusions(ScanContext ctx)
        {
            var kinds = new[] { "Paths", "Processes", "Extensions" };
            foreach (var kind in kinds)
                using (var k = Hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows Defender\Exclusions\" + kind))
                {
                    if (k == null) continue;
                    foreach (var x in k.GetValueNames())
                    {
                        if (string.IsNullOrEmpty(x)) continue;
                        if (kind == "Paths")
                        {
                            string z = Util.Zone(x);
                            bool bad = z == "user" || z == "temp" || Sig.Launcher.IsMatch(x) || Util.Has(x, "mods");
                            ctx.AddSys("Defender dışlama (klasör): " + x, bad ? 45 : 20, "Antivirüs bu klasörü taramıyor; hile dosyaları saklanabilir.");
                        }
                        else if (kind == "Processes") ctx.AddSys("Defender dışlama (program): " + x, 35, "Antivirüs bu programı taramıyor.");
                        else ctx.AddSys("Defender dışlama (uzantı): " + x, 40, "Bu uzantılı dosyalar taranmıyor.");
                    }
                }
        }

        static void Hosts(ScanContext ctx)
        {
            string p = Path.Combine(Util.Windows, @"System32\drivers\etc\hosts");
            if (!File.Exists(p)) return;
            var lines = File.ReadAllLines(p).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("#", StringComparison.Ordinal)).ToList();
            var t = File.GetLastWriteTime(p);
            if (lines.Count > 5 || (t > DateTime.Now.AddDays(-30) && lines.Count > 0))
                ctx.AddSys("hosts dosyası değiştirilmiş", 20, "Özel yönlendirme/engelleme kayıtları var (anticheat atlatma araçları kullanabilir).", null, lines.Count + " özel satır", t);
        }

        static void CleanerTasks(ScanContext ctx)
        {
            var rx = new Regex(@"wevtutil\s+(cl|clear-log)|fsutil\s+usn\s+deletejournal|cipher\s*/w|del\s+/f.*prefetch|Clear-EventLog|Remove-Item.*Prefetch", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var f in Walker.Files(Path.Combine(Util.Windows, @"System32\Tasks"), 8, null, ctx.Token))
            {
                if (f.Size > 262144) continue;
                try
                {
                    if (rx.IsMatch(File.ReadAllText(f.Path)))
                        ctx.AddSys("Zamanlanmış görev iz temizliyor: " + f.Name, 45, "Bu görev log/prefetch/USN temizleme komutu içeriyor.", f.WriteTime, f.Path, f.WriteTime);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public static List<EventRecord> Query(string log, string xpath, int max)
        {
            var res = new List<EventRecord>();
            try
            {
                var q = new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true };
                using (var r = new EventLogReader(q))
                {
                    EventRecord e;
                    while (res.Count < max && (e = r.ReadEvent()) != null) res.Add(e);
                }
            }
            catch (EventLogException) { }
            catch (UnauthorizedAccessException) { }
            return res;
        }

        static string Prop(EventRecord e, int i)
        {
            try { return Convert.ToString(e.Properties[i].Value); }
            catch { return ""; }
        }

        static void Events(ScanContext ctx)
        {
            var cleared = new[]
            {
                Tuple.Create("Security", 1102, "Güvenlik olay günlüğü TEMİZLENMİŞ", 50),
                Tuple.Create("System", 104, "Sistem olay günlüğü TEMİZLENMİŞ", 50),
                Tuple.Create("Application", 3079, "Bir olay günlüğü elle temizlenmiş (3079)", 40)
            };
            foreach (var c in cleared)
                foreach (var e in Query(c.Item1, "*[System[(EventID=" + c.Item2 + ")]]", 3))
                    ctx.AddSys(c.Item3, c.Item4, "Windows olay kaydı silinmiş (Event " + c.Item2 + ").", e.TimeCreated, "", e.TimeCreated);

            // Son 30 gunde elle durdurulan / ayari degistirilen servisler
            var wanted = new[] { "DPS", "PcaSvc", "SysMain", "WinDefend", "Appinfo", "WSearch", "Dnscache", "BFE", "mpssvc", "DiagTrack" };
            var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in wanted)
                try { using (var sc = new ServiceController(w)) display[sc.DisplayName] = w; }
                catch { }
            const string month = "TimeCreated[timediff(@SystemTime) <= 2592000000]";
            var shutdowns = Query("System", "*[System[Provider[@Name='EventLog'] and (EventID=6006) and " + month + "]]", 300).Where(e => e.TimeCreated.HasValue).Select(e => e.TimeCreated.Value).ToList();

            var stops = new Dictionary<string, Tuple<int, DateTime?>>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in Query("System", "*[System[Provider[@Name='Service Control Manager'] and (EventID=7036) and " + month + "]]", 5000))
            {
                string dn = Prop(e, 0), st = Prop(e, 1);
                if (!display.ContainsKey(dn) || !e.TimeCreated.HasValue || !Regex.IsMatch(st, "(?i)stopp|durdu")) continue;
                var t = e.TimeCreated.Value;
                if (shutdowns.Any(d => t >= d.AddMinutes(-4) && t <= d.AddMinutes(1))) continue;
                Tuple<int, DateTime?> cur;
                stops[dn] = stops.TryGetValue(dn, out cur) ? Tuple.Create(cur.Item1 + 1, cur.Item2) : Tuple.Create(1, e.TimeCreated);
            }
            foreach (var kv in stops)
            {
                string svc = display[kv.Key];
                int score = svc == "DPS" || svc == "PcaSvc" || svc == "SysMain" ? 40 : 30;
                ctx.AddSys("Servis ELLE durdurulmuş (son 30 gün): " + kv.Key + " (" + svc + ")", score, "Servis, bilgisayar kapanmadan durdu (" + kv.Value.Item1 + " kez). Tekrar açılmış olsa bile iz kalır.", kv.Value.Item2, "", kv.Value.Item2);
            }
            var cfg = Query("System", "*[System[Provider[@Name='Service Control Manager'] and (EventID=7040) and " + month + "]]", 400)
                .Where(e => display.ContainsKey(Prop(e, 0))).GroupBy(e => Prop(e, 0));
            // Windows kendisi de otomatik <-> elle gecisi yapar; yalnizca devre disi birakma anlamli
            foreach (var g in cfg)
            {
                bool disabled = g.Any(e => Regex.IsMatch(Prop(e, 2), "(?i)disabled|devre d"));
                int score = !disabled ? 10 : display[g.Key] == "DiagTrack" || display[g.Key] == "WSearch" ? 20 : 40;
                ctx.AddSys("Servis başlatma tipi değiştirilmiş: " + g.Key + " (" + g.Count() + " kez)", score, disabled ? "Servis devre dışı bırakılmış; iz bırakmamak için kapatılmış olabilir." : "Servis ayarı değişmiş (Windows güncellemeleri de yapar).", g.First().TimeCreated, Prop(g.First(), 1) + " → " + Prop(g.First(), 2), g.First().TimeCreated);
            }

            // saat degisikligi
            var clock = Query("System", "*[System[Provider[@Name='Microsoft-Windows-Kernel-General'] and (EventID=1) and " + month + "]]", 400);
            foreach (var e in clock)
            {
                try
                {
                    DateTime newT = Convert.ToDateTime(e.Properties[0].Value), oldT = Convert.ToDateTime(e.Properties[1].Value);
                    // neden 1 = bir program/kullanici degistirdi; 2 = uykudan uyanma, 3 = saat dilimi
                    if (e.Properties.Count > 2 && Convert.ToInt32(e.Properties[2].Value) != 1) continue;
                    // saat dilimi / cift isletim sistemi farklari birkac saattir: yalnizca gun olceginde degisiklik
                    if (Math.Abs((newT - oldT).TotalHours) >= 20)
                    {
                        ctx.AddSys("Sistem saati büyük miktarda değiştirilmiş", 35, "Saat değiştirilerek çalıştırma zamanları karıştırılabilir.", e.TimeCreated, Fmt.Date(oldT.ToLocalTime()) + " → " + Fmt.Date(newT.ToLocalTime()), e.TimeCreated);
                        break;
                    }
                }
                catch { }
            }

            // Servis/surucu kurulumu (7045)
            foreach (var e in Query("System", "*[System[(EventID=7045) and " + month + "]]", 200))
            {
                string name = Prop(e, 0), image = Prop(e, 1).Trim('"');
                var hit = Sig.Hit(name + " " + image, false);
                string z = Util.Zone(image);
                if (hit != null) ctx.Add("Servis/surucu kurulumu (7045)", name.ToLowerInvariant(), image, 70, "hile ismiyle servis/sürücü kurulmuş: " + hit.Name, e.TimeCreated, "Bilinmiyor");
                else if (z == "user" || z == "temp") ctx.Add("Servis/surucu kurulumu (7045)", name.ToLowerInvariant(), image, 45, "kullanıcı/temp klasöründen servis/sürücü kurulmuş", e.TimeCreated, "Bilinmiyor");
            }

            // olay gunlugu cok yeni mi
            var install = InstallDate();
            foreach (var log in new[] { "System", "Application" })
            {
                try
                {
                    var info = EventLogSession.GlobalSession.GetLogInformation(log, PathType.LogName);
                    using (var conf = new EventLogConfiguration(log))
                    using (var r = new EventLogReader(new EventLogQuery(log, PathType.LogName)))
                    {
                        var first = r.ReadEvent();
                        double fill = conf.MaximumSizeInBytes > 0 ? (info.FileSize ?? 0) / (double)conf.MaximumSizeInBytes : 1;
                        if (first != null && install.HasValue && install < DateTime.Now.AddDays(-20) && first.TimeCreated > DateTime.Now.AddDays(-5) && fill < 0.8)
                            ctx.AddSys(log + " olay günlüğünün en eski kaydı çok yeni", 50, "Windows uzun süredir kurulu ama günlük dolmadığı halde eski kayıt yok: temizlenmiş olabilir.", first.TimeCreated, "doluluk: %" + (int)(fill * 100));
                    }
                }
                catch (EventLogException) { }
            }
        }

        static void MacroSoftware(ScanContext ctx)
        {
            var pairs = new[]
            {
                Tuple.Create("Logitech G HUB", Path.Combine(Util.LocalAppData, "LGHUB")),
                Tuple.Create("Razer Synapse", Path.Combine(Util.LocalAppData, "Razer")),
                Tuple.Create("Bloody7", Path.Combine(Util.AppData, "Bloody7")),
                Tuple.Create("SteelSeries", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SteelSeries"))
            };
            foreach (var p in pairs)
                if (Directory.Exists(p.Item2))
                    ctx.AddSys("Fare/klavye yazılımı: " + p.Item1, 15, "Makro/autoclick profili tanımlanmış olabilir (profil içeriği okunmaz, elle kontrol et).", Directory.GetLastWriteTime(p.Item2));
        }
    }
}
