using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace LitusScanner
{
    public class ScoreResult
    {
        public int Percent;
        public int Level;
        // yuzdeyi olusturan kalemler (aciklama, puan)
        public List<KeyValuePair<string, int>> Reasons = new List<KeyValuePair<string, int>>();

        public string Title { get { return Verdict.Title(Level); } }
        public string Explain { get { return Verdict.Explain(Level); } }
        public string Color { get { return Verdict.Color(Level); } }
    }

    // Genel "hile olasiligi": kural tabanli bir tahmindir, olculmus bir istatistik degildir.
    public static class Score
    {
        public static readonly string[] Categories = { "Bellek ve enjeksiyon", "Modlar", "Dosyalar", "Çalıştırma geçmişi", "Silinen dosyalar", "İnternet", "Makro ve diğer" };

        public static int Category(string source)
        {
            string s = source.StartsWith("Motor: ", StringComparison.Ordinal) ? source.Substring(7) : source;
            if (Has(s, "Bellek", "Enjeksiyon", "Java komut", "Java modulu", "Overlay", "Calisan process", "Servis bellegi", "javaagent")) return 0;
            if (Has(s, "Mod klasoru", "Jar/zip", "Mod envanteri", "Luyten", "Meow Mod")) return 1;
            if (Has(s, "USN", "Geri donusum")) return 4;
            if (Has(s, "Tarayici", "Indirme", "DNS", "BrowsingHistory")) return 5;
            if (Has(s, "Prefetch", "BAM", "UserAssist", "MuiCache", "Shimcache", "Recent", "Jump List", "Uyumluluk", "Win+R", "Kayit defteri", "Amcache", "ShellBag", "Minecraft logu")) return 3;
            if (Has(s, "Dosya", "Ayar", "ADS", "Sifreli", "Sistem klasorunde", "Hard link", "Ozel dize")) return 2;
            return 6;
        }

        static bool Has(string s, params string[] parts)
        {
            return parts.Any(p => s.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public static ScoreResult Compute(IEnumerable<MergedItem> items, IEnumerable<SysIssue> issues)
        {
            var res = new ScoreResult();
            var list = items.Where(i => !i.Benign).OrderByDescending(i => i.Skor).ThenByDescending(i => i.Live).ToList();
            int bypass = issues.Select(s => s.Skor).DefaultIfEmpty(0).Max();
            var top = list.FirstOrDefault();
            int value;
            if (top == null || top.Skor < 30)
            {
                value = top == null ? 0 : Math.Min(20, top.Skor / 2 + 5);
                if (value > 0) res.Reasons.Add(new KeyValuePair<string, int>("Yalnızca zayıf izler", value));
                if (bypass >= 45)
                {
                    int add = Math.Max(0, 35 - value);
                    res.Reasons.Add(new KeyValuePair<string, int>("Güçlü bypass uyarısı (hile izi yok)", add));
                    value += add;
                }
            }
            else
            {
                value = Math.Min(top.Skor, top.Certain ? 97 : 84);
                res.Reasons.Add(new KeyValuePair<string, int>("En güçlü iz: " + top.Ad, value));
                int topCategory = Category(top.Kaynaklar.FirstOrDefault() ?? "");
                var others = list.Where(i => i.Skor >= 30).SelectMany(i => i.Kaynaklar.Select(k => new { Cat = Category(k), i.Skor }))
                    .Where(x => x.Cat != topCategory).GroupBy(x => x.Cat).ToList();
                int bonus = Math.Min(12, others.Sum(g => g.Max(x => x.Skor) >= 60 ? 5 : 2));
                if (bonus > 0)
                {
                    res.Reasons.Add(new KeyValuePair<string, int>("Başka alanlarda da iz: " + string.Join(", ", others.Select(g => Categories[g.Key].ToLowerInvariant())), bonus));
                    value += bonus;
                }
                if (bypass >= 45)
                {
                    res.Reasons.Add(new KeyValuePair<string, int>("İz silme / bypass uyarısı", 3));
                    value += 3;
                }
                if (top.Live == 2 && top.Skor >= 60)
                {
                    res.Reasons.Add(new KeyValuePair<string, int>("En güçlü iz şu an çalışıyor", 2));
                    value += 2;
                }
                // kesin kanit yoksa "kesin" bandina cikilamaz; hicbir durumda %100 denmez
                int cap = list.Any(i => i.Certain && i.Skor >= 85) ? 99 : top.Skor >= 60 ? 84 : 59;
                if (value > cap)
                {
                    // dokum toplami sonucla tutsun
                    res.Reasons.Add(new KeyValuePair<string, int>(cap >= 99 ? "Üst sınır: hiçbir zaman %100 denmez" : "Kesin kanıt yok: üst sınır %" + cap, cap - value));
                    value = cap;
                }
            }
            res.Percent = value;
            res.Level = value >= 85 ? 3 : value >= 60 ? 2 : value >= 30 ? 1 : 0;
            return res;
        }
    }

    public class ReportData
    {
        public string Player = "";
        public ScanMode Mode;
        public DateTime Started, Finished;
        public bool Cancelled;
        public bool JavaRunning;
        public long Files;
        public List<MergedItem> Items = new List<MergedItem>();
        public List<SysIssue> Issues = new List<SysIssue>();
        public List<string> Notes = new List<string>();
        public List<string> Usb = new List<string>();
        public List<Account> Accounts = new List<Account>();
        // kontrol eden kisinin elle gizledikleri: raporda gorunur kalir
        public List<string> Hidden = new List<string>();
        public List<string> Custom = new List<string>();
        public bool Consent;
        public bool Online;
        public Review Review;
        // yetkilinin tek tek "dogrulandi" isaretledigi kayitlarin anahtarlari
        public HashSet<string> Confirmed = new HashSet<string>();

        public static string ModeName(ScanMode m)
        {
            return m == ScanMode.Hizli ? "Hızlı tarama" : m == ScanMode.Derin ? "Derin tarama" : "Ayrıntılı tarama";
        }

        public IEnumerable<KeyValuePair<string, string>> Header()
        {
            var boot = DateTime.Now - TimeSpan.FromMilliseconds(Native.TickCount());
            yield return Pair("Oyuncu", Player.Length > 0 ? Player : "(belirtilmedi)");
            yield return Pair("Bilgisayar / kullanıcı", Environment.MachineName + " / " + Environment.UserName);
            yield return Pair("Tarama modu", ModeName(Mode) + (Cancelled ? "  — YARIDA KESİLDİ" : ""));
            yield return Pair("Başlangıç", Fmt.Date(Started));
            yield return Pair("Süre", (Finished - Started).ToString(@"hh\:mm\:ss"));
            yield return Pair("Minecraft/Java açık mıydı", JavaRunning ? "Evet" : "HAYIR (bellek kontrolü eksik)");
            yield return Pair("Bilgisayar açılışı", Fmt.Date(boot));
            yield return Pair("Windows kurulum tarihi", Fmt.Date(SystemScan.InstallDate()));
            yield return Pair("İncelenen dosya", Files.ToString("N0"));
            yield return Pair("Oyuncu onayı", Consent ? "Verildi" : "Kaydedilmedi");
            yield return Pair("Online mod doğrulama", Online ? "Açık" : "Kapalı");
            if (Custom.Count > 0) yield return Pair("Özel dizeler", string.Join(", ", Custom));
        }

        static KeyValuePair<string, string> Pair(string a, string b) { return new KeyValuePair<string, string>(a, b); }
    }

    // Tek dosyalik, internete ihtiyac duymayan HTML rapor. Veri JSON olarak gomulur; sayfa yalnizca metin olarak basar.
    public static class Report
    {
        static Dictionary<string, object> Obj(params object[] pairs)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < pairs.Length; i += 2) d[(string)pairs[i]] = pairs[i + 1];
            return d;
        }

        public static string Json(ReportData d)
        {
            var score = Score.Compute(d.Items, d.Issues);
            var visible = d.Items.Where(i => !i.Benign).ToList();
            var categories = Score.Categories.Select((name, index) =>
            {
                var inCategory = visible.Where(i => i.Skor >= 30 && i.Kaynaklar.Any(k => Score.Category(k) == index)).ToList();
                return Obj("name", name, "count", inCategory.Count, "score", inCategory.Select(i => i.Skor).DefaultIfEmpty(0).Max());
            }).ToList();

            Func<MergedItem, object> item = i =>
            {
                var guide = Guide.For(i.Kaynaklar, i.Detaylar);
                return Obj(
                    "score", i.Skor, "name", i.Ad, "path", i.Yol, "status", i.Durum, "live", i.Live, "liveText", i.LiveText,
                    "ago", i.Ago(d.Started), "last", Fmt.Date(i.Son), "first", Fmt.Date(i.Ilk), "certain", i.Certain,
                    "category", Score.Category(i.Kaynaklar.FirstOrDefault() ?? ""), "sources", i.Kaynaklar, "details", i.Detaylar,
                    "meaning", guide.Meaning, "verify", guide.Verify, "falseAlarm", guide.FalseAlarm, "confirmed", d.Confirmed.Contains(i.Key));
            };

            var main = visible.Where(i => i.Skor >= 30).OrderByDescending(i => i.Skor).ThenByDescending(i => i.Live).ThenByDescending(i => i.Son).Take(600).Select(item).ToList();
            var low = d.Items.Where(i => i.Benign || i.Skor < 30).OrderByDescending(i => i.Skor).Take(800)
                .Select(i => Obj("score", i.Skor, "name", i.Ad, "path", i.Yol)).ToList();

            var timeline = new List<Tuple<DateTime, string, string, int>>();
            foreach (var i in visible.Where(x => x.Skor >= 30))
            {
                if (i.Silinme.HasValue) timeline.Add(Tuple.Create(i.Silinme.Value, "Silindi", i.Ad, i.Skor));
                if (i.Son.HasValue) timeline.Add(Tuple.Create(i.Son.Value, "Çalıştırıldı / değişti", i.Ad, i.Skor));
                if (i.Ilk.HasValue) timeline.Add(Tuple.Create(i.Ilk.Value, "İlk görüldü", i.Ad, i.Skor));
            }
            foreach (var s in d.Issues)
                if (s.Zaman.HasValue) timeline.Add(Tuple.Create(s.Zaman.Value, "Sistem", s.Baslik, s.Skor));

            var root = Obj(
                "score", score.Percent, "level", score.Level, "title", d.Cancelled ? score.Title + " (tarama yarıda kaldı)" : score.Title, "explain", score.Explain,
                "reasons", score.Reasons.Select(r => Obj("text", r.Key, "points", r.Value)).ToList(),
                "player", d.Player, "date", Fmt.Date(d.Started), "mode", ReportData.ModeName(d.Mode), "java", d.JavaRunning, "cancelled", d.Cancelled,
                "info", d.Header().Select(kv => new[] { kv.Key, kv.Value }).ToList(),
                "categoryNames", Score.Categories, "categories", categories,
                "findings", main, "low", low,
                "issues", d.Issues.OrderByDescending(x => x.Skor).Select(s => Obj("score", s.Skor, "title", s.Baslik, "text", s.Aciklama, "state", s.Durum,
                    "time", s.Zaman.HasValue ? Fmt.Date(s.Zaman) : "", "ago", s.Zaman.HasValue ? Fmt.Ago(s.Zaman.Value, d.Started) : "")).ToList(),
                "timeline", timeline.OrderByDescending(t => t.Item1).Take(400).Select(t => Obj("time", Fmt.Date(t.Item1), "ago", Fmt.Ago(t.Item1, d.Started), "kind", t.Item2, "text", t.Item3, "score", t.Item4)).ToList(),
                "accounts", d.Accounts.Select(a => Obj("name", a.Name, "source", a.Source, "seen", Fmt.Date(a.LastSeen))).ToList(),
                "usb", d.Usb, "notes", d.Notes, "hidden", d.Hidden,
                "glossary", Guide.Glossary(visible.Where(i => i.Skor >= 30).SelectMany(i => i.Detaylar)).Select(g => new[] { g.Key, g.Value }).ToList(),
                "review", d.Review == null ? null : Obj("staff", d.Review.Staff, "decision", d.Review.Decision, "decisionText", Review.Decisions[d.Review.Decision], "notes", d.Review.Notes,
                    "steps", Review.Steps.Select((s, i) => Obj("text", s, "done", d.Review.Done[i])).ToList()),
                "summary", Summary.Text(d));

            // </script> ile bloktan cikilamasin
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(root).Replace("<", "\\u003c");
        }

        public static string Html(ReportData d)
        {
            using (var s = Sig.Resource("rapor.html"))
            using (var r = new StreamReader(s, Encoding.UTF8))
                return r.ReadToEnd().Replace("__DATA__", Json(d));
        }
    }
}
