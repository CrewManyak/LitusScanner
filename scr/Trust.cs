using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace LitusScanner
{
    // YANLIS ALARM FILTRESI. Tum kaynaklar (orijinal motor dahil) buradan gecer.
    //   Strength 2 = kesin kanit, 1 = somut iz (isim/icerik/uzanti), 0 = yalnizca sezgisel (imzasiz, konum, rastgele ad)
    public static class Trust
    {
        static readonly RegexOptions CI = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
        static readonly Regex Certain = new Regex(@"KESIN|paket yolu|ISMI DEGISTIRILMIS", CI);
        static readonly Regex CertainSource = new Regex(@"Enjeksiyon|yeniden adlandirma|istemci siniflari", CI);
        static readonly Regex Evidence = new Regex(@"isim eslesmesi|ismi taklidi|araci ismi|dosya adi:|ICINDE|hile modul|hile string|istemci ismi|hile ismi|\(MZ\)|\(PK\)|uzanti degis|cift uzanti|RTLO|hile sitesi|enjektor|-javaagent|\bADS\)|Defender tespit|JNI/JVMTI|gizli/benzer|yuklenmis DLL|modul listesinde|Fake mod identity|ozel dize|makro ismi|hard link", CI);
        static readonly Regex EvidenceSource = new Regex(@"Defender|Java modulu|Overlay|Minecraft logu|\bADS\b|Bellek|ziyaret|Servis|PowerShell", CI);
        static readonly Regex AboutBehaviour = new Regex(@"Bellek|Enjeksiyon|Overlay|Java|Defender|Servis|ADS|Minecraft logu|PowerShell|Jump List|Recent|Kayit defteri|Win\+R|Ozel dize|Makro|Hard link", CI);
        // Minecraft'la ilgisi olmayan, yaygin ve bilinen araclar
        static readonly Regex KnownHarmless = new Regex(@"^(goodbyedpi|windivert\d*|winmtr|zapret|winws|cloudflare warp|warp-svc|nvcontainer|rtss|msiafterburner)(\.exe|\.sys)?$", CI);
        // imzali olsa da hile/makro icin kullanilan araclar: imza bunlari aklamaz
        static readonly Regex CheatTools = new Regex(@"cheat ?engine|process ?hacker|system ?informer|extreme ?injector|xenos|auto ?clicker|tiny ?task|jitbit|autohotkey|x64dbg|dnspy|reclass|recaf|jattach|jcmd|jdb|jconsole|jhsdb", CI);
        // gelistirici / yapay zeka / onbellek klasorlerindeki metinler hile ayari degildir
        static readonly Regex TextNoise = new Regex(@"\\(\.claude|Claude-Data|Claude|\.cursor|\.vscode|\.git|\.gradle|\.m2|\.nuget|node_modules|site-packages|\.idea|workspaceStorage|GitHub|repos|source|Codex|AppData\\Local\\Packages)\\", CI);

        public static void Classify(Finding f)
        {
            string note = f.Not ?? "";
            f.Strength = Certain.IsMatch(note) || CertainSource.IsMatch(f.Kaynak) ? 2
                : Evidence.IsMatch(note) || EvidenceSource.IsMatch(f.Kaynak) ? 1 : 0;

            bool textHit = f.Kaynak.IndexOf("Ayar dosyasi", StringComparison.Ordinal) >= 0 || f.Kaynak.IndexOf("PowerShell", StringComparison.Ordinal) >= 0 || note.StartsWith("script icinde", StringComparison.Ordinal);
            if (textHit && f.Strength < 2 && TextNoise.IsMatch(f.Yol ?? "")) f.Benign = true;
            if (f.Strength < 2 && (KnownHarmless.IsMatch(f.Ad ?? "") || KnownHarmless.IsMatch(Util.Leaf((f.Yol ?? "").Split('"')[0])))) f.Trusted = true;

            // Imza yalnizca DOSYANIN KENDISI hakkindaki kayitlari aklar. Bellek, enjeksiyon, overlay vb. kayitlarda
            // yol, olayin gectigi programdir (imzali javaw.exe gibi); icindeki hile izini aklayamaz.
            if (f.Strength < 2 && !AboutBehaviour.IsMatch(f.Kaynak) && IsFile(f.Yol))
            {
                string ext = Util.Ext(f.Yol);
                if ((ext == ".exe" || ext == ".dll" || ext == ".sys") && !CheatTools.IsMatch(f.Ad + " " + Util.Leaf(f.Yol)) && Util.Signed(f.Yol))
                    f.Trusted = true;
            }
        }

        static bool IsFile(string p)
        {
            if (string.IsNullOrEmpty(p) || p.Length < 4 || p[1] != ':') return false;
            try { return File.Exists(p); }
            catch (ArgumentException) { return false; }
        }

        // birlesik kaydin son puani
        public static int Cap(int raw, int strength, bool trusted)
        {
            if (strength >= 2) return raw;
            if (trusted) return Math.Min(raw, 20);
            if (strength == 0) return Math.Min(raw, 29);
            // tek tur iz asla "kesin" sayilmaz
            return Math.Min(raw, 84);
        }

        public static string Publisher(string path)
        {
            try
            {
                string subject = new X509Certificate2(X509Certificate.CreateFromSignedFile(path)).GetNameInfo(X509NameType.SimpleName, false);
                return Util.Signed(path) ? subject : subject + " (imza GEÇERSİZ)";
            }
            catch (System.Security.Cryptography.CryptographicException) { return Util.Signed(path) ? "Windows kataloğu ile imzalı" : ""; }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
            catch (NotSupportedException) { return ""; }
            catch (ArgumentException) { return ""; }
        }
    }
}
