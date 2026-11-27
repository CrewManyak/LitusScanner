using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LitusScanner
{
    // Process bellegi taramasi (SADECE OKUR). Hile oyun acikken yakalanir.
    public static class MemoryScan
    {
        static readonly Regex SkipProc = new Regex(@"^(powershell|pwsh|conhost|WindowsTerminal|chrome|msedge|firefox|opera|brave|discord|code|notepad|explorer|steam|steamwebhelper|OneDrive|Teams|slack|Spotify|devenv|cmd|claude)$", RegexOptions.IgnoreCase);
        static readonly Regex JavaProc = new Regex("^javaw?$", RegexOptions.IgnoreCase);
        static readonly Encoding Latin = Encoding.GetEncoding(28591);

        // Hile istemcisi paket yollari: bellekte bu paketten COK SAYIDA farkli sinif varsa istemci yuklu demektir
        static readonly string[,] Clients =
        {
            { "LiquidBounce", "net/ccbluex/liquidbounce" }, { "Meteor Client", "meteordevelopment/meteorclient" }, { "Wurst", "net/wurstclient" },
            { "KAMI", "me/zeroeightsix/kami" }, { "Chainlibs", "org/chainlibs/module" }, { "Greaj", "xyz/greaj" }, { "Gamble Client", "dev/gambleclient" },
            { "Krypton", "dev/krypton" }, { "Phobos", "me/earth/phobos" }, { "3arthh4ck", "me/earth/earthhack" }, { "Konas", "com/konasclient" },
            { "ForgeHax", "dev/tigr/forgehax" }, { "BleachHack", "org/bleachhack" }, { "GameSense", "com/gamesense" }, { "RusherHack", "org/rusherhack" },
            { "Novoline", "cc/novoline" }, { "Opai", "today/opai" }, { "Moonlight", "wtf/moonlight" }, { "Alan Clients", "com/alan/clients" }, { "Maxstats", "club/maxstats" }
        };

        static readonly ByteAutomaton packages = new ByteAutomaton(false);
        // desen no -> (istemci no, utf16 mi)
        static readonly List<Tuple<int, bool>> packageIds = new List<Tuple<int, bool>>();

        static MemoryScan()
        {
            for (int i = 0; i < Clients.GetLength(0); i++)
                foreach (var separator in new[] { '/', '.' })
                {
                    string form = Clients[i, 1].Replace('/', separator) + separator;
                    packages.Add(Encoding.ASCII.GetBytes(form));
                    packageIds.Add(Tuple.Create(i, false));
                    packages.Add(Encoding.Unicode.GetBytes(form));
                    packageIds.Add(Tuple.Create(i, true));
                }
            packages.Build();
        }

        class Hits
        {
            public readonly HashSet<string> Terms = new HashSet<string>();
            public readonly HashSet<string> Brands = new HashSet<string>();
            public readonly Dictionary<int, HashSet<string>> Classes = new Dictionary<int, HashSet<string>>();
            public readonly List<string> Samples = new List<string>();
            public readonly HashSet<string> Custom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public long Bytes;
        }

        public static void Run(ScanContext ctx, bool allSuspicious)
        {
            Native.EnableDebugPrivilege();
            var targets = new List<Tuple<int, string, string, bool>>();
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    if (p.Id <= 4 || p.Id == Self.Pid) continue;
                    bool java = JavaProc.IsMatch(p.ProcessName);
                    if (!java && (!allSuspicious || SkipProc.IsMatch(p.ProcessName))) continue;
                    string path = "";
                    try { path = p.MainModule.FileName; } catch { }
                    if (!java && (path.Length == 0 || Util.Zone(path) == "system" || Util.Signed(path) || Self.Is(path, null))) continue;
                    targets.Add(Tuple.Create(p.Id, p.ProcessName, path, java));
                }
            if (targets.Count == 0)
            {
                ctx.Note("Taranacak Java/şüpheli process yok (Minecraft kapalıysa bellek taraması sonuç vermez).");
                return;
            }
            targets = targets.OrderByDescending(t => t.Item4).ToList();
            for (int i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                long cap = t.Item4 ? 12L << 30 : 256L << 20;
                var sw = Stopwatch.StartNew();
                var h = Scan(ctx, t.Item1, cap, i, targets.Count, t.Item2);
                if (h == null) { ctx.Log("   bellek okunamadi: " + t.Item2 + " (PID " + t.Item1 + ")"); continue; }
                ctx.Note("Bellek: " + t.Item2 + " (PID " + t.Item1 + ") " + (h.Bytes >> 20) + " MB tarandı, " + sw.Elapsed.TotalSeconds.ToString("0.0") + " sn");
                Report(ctx, t.Item1, t.Item2, t.Item3, t.Item4, h);
            }
        }

        static void Report(ScanContext ctx, int pid, string name, string path, bool java, Hits h)
        {
            string label = "bellek: " + name.ToLowerInvariant() + " (PID " + pid + ")";
            string samples = h.Samples.Count > 0 ? " | ornek: " + string.Join(" ;; ", h.Samples) : "";
            if (h.Custom.Count > 0) CustomSearch.Report(ctx, "process bellegi", label + " ozel dize", path, h.Custom, null);
            foreach (var kv in h.Classes)
            {
                string client = Clients[kv.Key, 0];
                int n = kv.Value.Count;
                string list = " | siniflar: " + string.Join(" ;; ", kv.Value.Take(8));
                if (java && n >= 8)
                    ctx.Add("Bellek: istemci siniflari", label + " " + client.ToLowerInvariant(), path, 100, "KESIN: " + client + " paketinden " + n + " farkli sinif adi Java belleginde yuklu" + list, null, "Evet");
                else if (n >= 3)
                    ctx.Add("Bellek stringi: istemci paketi", label + " " + client.ToLowerInvariant(), path, 45, client + " paket yolu bellekte " + n + " kez geciyor (bir modun uyumluluk kontrolu de olabilir)" + list, null, "Evet");
            }
            int tc = h.Terms.Count;
            // tek tuk kelime her oyunda gecebilir (sohbet, sunucu adi, mod ayari): en az 3 farkli modul adi gerekir
            if (tc >= 3)
            {
                int score = tc >= 12 ? 84 : tc >= 8 ? 75 : tc >= 5 ? 60 : 40;
                ctx.Add("Bellek stringi: hile modul isimleri", label, path, score, "hile modulu isimleri (" + tc + "): " + Fmt.Join(h.Terms, 20) + samples + " | sohbet/sunucu menusu metni de olabilir", null, "Evet");
            }
            if (h.Brands.Count >= 1 && (h.Brands.Count >= 2 || tc >= 3))
                ctx.Add("Bellek stringi: hile istemcisi ismi", label + " istemci", path, h.Brands.Count >= 3 ? 65 : 45, "istemci ismi: " + Fmt.Join(h.Brands, 12) + samples + " | sunucu listesi/sohbet metni de olabilir", null, "Evet");
        }

        class Chunk { public byte[] Data; public int Length; }

        static Hits Scan(ScanContext ctx, int pid, long maxBytes, int index, int count, string name)
        {
            IntPtr h = Native.OpenProcess(0x0410, false, pid);
            if (h == IntPtr.Zero) h = Native.OpenProcess(0x1010, false, pid);
            if (h == IntPtr.Zero) return null;
            var res = new Hits();
            int workers = Math.Max(2, Util.Threads - 1);
            const int chunkSize = 2 * 1024 * 1024;
            var free = new BlockingCollection<byte[]>();
            for (int i = 0; i < workers * 2; i++) free.Add(new byte[chunkSize]);
            var queue = new BlockingCollection<Chunk>();
            var tasks = new Task[workers];
            for (int w = 0; w < workers; w++)
                tasks[w] = Task.Factory.StartNew(() =>
                {
                    foreach (var c in queue.GetConsumingEnumerable())
                    {
                        try { Search(c.Data, c.Length, res); }
                        finally { free.Add(c.Data); }
                    }
                }, TaskCreationOptions.LongRunning);
            try
            {
                long expected = 1;
                try { using (var p = Process.GetProcessById(pid)) expected = Math.Max(1, p.PrivateMemorySize64); } catch (ArgumentException) { }
                var mbiSize = new IntPtr(Marshal.SizeOf(typeof(Native.MBI)));
                long addr = 0;
                while (res.Bytes < maxBytes)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    Native.MBI m;
                    if (Native.VirtualQueryEx(h, new IntPtr(addr), out m, mbiSize) == IntPtr.Zero) break;
                    long size = m.RegionSize.ToInt64(), start = m.BaseAddress.ToInt64();
                    if (size <= 0) break;
                    // committed, okunabilir; Private veya Mapped (imaj bolgeleri degil)
                    if (m.State == 0x1000 && m.Protect != 0 && (m.Protect & 0x101) == 0 && (m.Type == 0x20000 || m.Type == 0x40000))
                    {
                        long off = 0;
                        while (off < size && res.Bytes < maxBytes)
                        {
                            var buf = free.Take(ctx.Token);
                            int want = (int)Math.Min(buf.Length, size - off);
                            IntPtr read;
                            if (!Native.ReadProcessMemory(h, new IntPtr(start + off), buf, new IntPtr(want), out read) || read.ToInt64() <= 0) { free.Add(buf); break; }
                            int n = read.ToInt32();
                            res.Bytes += n;
                            queue.Add(new Chunk { Data = buf, Length = n });
                            // sinirda kalan eslesmeler icin 256 bayt ortusme
                            off += off + n < size && n > 1024 ? n - 256 : n;
                            ctx.Progress((index + Math.Min(1.0, res.Bytes / (double)expected)) / count, name + " belleği  " + (res.Bytes >> 20) + " MB");
                        }
                    }
                    addr = start + size;
                    if (addr < 0) break;
                }
            }
            finally
            {
                queue.CompleteAdding();
                Task.WaitAll(tasks);
                Native.CloseHandle(h);
            }
            return res;
        }

        static bool Printable(byte b) { return b >= 0x20 && b < 0x7F; }

        static void Search(byte[] data, int length, Hits res)
        {
            if (CustomSearch.Active)
            {
                var custom = new List<string>();
                CustomSearch.Find(data, length, custom);
                if (custom.Count > 0) lock (res) res.Custom.UnionWith(custom);
            }
            TermMatcher.Scan(data, length, (kind, value, pos, wide) =>
            {
                lock (res)
                {
                    var set = kind == TermMatcher.Term ? res.Terms : res.Brands;
                    if (!set.Add(value) || res.Samples.Count >= 8 || wide) return;
                    int a = pos, e = pos;
                    while (a > 0 && pos - a < 40 && Printable(data[a - 1])) a--;
                    while (e < length && e - pos < 60 && Printable(data[e])) e++;
                    res.Samples.Add(Latin.GetString(data, a, e - a));
                }
            });
            packages.Scan(data, length, (id, start) =>
            {
                var info = packageIds[id];
                int step = info.Item2 ? 2 : 1;
                var sb = new StringBuilder();
                for (int i = start; i < length && sb.Length < 140; i += step)
                {
                    byte b = data[i];
                    if (info.Item2 && (i + 1 >= length || data[i + 1] != 0)) break;
                    if (!(char.IsLetterOrDigit((char)b) && b < 128) && b != '/' && b != '.' && b != '_' && b != '$') break;
                    sb.Append((char)b);
                }
                string cls = sb.ToString().Replace('.', '/');
                if (cls.EndsWith("/class", StringComparison.Ordinal)) cls = cls.Substring(0, cls.Length - 6);
                // yalnizca sinif adi gibi gorunenler (son parca buyuk harfle baslar)
                int slash = cls.LastIndexOf('/');
                if (slash < 0 || slash + 1 >= cls.Length || !char.IsUpper(cls[slash + 1])) return;
                lock (res)
                {
                    HashSet<string> set;
                    if (!res.Classes.TryGetValue(info.Item1, out set)) res.Classes[info.Item1] = set = new HashSet<string>();
                    if (set.Count < 200) set.Add(cls.Split('$')[0]);
                }
            });
        }
    }
}
