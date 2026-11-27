using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LitusScanner
{
    // Calistirma gecmisi: Prefetch, BAM, UserAssist, MuiCache, Uyumluluk, Shimcache, Recent, Jump List, geri donusum kutusu
    public static class HistoryScan
    {
        static readonly string[] ExecExt = { ".exe", ".dll", ".scr", ".com", ".msi" };
        static readonly string[] CodeExt = { ".exe", ".dll", ".scr", ".com", ".msi", ".jar", ".bat", ".cmd", ".ps1", ".vbs" };

        // Calistirilmis bir program kaydini degerlendirir (orijinal Eval-Exec)
        public static void Eval(ScanContext ctx, string source, string path, bool exists, bool removed, DateTime? last, DateTime? first, string note, bool noLoc = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string leaf = Util.Leaf(path);
            if (leaf.Length == 0) return;
            string zone = noLoc ? "other" : Util.Zone(path);
            var hit = Sig.Hit(leaf, true);
            string ext = Util.Ext(leaf);
            bool isCode = CodeExt.Contains(ext);
            int score = 0;
            var why = new List<string>();
            if (hit != null && Sig.Score(hit, true) > 0) { score += Sig.Score(hit, true); why.Add("isim eslesmesi: " + hit.Name); }
            if (hit == null && !isCode) return;
            if (isCode && !noLoc && zone != "system")
            {
                string b = Util.BaseName(leaf);
                if (Sig.MixedRandom(b) || Sig.Gibberish(b)) { score += 25; why.Add("rastgele/anlamsiz karakterli dosya adi"); }
            }
            if (!noLoc)
            {
                if (zone == "system" && score == 0) return;
                if (removed) { score += 30; why.Add("cikarilmis/eski surucuden calistirilmis"); }
                else if (zone == "user" || zone == "temp")
                {
                    if (!exists) { score += 30; why.Add("kullanici/temp klasorunden calistirilmis, su an SILINMIS"); }
                    else
                    {
                        score += 12; why.Add("kullanici/temp klasorunden calistirilmis");
                        if (ExecExt.Contains(ext) && !Util.Signed(path)) { score += 20; why.Add("imzasiz calistirilabilir dosya"); }
                    }
                }
                else if (zone == "shared")
                {
                    if (!exists) { score += 20; why.Add("ortak klasorden calistirilmis, SILINMIS"); }
                    else if (ExecExt.Contains(ext) && !Util.Signed(path)) { score += 15; why.Add("ortak klasorde imzasiz program"); }
                }
                else if (zone == "appdata") { if (!exists) { score += 12; why.Add("AppData programi, su an yok"); } }
                else if (zone == "other") { if (!exists) { score += 12; why.Add("calistirilmis, su an bulunamiyor"); } }
            }
            bool benign = false;
            if (Sig.Benign.IsMatch(leaf) && score < 40) { benign = true; score -= 15; }
            if (leaf.Equals("dismhost.exe", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(path, @"(?i)\\Temp\\\{?[0-9A-F]{8}(-[0-9A-F]{4}){3}-[0-9A-F]{12}\}?\\dismhost\.exe$"))
                if (!exists || Util.Signed(path)) { benign = true; score = Math.Min(score, 10); }
            if (score < 10) return;
            string nt = string.Join("; ", why);
            if (!string.IsNullOrEmpty(note)) nt += " | " + note;
            if (exists && score >= 20)
            {
                string h, r;
                if (Util.ZoneIdentifier(path, out h, out r) && h.Length + r.Length > 0) nt += " | indirildigi adres: " + h + (r.Length > 0 ? " ref: " + r : "");
            }
            ctx.Add(source, leaf.ToLowerInvariant(), path, Math.Min(100, score), nt, last, noLoc ? "Bilinmiyor" : (exists ? "Evet" : "Hayir"), first, null, benign);
        }

        static void EvalPath(ScanContext ctx, string source, string path, DateTime? last, DateTime? first, string note)
        {
            bool ex, rm;
            Util.PathInfo(path, out ex, out rm);
            Eval(ctx, source, path, ex, rm, last, first, note);
        }

        public static void Run(ScanContext ctx, bool deep)
        {
            var steps = new List<Tuple<string, Action>>
            {
                Tuple.Create<string, Action>("Prefetch", () => Prefetch(ctx)),
                Tuple.Create<string, Action>("BAM", () => Bam(ctx)),
                Tuple.Create<string, Action>("UserAssist", () => UserAssist(ctx)),
                Tuple.Create<string, Action>("MuiCache / Uyumluluk / RunMRU", () => ShellKeys(ctx)),
                Tuple.Create<string, Action>("Recent / Jump List", () => Recent(ctx, deep)),
                Tuple.Create<string, Action>("Geri donusum kutusu", () => RecycleBin(ctx))
            };
            if (deep) steps.Add(Tuple.Create<string, Action>("Shimcache", () => Shimcache(ctx)));
            for (int i = 0; i < steps.Count; i++)
            {
                ctx.Token.ThrowIfCancellationRequested();
                ctx.Progress(i / (double)steps.Count, steps[i].Item1);
                try { steps[i].Item2(); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ctx.Log("   (" + steps[i].Item1 + " okunamadi: " + ex.Message + ")"); }
            }
        }

        // ---------------- Prefetch ----------------
        public class Pf
        {
            public string Exe = "";
            public List<DateTime> Runs = new List<DateTime>();
            public string[] Paths = new string[0];
        }

        public class Deleted
        {
            public string Original = "";
            public DateTime? Time;
            public bool StillInBin;
        }

        public static List<Deleted> RecycleEntries(string drive)
        {
            var res = new List<Deleted>();
            string bin = drive + @"\$Recycle.Bin";
            if (!Directory.Exists(bin)) return res;
            DirectoryInfo[] sids;
            try { sids = new DirectoryInfo(bin).GetDirectories(); }
            catch (IOException) { return res; }
            catch (UnauthorizedAccessException) { return res; }
            foreach (var sd in sids)
            {
                FileInfo[] infos;
                try { infos = sd.GetFiles("$I*"); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (var fi in infos)
                {
                    try
                    {
                        var b = File.ReadAllBytes(fi.FullName);
                        if (b.Length < 28) continue;
                        long ver = BitConverter.ToInt64(b, 0);
                        string orig = ver == 2
                            ? Encoding.Unicode.GetString(b, 28, Math.Max(0, Math.Min(BitConverter.ToInt32(b, 24) * 2, b.Length - 28))).TrimEnd('\0')
                            : Encoding.Unicode.GetString(b, 24, b.Length - 24).TrimEnd('\0');
                        res.Add(new Deleted { Original = orig, Time = Native.FileTime(BitConverter.ToInt64(b, 16)), StillInBin = File.Exists(Path.Combine(sd.FullName, "$R" + fi.Name.Substring(2))) });
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            return res;
        }

        public static Pf ReadPrefetch(string file)
        {
            var res = new Pf();
            try
            {
                var raw = File.ReadAllBytes(file);
                var data = raw;
                if (raw.Length > 8 && raw[0] == 0x4D && raw[1] == 0x41 && raw[2] == 0x4D)
                {
                    var comp = new byte[raw.Length - 8];
                    Array.Copy(raw, 8, comp, 0, comp.Length);
                    data = Native.Xpress(comp, BitConverter.ToUInt32(raw, 4));
                }
                if (data == null || data.Length < 200 || Encoding.ASCII.GetString(data, 4, 4) != "SCCA") return res;
                uint ver = BitConverter.ToUInt32(data, 0);
                res.Exe = Encoding.Unicode.GetString(data, 16, 60).Split('\0')[0];
                int count = ver >= 26 ? 8 : 1;
                int start = ver == 17 ? 120 : 128;
                for (int i = 0; i < count; i++)
                {
                    var t = Native.FileTime(BitConverter.ToInt64(data, start + 8 * i));
                    if (t.HasValue) res.Runs.Add(t.Value);
                }
                int so = BitConverter.ToInt32(data, 100), sl = BitConverter.ToInt32(data, 104);
                if (so > 0 && sl > 0 && (long)so + sl <= data.Length)
                    res.Paths = Encoding.Unicode.GetString(data, so, sl).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            }
            catch { }
            return res;
        }

        static Dictionary<string, string> serialMap;

        public static string ResolveVolume(string p, out bool removed)
        {
            removed = false;
            var m = Regex.Match(p, @"^\\VOLUME\{[0-9a-fA-F]+-([0-9a-fA-F]{8})\}(\\.*)$");
            if (!m.Success) return Util.ResolveDevice(p);
            if (serialMap == null)
            {
                serialMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    using (var s = new System.Management.ManagementObjectSearcher("SELECT DeviceID, VolumeSerialNumber FROM Win32_LogicalDisk"))
                    using (var col = s.Get())
                        foreach (System.Management.ManagementObject o in col)
                            if (o["VolumeSerialNumber"] != null) serialMap[(string)o["VolumeSerialNumber"]] = (string)o["DeviceID"];
                }
                catch { }
            }
            string dl;
            if (serialMap.TryGetValue(m.Groups[1].Value, out dl)) return dl + m.Groups[2].Value;
            removed = true;
            return "(cikarilmis/eski surucu)" + m.Groups[2].Value;
        }

        static void Prefetch(ScanContext ctx)
        {
            var files = new DirectoryInfo(Path.Combine(Util.Windows, "Prefetch")).GetFiles("*.pf");
            foreach (var f in files)
            {
                ctx.Token.ThrowIfCancellationRequested();
                var pf = ReadPrefetch(f.FullName);
                string exe = pf.Exe.Length > 0 ? pf.Exe : Util.BaseName(f.Name).Split('-')[0];
                DateTime last = f.LastWriteTime;
                string note = "";
                if (pf.Runs.Count > 0)
                {
                    var sorted = pf.Runs.OrderByDescending(x => x).ToList();
                    last = sorted[0];
                    note = "Prefetch calisma saatleri: " + string.Join(", ", sorted.Take(8).Select(x => Fmt.Date(x)));
                }
                string full = pf.Paths.FirstOrDefault(s => s.EndsWith("\\" + exe, StringComparison.OrdinalIgnoreCase));
                if (full != null)
                {
                    bool removed, exists = false;
                    string path = ResolveVolume(full, out removed);
                    if (!removed) exists = File.Exists(path);
                    Eval(ctx, "Prefetch", path, exists, removed, last, f.CreationTime, note);
                }
                else Eval(ctx, "Prefetch", exe, false, false, last, f.CreationTime, note, true);

                // java ile acilan dosyalar: uzantisi degistirilmis jar yakalamak icin
                if (Regex.IsMatch(exe, "(?i)^javaw?\\.exe$"))
                    foreach (var lp in pf.Paths)
                    {
                        bool removed;
                        string path = ResolveVolume(lp, out removed);
                        string leaf = Util.Leaf(path);
                        var hit = Sig.Hit(leaf, false);
                        string ext = Util.Ext(leaf);
                        string z = Util.Zone(path);
                        bool userArea = z == "user" || z == "temp";
                        if (hit == null && !(userArea && ext == ".jar")) continue;
                        bool exists = !removed && File.Exists(path);
                        ctx.Add("JAVA Prefetch (acilan dosya)", leaf.ToLowerInvariant(), path, hit != null ? 70 : 30, "java calisirken bu dosyayi acmis" + (hit != null ? " | isim: " + hit.Name : ""), last, exists ? "Evet" : "Hayir");
                    }
            }
            ctx.Log("   " + files.Length + " Prefetch kaydi incelendi.");
        }

        // ---------------- BAM ----------------
        static void Bam(ScanContext ctx)
        {
            int n = 0;
            foreach (var root in new[] { @"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings", @"SYSTEM\CurrentControlSet\Services\bam\UserSettings" })
                using (var k = SystemScan.Hklm.OpenSubKey(root))
                {
                    if (k == null) continue;
                    foreach (var sid in k.GetSubKeyNames())
                        using (var sk = k.OpenSubKey(sid))
                            foreach (var vn in sk.GetValueNames())
                            {
                                if (!Regex.IsMatch(vn, @"^\\Device\\|^[A-Za-z]:\\")) continue;
                                var b = sk.GetValue(vn) as byte[];
                                DateTime? t = b != null && b.Length >= 8 ? Native.FileTime(BitConverter.ToInt64(b, 0)) : null;
                                if (t.HasValue && t > DateTime.Now.AddMinutes(10))
                                    ctx.AddSys("BAM'de GELECEK tarihli kayıt var", 55, "Sistem saati ileri alınıp program çalıştırılmış olabilir: " + vn, t);
                                EvalPath(ctx, "BAM", Util.ResolveDevice(vn), t, null, "BAM son calistirma kaydi");
                                n++;
                            }
                }
            if (n == 0) ctx.AddSys("BAM kayıtları okunamadı/boş", 25, "BAM altında kayıt yok (servis kapalı, anahtar silinmiş veya yönetici değil).");
        }

        // ---------------- UserAssist ----------------
        public static string Rot13(string s)
        {
            var c = s.ToCharArray();
            for (int i = 0; i < c.Length; i++)
            {
                if (c[i] >= 'A' && c[i] <= 'Z') c[i] = (char)((c[i] - 'A' + 13) % 26 + 'A');
                else if (c[i] >= 'a' && c[i] <= 'z') c[i] = (char)((c[i] - 'a' + 13) % 26 + 'a');
            }
            return new string(c);
        }

        static void UserAssist(ScanContext ctx)
        {
            var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "{374DE290-123F-4565-9164-39C4925E467B}", Util.Profile + @"\Downloads" },
                { "{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", Util.Profile + @"\Desktop" },
                { "{FDD39AD0-238F-46AF-ADB4-6C85480369C7}", Util.Profile + @"\Documents" },
                { "{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}", Util.AppData },
                { "{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", Util.LocalAppData },
                { "{5E6C858F-0E22-4760-9AFE-EA3317B67173}", Util.Profile },
                { "{6D809377-6AF0-444B-8957-A3773F02200E}", @"C:\Program Files" },
                { "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", @"C:\Program Files (x86)" },
                { "{F38BF404-1D43-42F2-9305-67DE0B28FC23}", Util.Windows },
                { "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", Util.Windows + @"\System32" }
            };
            using (var k = SystemScan.Hkcu.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist"))
            {
                if (k == null) return;
                foreach (var g in k.GetSubKeyNames())
                    using (var ck = k.OpenSubKey(g + @"\Count"))
                    {
                        if (ck == null) continue;
                        foreach (var vn in ck.GetValueNames())
                        {
                            string dec = Rot13(vn);
                            if (!dec.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                            if (dec.Length > 38 && known.ContainsKey(dec.Substring(0, 38))) dec = known[dec.Substring(0, 38)] + dec.Substring(38);
                            if (!Regex.IsMatch(dec, @"^[A-Za-z]:\\")) continue;
                            var b = ck.GetValue(vn) as byte[];
                            DateTime? t = null;
                            string note = "";
                            if (b != null && b.Length >= 68)
                            {
                                t = Native.FileTime(BitConverter.ToInt64(b, 60));
                                note = "UserAssist calistirma sayisi: " + BitConverter.ToUInt32(b, 4);
                            }
                            EvalPath(ctx, "UserAssist", dec, t, null, note);
                        }
                    }
            }
        }

        static void ShellKeys(ScanContext ctx)
        {
            using (var k = SystemScan.Hkcu.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache"))
                if (k != null)
                    foreach (var vn in k.GetValueNames())
                    {
                        var m = Regex.Match(vn, @"^([A-Za-z]:\\.+\.(exe|jar|bat|scr|com))(\.[A-Za-z]+)?$", RegexOptions.IgnoreCase);
                        if (m.Success) EvalPath(ctx, "MuiCache", m.Groups[1].Value, null, null, "MuiCache kaydi");
                    }
            using (var k = SystemScan.Hkcu.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store"))
                if (k != null)
                    foreach (var vn in k.GetValueNames())
                        if (Regex.IsMatch(vn, @"^[A-Za-z]:\\")) EvalPath(ctx, "Uyumluluk kaydi", vn, null, null, "Compatibility Assistant kaydi");
            using (var k = SystemScan.Hkcu.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU"))
                if (k != null)
                    foreach (var vn in k.GetValueNames())
                    {
                        var s = k.GetValue(vn) as string;
                        if (string.IsNullOrEmpty(s) || vn == "MRUList") continue;
                        if (s.EndsWith("\\1", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 2);
                        var hit = Sig.Hit(s, false);
                        if (hit != null) ctx.Add("Calistir (Win+R) gecmisi", s.ToLowerInvariant(), "RunMRU", 55, "isim eslesmesi: " + hit.Name, Native.KeyTime(k), "Bilinmiyor");
                    }
            // dosya acma/kaydetme pencerelerinde secilen dosyalar
            foreach (var root in new[] { @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\OpenSavePidlMRU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs", @"Software\WinRAR\ArcHistory", @"Software\7-Zip\Compression", @"Software\Microsoft\Windows\CurrentVersion\Explorer\WordWheelQuery" })
                using (var k = SystemScan.Hkcu.OpenSubKey(root))
                    if (k != null) RegistryNames(ctx, k, root, 0);
        }

        static void RegistryNames(ScanContext ctx, RegistryKey k, string label, int depth)
        {
            foreach (var vn in k.GetValueNames())
            {
                var v = k.GetValue(vn);
                var texts = new List<string>();
                var bytes = v as byte[];
                if (bytes != null) texts.AddRange(Encoding.Unicode.GetString(bytes).Split('\0').Where(x => x.Length > 3 && x.Length < 260));
                else if (v is string[]) texts.AddRange((string[])v);
                else if (v is string) texts.Add((string)v);
                foreach (var t in texts)
                {
                    var hit = Sig.Hit(t, false);
                    if (hit == null) continue;
                    ctx.Add("Kayit defteri izi", Util.Leaf(t).ToLowerInvariant(), t, 40, "isim eslesmesi: " + hit.Name + " | " + label, Native.KeyTime(k), "Bilinmiyor");
                    break;
                }
            }
            if (depth < 2)
                foreach (var s in k.GetSubKeyNames())
                    using (var sk = k.OpenSubKey(s))
                        if (sk != null) RegistryNames(ctx, sk, label + "\\" + s, depth + 1);
        }

        // ---------------- Shimcache ----------------
        static readonly Regex PathRx = new Regex(@"[A-Za-z]:\\[^\x00-\x1f""<>|*?:]{2,250}?\.(exe|jar|bat|ps1|scr|cmd|vbs)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        static void Shimcache(ScanContext ctx)
        {
            using (var k = SystemScan.Hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\AppCompatCache"))
            {
                var blob = k == null ? null : k.GetValue("AppCompatCache") as byte[];
                if (blob == null) return;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int off = 0; off < 2; off++)
                    foreach (Match m in PathRx.Matches(Encoding.Unicode.GetString(blob, off, (blob.Length - off) & ~1)))
                        if (seen.Add(m.Value)) EvalPath(ctx, "Shimcache", m.Value, null, null, "Shimcache kaydi (zaman bilgisi yok)");
            }
        }

        // ---------------- Recent / Jump List ----------------
        public static string LnkTarget(byte[] b)
        {
            if (b.Length < 76 || BitConverter.ToUInt32(b, 0) != 76) return "";
            uint flags = BitConverter.ToUInt32(b, 20);
            int pos = 76;
            if ((flags & 1) != 0) { if (pos + 2 > b.Length) return ""; pos += 2 + BitConverter.ToUInt16(b, pos); }
            if ((flags & 2) == 0 || pos + 28 > b.Length) return "";
            int header = BitConverter.ToInt32(b, pos + 4);
            uint infoFlags = BitConverter.ToUInt32(b, pos + 8);
            if ((infoFlags & 1) == 0) return "";
            if (header >= 36 && pos + 32 <= b.Length)
            {
                int uo = pos + BitConverter.ToInt32(b, pos + 28);
                int end = uo;
                while (end + 1 < b.Length && (b[end] != 0 || b[end + 1] != 0)) end += 2;
                if (uo > pos && uo < b.Length) return Encoding.Unicode.GetString(b, uo, end - uo);
            }
            int o = pos + BitConverter.ToInt32(b, pos + 16);
            if (o <= pos || o >= b.Length) return "";
            int e = o;
            while (e < b.Length && b[e] != 0) e++;
            return Encoding.Default.GetString(b, o, e - o);
        }

        static void Recent(ScanContext ctx, bool deep)
        {
            string recent = Path.Combine(Util.AppData, @"Microsoft\Windows\Recent");
            if (!Directory.Exists(recent)) return;
            var lnks = Directory.GetFiles(recent, "*.lnk");
            if (lnks.Length == 0) ctx.AddSys("Recent (son kullanılanlar) klasörü boş", 30, "Normal kullanımda dolu olur; temizlenmiş olabilir.");
            foreach (var l in lnks)
            {
                try
                {
                    string target = LnkTarget(File.ReadAllBytes(l));
                    string name = target.Length > 0 ? Util.Leaf(target) : Util.BaseName(l);
                    var hit = Sig.Hit(name, false);
                    var t = File.GetLastWriteTime(l);
                    if (hit != null)
                    {
                        bool ex, rm;
                        Util.PathInfo(target, out ex, out rm);
                        ctx.Add("Recent kisayolu", name.ToLowerInvariant(), target.Length > 0 ? target : l, 60, "isim eslesmesi: " + hit.Name + (rm ? " | cikarilmis surucu" : ""), t, target.Length == 0 ? "Bilinmiyor" : ex ? "Evet" : "Hayir", File.GetCreationTime(l));
                    }
                    else if (target.Length > 0 && CodeExt.Contains(Util.Ext(target)))
                        EvalPath(ctx, "Recent kisayolu", target, t, null, "Recent kaydi");
                }
                catch (IOException) { }
            }
            if (!deep) return;
            var jumpRx = new Regex(@"[A-Za-z]:\\[^\x00-\x1f""<>|*?:]{2,250}?\.(exe|jar|zip|rar|7z|bat|ps1|dll)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var sub in new[] { "AutomaticDestinations", "CustomDestinations" })
            {
                string dir = Path.Combine(recent, sub);
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir))
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var b = Util.ReadBytes(f, 8 * 1024 * 1024);
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var text in new[] { Encoding.Unicode.GetString(b, 0, b.Length & ~1), b.Length > 1 ? Encoding.Unicode.GetString(b, 1, (b.Length - 1) & ~1) : "" })
                            foreach (Match m in jumpRx.Matches(text))
                            {
                                if (!seen.Add(m.Value)) continue;
                                var hit = Sig.Hit(Util.Leaf(m.Value), false);
                                if (hit == null) continue;
                                bool ex, rm;
                                Util.PathInfo(m.Value, out ex, out rm);
                                ctx.Add("Jump List", Util.Leaf(m.Value).ToLowerInvariant(), m.Value, 55, "isim eslesmesi: " + hit.Name, File.GetLastWriteTime(f), ex ? "Evet" : "Hayir");
                            }
                    }
                    catch (IOException) { }
                }
            }
        }

        // ---------------- Geri donusum kutusu ----------------
        static void RecycleBin(ScanContext ctx)
        {
            var codeExt = new[] { ".exe", ".jar", ".rar", ".zip", ".7z", ".bat", ".ps1", ".scr" };
            foreach (var dl in Util.Drives)
            {
                var entries = RecycleEntries(dl);
                foreach (var e in entries)
                {
                    string leaf = Util.Leaf(e.Original);
                    if (leaf.Length == 0) continue;
                    var hit = Sig.Hit(leaf, true);
                    int score = Sig.Score(hit, true);
                    if (codeExt.Contains(Util.Ext(leaf))) score += 30;
                    if (score < 20) continue;
                    ctx.Add("Geri donusum kutusu", leaf.ToLowerInvariant(), e.Original, Math.Min(100, score),
                        (hit != null ? "isim eslesmesi: " + hit.Name + " | " : "") + (e.StillInBin ? "geri donusum kutusunda" : "geri donusum kutusu kaydi var ama dosya artik yok (kutu bosaltilmis)"),
                        null, File.Exists(e.Original) ? "Evet" : "Hayir", null, e.Time, hit == null && Sig.Benign.IsMatch(leaf));
                }
                if (entries.Count > 0) ctx.Note(dl + " geri dönüşüm kutusu: " + entries.Count + " kayıt");
            }
        }
    }
}
