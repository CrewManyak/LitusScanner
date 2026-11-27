using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace LitusScanner
{
    // NTFS degisiklik gunlugu (USN) dogrudan API ile okunur: fsutil'e gore kat kat hizli.
    public static class UsnScan
    {
        const uint QueryJournal = 0x000900f4, ReadJournal = 0x000900bb;
        const uint ReasonDelete = 0x200, ReasonRenameOld = 0x1000, ReasonRenameNew = 0x2000;

        public class Change
        {
            public string Name = "";
            public string NewName;  // null ise silme
            public DateTime? Time;
            public string Drive = "";
        }

        static List<string> NtfsDrives()
        {
            return DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed && d.DriveFormat == "NTFS").Select(d => d.Name.Substring(0, 2)).ToList();
        }

        // SS araclari icin: ilgili uzantilardaki silme ve yeniden adlandirma kayitlari
        public static List<Change> Changes(System.Threading.CancellationToken token, TimeSpan window, Func<string, bool> wanted)
        {
            var res = new List<Change>();
            var since = DateTime.Now - window;
            foreach (var drive in NtfsDrives())
                using (var h = Native.CreateFile(@"\\.\" + drive, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) throw new UnauthorizedAccessException("Bu araç yönetici izni ister.");
                    Native.USN_JOURNAL_DATA j;
                    int ret;
                    if (!Native.DeviceIoControl(h, QueryJournal, IntPtr.Zero, 0, out j, Marshal.SizeOf(typeof(Native.USN_JOURNAL_DATA)), out ret, IntPtr.Zero)) continue;
                    var req = new Native.READ_USN_JOURNAL_DATA { StartUsn = j.FirstUsn, ReasonMask = ReasonDelete | ReasonRenameOld | ReasonRenameNew, JournalId = j.JournalId };
                    var buf = new byte[1 << 20];
                    var renamed = new Dictionary<ulong, string>();
                    var seen = new HashSet<string>();
                    while (req.StartUsn < j.NextUsn)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Native.DeviceIoControl(h, ReadJournal, ref req, Marshal.SizeOf(typeof(Native.READ_USN_JOURNAL_DATA)), buf, buf.Length, out ret, IntPtr.Zero) || ret <= 8) break;
                        long next = BitConverter.ToInt64(buf, 0);
                        for (int off = 8, len; off + 60 <= ret; off += len)
                        {
                            len = BitConverter.ToInt32(buf, off);
                            if (len < 60 || off + len > ret) break;
                            if (BitConverter.ToUInt16(buf, off + 4) != 2) continue;
                            var time = Native.FileTime(BitConverter.ToInt64(buf, off + 32));
                            if (time < since) continue;
                            ulong frn = BitConverter.ToUInt64(buf, off + 8);
                            uint reason = BitConverter.ToUInt32(buf, off + 40);
                            string name = Encoding.Unicode.GetString(buf, off + BitConverter.ToUInt16(buf, off + 58), BitConverter.ToUInt16(buf, off + 56));
                            string old;
                            if ((reason & ReasonRenameOld) != 0) renamed[frn] = name;
                            else if ((reason & ReasonRenameNew) != 0 && renamed.TryGetValue(frn, out old))
                            {
                                renamed.Remove(frn);
                                if (!string.Equals(old, name, StringComparison.OrdinalIgnoreCase) && (wanted(old) || wanted(name)))
                                    res.Add(new Change { Name = old, NewName = name, Time = time, Drive = drive });
                            }
                            if ((reason & ReasonDelete) != 0 && wanted(name) && seen.Add(frn + "|" + name))
                                res.Add(new Change { Name = name, Time = time, Drive = drive });
                        }
                        if (next <= req.StartUsn) break;
                        req.StartUsn = next;
                    }
                }
            return res;
        }

        public static void Run(ScanContext ctx)
        {
            var drives = NtfsDrives();
            for (int i = 0; i < drives.Count; i++)
            {
                try { Drive(ctx, drives[i], i, drives.Count); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ctx.Log("   (USN okunamadi " + drives[i] + ": " + ex.Message + ")"); }
            }
        }

        static void Drive(ScanContext ctx, string drive, int index, int count)
        {
            using (var h = Native.CreateFile(@"\\.\" + drive, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) { ctx.Log("   " + drive + " acilamadi (yonetici izni gerekli)"); return; }
                Native.USN_JOURNAL_DATA j;
                int ret;
                if (!Native.DeviceIoControl(h, QueryJournal, IntPtr.Zero, 0, out j, Marshal.SizeOf(typeof(Native.USN_JOURNAL_DATA)), out ret, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 1179 || err == 1178)
                        ctx.AddSys("USN günlüğü YOK/silinmiş: " + drive, 45, "USN günlüğü silme/değiştirme kayıtlarını tutar; silinmiş olması iz temizleme girişimi olabilir (fsutil usn deletejournal).");
                    return;
                }
                var created = Native.FileTime((long)j.JournalId);
                if (created.HasValue && created > DateTime.Now.AddDays(-3) && created < DateTime.Now)
                    ctx.AddSys("USN günlüğü son 3 günde yeniden oluşturulmuş: " + drive, 35, "Günlük silinip yeniden açılmış olabilir (disk araçları ve güncellemeler de yapabilir).", created);

                var req = new Native.READ_USN_JOURNAL_DATA { StartUsn = j.FirstUsn, ReasonMask = ReasonDelete | ReasonRenameOld | ReasonRenameNew, JournalId = j.JournalId };
                var buf = new byte[1 << 20];
                var renamedFrom = new Dictionary<ulong, string>();
                var deletedPf = new List<Tuple<string, DateTime?>>();
                var found = new Dictionary<string, Tuple<DateTime?, string, string>>(StringComparer.OrdinalIgnoreCase);
                DateTime? emptied = null;
                long span = Math.Max(1, j.NextUsn - j.FirstUsn);

                while (req.StartUsn < j.NextUsn)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    if (!Native.DeviceIoControl(h, ReadJournal, ref req, Marshal.SizeOf(typeof(Native.READ_USN_JOURNAL_DATA)), buf, buf.Length, out ret, IntPtr.Zero) || ret <= 8) break;
                    long next = BitConverter.ToInt64(buf, 0);
                    int off = 8;
                    while (off + 60 <= ret)
                    {
                        int len = BitConverter.ToInt32(buf, off);
                        if (len < 60 || off + len > ret) break;
                        if (BitConverter.ToUInt16(buf, off + 4) == 2)
                        {
                            ulong frn = BitConverter.ToUInt64(buf, off + 8);
                            uint reason = BitConverter.ToUInt32(buf, off + 40);
                            int nameLen = BitConverter.ToUInt16(buf, off + 56), nameOff = BitConverter.ToUInt16(buf, off + 58);
                            string name = Encoding.Unicode.GetString(buf, off + nameOff, nameLen);
                            string ext = Util.Ext(name);
                            if ((reason & ReasonRenameOld) != 0) renamedFrom[frn] = name;
                            else if ((reason & ReasonRenameNew) != 0)
                            {
                                string old;
                                if (renamedFrom.TryGetValue(frn, out old))
                                {
                                    renamedFrom.Remove(frn);
                                    var hit = Sig.Hit(old, false);
                                    if (hit != null && !string.Equals(old, name, StringComparison.OrdinalIgnoreCase) && (ext == ".jar" || ext == ".exe" || ext == ".dll" || ext == ".zip" || Util.Ext(old) == ".jar" || Util.Ext(old) == ".exe"))
                                        found["ren:" + old + ">" + name] = Tuple.Create(Native.FileTime(BitConverter.ToInt64(buf, off + 32)), old, name);
                                }
                            }
                            if ((reason & ReasonDelete) != 0)
                            {
                                var time = Native.FileTime(BitConverter.ToInt64(buf, off + 32));
                                if (name.StartsWith("$I", StringComparison.OrdinalIgnoreCase) && name.Length >= 8) { if (!emptied.HasValue || time > emptied) emptied = time; }
                                else if (!name.StartsWith("$R", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (ext == ".pf") deletedPf.Add(Tuple.Create(name, time));
                                    if (name.Equals("ConsoleHost_history.txt", StringComparison.OrdinalIgnoreCase)) ctx.AddSys("PowerShell komut geçmişi SİLİNMİŞ", 45, "ConsoleHost_history.txt silinmiş: komut izi temizleme.", time);
                                    if (name.Equals("JavaLauncher.log", StringComparison.OrdinalIgnoreCase)) ctx.AddSys("JavaLauncher.log silinmiş", 30, "java -jar ile başlatılan dosyaların izi silinmiş.", time);
                                    if (ext == ".exe" || ext == ".jar" || ext == ".rar" || ext == ".zip" || ext == ".7z" || ext == ".dll" || ext == ".bat" || ext == ".ps1")
                                        if (Sig.Hit(name, true) != null) found["del:" + name] = Tuple.Create(time, name, (string)null);
                                }
                            }
                        }
                        off += len;
                    }
                    if (next <= req.StartUsn) break;
                    req.StartUsn = next;
                    ctx.Progress((index + (next - j.FirstUsn) / (double)span) / count, "USN " + drive);
                }

                foreach (var kv in found)
                {
                    var t = kv.Value.Item1;
                    var hit = Sig.Hit(kv.Value.Item2, true);
                    if (kv.Value.Item3 != null)
                        ctx.Add("USN yeniden adlandirma kaydi", kv.Value.Item3.ToLowerInvariant(), drive + @"\...\" + kv.Value.Item3, 75,
                            "ISMI DEGISTIRILMIS: eski ad '" + kv.Value.Item2 + "' (" + hit.Name + ") -> yeni ad '" + kv.Value.Item3 + "' | " + Fmt.Date(t), t, "Bilinmiyor");
                    else if (Sig.Score(hit, true) > 0)
                        ctx.Add("USN silinme kaydi", kv.Value.Item2.ToLowerInvariant(), kv.Value.Item2, Sig.Score(hit, true) + 5, "dosya silinmis (USN gunlugu " + drive + "): " + hit.Name, null, "Hayir", null, t);
                }

                var java = deletedPf.Where(p => p.Item1.StartsWith("JAVA.EXE", StringComparison.OrdinalIgnoreCase) || p.Item1.StartsWith("JAVAW.EXE", StringComparison.OrdinalIgnoreCase)).OrderByDescending(p => p.Item2).ToList();
                if (java.Count > 0)
                    ctx.AddSys("JAVA/JAVAW Prefetch kaydı SİLİNMİŞ (" + java.Count + " adet) " + drive, 55, "Java çalıştırma geçmişini gizlemek için kullanılan bir yöntemdir.", java[0].Item2, string.Join("; ", java.Take(5).Select(p => p.Item1 + " (" + Fmt.Date(p.Item2) + ")")));
                // Windows eski .pf dosyalarini kendisi de siler; sadece toplu silme anlamli
                var bulk = deletedPf.Except(java).GroupBy(p => p.Item2.HasValue ? p.Item2.Value.ToString("yyyyMMddHHmm") : "").Where(g => g.Count() >= 15).OrderByDescending(g => g.Key).FirstOrDefault();
                if (bulk != null)
                    ctx.AddSys("Toplu Prefetch silme (" + bulk.Count() + " dosya aynı dakikada) " + drive, 45, "Çalıştırma geçmişi topluca temizlenmiş olabilir.", bulk.First().Item2, string.Join(", ", bulk.Take(5).Select(p => p.Item1)));
                if (emptied.HasValue) ctx.Note(drive + " geri dönüşüm kutusu en son boşaltma/silme: " + Fmt.Date(emptied));
                ctx.Log("   " + drive + " USN gunlugu okundu.");
            }
        }
    }
}
