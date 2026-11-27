using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace LitusScanner
{
    public enum ScanMode { Hizli, Derin, Ayrintili }

    // Tek bir kaynaktan gelen ham iz (orijinal motordaki Add-F karsiligi)
    public class Finding
    {
        public string Kaynak = "";
        public string Ad = "";
        public string Yol = "";
        public int Skor;
        public DateTime? Son;
        public DateTime? Ilk;
        public string Var = "Bilinmiyor";
        public DateTime? Silinme;
        public string Not = "";
        public bool Benign;
        public int Strength;
        public bool Trusted;
        // 2 = su an calisiyor, 1 = acik oyunun mod klasorunde, 0 = gecmis iz
        public int Live;
    }

    // Sistem / bypass uyarisi (orijinal motordaki Add-Sys karsiligi)
    public class SysIssue
    {
        public string Baslik = "";
        public int Skor;
        public string Aciklama = "";
        public DateTime? Zaman;
        public string Durum = "";
        public DateTime? Degisim;
    }

    public class ScanOptions
    {
        public ScanMode Mode = ScanMode.Hizli;
        public bool OnlineCheck = true;
        public bool MemoryScan = true;
        public string PlayerName = "";
        public List<string> Custom = new List<string>();
    }

    public class ScanContext
    {
        public readonly ScanOptions Options;
        public readonly CancellationToken Token;
        public readonly List<Finding> Findings = new List<Finding>();
        public readonly List<SysIssue> Issues = new List<SysIssue>();
        public readonly List<string> Notes = new List<string>();
        public readonly List<string> Usb = new List<string>();
        public readonly ConcurrentDictionary<string, bool> GameDirs = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // dosya gezme asamasinin sonraki asamalara biraktigi adaylar
        public readonly ConcurrentDictionary<string, bool> JarCandidates = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, bool> BinCandidates = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, bool> CfgCandidates = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, bool> LogCandidates = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, bool> ModDirs = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public event Action<Finding> FindingAdded;
        public event Action<SysIssue> IssueAdded;
        public event Action<string> LogLine;
        public event Action<double, string, string> ProgressChanged;

        public long FilesSeen;
        public bool JavaRunning;
        public DateTime? JavaStart;
        public readonly DateTime Started = DateTime.Now;
        public readonly List<Account> Accounts = new List<Account>();
        // acik programlarin yollari ve Java komut satirlari ("su an calisiyor" etiketi icin)
        public readonly ConcurrentDictionary<string, bool> RunningPaths = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public string JavaCommandLines = "";

        int LiveLevel(Finding f)
        {
            string k = f.Kaynak;
            if (Regex.IsMatch(k, "Bellek|Enjeksiyon|Java komut|Calisan process|Overlay|modul disi|Java modulu", RegexOptions.IgnoreCase) && k.IndexOf("Servis bellegi", StringComparison.Ordinal) < 0) return 2;
            string p = f.Yol ?? "";
            if (p.Length < 4 || p[1] != ':') return 0;
            if (RunningPaths.ContainsKey(p) || JavaCommandLines.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0) return 2;
            if (!JavaRunning || !JavaStart.HasValue) return 0;
            foreach (var g in GameDirs.Keys)
                if (p.StartsWith(g.TrimEnd('\\') + "\\mods\\", StringComparison.OrdinalIgnoreCase))
                {
                    try { if (File.GetLastWriteTime(p) < JavaStart.Value) return 1; }
                    catch (ArgumentException) { }
                }
            return 0;
        }

        double stageFrom, stageTo;
        string stageName = "";
        int lastProgressTick;

        public ScanContext(ScanOptions options, CancellationToken token)
        {
            Options = options;
            Token = token;
        }

        public void Stage(string name, double from, double to)
        {
            stageName = name;
            stageFrom = from;
            stageTo = to;
            Log("▶ " + name);
            Raise(from, name, "");
        }

        public void Progress(double fraction, string detail)
        {
            int now = Environment.TickCount;
            if (fraction < 1 && unchecked(now - lastProgressTick) < 120) return;
            lastProgressTick = now;
            if (fraction < 0) fraction = 0;
            if (fraction > 1) fraction = 1;
            Raise(stageFrom + (stageTo - stageFrom) * fraction, stageName, detail);
        }

        void Raise(double total, string stage, string detail)
        {
            var h = ProgressChanged;
            if (h != null) h(total, stage, detail);
        }

        public void Log(string line)
        {
            var h = LogLine;
            if (h != null) h(line);
        }

        public void Note(string text)
        {
            lock (Notes) Notes.Add(text);
            Log("   " + text);
        }

        public void Add(Finding f)
        {
            if (f == null || Self.Is(f.Yol, f.Ad)) return;
            if (f.Skor > 100) f.Skor = 100;
            // hile sitesinden indirilme bilgisi hangi kaynaktan gelirse gelsin KESIN hile yapar
            if (!f.Benign && f.Skor < 100 && f.Not != null)
            {
                var m = Regex.Match(f.Not, "(indirildigi adres:|NEREDEN INDIRILDI:|indirme adresi:).*$");
                if (m.Success && f.Not.IndexOf("KESIN: hile sitesinden", StringComparison.Ordinal) < 0)
                {
                    string site = Sig.CheatSite(m.Value);
                    if (site.Length > 0)
                    {
                        f.Skor = 100;
                        f.Not += " | KESIN: hile sitesinden indirilmis (" + site + ")";
                    }
                }
            }
            Trust.Classify(f);
            f.Live = LiveLevel(f);
            lock (Findings) Findings.Add(f);
            var h = FindingAdded;
            if (h != null) h(f);
        }

        public void Add(string kaynak, string ad, string yol, int skor, string not, DateTime? son, string var, DateTime? ilk = null, DateTime? silinme = null, bool benign = false)
        {
            Add(new Finding { Kaynak = kaynak, Ad = ad ?? "", Yol = yol ?? "", Skor = skor, Not = not ?? "", Son = son, Var = var, Ilk = ilk, Silinme = silinme, Benign = benign });
        }

        public void AddSys(SysIssue s)
        {
            lock (Issues)
            {
                foreach (var x in Issues) if (x.Baslik == s.Baslik && x.Durum == s.Durum) return;
                Issues.Add(s);
            }
            var h = IssueAdded;
            if (h != null) h(s);
        }

        public void AddSys(string baslik, int skor, string aciklama, DateTime? zaman = null, string durum = "", DateTime? degisim = null)
        {
            AddSys(new SysIssue { Baslik = baslik, Skor = skor, Aciklama = aciklama, Zaman = zaman, Durum = durum, Degisim = degisim });
        }
    }

    // Programin kendi dosyalarini bulgu saymamak icin. Sadece isme guvenilmez: dosya varsa icerik ozeti de ayni olmali.
    public static class Self
    {
        public static readonly string ExePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
        public static readonly int Pid = System.Diagnostics.Process.GetCurrentProcess().Id;
        static string selfHash;
        static readonly ConcurrentDictionary<string, bool> cache = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public static bool Is(string path, string name)
        {
            string own = Path.GetFileName(ExePath);
            if (!string.IsNullOrEmpty(path))
            {
                if (path.Equals(ExePath, StringComparison.OrdinalIgnoreCase)) return true;
                if (path.IndexOf(@"\hk_motor_", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                int slash = path.LastIndexOf('\\');
                string leaf = slash >= 0 ? path.Substring(slash + 1) : path;
                if (leaf.Equals(own, StringComparison.OrdinalIgnoreCase) || leaf.Equals("LitusScanner.exe", StringComparison.OrdinalIgnoreCase))
                    return !File.Exists(path) || SameAsSelf(path);
            }
            if (!string.IsNullOrEmpty(name))
            {
                if (name.IndexOf("(pid " + Pid.ToString(CultureInfo.InvariantCulture) + ")", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (Regex.IsMatch(name, @"^hilekiran[^\\]*\.(ps1|txt|html)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return true;
                if (string.IsNullOrEmpty(path) || path.IndexOf('\\') < 0)
                    if (name.Equals(own, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        static bool SameAsSelf(string path)
        {
            return cache.GetOrAdd(path, p =>
            {
                try
                {
                    if (selfHash == null) selfHash = Hash(ExePath);
                    return Hash(p) == selfHash;
                }
                catch { return false; }
            });
        }

        static string Hash(string p)
        {
            using (var s = SHA256.Create())
            using (var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                return BitConverter.ToString(s.ComputeHash(f));
        }
    }

    public static class Fmt
    {
        public static string Date(DateTime? d)
        {
            return d.HasValue ? d.Value.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture) : "-";
        }

        public static string Ago(DateTime t, DateTime scanStart)
        {
            var d = scanStart - t;
            if (d.TotalSeconds < -60) return "tarama sırasında / sonrasında";
            if (d.TotalMinutes < 1) return "taramadan hemen önce";
            if (d.TotalMinutes < 60) return "taramadan " + (int)d.TotalMinutes + " dk önce";
            if (d.TotalHours < 48) return "taramadan " + (int)d.TotalHours + " saat önce";
            return "taramadan " + (int)d.TotalDays + " gün önce";
        }

        public static string Join(IEnumerable<string> items, int max)
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var s in items)
            {
                if (n >= max) { sb.Append(", ..."); break; }
                if (n > 0) sb.Append(", ");
                sb.Append(s);
                n++;
            }
            return sb.ToString();
        }
    }

    // Ayni dosyaya ait izlerin birlestirilmis hali (arayuz ve rapor bunu gosterir)
    public class MergedItem
    {
        public string Key = "";
        public string Ad = "";
        public string Yol = "";
        public int Skor;
        public bool Benign = true;
        public string Var = "Bilinmiyor";
        public DateTime? Son, Ilk, Silinme;
        public readonly List<string> Kaynaklar = new List<string>();
        public readonly List<string> Detaylar = new List<string>();

        public static string KeyOf(Finding f)
        {
            string ad = (f.Ad ?? "").ToLowerInvariant();
            if (ad.StartsWith("log:", StringComparison.Ordinal))
            {
                int bar = ad.IndexOf('|');
                return bar > 0 ? ad.Substring(0, bar).Trim() : ad;
            }
            if (ad.StartsWith("bellek:", StringComparison.Ordinal) || ad.StartsWith("java", StringComparison.Ordinal)) return ad;
            string y = (f.Yol ?? "").ToLowerInvariant();
            if (y.Length > 3 && y[1] == ':') return y;
            return ad + "|" + y;
        }

        int raw, strength;
        bool trusted;
        public int Live;
        public bool Certain { get { return strength >= 2; } }

        public string LiveText
        {
            get { return Live == 2 ? "ŞU AN ÇALIŞIYOR" : Live == 1 ? "AÇIK OYUNUN MOD KLASÖRÜNDE" : "GEÇMİŞ İZ"; }
        }

        // olayin taramaya gore ne kadar once oldugu
        public string Ago(DateTime scanStart)
        {
            DateTime? t = Silinme ?? Son;
            return t.HasValue ? Fmt.Ago(t.Value, scanStart) : "";
        }

        public void Absorb(Finding f)
        {
            if (Ad.Length == 0 || f.Skor > raw) Ad = f.Ad;
            if (Yol.Length == 0) Yol = f.Yol;
            if (f.Skor > raw) raw = f.Skor;
            if (f.Strength > strength) strength = f.Strength;
            if (f.Live > Live) Live = f.Live;
            if (f.Trusted) trusted = true;
            Skor = Trust.Cap(raw, strength, trusted);
            if (!f.Benign) Benign = false;
            if (f.Var == "Evet" || (Var == "Bilinmiyor" && f.Var == "Hayir")) Var = f.Var;
            if (f.Son.HasValue && (!Son.HasValue || f.Son > Son)) Son = f.Son;
            if (f.Ilk.HasValue && (!Ilk.HasValue || f.Ilk < Ilk)) Ilk = f.Ilk;
            if (f.Silinme.HasValue && (!Silinme.HasValue || f.Silinme > Silinme)) Silinme = f.Silinme;
            if (!Kaynaklar.Contains(f.Kaynak)) Kaynaklar.Add(f.Kaynak);
            string d = "[" + f.Kaynak + "] " + f.Not;
            if (!string.IsNullOrEmpty(f.Not) && !Detaylar.Contains(d) && Detaylar.Count < 40) Detaylar.Add(d);
        }

        public string Durum
        {
            get
            {
                if (Var == "Evet") return "Duruyor";
                if (Var == "Hayir") return Silinme.HasValue ? "Silinmiş (" + Fmt.Date(Silinme) + ")" : "Silinmiş";
                return "Bilinmiyor";
            }
        }
    }

    public static class Verdict
    {
        // 0 temiz, 1 kontrol et, 2 supheli, 3 hile izi
        public static int Level(IEnumerable<MergedItem> items, IEnumerable<SysIssue> issues)
        {
            int level = 0;
            foreach (var i in items)
            {
                if (i.Benign) continue;
                int l = i.Skor >= 85 ? 3 : i.Skor >= 60 ? 2 : i.Skor >= 30 ? 1 : 0;
                if (l > level) level = l;
            }
            foreach (var s in issues)
            {
                int l = s.Skor >= 55 ? 2 : s.Skor >= 35 ? 1 : 0;
                if (l > level) level = l;
            }
            return level;
        }

        public static string Title(int level)
        {
            switch (level)
            {
                case 3: return "HİLE İZİ BULUNDU";
                case 2: return "ŞÜPHELİ — DOĞRULA";
                case 1: return "KONTROL ET";
                default: return "TEMİZ GÖRÜNÜYOR";
            }
        }

        public static string Explain(int level)
        {
            switch (level)
            {
                case 3: return "En az bir güçlü hile izi var. Listenin başındaki kayıtların detayını açıp doğrula.";
                case 2: return "Güçlü şüphe var ama tek başına kanıt olmayabilir. Dosyayı ve zamanını kontrol et.";
                case 1: return "Zayıf izler veya sistem uyarıları var. Normal programlar da bunu üretebilir.";
                default: return "Bu taramada hile izi bulunmadı. Bu, hile kullanılmadığının kesin kanıtı değildir.";
            }
        }

        public static string Color(int level)
        {
            switch (level)
            {
                case 3: return "#E5383B";
                case 2: return "#F48C06";
                case 1: return "#E9C46A";
                default: return "#52B788";
            }
        }

        public static string ScoreColor(int s)
        {
            return s >= 85 ? "#E5383B" : s >= 60 ? "#F48C06" : s >= 30 ? "#E9C46A" : "#7C7C8A";
        }
    }
}
