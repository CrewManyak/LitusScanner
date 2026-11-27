using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LitusScanner
{
    public class ToolRow
    {
        // arayuz baglamasi (siralama dahil) ozellik ister
        public string[] Cells { get; set; }
        public bool Flag { get; set; }
        public string Path { get; set; }
        public DateTime? Time { get; set; }
    }

    public class ToolDef
    {
        public string Id, Title, Description, Icon;
        public string[] Columns;
        public double[] Widths;
        public Func<CancellationToken, List<ToolRow>> Load;
        // metin girisi isteyen araclar
        public Func<string, CancellationToken, List<ToolRow>> Search;
        public string Hint = "";
    }

    // SS ARACLARI: kontrol eden kisinin elle bakmasi icin tablolar. Hepsi yalnizca okur.
    public static class Tools
    {
        public static readonly List<ToolDef> All = new List<ToolDef>
        {
            Def("zaman", "Zaman çizelgesi", "Açılış, çalıştırma, silme, indirme ve USB olayları tek listede", "", Timeline, "Zaman:150", "Olay:170", "Ayrıntı:520"),
            Def("silinen", "Silinen / adı değişen", "Son 14 günde silinen veya adı değiştirilen jar, exe, zip (NTFS günlüğü)", "", DeletedFiles, "Zaman:150", "İşlem:120", "Dosya:300", "Yeni ad:260", "Sürücü:60"),
            Def("prefetch", "Prefetch görüntüleyici", "Çalıştırılan programlar ve son çalışma saatleri", "", Prefetch, "Son çalışma:150", "Program:200", "Önceki çalışmalar:230", "Yol:420"),
            Def("bam", "BAM görüntüleyici", "Windows'un tuttuğu son çalıştırma zamanları", "", Bam, "Zaman:150", "Program:200", "Durum:80", "Yayıncı:170", "Yol:420"),
            Def("islemler", "Çalışan işlemler", "Şu an açık programlar, imzaları ve başlangıç saatleri", "", Processes, "Program:180", "PID:60", "Başlangıç:150", "Yayıncı:190", "Yol:420"),
            Def("java", "Java / JVM inceleyici", "Java parametreleri, agentlar ve yüklü DLL'ler", "", Java, "PID:60", "Tür:110", "Değer:560", "Yayıncı:190"),
            Def("indirme", "İndirme geçmişi", "Tarayıcılardan indirilen dosyalar ve kaynak adresleri", "", Downloads, "Zaman:150", "Dosya:230", "Durum:80", "Kaynak:520"),
            Def("dns", "DNS önbelleği", "Son bağlanılan alan adları, hile siteleri işaretli", "", Dns, "Alan adı:420", "Eşleşme:240"),
            Def("modlar", "Mod envanteri", "Tüm mod klasörlerindeki dosyalar, tarih ve indirme kaynağı", "", Mods, "Mod:260", "Boyut:80", "Değiştirilme:150", "Kaynak:260", "Klasör:380"),
            Def("cop", "Geri dönüşüm kutusu", "Silinme zamanları ve özgün yollar", "", Recycle, "Silinme:150", "Dosya:220", "Durum:130", "Özgün yol:460"),
            Def("recent", "Son açılanlar", "Recent kısayollarının gösterdiği dosyalar", "", Recent, "Zaman:150", "Ad:240", "Durum:80", "Hedef:480"),
            Def("usb", "USB geçmişi", "Bilgisayara takılmış USB depolama aygıtları", "", Usb, "Son görülme:150", "Aygıt:360", "Seri:280"),
            Def("servis", "Servis durumu", "İz tutan Windows servisleri açık mı, yeniden başlatılmış mı", "", Services, "Servis:120", "Durum:100", "Başlatma:110", "Yeniden başladı:150", "Açıklama:360"),
            Def("userassist", "UserAssist görüntüleyici", "Gezginden açılan programlar, kaç kez ve en son ne zaman", "", UserAssist, "Son çalıştırma:150", "Program:220", "Sayı:60", "Yol:520"),
            Def("makro", "Makro kontrolü", "Logitech, Razer, Bloody, X-Mouse ve AutoHotkey makroları", "", Macro, "Değiştirilme:150", "Yazılım:180", "Makro:220", "Dosya:460"),
            Def("hesap", "Hesap adları", "Launcher'larda ve loglarda görülen Minecraft adları", "", Account_, "Son görülme:150", "Hesap:200", "Kaynak:260"),
            Def("ortam", "Ortam kontrolü", "Sanal makine, ağ geçidi, etkin nokta, açılış ve kurulum zamanı", "", Environment_Rows, "Kontrol:200", "Değer:330", "Not:520"),
            Def("sistem32", "İmzasız sistem dosyaları", "System32, SysWOW64 ve Temp içindeki imzasız programlar", "", SystemUnsigned, "Oluşturma:150", "Dosya:240", "Klasör:520"),
            Def("hardlink", "Hard link bulucu", "Birden fazla adı olan jar, exe ve dll dosyaları", "", HardLink, "Dosya:240", "Ad sayısı:80", "Bütün adlar:700"),
            Input("dize", "Dize arama", "Yazdığın dizeleri açık Java belleğinde ve mod jar'larında arar", "", FindStrings, "virgülle ayır: killaura, ornekclient", "Dize:200", "Nerede:150", "Ayrıntı:600")
        };

        // yetkili icin "bu tabloda neye bakmaliyim"
        public static string Help(string id)
        {
            switch (id)
            {
                case "zaman": return "SS'in istendiği saatten SONRA silinen, kapatılan veya takılan her şeye bak. En üstteki satır en yenisidir.";
                case "silinen": return "SS öncesi dakikalarda silinen veya adı değiştirilen jar/exe en önemli işarettir. 'ADI DEĞİŞTİ' satırlarında eski adı oku.";
                case "prefetch": return "Oyun oturumu sırasında çalışmış tanımadığın programlara ve 'cikarilmis surucu' yollarına bak.";
                case "bam": return "'Yok' yazan ama yakın zamanda çalışmış programlar silinmiş demektir. İmzasız olanları sor.";
                case "islemler": return "Kırmızı satırlar: hile adıyla eşleşen veya kullanıcı klasöründen çalışan imzasız programlar.";
                case "java": return "'-javaagent', '-agentpath' parametrelerine ve oyun klasörü dışından yüklenen imzasız DLL'lere bak.";
                case "indirme": return "Hile sitesi adresleri kırmızıdır. 'Yok' olan indirmelerin ne zaman silindiğini 'Silinen' aracından kontrol et.";
                case "dns": return "Hile sitesi eşleşmesi yalnızca o adresin sorgulandığını gösterir; tek başına kullanım kanıtı değildir.";
                case "modlar": return "SS'ten hemen önce değişmiş modlara ve indirme kaynağı Discord / dosya paylaşım sitesi olanlara bak. Çift tıkla, sonra Dosya analizi'nde aç.";
                case "cop": return "Silinme zamanı SS'e yakın olanları geri yükletip analiz et.";
                case "recent": return "'Yok' olan hedefler silinmiş veya USB'den açılmış olabilir.";
                case "usb": return "SS sırasında veya hemen önce takılan/çıkarılan aygıtları sor.";
                case "servis": return "Devre dışı veya yeniden başlatılmış kayıt servisleri iz silme işareti olabilir.";
                case "userassist": return "Sayısı yüksek tanımadık programlar düzenli kullanılıyor demektir.";
                case "makro": return "Kırmızı makroyu yazılımdan açtır: tıklama aralığı ve bağlı tuş. Fare belleğindeki makrolar burada görünmez.";
                case "hesap": return "Ban geçmişi olan bir hesap adı var mı karşılaştır. Loglarda görülen ad o bilgisayarda oynanmış demektir.";
                case "ortam": return "Sanal makine veya yeni açılmış bilgisayar, asıl izlerin burada olmayabileceğini gösterir.";
                case "sistem32": return "System32'de yeni eklenmiş imzasız dosya olağan değildir; Temp'tekiler çoğunlukla kurulum artığıdır.";
                case "hardlink": return "Zararsız görünen bir adın arkasında başka adla duran aynı dosya olup olmadığına bak.";
                case "dize": return "Örnek: istemci adı, modül adı, ayar cümlesi. Boşluklu yazım farklıdır ('anchor macro' ile 'anchormacro').";
                default: return "";
            }
        }

        static ToolDef Input(string id, string title, string description, string icon, Func<string, CancellationToken, List<ToolRow>> search, string hint, params string[] columns)
        {
            var d = Def(id, title, description, icon, null, columns);
            d.Search = search;
            d.Hint = hint;
            return d;
        }

        static List<ToolRow> UserAssist(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            using (var k = SystemScan.Hkcu.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist"))
            {
                if (k == null) return rows;
                foreach (var g in k.GetSubKeyNames())
                    using (var ck = k.OpenSubKey(g + @"\Count"))
                    {
                        if (ck == null) continue;
                        foreach (var vn in ck.GetValueNames())
                        {
                            token.ThrowIfCancellationRequested();
                            var b = ck.GetValue(vn) as byte[];
                            if (b == null || b.Length < 68) continue;
                            string name = HistoryScan.Rot13(vn);
                            if (name.StartsWith("UEME_", StringComparison.Ordinal)) continue;
                            var t = Native.FileTime(BitConverter.ToInt64(b, 60));
                            string leaf = Util.Leaf(name);
                            rows.Add(Row(t, name.Length > 2 && name[1] == ':' ? name : "", Suspicious(leaf), Fmt.Date(t), leaf, BitConverter.ToUInt32(b, 4).ToString(), name));
                        }
                    }
            }
            return Newest(rows);
        }

        static List<ToolRow> Macro(CancellationToken token)
        {
            return Macros.Scan(token).Select(m => Row(m.Changed, m.File, m.Clicky, Fmt.Date(m.Changed), m.Software, m.Name, m.File)).ToList();
        }

        static List<ToolRow> Account_(CancellationToken token)
        {
            return Accounts.Find(token).Select(a => Row(a.LastSeen, "", false, Fmt.Date(a.LastSeen), a.Name, a.Source)).ToList();
        }

        static List<ToolRow> Environment_Rows(CancellationToken token)
        {
            var rows = Environment_.Checks().Select(c => Row(null, "", c.Score >= 20, c.Name, c.Value, c.Note)).ToList();
            foreach (var s in Environment_.RestartedServices())
                rows.Add(Row(s.Item2, "", true, "Yeniden başlayan servis", s.Item1 + "  " + Fmt.Date(s.Item2), "Bilgisayar açıldıktan sonra tekrar başlamış."));
            return rows;
        }

        static List<ToolRow> SystemUnsigned(CancellationToken token)
        {
            var files = SystemFiles.Unsigned(token, null);
            try
            {
                files.AddRange(new DirectoryInfo(System.IO.Path.GetTempPath()).GetFiles()
                    .Where(f => Regex.IsMatch(f.Extension, @"(?i)^\.(exe|dll|sys|scr)$") && !Util.Signed(f.FullName)).Take(500));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return files.OrderByDescending(f => f.CreationTime)
                .Select(f => Row(f.CreationTime, f.FullName, Suspicious(f.Name) || (f.CreationTime > DateTime.Now.AddDays(-30) && !Util.Has(f.FullName, @"\Temp\")), Fmt.Date(f.CreationTime), f.Name, f.DirectoryName)).ToList();
        }

        static List<ToolRow> HardLink(CancellationToken token)
        {
            return HardLinks.Find(token).Select(n =>
            {
                var leaves = n.Select(Util.Leaf).ToList();
                return Row(null, n[0], leaves.Any(Suspicious), leaves[0], n.Count.ToString(), string.Join("   |   ", n));
            }).OrderByDescending(r => r.Flag).ToList();
        }

        static List<ToolRow> FindStrings(string input, CancellationToken token)
        {
            var words = CustomSearch.Parse(input);
            if (words.Count == 0) throw new ArgumentException("En az 3 harfli bir dize yaz.");
            var automaton = new ByteAutomaton(true);
            var ids = new List<string>();
            foreach (var w in words)
            {
                automaton.Add(Encoding.UTF8.GetBytes(w));
                ids.Add(w);
                automaton.Add(Encoding.Unicode.GetBytes(w));
                ids.Add(w);
            }
            automaton.Build();
            var rows = new List<ToolRow>();
            var latin = Encoding.GetEncoding(28591);
            Native.EnableDebugPrivilege();
            foreach (var p in ProcessScan.List().Where(x => x.IsJava))
            {
                var found = new Dictionary<string, string>();
                bool ok = Memory.ForEachChunk(token, p.Id, 12L << 30, (data, length) => automaton.Scan(data, length, (id, start) =>
                {
                    string w = ids[id];
                    if (found.ContainsKey(w)) return;
                    int a = start, e = start;
                    while (a > 0 && start - a < 60 && data[a - 1] >= 32 && data[a - 1] < 127) a--;
                    while (e < length && e - start < 100 && data[e] >= 32 && data[e] < 127) e++;
                    found[w] = latin.GetString(data, a, e - a);
                }));
                if (!ok) rows.Add(Row(null, "", false, "-", "Java PID " + p.Id, "Bellek okunamadı (yönetici gerekli olabilir)."));
                foreach (var f in found) rows.Add(Row(null, "", true, f.Key, "Bellek PID " + p.Id, f.Value));
            }
            var ctx = new ScanContext(new ScanOptions(), token);
            foreach (var p in ProcessScan.List().Where(x => x.IsJava))
            {
                var gd = Regex.Match(p.CommandLine ?? "", "--gameDir\\s+(?:\"([^\"]+)\"|(\\S+))");
                if (gd.Success) ctx.GameDirs[gd.Groups[1].Success ? gd.Groups[1].Value : gd.Groups[2].Value] = true;
            }
            foreach (var dir in ModScan.FindModDirs(ctx))
                foreach (var f in Walker.Files(dir, 2, null, token).Where(f => f.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && !f.CloudOnly))
                {
                    try
                    {
                        using (var fs = Util.Open(f.Path))
                        using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                        {
                            var found = new Dictionary<string, string>();
                            foreach (var e in zip.Entries)
                            {
                                token.ThrowIfCancellationRequested();
                                if (e.Length > 3145728) continue;
                                using (var s = e.Open())
                                using (var ms = new MemoryStream())
                                {
                                    s.CopyTo(ms);
                                    var data = ms.ToArray();
                                    automaton.Scan(data, data.Length, (id, start) => { if (!found.ContainsKey(ids[id])) found[ids[id]] = e.FullName; });
                                    var name = Encoding.UTF8.GetBytes(e.FullName);
                                    automaton.Scan(name, name.Length, (id, start) => { if (!found.ContainsKey(ids[id])) found[ids[id]] = e.FullName; });
                                }
                            }
                            foreach (var x in found) rows.Add(Row(f.WriteTime, f.Path, true, x.Key, "Mod jar", f.Name + "  ›  " + x.Value));
                        }
                    }
                    catch (InvalidDataException) { }
                    catch (IOException) { }
                }
            return rows;
        }

        static ToolDef Def(string id, string title, string description, string icon, Func<CancellationToken, List<ToolRow>> load, params string[] columns)
        {
            return new ToolDef
            {
                Id = id, Title = title, Description = description, Icon = icon, Load = load,
                Columns = columns.Select(c => c.Split(':')[0]).ToArray(),
                Widths = columns.Select(c => double.Parse(c.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture)).ToArray()
            };
        }

        static ToolRow Row(DateTime? time, string path, bool flag, params string[] cells)
        {
            return new ToolRow { Time = time, Path = path ?? "", Flag = flag, Cells = cells };
        }

        static bool Suspicious(string name)
        {
            return Sig.Hit(Util.Leaf(name), false) != null;
        }

        static string Publisher(string path)
        {
            try { return File.Exists(path) ? Trust.Publisher(path) : ""; }
            catch (ArgumentException) { return ""; }
        }

        static List<ToolRow> Newest(List<ToolRow> rows)
        {
            return rows.OrderByDescending(r => r.Time ?? DateTime.MinValue).ToList();
        }

        static readonly Regex CodeFile = new Regex(@"\.(exe|jar|dll|zip|rar|7z|bat|cmd|ps1|vbs|scr|pf)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        static List<ToolRow> DeletedFiles(CancellationToken token)
        {
            return Newest(UsnScan.Changes(token, TimeSpan.FromDays(14), n => CodeFile.IsMatch(n))
                .Select(c => Row(c.Time, "", Suspicious(c.Name) || (c.NewName != null && Suspicious(c.NewName)),
                    Fmt.Date(c.Time), c.NewName == null ? "SİLİNDİ" : "ADI DEĞİŞTİ", c.Name, c.NewName ?? "", c.Drive)).ToList()).Take(5000).ToList();
        }

        static string[] PrefetchFiles()
        {
            try { return Directory.GetFiles(Path.Combine(Util.Windows, "Prefetch"), "*.pf"); }
            catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException("Bu araç yönetici izni ister."); }
        }

        static List<ToolRow> Prefetch(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            foreach (var f in PrefetchFiles())
            {
                token.ThrowIfCancellationRequested();
                var pf = HistoryScan.ReadPrefetch(f);
                string exe = pf.Exe.Length > 0 ? pf.Exe : Util.BaseName(f).Split('-')[0];
                var runs = pf.Runs.OrderByDescending(x => x).ToList();
                var last = runs.Count > 0 ? runs[0] : File.GetLastWriteTime(f);
                string full = pf.Paths.FirstOrDefault(s => s.EndsWith("\\" + exe, StringComparison.OrdinalIgnoreCase));
                bool removed = false;
                string path = full == null ? "" : HistoryScan.ResolveVolume(full, out removed);
                rows.Add(Row(last, path, Suspicious(exe) || removed, Fmt.Date(last), exe, string.Join("  ", runs.Skip(1).Take(3).Select(x => x.ToString("dd.MM HH:mm"))), path));
            }
            return Newest(rows);
        }

        static List<ToolRow> Bam(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            foreach (var root in new[] { @"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings", @"SYSTEM\CurrentControlSet\Services\bam\UserSettings" })
                using (var k = SystemScan.Hklm.OpenSubKey(root))
                {
                    if (k == null) continue;
                    foreach (var sid in k.GetSubKeyNames())
                        using (var sk = k.OpenSubKey(sid))
                            foreach (var vn in sk.GetValueNames())
                            {
                                token.ThrowIfCancellationRequested();
                                if (!Regex.IsMatch(vn, @"^\\Device\\|^[A-Za-z]:\\")) continue;
                                var b = sk.GetValue(vn) as byte[];
                                DateTime? t = b != null && b.Length >= 8 ? Native.FileTime(BitConverter.ToInt64(b, 0)) : null;
                                string path = Util.ResolveDevice(vn);
                                bool exists, removed;
                                Util.PathInfo(path, out exists, out removed);
                                string leaf = Util.Leaf(path);
                                rows.Add(Row(t, path, Suspicious(leaf) || (!exists && Util.Zone(path) == "user"), Fmt.Date(t), leaf, exists ? "Duruyor" : "Yok", exists && Util.Zone(path) != "system" ? Publisher(path) : "", path));
                            }
                }
            return Newest(rows);
        }

        static List<ToolRow> Processes(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            foreach (var p in ProcessScan.List())
            {
                token.ThrowIfCancellationRequested();
                string path = p.Path ?? "";
                bool outside = path.Length > 0 && !Util.Starts(path, Util.Windows + "\\");
                string pub = outside ? Publisher(path) : "";
                string zone = Util.Zone(path);
                bool flag = Suspicious(p.Name) || (outside && pub.Length == 0 && (zone == "user" || zone == "temp" || zone == "shared"));
                rows.Add(Row(p.Started, path, flag, p.Name, p.Id.ToString(), Fmt.Date(p.Started), outside ? (pub.Length > 0 ? pub : "imzasız") : "Windows", path));
            }
            return rows.OrderByDescending(r => r.Flag).ThenByDescending(r => r.Time ?? DateTime.MinValue).ToList();
        }

        static List<ToolRow> Java(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            foreach (var p in ProcessScan.List().Where(x => x.IsJava))
            {
                string pid = p.Id.ToString();
                rows.Add(Row(p.Started, p.Path, false, pid, "Program", p.Path + "   (başladı " + Fmt.Date(p.Started) + ")", Publisher(p.Path)));
                foreach (Match m in Regex.Matches(p.CommandLine ?? "", "\"[^\"]*\"|\\S+"))
                {
                    string a = m.Value.Trim('"');
                    // oturum anahtari gibi gizli degerler ekrana/rapora yazilmaz
                    if (!Regex.IsMatch(a, @"^-(javaagent|agentpath|agentlib|Xbootclasspath|noverify|Xverify|Djdk\.attach|Dfabric\.addMods|Dfabric|Djava\.library\.path|XX:\+EnableDynamicAgentLoading)")) continue;
                    rows.Add(Row(null, "", Regex.IsMatch(a, "^-(javaagent|agentpath|noverify|Xverify|Xbootclasspath)"), pid, "Parametre", a, ""));
                }
                try
                {
                    using (var proc = Process.GetProcessById(p.Id))
                        foreach (ProcessModule mod in proc.Modules)
                        {
                            token.ThrowIfCancellationRequested();
                            string mp = mod.FileName;
                            if (Util.SysPath(mp)) continue;
                            string pub = Publisher(mp);
                            string zone = Util.Zone(mp);
                            rows.Add(Row(null, mp, pub.Length == 0 && (zone == "user" || zone == "temp" || zone == "shared"), pid, "DLL", mp, pub.Length > 0 ? pub : "imzasız"));
                        }
                }
                catch (System.ComponentModel.Win32Exception ex) { rows.Add(Row(null, "", false, pid, "Hata", "Modüller okunamadı: " + ex.Message, "")); }
            }
            return rows;
        }

        static List<ToolRow> Downloads(CancellationToken token)
        {
            return Newest(Browser.History(token).Select(d =>
            {
                bool exists = File.Exists(d.Target);
                bool flag = Sig.CheatSite(d.Url + " " + d.Page).Length > 0 || Suspicious(d.Target);
                return Row(d.Time, d.Target, flag, Fmt.Date(d.Time), Util.Leaf(d.Target), exists ? "Duruyor" : "Yok", d.Browser + ": " + d.Url);
            }).ToList());
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DnsEntry { public IntPtr Next; public IntPtr Name; public ushort Type; public ushort Length; public uint Flags; }
        [DllImport("dnsapi.dll")] static extern int DnsGetCacheDataTable(out IntPtr table);

        static List<ToolRow> Dns(CancellationToken token)
        {
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            IntPtr p;
            DnsGetCacheDataTable(out p);
            for (int i = 0; p != IntPtr.Zero && i < 20000; i++)
            {
                var e = (DnsEntry)Marshal.PtrToStructure(p, typeof(DnsEntry));
                string n = Marshal.PtrToStringUni(e.Name);
                if (!string.IsNullOrEmpty(n)) names.Add(n);
                p = e.Next;
            }
            return names.Select(n =>
            {
                string site = Sig.CheatSite(n);
                return Row(null, "", site.Length > 0, n, site);
            }).OrderByDescending(r => r.Flag).ToList();
        }

        static List<ToolRow> Mods(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            var ctx = new ScanContext(new ScanOptions(), token);
            foreach (var p in ProcessScan.List().Where(x => x.IsJava))
            {
                var gd = Regex.Match(p.CommandLine ?? "", "--gameDir\\s+(?:\"([^\"]+)\"|(\\S+))");
                if (gd.Success) ctx.GameDirs[gd.Groups[1].Success ? gd.Groups[1].Value : gd.Groups[2].Value] = true;
            }
            foreach (var dir in ModScan.FindModDirs(ctx))
                foreach (var f in Walker.Files(dir, 2, null, token))
                {
                    string src = f.CloudOnly ? "" : Util.DownloadSource(f.Path).Replace("NEREDEN INDIRILDI: ", "");
                    rows.Add(Row(f.WriteTime, f.Path, Suspicious(f.Name) || Sig.CheatSite(src).Length > 0, f.Name, (f.Size >> 10).ToString("N0") + " KB", Fmt.Date(f.WriteTime), src, dir));
                }
            return Newest(rows);
        }

        static List<ToolRow> Recycle(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            foreach (var d in Util.Drives)
                foreach (var e in HistoryScan.RecycleEntries(d))
                    rows.Add(Row(e.Time, e.Original, Suspicious(e.Original), Fmt.Date(e.Time), Util.Leaf(e.Original), e.StillInBin ? "Kutuda" : "Kutudan silinmiş", e.Original));
            return Newest(rows);
        }

        static List<ToolRow> Recent(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            string dir = Path.Combine(Util.AppData, @"Microsoft\Windows\Recent");
            if (!Directory.Exists(dir)) return rows;
            foreach (var l in Directory.GetFiles(dir, "*.lnk"))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string target = HistoryScan.LnkTarget(File.ReadAllBytes(l));
                    var t = File.GetLastWriteTime(l);
                    bool exists = target.Length > 0 && (File.Exists(target) || Directory.Exists(target));
                    rows.Add(Row(t, target, Suspicious(target.Length > 0 ? target : l), Fmt.Date(t), Util.BaseName(l), target.Length == 0 ? "?" : exists ? "Duruyor" : "Yok", target));
                }
                catch (IOException) { }
            }
            return Newest(rows);
        }

        static List<ToolRow> Usb(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            using (var k = SystemScan.Hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USBSTOR"))
            {
                if (k == null) return rows;
                foreach (var dev in k.GetSubKeyNames())
                    using (var d = k.OpenSubKey(dev))
                        foreach (var inst in d.GetSubKeyNames())
                            using (var i = d.OpenSubKey(inst))
                            {
                                if (i == null) continue;
                                var last = Native.KeyTime(i);
                                rows.Add(Row(last, "", last > DateTime.Now.AddDays(-1), Fmt.Date(last), Convert.ToString(i.GetValue("FriendlyName", dev)), inst));
                            }
            }
            return Newest(rows);
        }

        static List<ToolRow> Services(CancellationToken token)
        {
            var list = new[]
            {
                "SysMain|Prefetch verisi", "PcaSvc|Program uyumluluk kayıtları", "DPS|Tanılama kayıtları", "EventLog|Olay günlüğü", "bam|Son çalıştırma zamanları",
                "Appinfo|Uygulama bilgisi", "WSearch|Dosya dizini", "Dnscache|DNS önbelleği", "WinDefend|Antivirüs", "mpssvc|Güvenlik duvarı", "DiagTrack|Telemetri", "Schedule|Görev zamanlayıcı"
            };
            var rows = new List<ToolRow>();
            var restarted = Environment_.RestartedServices().ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                var parts = item.Split('|');
                string state = "Yok", start = "";
                try { using (var sc = new ServiceController(parts[0])) state = sc.Status == ServiceControllerStatus.Running ? "Çalışıyor" : sc.Status == ServiceControllerStatus.Stopped ? "Durdu" : "Beklemede"; }
                catch (InvalidOperationException) { }
                using (var k = SystemScan.Hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + parts[0]))
                {
                    var v = k == null ? null : k.GetValue("Start");
                    if (v != null) start = new[] { "Önyükleme", "Sistem", "Otomatik", "Elle", "DEVRE DIŞI" }[Math.Min(4, Convert.ToInt32(v))];
                }
                DateTime again;
                bool re = restarted.TryGetValue(parts[0], out again);
                rows.Add(Row(null, "", re || start == "DEVRE DIŞI" || (state != "Çalışıyor" && start == "Otomatik"), parts[0], state, start, re ? Fmt.Date(again) : "Hayır", parts[1]));
            }
            return rows;
        }

        // Her kaynak ayri denenir: yetki gerektiren biri digerlerini engellemez
        static List<ToolRow> Timeline(CancellationToken token)
        {
            var rows = new List<ToolRow>();
            var since = DateTime.Now.AddDays(-3);
            Action<DateTime?, string, string, bool> add = (t, kind, detail, flag) =>
            {
                if (t.HasValue && t >= since) rows.Add(Row(t, "", flag, Fmt.Date(t), kind, detail));
            };
            Action<Action> source = a =>
            {
                try { a(); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { rows.Add(Row(DateTime.Now, "", false, "-", "Kaynak okunamadı", ex.Message)); }
            };
            add(DateTime.Now - TimeSpan.FromMilliseconds(Native.TickCount()), "BİLGİSAYAR AÇILDI", "", false);
            source(() =>
            {
                foreach (var p in ProcessScan.List().Where(x => x.Path.Length > 0 && !Util.Starts(x.Path, Util.Windows + "\\")))
                    add(p.Started, p.IsJava ? "JAVA BAŞLADI" : "Program başladı (açık)", p.Path, Suspicious(p.Name));
            });
            source(() => { foreach (var r in Prefetch(token)) add(r.Time, "Çalıştırıldı (Prefetch)", r.Cells[1] + "  " + r.Cells[3], r.Flag); });
            source(() => { foreach (var r in Bam(token).Where(x => Util.Zone(x.Path) != "system")) add(r.Time, "Çalıştırıldı (BAM)", r.Path, r.Flag); });
            source(() =>
            {
                foreach (var c in UsnScan.Changes(token, TimeSpan.FromDays(3), n => CodeFile.IsMatch(n) && !n.EndsWith(".pf", StringComparison.OrdinalIgnoreCase) && !n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                    add(c.Time, c.NewName == null ? "Dosya silindi" : "Dosya adı değişti", c.Name + (c.NewName == null ? "" : "  →  " + c.NewName), Suspicious(c.Name));
            });
            source(() => { foreach (var r in Recycle(token)) add(r.Time, "Çöp kutusuna atıldı", r.Path, r.Flag); });
            source(() => { foreach (var r in Downloads(token)) add(r.Time, "İndirildi", r.Cells[1] + "  ←  " + r.Cells[3], r.Flag); });
            source(() => { foreach (var r in Usb(token)) add(r.Time, "USB aygıtı", r.Cells[1], false); });
            source(() =>
            {
                foreach (var e in SystemScan.Query("System", "*[System[(EventID=104)]]", 5)) add(e.TimeCreated, "OLAY GÜNLÜĞÜ TEMİZLENDİ", "System", true);
            });
            return Newest(rows).Take(5000).ToList();
        }
    }

    // Tek bir dosyayi butun analizlerden gecirir
    public static class FileAnalyzer
    {
        public static string Analyze(string path, bool online, CancellationToken token)
        {
            var fi = new FileInfo(Native.Long(path));
            var sb = new StringBuilder();
            sb.AppendLine(fi.Name).AppendLine(path).AppendLine();
            sb.AppendLine("Boyut: " + fi.Length.ToString("N0") + " bayt");
            sb.AppendLine("Oluşturma: " + Fmt.Date(fi.CreationTime) + "    Değiştirme: " + Fmt.Date(fi.LastWriteTime));
            string magic = Util.Magic(path);
            sb.AppendLine("Gerçek tür: " + (magic == "MZ" ? "Windows programı / DLL" : magic == "PK" ? "ZIP / JAR arşivi" : "diğer") + "    Uzantı: " + fi.Extension);
            string pub = magic == "MZ" ? Trust.Publisher(path) : "";
            if (magic == "MZ") sb.AppendLine("İmza: " + (pub.Length > 0 ? pub : "YOK"));
            if (fi.Length < 1L << 30)
            {
                sb.AppendLine("SHA1: " + Util.Sha1(path));
                sb.AppendLine("SHA256: " + Util.Sha256(path));
            }
            if (fi.Length > 0) sb.AppendLine("Entropi: " + ContentScan.Entropy(Util.ReadBytes(path, 8388608)).ToString("0.00") + "  (7.4 üstü: sıkıştırılmış/şifreli olabilir)");
            string src = Util.DownloadSource(path);
            sb.AppendLine(src.Length > 0 ? src : "İndirme kaynağı bilgisi yok.");
            foreach (var s in Native.Streams(path)) sb.AppendLine("Ek veri akışı: " + s.Key + " (" + s.Value + " bayt)");

            var ctx = new ScanContext(new ScanOptions { OnlineCheck = online }, token);
            var item = new MergedItem();
            var findings = new List<Finding>();
            ctx.FindingAdded += f => { lock (findings) findings.Add(f); };
            var list = new List<string> { path };
            var hit = Sig.Hit(fi.Name, true);
            if (hit != null) ctx.Add("Dosya adi", fi.Name.ToLowerInvariant(), path, Sig.Score(hit, true), "isim eslesmesi: " + hit.Name, fi.LastWriteTime, "Evet");
            string csite = Sig.CheatSite(src);
            if (csite.Length > 0) ctx.Add("Indirme kaynagi", fi.Name.ToLowerInvariant(), path, 100, "KESIN: hile sitesinden indirilmis (" + csite + ")", fi.LastWriteTime, "Evet");
            if (magic == "PK")
            {
                ModScan.AnalyzeFile(ctx, path);
                ContentScan.Jars(ctx, list);
            }
            else if (magic == "MZ") ContentScan.Binaries(ctx, list);
            else ContentScan.Configs(ctx, list);
            foreach (var f in findings) item.Absorb(f);

            sb.AppendLine().AppendLine("──────── SONUÇ ────────");
            foreach (var n in ctx.Notes) sb.AppendLine(n);
            if (findings.Count == 0) sb.AppendLine("Hile izi bulunmadı. (Kesin temiz olduğu anlamına gelmez.)");
            else
            {
                sb.AppendLine("Hile olasılığı: %" + item.Skor);
                foreach (var f in findings)
                    sb.AppendLine().AppendLine("[" + f.Kaynak + "] %" + f.Skor).AppendLine(f.Not.Replace(" ;; ", "\n   - ").Replace("; ", "\n• ").Replace(" | ", "\n• "));
            }
            return sb.ToString();
        }
    }
}
