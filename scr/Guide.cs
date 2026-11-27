using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LitusScanner
{
    public class GuideEntry
    {
        public string Meaning = "", Verify = "", FalseAlarm = "";
    }

    // YETKILI REHBERI: her tespit turu icin ne anlama geldigi, nasil dogrulanacagi ve ne zaman yanlis alarm olabilecegi
    public static class Guide
    {
        class Rule
        {
            public Regex Match;
            public GuideEntry Entry;
        }

        static Rule R(string pattern, string meaning, string verify, string falseAlarm)
        {
            return new Rule { Match = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), Entry = new GuideEntry { Meaning = meaning, Verify = verify, FalseAlarm = falseAlarm } };
        }

        // sira onemli: ilk eslesen kural kullanilir
        static readonly List<Rule> Rules = new List<Rule>
        {
            R("manual map", "Java'nın içine, modül listesinde görünmeyecek şekilde bir program (DLL) yerleştirilmiş.",
                "Oyunu KAPATTIRMA. Ekran kaydını al, taramayı bir kez daha çalıştır. Aynı adres tekrar çıkıyorsa güçlü kanıttır.", "Çok nadir. Bazı anti-cheat veya koruma yazılımları benzer teknik kullanabilir."),
            R("modul disi thread", "Hiçbir DLL'e ait olmayan bellekte kod çalışıyor.",
                "Gizli DLL, hook ve bellek bulgularıyla birlikte değerlendir. Tek başınaysa tekrar tara.", "Nadir; bazı overlay ve güvenlik yazılımları yapabilir."),
            R("fonksiyon hook", "Ekrana çizim veya ağ gönderimi yapan bir fonksiyon başka bir koda yönlendirilmiş (ESP, overlay veya paket hilesi tekniği).",
                "Yönlendirilen modülün adına ve imzasına bak. Discord, Steam, OBS ve ekran kartı overlay'lerini kapattırıp tekrar tara.", "İmzasız ama meşru overlay veya FPS sayacı programları."),
            R("sonradan Java agent", "Oyun açıldıktan sonra Java'ya bir agent bağlanmış.",
                "Oyuncuya hangi programın bağlandığını sor; mods klasöründe profiler (spark vb.) var mı bak.", "Profiler modları ve bazı launcher'lar."),
            R("Java modulu|Java icinde DLL|Enjeksiyon", "Oyunun içine olağan olmayan bir DLL yüklenmiş.",
                "'Klasörde göster' ile dosyaya bak, 'Dosyayı analiz et' ile incele, oluşturulma zamanını oyunun başlama saatiyle karşılaştır.", "Fare, ses veya kayıt yazılımlarının imzasız bileşenleri."),
            R("istemci siniflari", "Java belleğinde bir hile istemcisinin çok sayıda sınıfı yüklü: istemci şu an çalışıyor.",
                "En güçlü kanıtlardan biri. Ekran kaydıyla birlikte raporu sakla.", "Çok düşük."),
            R("Bellek stringi", "Açık oyunun belleğinde hile modülü veya istemci adları geçiyor.",
                "Örnek satırlara bak: ayar açıklaması gibi cümleler güçlü, tek tek kelimeler zayıftır. Mod listesindeki jar'larla eşleştir.", "Sohbet mesajı, sunucu menüsü veya anti-hile listesi taşıyan mod."),
            R("Mod klasoru|Jar/zip", "Mod veya jar dosyasının İÇİNDE hile izi bulundu.",
                "'Dosyayı analiz et' → 'Jar içeriği' sekmesinde kırmızı sınıfları aç. Mod adını resmi sitesindekiyle ve boyutuyla karşılaştır.", "Başka hileleri engellemek için adlarını listeleyen meşru istemciler."),
            R("ozel dize", "Senin yazdığın dize burada bulundu.", "Dizenin geçtiği yeri aç ve bağlamını oku.", "Kısa veya genel dizeler her yerde çıkabilir."),
            R("Makro", "Fare veya klavye yazılımında tıklama/PvP makrosuna benzeyen bir kayıt var.",
                "Oyuncudan yazılımı açtırıp makronun içeriğini ve hangi tuşa bağlı olduğunu göster. Değişme zamanına bak.", "Oyun dışı iş için yazılmış makrolar. Fare belleğine kayıtlı makrolar burada görünmez."),
            R("USN yeniden", "Dosyanın adı değiştirilmiş: eski adı hile adıyla eşleşiyor.", "Yeni adlı dosyayı bul ve analiz et.", "Aynı adda meşru bir dosya olabilir; içeriğine bak."),
            R("USN silinme|Geri donusum", "Hile adıyla eşleşen bir dosya silinmiş.",
                "Silinme zamanına bak: SS istendikten sonra silindiyse ciddidir. Çöp kutusundaysa geri yükletip analiz et.", "Eski, uzun zaman önce silinmiş dosyalar tek başına güncel kullanım göstermez."),
            R("Prefetch|BAM|UserAssist|MuiCache|Uyumluluk|Shimcache|Amcache|JAVA Prefetch|Servis bellegi", "Windows bu programın çalıştırıldığını veya açıldığını kaydetmiş.",
                "Son çalışma zamanına bak. Dosya duruyorsa analiz et; silinmişse silinme zamanıyla karşılaştır.", "Adı benzeyen ama ilgisiz programlar; kayıt yalnızca geçmişi gösterir."),
            R("Tarayici|ziyaret|Indirme", "Hile sitesinden indirme veya ziyaret kaydı.",
                "İndirilen dosya hâlâ duruyor mu bak; indirme zamanını oyun zamanıyla karşılaştır.", "Yalnızca ziyaret (merak, video linki) kullanım kanıtı değildir."),
            R("Minecraft logu", "Oyun loglarında hile adı geçiyor (sohbet satırları hariç).", "Logu açıp satırın bağlamını oku; mod yükleme satırıysa güçlüdür.", "Sunucu eklentisi veya hata mesajı metni."),
            R("ADS|unicode|uzanti|Dosya taramasi|Sifreli", "Dosya adı, uzantısı veya yapısı hile gizlemeye uygun görünüyor.",
                "Dosyayı analiz et: gerçek türü, imzası, indirildiği yer.", "Güncelleyicilerin yedek dosyaları, geliştirici araçları."),
            R("exe/dll|Ayar dosyasi|Sistem klasorunde|Hard link", "Programın veya ayar dosyasının içeriğinde/konumunda hile göstergesi var.",
                "Hangi kelimelerin bulunduğuna bak, dosyayı kimin oluşturduğunu sor, VirusTotal'da özetini ara.", "Hile adlarını bilen güvenlik araçları, notlar, kaynak kodları."),
            R("Overlay", "Saydam, hep üstte ve tıklamayı geçiren bir pencere açık.", "Pencerenin hangi programa ait olduğuna bak, kapattırıp tekrar tara.", "Overlay kullanan meşru uygulamalar."),
            R("Calisan process|Java komut", "Şu an çalışan program veya Java başlatma ayarı dikkat çekiyor.", "Programın yolunu ve imzasını kontrol et; javaagent dosyasını analiz et.", "Launcher'ların kendi agent'ları."),
            R("Defender", "Windows Defender bu dosyayı tehdit olarak yakalamış.", "Tehdit adına ve zamanına bak.", "Crack veya araçlar hile olmayabilir.")
        };

        static readonly GuideEntry General = new GuideEntry
        {
            Meaning = "Bu kayıt hile veya iz silme ile ilişkili olabilir.",
            Verify = "Dosyanın konumunu, zamanını ve kaynağını kontrol et.",
            FalseAlarm = "Tek başına kanıt sayma."
        };

        public static GuideEntry For(IEnumerable<string> sources, IEnumerable<string> details)
        {
            // ozgun motorun kayitlari "Motor: ..." onekiyle gelir; kurallar kaynak adina ve detaya bakar
            var texts = sources.ToList();
            foreach (var rule in Rules)
                if (texts.Any(t => rule.Match.IsMatch(t))) return rule.Entry;
            return General;
        }

        static readonly Dictionary<string, string> Terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "killaura", "Yakındaki hedeflere otomatik vurur." }, { "aimassist", "Nişanı hedefe doğru çeker." }, { "aimbot", "Nişanı otomatik hedefe kilitler." },
            { "silentaim", "Ekranda dönmeden hedefe vurdurur." }, { "triggerbot", "İmleç hedefin üstüne gelince kendiliğinden tıklar." }, { "autoclicker", "Otomatik tıklar." },
            { "autocrystal", "End kristalini otomatik koyup patlatır." }, { "crystalaura", "Çevredeki düşmanlara otomatik kristal saldırısı yapar." },
            { "anchormacro", "Respawn anchor koyup şarj edip patlatma işini tek tuşla yapar." }, { "autoanchor", "Anchor saldırısını otomatik yapar." }, { "anchoraura", "Anchor ile otomatik saldırır." },
            { "autototem", "Totemi otomatik olarak yan ele alır." }, { "autoinvtotem", "Envanter açılınca totemi otomatik yerleştirir." }, { "shieldbreaker", "Rakibin kalkanını baltayla otomatik kırar." },
            { "autopot", "İksirleri otomatik atar." }, { "autodtap", "Çift kristal vuruşunu otomatik yapar." }, { "stunslam", "Kalkan kırma + topuz vuruşunu otomatik zincirler." },
            { "maceswap", "Vuruş anında topuza otomatik geçer." }, { "scaffold", "Altına otomatik blok koyarak köprü kurar." }, { "chestesp", "Sandıkları duvar arkasından gösterir." },
            { "cheststealer", "Sandığı saniyeler içinde boşaltır." }, { "antiknockback", "Geri savrulmayı azaltır veya kaldırır." }, { "antikb", "Geri savrulmayı azaltır veya kaldırır." },
            { "jumpreset", "Vurulunca otomatik zıplayarak savrulmayı azaltır." }, { "wtap", "Sprint sıfırlamayı otomatik yapar." }, { "blockhit", "Vuruşlar arasında otomatik blok yapar." },
            { "elytratarget", "Elytra ile hedefi otomatik takip eder." }, { "targetstrafe", "Hedefin etrafında otomatik döner." }, { "hitboxexpand", "Rakibin vurulabilir alanını büyütür." },
            { "noslowdown", "Yemek yerken veya blok yaparken yavaşlamayı kaldırır." }, { "clickgui", "Hile istemcilerinin açılır menüsü (meşru modlarda da olabilir)." },
            { "selfdestruct", "Hileyi iz bırakmadan kapatma özelliği." }, { "pearlcatch", "Ender incisini otomatik yakalar." }
        };

        // metinde gecen hile modullerinin ne yaptigi
        public static List<KeyValuePair<string, string>> Glossary(IEnumerable<string> texts)
        {
            string all = string.Join(" ", texts).ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
            return Terms.Where(t => all.Contains(t.Key)).Select(t => new KeyValuePair<string, string>(t.Key, t.Value)).OrderBy(t => t.Key).ToList();
        }
    }

    // ---------------- yetkilinin degerlendirmesi ----------------
    public class Review
    {
        public static readonly string[] Decisions = { "Henüz karar verilmedi", "Temiz", "Şüpheli — tekrar kontrol", "Hile tespit edildi" };
        public static readonly string[] Steps =
        {
            "Ekran kaydı açık ve oyuncu ekranını paylaşıyor",
            "Minecraft kapatılmadan tarama başlatıldı",
            "Tarama sırasında oyuncunun bir şey silmesine / kapatmasına izin verilmedi",
            "Güçlü tespitler (%60+) tek tek açılıp doğrulandı",
            "Bypass uyarıları kontrol edildi",
            "Silinen / adı değişen dosyalar (son 14 gün) incelendi",
            "Mod klasörü ve açık oyunun modları karşılaştırıldı",
            "Makrolar ve fare yazılımı kontrol edildi",
            "Zaman çizelgesi: SS istendikten sonra yapılan işlemlere bakıldı",
            "Oyuncuya bulgular hakkında açıklama hakkı verildi"
        };

        public string Staff = "";
        public int Decision;
        public string Notes = "";
        public bool[] Done = new bool[10];

        public int DoneCount { get { return Done.Count(d => d); } }
    }

    // ---------------- Discord / ceza kaydi icin ozet ----------------
    public static class Summary
    {
        // paylasilan metinde Windows kullanici adi gizlenir
        public static string Mask(string path)
        {
            return Regex.Replace(path ?? "", @"(?i)^([a-z]:\\Users\\)[^\\]+", "~");
        }

        public static string Text(ReportData d)
        {
            var score = Score.Compute(d.Items, d.Issues);
            var lines = new List<string>
            {
                "**LitusScanner SS özeti**",
                "Oyuncu: " + (d.Player.Length > 0 ? d.Player : "(belirtilmedi)") + "  |  " + Fmt.Date(d.Started) + "  |  " + ReportData.ModeName(d.Mode),
                "Hile olasılığı: **%" + score.Percent + "** (" + score.Title + ")" + (d.Cancelled ? " — TARAMA YARIDA KALDI" : "")
            };
            if (!d.JavaRunning) lines.Add("⚠ Minecraft kapalıydı: bellek kontrolü yapılamadı.");
            if (d.Review != null)
            {
                lines.Add("Yetkili: " + (d.Review.Staff.Length > 0 ? d.Review.Staff : "-") + "  |  Karar: **" + Review.Decisions[d.Review.Decision] + "**  |  Kontrol listesi " + d.Review.DoneCount + "/" + Review.Steps.Length);
                if (d.Review.Notes.Trim().Length > 0) lines.Add("Not: " + d.Review.Notes.Trim());
            }
            var confirmed = d.Items.Where(i => d.Confirmed.Contains(i.Key)).ToList();
            var shown = confirmed.Count > 0 ? confirmed : d.Items.Where(i => !i.Benign && i.Skor >= 60).OrderByDescending(i => i.Skor).ToList();
            lines.Add("");
            lines.Add(confirmed.Count > 0 ? "__Yetkilinin doğruladığı tespitler__" : "__Güçlü tespitler (henüz doğrulanmadı)__");
            if (shown.Count == 0) lines.Add("Yok.");
            foreach (var i in shown.Take(8))
                lines.Add("• %" + i.Skor + " " + i.Ad + " — " + (i.Live == 2 ? "şu an çalışıyor" : i.Live == 1 ? "açık oyunun mod klasöründe" : "geçmiş iz") +(i.Ago(d.Started).Length > 0 ? ", " + i.Ago(d.Started) : "") + (i.Yol.Length > 3 && i.Yol[1] == ':' ? "\n   `" + Mask(i.Yol) + "`" : ""));
            if (shown.Count > 8) lines.Add("… ve " + (shown.Count - 8) + " tespit daha (raporda).");
            var bypass = d.Issues.Where(s => s.Skor >= 35).OrderByDescending(s => s.Skor).Take(4).ToList();
            if (bypass.Count > 0)
            {
                lines.Add("");
                lines.Add("__Bypass uyarıları__");
                foreach (var s in bypass) lines.Add("• " + s.Baslik);
            }
            lines.Add("");
            if (d.Hidden.Count > 0) lines.Add("⚠ " + d.Hidden.Count + " kayıt yetkili tarafından gizlendi ve skora katılmadı (raporda listelenir).");
            lines.Add("_Puan kural tabanlı bir göstergedir; karar yetkiliye aittir._");
            return string.Join("\n", lines);
        }

        public static string Csv(ReportData d)
        {
            Func<string, string> q = s =>
            {
                s = s ?? "";
                if (s.Length > 0 && "=+-@".IndexOf(s[0]) >= 0) s = "'" + s;
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            };
            var rows = new List<string> { "Puan;Ad;Konum;Durum;Aktiflik;Son;Kaynaklar;Yetkili" };
            foreach (var i in d.Items.Where(x => !x.Benign && x.Skor >= 30).OrderByDescending(x => x.Skor))
                rows.Add(string.Join(";", q(i.Skor.ToString()), q(i.Ad), q(i.Yol), q(i.Durum), q(i.LiveText), q(Fmt.Date(i.Son)), q(string.Join(", ", i.Kaynaklar)), q(d.Confirmed.Contains(i.Key) ? "Doğrulandı" : "")));
            return string.Join("\r\n", rows);
        }
    }
}
