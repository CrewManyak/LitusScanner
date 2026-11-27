using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LitusScanner
{
    public class ScanRoot
    {
        public string Path;
        public int Depth;
        public ScanRoot(string path, int depth) { Path = path; Depth = depth; }
    }

    // Dosya gezme + isim / uzanti / icerik turu / ADS / indirme kaynagi kontrolu
    public static class FileScan
    {
        static readonly HashSet<string> IntExt = new HashSet<string>(new[] { ".exe", ".dll", ".jar", ".zip", ".rar", ".7z", ".bat", ".cmd", ".ps1", ".vbs", ".scr", ".msi", ".com" });
        static readonly HashSet<string> DisguiseExt = new HashSet<string>(new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".txt", ".dat", ".bin", ".log", ".pdf", ".mp3", ".mp4", ".wav", ".ico", ".db", ".ttf", ".cfg", ".ini", ".json", ".xml", ".lang", ".mcmeta", ".nbt", ".bak", ".old", ".mod", ".disabled", ".html", ".htm", ".css", ".csv", ".md", ".rtf", ".webp", ".svg", ".tga", ".ogg", ".m4a", ".avi", ".mkv", ".mov", ".wmv", ".webm", ".cache", ".temp", ".sav", ".save", ".backup", ".bkp", ".orig", ".res", ".data" });
        static readonly HashSet<string> CfgExt = new HashSet<string>(new[] { ".json", ".cfg", ".toml", ".txt", ".properties", ".yml", ".yaml", ".ini", ".conf" });
        static readonly RegexOptions CI = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
        static readonly Regex SigDirs = new Regex(@"\\(Downloads|Desktop|Documents|Temp|Public)\\", CI);
        static readonly Regex UserDocs = new Regex(@"\\Users\\[^\\]+\\(Downloads|Desktop|Documents)\\", CI);
        static readonly Regex CfgDirs = new Regex(@"\\(\.minecraft|AppData\\Roaming|AppData\\Local|Documents|Downloads|Desktop)\\", CI);
        static readonly Regex LogDirs = new Regex(@"\\(logs|crash-reports)\\", CI);
        static readonly Regex DoubleExt = new Regex(@"\.(png|jpe?g|gif|txt|pdf|docx?|xlsx?|mp3|mp4|zip|rar|lnk)\.(exe|scr|bat|cmd|jar|com|vbs|ps1|dll)$", CI);
        static readonly Regex OddName = new Regex(@"[^\u0000-\u024F\u1E00-\u1EFF]", RegexOptions.Compiled);
        static readonly Regex ScriptDanger = new Regex(@"((Invoke-Expression|\bIEX\b)[^\r\n]*(https?://|DownloadString|Invoke-RestMethod|Invoke-WebRequest))|((Invoke-RestMethod|Invoke-WebRequest|DownloadString)[^\r\n]*(Invoke-Expression|\bIEX\b))|(Reflection\.Assembly\]?::Load)|wevtutil\s+(cl|clear-log)|fsutil\s+usn\s+deletejournal|del\s+/[a-z/ ]*.*\\Prefetch", CI);

        public static List<ScanRoot> QuickRoots()
        {
            var roots = new List<ScanRoot>();
            string u = Util.Profile;
            roots.Add(new ScanRoot(Path.Combine(u, "Downloads"), 5));
            roots.Add(new ScanRoot(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), 5));
            roots.Add(new ScanRoot(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), 4));
            roots.Add(new ScanRoot(Path.GetTempPath(), 2));
            roots.Add(new ScanRoot(Util.AppData, 3));
            roots.Add(new ScanRoot(Path.Combine(u, ".lunarclient"), 3));
            roots.Add(new ScanRoot(@"C:\Users\Public", 4));
            return roots.Where(r => Directory.Exists(r.Path)).ToList();
        }

        // Tum sabit ve cikarilabilir suruculer; en ust klasorlere bolunur ki is parcaciklari paylassin
        public static List<ScanRoot> DeepRoots()
        {
            var roots = new List<ScanRoot>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue;
                    string root = d.RootDirectory.FullName;
                    roots.Add(new ScanRoot(root, 0));
                    foreach (var sub in SubDirs(root))
                    {
                        if (SkipDir(sub)) continue;
                        if (sub.Equals(@"C:\Users", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var user in SubDirs(sub))
                            {
                                roots.Add(new ScanRoot(user, 0));
                                foreach (var x in SubDirs(user)) roots.Add(new ScanRoot(x, 40));
                            }
                        }
                        else roots.Add(new ScanRoot(sub, 40));
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            string winTemp = Path.Combine(Util.Windows, "Temp");
            if (Directory.Exists(winTemp)) roots.Add(new ScanRoot(winTemp, 6));
            return roots;
        }

        // junction olmayan alt klasorler; erisilemeyen biri digerlerini engellemez
        static List<string> SubDirs(string dir)
        {
            var res = new List<string>();
            try
            {
                foreach (var d in new DirectoryInfo(dir).GetDirectories())
                    if ((d.Attributes & FileAttributes.ReparsePoint) == 0) res.Add(d.FullName);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return res;
        }

        static bool SkipDir(string full)
        {
            if (full.EndsWith(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase)) return true;
            if (full.EndsWith(@"\System Volume Information", StringComparison.OrdinalIgnoreCase)) return true;
            if (full.Equals(Util.Windows, StringComparison.OrdinalIgnoreCase)) return true;
            if (full.EndsWith(@"\WinSxS", StringComparison.OrdinalIgnoreCase)) return true;
            if (full.EndsWith(@"\node_modules", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static void Run(ScanContext ctx, List<ScanRoot> roots, bool deep)
        {
            // kullanici klasorleri once: bulgular erken gorunsun
            var queue = new ConcurrentQueue<ScanRoot>(roots.OrderByDescending(r => Util.Has(r.Path, @"\Users\") ? 1 : 0));
            int total = Math.Max(1, queue.Count), done = 0;
            var seen = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var workers = new Task[Util.Threads];
            for (int w = 0; w < workers.Length; w++)
                workers[w] = Task.Factory.StartNew(() =>
                {
                    ScanRoot r;
                    while (queue.TryDequeue(out r))
                    {
                        foreach (var f in Walker.Files(r.Path, r.Depth, SkipDir, ctx.Token))
                        {
                            // hizli modda kokler cakisabilir; derin modda cakisma yok, bellek harcanmasin
                            if (!deep && !seen.TryAdd(f.Path, true)) continue;
                            long n = Interlocked.Increment(ref ctx.FilesSeen);
                            if ((n & 511) == 0) ctx.Progress(Math.Min(0.99, done / (double)total), n.ToString("N0") + " dosya  " + r.Path);
                            try { Inspect(ctx, f, deep); }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }
                            catch (Exception ex) { ctx.Log("   (dosya atlandi: " + f.Path + ": " + ex.Message + ")"); }
                        }
                        Interlocked.Increment(ref done);
                    }
                }, ctx.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try { Task.WaitAll(workers); }
            catch (AggregateException ae)
            {
                if (ae.Flatten().InnerExceptions.Any(e => e is OperationCanceledException)) throw new OperationCanceledException();
                throw;
            }
            ctx.Token.ThrowIfCancellationRequested();
            ctx.Log("   " + ctx.FilesSeen.ToString("N0") + " dosya incelendi.");
        }

        static bool IsModFolder(string path)
        {
            int i = path.LastIndexOf('\\');
            if (i < 5) return false;
            string dir = path.Substring(0, i);
            return dir.EndsWith(@"\mods", StringComparison.OrdinalIgnoreCase);
        }

        static void Inspect(ScanContext ctx, FileEntry f, bool deep)
        {
            string path = f.Path, name = f.Name, ext = Util.Ext(name);
            if (Self.Is(path, name)) return;
            bool heavy = Sig.Heavy.IsMatch(path);
            if (CustomSearch.Active)
            {
                var custom = CustomSearch.InText(name);
                if (custom.Count > 0) CustomSearch.Report(ctx, "dosya adi", name.ToLowerInvariant(), path, custom, f.WriteTime);
            }

            if (OddName.IsMatch(name))
            {
                int us = 0;
                string uw = "";
                if (Regex.IsMatch(name, "[\u202A-\u202E\u2066-\u2069]")) { us = 65; uw = "sag-sol yon degistirici karakter (uzanti gizleme hilesi)"; }
                else if (Regex.IsMatch(name, "[\u200B-\u200F\u2060-\u2064\uFEFF]") && IntExt.Contains(ext)) { us = 45; uw = "gorunmeyen (sifir genislikli) karakter"; }
                else if (IntExt.Contains(ext) && Regex.IsMatch(name, "[A-Za-z]") && Regex.IsMatch(name, "[\u0370-\u03FF\u0400-\u04FF]")) { us = 40; uw = "Latin harflerle karisik Kiril/Yunan benzer karakter"; }
                else if (IntExt.Contains(ext) && Regex.IsMatch(name, "[\uFF00-\uFFEF]")) { us = 35; uw = "tam genislikli (fullwidth) karakter"; }
                if (us > 0) ctx.Add("Dosya adinda gizli/benzer unicode karakter", name, path, us, "dosya adinda " + uw, f.WriteTime, "Evet", f.CreationTime);
            }

            if (IsModFolder(path) && (ext == ".jar" || ext == ".disabled")) ctx.ModDirs[path.Substring(0, path.LastIndexOf('\\'))] = true;

            if (!heavy)
            {
                if ((ext == ".jar" || (ext == ".zip" && SigDirs.IsMatch(path))) && f.Size < 104857600) ctx.JarCandidates[path] = true;
                if ((ext == ".exe" || ext == ".dll") && f.Size > 4096 && f.Size < 41943040) ctx.BinCandidates[path] = true;
                if (CfgExt.Contains(ext) && f.Size > 100 && f.Size < 3145728 && CfgDirs.IsMatch(path) && !LogDirs.IsMatch(path) && !name.StartsWith("launcher_profiles", StringComparison.OrdinalIgnoreCase))
                    ctx.CfgCandidates[path] = true;
            }
            if (ext == ".rar" || ext == ".7z") ArchiveEncryption(ctx, f);
            if ((ext == ".log" || ext == ".gz" || ext == ".txt") && LogDirs.IsMatch(path) && Sig.Launcher.IsMatch(path)) ctx.LogCandidates[path] = true;

            bool isInt = IntExt.Contains(ext);
            int score = 0;
            var why = new List<string>();
            if (isInt || ext.Length == 0)
            {
                var hit = Sig.Hit(name, true);
                if (hit != null && Sig.Score(hit, true) > 0)
                {
                    // asset/kutuphane klasorlerindeki zayif isimler gurultu
                    if (!(hit.Weak && heavy)) { score += Sig.Score(hit, true); why.Add("dosya adi: " + hit.Name); }
                }
            }
            if (DoubleExt.IsMatch(name)) { score += 55; why.Add("cift uzanti (gizlenmis calistirilabilir dosya)"); }
            if (name.IndexOf('\u202E') >= 0) { score += 60; why.Add("RTLO (ters yazdirma) uzanti hilesi"); }
            if ((ext == ".exe" || ext == ".jar" || ext == ".dll" || ext == ".bat" || ext == ".ps1" || ext == ".scr") && !heavy && UserDocs.IsMatch(path) && Sig.Gibberish(Util.BaseName(name)))
            { score += 30; why.Add("rastgele/anlamsiz karakterli dosya adi"); }

            if (f.CloudOnly) { Report(ctx, f, score, why); return; }

            string magic = "";
            bool disguise = DisguiseExt.Contains(ext);
            if (ext == ".tmp" && Regex.IsMatch(path, @"(?i)\\\.minecraft\\(mods|versions)\\")) disguise = true;
            if (f.Size >= 4 && !heavy && (((disguise || ext.Length == 0) && f.Size >= 20480) || ext == ".jar" || ext == ".exe" || ext == ".dll"))
                magic = Util.Magic(path);

            // guncelleyiciler (Steam .old, NVIDIA .bin...) imzali programlari yeniden adlandirir: gizleme sayilmaz
            if (magic == "MZ" && (disguise || ext.Length == 0) && Util.Signed(path)) magic = "";
            // zip tabanli bicim cok (msix, oyun harita paketleri...): gizlenmis JAR sayilmasi icin icinde .class olmali
            if (magic == "PK" && (disguise || ext == ".exe" || ext == ".dll") && !HasClassFiles(path)) magic = "";
            if (magic == "MZ" && (disguise || ext.Length == 0) && Util.Zone(path) == "system")
            {
                score += 25;
                why.Add("Program Files icinde uzantisi farkli imzasiz program (uygulamanin kendi dosyasi olabilir)");
                magic = "";
            }
            if (magic == "MZ" && (disguise || ext.Length == 0))
            { score += 60; why.Add("uzanti " + (ext.Length > 0 ? ext : "(uzantisiz)") + " ama icerik EXE/DLL (MZ) - uzanti degistirilmis/silinmis"); }
            else if (magic == "PK" && (disguise || ext == ".exe" || ext == ".dll"))
            { score += 45; why.Add("uzanti " + ext + " ama icerik ZIP/JAR (PK) - uzanti degistirilmis"); }
            else if (magic == "OTHER" && ext == ".jar") { score += 35; why.Add(".jar uzantili ama gercek jar/zip degil (sifreli/bozuk olabilir)"); }
            else if (magic == "OTHER" && (ext == ".exe" || ext == ".dll") && Util.Has(path, @"\Users\")) { score += 40; why.Add(ext + " uzantili ama gercek program degil"); }

            bool zipContent = magic == "PK" && (disguise || ext == ".exe" || ext == ".dll");
            if (zipContent && f.Size < 104857600) ctx.JarCandidates[path] = true;
            if (magic == "MZ" && (disguise || ext.Length == 0) && f.Size < 41943040) ctx.BinCandidates[path] = true;

            if (!heavy && (ext == ".jar" || zipContent) && f.Size < 157286400) JarNames(path, ref score, why);

            if (!heavy && (!deep || Util.Has(path, @"\Users\"))) AlternateStreams(ctx, f);

            if (ext == ".exe" && SigDirs.IsMatch(path) && !Util.Signed(path)) { score += 20; why.Add("imzasiz exe"); }

            if ((ext == ".bat" || ext == ".cmd" || ext == ".ps1" || ext == ".vbs" || ext == ".hta" || ext == ".wsf") && f.Size < 1048576 && !heavy && Util.Has(path, @"\Users\"))
            {
                var m = ScriptDanger.Match(File.ReadAllText(Native.Long(path)));
                if (m.Success) { score += 45; why.Add("script icinde uzaktan kod calistirma / iz silme komutu: " + (m.Value.Length > 80 ? m.Value.Substring(0, 80) : m.Value)); }
            }

            if (isInt)
            {
                string host, refer;
                if (Util.ZoneIdentifier(path, out host, out refer))
                {
                    string site = Sig.CheatSite(host + " " + refer);
                    if (site.Length > 0) { score = 100; why.Add("KESIN: hile sitesinden indirilmis (" + site + ")"); }
                }
            }
            Report(ctx, f, score, why);
        }

        static bool HasClassFiles(string path)
        {
            try
            {
                using (var fs = Util.Open(path))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                    return zip.Entries.Any(e => e.FullName.EndsWith(".class", StringComparison.OrdinalIgnoreCase));
            }
            // okunamayan arsiv: icerik bilinmiyor, supheli say
            catch (InvalidDataException) { return true; }
        }

        static void Report(ScanContext ctx, FileEntry f, int score, List<string> why)
        {
            if (score < 10) return;
            string src = Util.DownloadSource(f.Path);
            if (src.Length > 0) why.Add(src);
            ctx.Add("Dosya taramasi", f.Name.ToLowerInvariant(), f.Path, Math.Min(100, score), string.Join("; ", why), f.WriteTime, "Evet", f.CreationTime);
        }

        static void JarNames(string path, ref int score, List<string> why)
        {
            string hit = null, chit = null, agent = null;
            try
            {
                using (var fs = Util.Open(path))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                    foreach (var e in zip.Entries)
                    {
                        string n = e.FullName;
                        if (n.EndsWith(".class", StringComparison.Ordinal))
                        {
                            if (hit == null)
                            {
                                var h = Sig.Hit(n, false);
                                // "RichClient" = Discord Rich Presence kutuphanesi sinifi
                                if (h != null && h.Name != "richclient") hit = h.Name;
                            }
                            if (chit == null)
                            {
                                var m = Sig.ClassName.Match(n);
                                if (m.Success) chit = m.Groups[1].Value;
                            }
                        }
                        else if (n == "META-INF/MANIFEST.MF" && e.Length < 1048576)
                        {
                            using (var sr = new StreamReader(e.Open()))
                            {
                                var m = Regex.Match(sr.ReadToEnd(), @"(?im)^(Premain-Class|Agent-Class|Launcher-Agent-Class):\s*(\S+)");
                                if (m.Success) agent = m.Groups[2].Value;
                            }
                        }
                    }
            }
            catch (InvalidDataException) { }
            if (hit != null) { score += 40; why.Add("jar ICINDE hile modulu/istemci ismi: " + hit); }
            if (chit != null) { score += 25; why.Add("jar ICINDE supheli class adi: " + chit); }
            if (agent != null) { score += 30; why.Add("jar bir Java agent (" + agent + ") - oyuna kod enjekte edebilir"); }
        }

        static readonly Regex NormalStream = new Regex(@"^(Zone\.Identifier|Win32App_\d+|SmartScreen|encryptable|com\.dropbox\.attrs|com\.dropbox\.attributes|AFP_AfpInfo|OECustomProperty|ms-properties|StreamedFileState)$", RegexOptions.IgnoreCase);

        static void AlternateStreams(ScanContext ctx, FileEntry f)
        {
            foreach (var s in Native.Streams(f.Path))
            {
                if (NormalStream.IsMatch(s.Key)) continue;
                int score = s.Value >= 1024 ? 45 : 30;
                string why = "gizli veri akisi (ADS): " + s.Key + " (" + s.Value + " bayt)";
                if (Regex.IsMatch(s.Key, @"(?i)\.(exe|dll|jar|bat|ps1|cmd|vbs)$")) { score = Math.Max(score, 60); why += " - kod uzantili"; }
                if (s.Value >= 2)
                {
                    var b = Native.ReadStream(f.Path, s.Key, 2);
                    if (b != null && b.Length == 2 && b[0] == 0x4D && b[1] == 0x5A) { score = 80; why += " - icerik EXE/DLL (MZ)"; }
                }
                ctx.Add("ADS (gizli veri akisi)", f.Name.ToLowerInvariant() + ":" + s.Key.ToLowerInvariant(), f.Path + ":" + s.Key, score, why, f.WriteTime, "Evet", f.CreationTime);
            }
        }

        // sifreli rar/7z: icerigi okunamaz, kullanici klasorlerindeyse bildir
        static void ArchiveEncryption(ScanContext ctx, FileEntry f)
        {
            if (f.CloudOnly || f.Size < 32 || !Util.Has(f.Path, @"\Users\")) return;
            try
            {
                var info = ContentScan.EncryptionInfo(f.Path);
                if (info.Length > 0)
                    ctx.Add("Sifreli arsiv", "arsiv: " + f.Name.ToLowerInvariant(), f.Path, 35, info + " | icerigi okunamadi, elle ac ve bak", f.WriteTime, "Evet", f.CreationTime);
            }
            catch (IOException) { }
        }
    }
}
