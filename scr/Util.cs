using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LitusScanner
{
    public struct FileEntry
    {
        public string Path;
        public string Name;
        public long Size;
        public uint Attributes;
        public long Created;
        public long Written;

        public DateTime? CreationTime { get { return Native.FileTime(Created); } }
        public DateTime? WriteTime { get { return Native.FileTime(Written); } }
        // bulutta duran (indirilmemis) dosyayi acmak indirmeye yol acar
        public bool CloudOnly { get { return (Attributes & 0x00441000) != 0; } }
    }

    public static class Util
    {
        public static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        public static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        static readonly RegexOptions CI = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
        static readonly Regex ZoneUser = new Regex(@"\\Users\\[^\\]+\\(Downloads|Desktop|Documents|Music|Videos|Pictures|OneDrive[^\\]*)\\", CI);
        static readonly Regex ZoneTemp = new Regex(@"\\AppData\\Local\\Temp\\|\\Windows\\Temp\\|\\Temp\\", CI);
        static readonly Regex ZoneApp = new Regex(@"\\AppData\\", CI);
        static readonly Regex ZoneShared = new Regex(@"\\Users\\Public\\|\\ProgramData\\", CI);
        static readonly Regex ZoneSystem = new Regex(@"\\Program Files( \(x86\))?\\|\\WindowsApps\\", CI);

        public static bool Starts(string s, string prefix) { return s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase); }
        public static bool Has(string s, string part) { return s.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0; }

        public static bool SysPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p.Substring(4);
            if (p.Length < 4 || p[1] != ':' || p[2] != '\\') return false;
            string rest = p.Substring(3);
            return Starts(rest, @"WINDOWS\") || Starts(rest, @"PROGRAM FILES\") || Starts(rest, @"PROGRAM FILES (X86)\");
        }

        public static string Zone(string p)
        {
            if (ZoneUser.IsMatch(p)) return "user";
            if (ZoneTemp.IsMatch(p)) return "temp";
            if (ZoneApp.IsMatch(p)) return "appdata";
            if (ZoneShared.IsMatch(p)) return "shared";
            if (SysPath(p) || ZoneSystem.IsMatch(p)) return "system";
            return "other";
        }

        public static string Leaf(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            p = p.TrimEnd('\\', '/');
            int i = p.LastIndexOfAny(new[] { '\\', '/' });
            return i >= 0 ? p.Substring(i + 1) : p;
        }

        public static string Ext(string name)
        {
            int dot = name.LastIndexOf('.');
            int slash = name.LastIndexOf('\\');
            return dot > slash ? name.Substring(dot).ToLowerInvariant() : "";
        }

        public static string BaseName(string name)
        {
            string leaf = Leaf(name);
            int dot = leaf.LastIndexOf('.');
            return dot > 0 ? leaf.Substring(0, dot) : leaf;
        }

        static readonly ConcurrentDictionary<string, bool> sigCache = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // PE dosyasinda gomulu imza tablosu var mi (hizli on kontrol)
        static bool HasEmbeddedSig(string p)
        {
            try
            {
                using (var fs = Open(p))
                {
                    var b = new byte[1024];
                    int n = fs.Read(b, 0, b.Length);
                    if (n < 256 || b[0] != 0x4D || b[1] != 0x5A) return true;
                    int pe = BitConverter.ToInt32(b, 0x3C);
                    if (pe < 64 || pe + 200 > n) return true;
                    if (b[pe] != 0x50 || b[pe + 1] != 0x45) return true;
                    int dd = pe + 24 + (BitConverter.ToUInt16(b, pe + 24) == 0x20B ? 112 : 96);
                    return BitConverter.ToUInt32(b, dd + 36) > 0;
                }
            }
            catch { return true; }
        }

        public static bool Signed(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            return sigCache.GetOrAdd(p, path =>
            {
                try
                {
                    if (!File.Exists(path)) return false;
                    bool sys = SysPath(path);
                    if (!sys) return HasEmbeddedSig(path) && Native.VerifyEmbedded(path);
                    return (HasEmbeddedSig(path) && Native.VerifyEmbedded(path)) || Native.VerifyCatalog(path);
                }
                catch { return false; }
            });
        }

        public static FileStream Open(string p)
        {
            return new FileStream(Native.Long(p), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        public static byte[] ReadBytes(string p, int max)
        {
            using (var fs = Open(p))
            {
                long len = Math.Min(fs.Length, max);
                var b = new byte[len];
                int off = 0;
                while (off < b.Length)
                {
                    int c = fs.Read(b, off, b.Length - off);
                    if (c <= 0) break;
                    off += c;
                }
                if (off != b.Length) Array.Resize(ref b, off);
                return b;
            }
        }

        public static string Magic(string p)
        {
            try
            {
                var b = ReadBytes(p, 4);
                if (b.Length >= 2 && b[0] == 0x4D && b[1] == 0x5A) return "MZ";
                if (b.Length >= 4 && b[0] == 0x50 && b[1] == 0x4B && b[2] == 3 && b[3] == 4) return "PK";
                if (b.Length >= 2) return "OTHER";
            }
            catch { }
            return "";
        }

        public static string Sha1(string p)
        {
            try
            {
                using (var sha = SHA1.Create())
                using (var fs = Open(p))
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
            catch { return ""; }
        }

        public static string Sha256(string p)
        {
            using (var sha = SHA256.Create())
            using (var fs = Open(p))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        // Zone.Identifier akisi: (HostUrl, ReferrerUrl)
        public static bool ZoneIdentifier(string p, out string host, out string referrer)
        {
            host = "";
            referrer = "";
            try
            {
                var b = Native.ReadStream(p, "Zone.Identifier", 8192);
                if (b == null) return false;
                foreach (var line in Encoding.UTF8.GetString(b).Split('\n'))
                {
                    string l = line.Trim();
                    if (l.StartsWith("HostUrl=", StringComparison.Ordinal)) host = l.Substring(8);
                    else if (l.StartsWith("ReferrerUrl=", StringComparison.Ordinal)) referrer = l.Substring(12);
                }
                return true;
            }
            catch { return false; }
        }

        public static string SiteName(string u)
        {
            if (Regex.IsMatch(u, @"discord(app)?\.(com|net)", CI)) return "Discord";
            if (Has(u, "mediafire.com")) return "MediaFire";
            if (Has(u, "mega.nz") || Has(u, "mega.co.nz")) return "MEGA";
            if (Has(u, "dropbox.com")) return "Dropbox";
            if (Has(u, "drive.google.com") || Has(u, "docs.google.com")) return "Google Drive";
            if (Has(u, "github.com") || Has(u, "githubusercontent.com")) return "GitHub";
            if (Has(u, "modrinth.com")) return "Modrinth";
            if (Has(u, "curseforge.com")) return "CurseForge";
            if (Regex.IsMatch(u, @"gofile\.io|pixeldrain\.com|anonfiles|transfer\.sh|workupload\.com|file\.io|catbox\.moe|sendspace\.com|1fichier\.com", CI)) return "dosya paylasim sitesi";
            var m = Regex.Match(u, @"https?://(?:www\.)?([^/?#:]+)", CI);
            return m.Success ? m.Groups[1].Value : "";
        }

        // "NEREDEN INDIRILDI" metni; adres yoksa bos
        public static string DownloadSource(string p)
        {
            string host, refer;
            if (ZoneIdentifier(p, out host, out refer) && (host.Length > 0 || refer.Length > 0))
            {
                string site = SiteName(host + " " + refer);
                return "NEREDEN INDIRILDI: " + (site.Length > 0 ? "[" + site + "] " : "") + host + (refer.Length > 0 ? " | sayfa: " + refer : "");
            }
            string br;
            if (Browser.DownloadIndex.TryGetValue(p, out br)) return "NEREDEN INDIRILDI: " + br;
            return "";
        }

        // ---------------- surucu / aygit yolu cozumleme ----------------
        static List<string> drives;
        static Dictionary<string, string> volMap;
        static readonly object driveLock = new object();

        public static List<string> Drives
        {
            get
            {
                lock (driveLock)
                {
                    if (drives != null) return drives;
                    var l = new List<string>();
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var d in DriveInfo.GetDrives())
                    {
                        try
                        {
                            if (!d.IsReady) continue;
                            string dl = d.Name.Substring(0, 2).ToUpperInvariant();
                            l.Add(dl);
                            var sb = new StringBuilder(512);
                            if (Native.QueryDosDevice(dl, sb, 512) > 0) map[sb.ToString()] = dl;
                        }
                        catch { }
                    }
                    volMap = map;
                    return drives = l;
                }
            }
        }

        public static void ResetDrives() { lock (driveLock) drives = null; }

        public static void PathInfo(string p, out bool exists, out bool removed)
        {
            exists = false;
            removed = false;
            if (string.IsNullOrEmpty(p)) return;
            if (p.Length > 2 && p[1] == ':' && !Drives.Contains(p.Substring(0, 2).ToUpperInvariant())) { removed = true; return; }
            if (p.StartsWith("(", StringComparison.Ordinal)) { removed = true; return; }
            try { exists = File.Exists(p) || Directory.Exists(p); } catch { }
        }

        public static string ResolveDevice(string p)
        {
            var m = Regex.Match(p, @"^(\\Device\\HarddiskVolume\d+)(\\.*)$", CI);
            if (!m.Success) return p;
            var unused = Drives;
            string dl;
            if (volMap.TryGetValue(m.Groups[1].Value, out dl)) return dl + m.Groups[2].Value;
            return "(cikarilmis/eski surucu)" + m.Groups[2].Value;
        }

        // ---------------- paralel yardimci ----------------
        public static int Threads { get { return Math.Min(12, Math.Max(2, Environment.ProcessorCount - 1)); } }

        public static void Parallelize<T>(ScanContext ctx, IList<T> items, Action<T> body, Func<T, string> label, int threads = 0)
        {
            if (items.Count == 0) return;
            int done = 0;
            var po = new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Threads, CancellationToken = ctx.Token };
            Parallel.ForEach(Partitioner.Create(items, true), po, item =>
            {
                try { body(item); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ctx.Log("   (atlandi) " + label(item) + ": " + ex.Message); }
                int d = System.Threading.Interlocked.Increment(ref done);
                ctx.Progress(d / (double)items.Count, d + "/" + items.Count + "  " + label(item));
            });
        }
    }

    // Reparse noktalarini (junction/symlink) izlemeyen, erisim hatalarinda durmayan hizli gezgin
    public static class Walker
    {
        public static IEnumerable<FileEntry> Files(string root, int maxDepth, Func<string, bool> skipDir, System.Threading.CancellationToken token)
        {
            var stack = new Stack<KeyValuePair<string, int>>();
            stack.Push(new KeyValuePair<string, int>(root.TrimEnd('\\'), 0));
            while (stack.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var cur = stack.Pop();
                Native.WIN32_FIND_DATA d;
                IntPtr h = Native.FindFirstFileEx(Native.Long(cur.Key) + @"\*", 1, out d, 0, IntPtr.Zero, 2);
                if (h == new IntPtr(-1)) continue;
                try
                {
                    do
                    {
                        if (d.FileName == "." || d.FileName == "..") continue;
                        string full = cur.Key + "\\" + d.FileName;
                        if ((d.Attributes & 0x10) != 0)
                        {
                            bool reparse = (d.Attributes & 0x400) != 0 && (d.Reserved0 == 0xA0000003 || d.Reserved0 == 0xA000000C);
                            if (!reparse && cur.Value < maxDepth && (skipDir == null || !skipDir(full)))
                                stack.Push(new KeyValuePair<string, int>(full, cur.Value + 1));
                            continue;
                        }
                        yield return new FileEntry
                        {
                            Path = full,
                            Name = d.FileName,
                            Size = ((long)d.SizeHigh << 32) | d.SizeLow,
                            Attributes = d.Attributes,
                            Created = ((long)d.CreationHigh << 32) | d.CreationLow,
                            Written = ((long)d.WriteHigh << 32) | d.WriteLow
                        };
                    } while (Native.FindNextFile(h, out d));
                }
                finally { Native.FindClose(h); }
            }
        }
    }
}
