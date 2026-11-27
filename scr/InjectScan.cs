using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace LitusScanner
{
    // ENJEKSIYON TESPITI (sadece okur): Java'ya disaridan sokulan kodu yontemine gore arar.
    //  1) Manuel map edilmis DLL: modul listesinde olmayan, calistirilabilir bellekte PE basligi
    //  2) Modul disi bellekten baslayan thread
    //  3) Cizim/ag fonksiyonlarinda imzasiz yere atlayan hook
    //  4) Olagan disi / imzasiz yuklu DLL
    //  5) Sonradan baglanan (attach) Java agent
    public static class InjectScan
    {
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenThread(uint access, bool inherit, int id);
        [DllImport("ntdll.dll")] static extern int NtQueryInformationThread(IntPtr thread, int cls, out IntPtr info, int length, IntPtr ret);
        [DllImport("psapi.dll", CharSet = CharSet.Unicode)] static extern uint GetMappedFileName(IntPtr process, IntPtr address, StringBuilder name, uint size);
        [DllImport("psapi.dll", SetLastError = true)] static extern bool EnumProcessModulesEx(IntPtr process, [Out] IntPtr[] modules, int cb, out int needed, uint filter);
        [DllImport("psapi.dll", CharSet = CharSet.Unicode)] static extern uint GetModuleFileNameEx(IntPtr process, IntPtr module, StringBuilder name, uint size);
        [DllImport("kernel32.dll")] static extern bool IsWow64Process(IntPtr process, out bool wow64);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);

        const uint MemImage = 0x1000000, MemCommit = 0x1000;

        // oyunla gelen / launcher'larin kullandigi yerel kutuphaneler
        static readonly Regex KnownNative = new Regex(@"^(lwjgl|glfw|openal|soft_oal|jemalloc|jna|jnidispatch|jinput|sqlitejdbc|sqlite-|zstd|snappy|lz4|netty|discord[-_]?(rpc|game)|discord_game_sdk|SAPIWrapper|flite|webrtc|rnnoise|opus|libopus|speex|libdatachannel|flatlaf|jawt|conpty|winpty|oshi|async-profiler|spark|libasyncProfiler|nvngx|amd_fidelityfx|libxess|sodium)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex GameDirs = new Regex(@"\\\.minecraft\\|ModrinthApp|PrismLauncher|MultiMC|\.lunarclient|\\\.feather|\\\.dawn\\|labymod|badlion|curseforge|\\runtime\\|\\jre|\\jdk|\\java|\\natives", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static void Run(ScanContext ctx)
        {
            Native.EnableDebugPrivilege();
            var javas = Process.GetProcesses().Where(p => Regex.IsMatch(p.ProcessName, "^javaw?$", RegexOptions.IgnoreCase)).ToList();
            if (javas.Count == 0)
            {
                ctx.Note("Enjeksiyon kontrolü yapılamadı: Java/Minecraft açık değil.");
                return;
            }
            var commandLines = ProcessScan.List().ToDictionary(p => p.Id, p => p.CommandLine ?? "");
            for (int i = 0; i < javas.Count; i++)
                using (var p = javas[i])
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    string cl;
                    commandLines.TryGetValue(p.Id, out cl);
                    ctx.Progress(i / (double)javas.Count, "PID " + p.Id);
                    try { Inspect(ctx, p.Id, p.ProcessName, cl ?? ""); }
                    catch (Exception ex) { ctx.Note("Enjeksiyon kontrolü tamamlanamadı (PID " + p.Id + "): " + ex.Message); }
                }
        }

        public static void Inspect(ScanContext ctx, int pid, string name, string commandLine)
        {
            IntPtr h = Native.OpenProcess(0x0410, false, pid);
            if (h == IntPtr.Zero) { ctx.Note("PID " + pid + " açılamadı: enjeksiyon kontrolü için yönetici izni gerekli."); return; }
            try
            {
                string label = name.ToLowerInvariant() + " (PID " + pid + ")";
                var modules = Modules(h);
                int mapped = ManualMaps(ctx, h, pid, label);
                int threads = Threads(ctx, h, pid, label);
                int dlls = ModuleCheck(ctx, modules, label, commandLine);
                bool wow;
                int hooks = 0;
                if (IsWow64Process(h, out wow) && !wow) hooks = Hooks(ctx, h, pid, label, modules);
                ctx.Note("Enjeksiyon kontrolü " + label + ": " + modules.Count + " modül, gizli DLL " + mapped + ", modül dışı thread " + threads + ", şüpheli DLL " + dlls + ", şüpheli hook " + hooks);
            }
            finally { Native.CloseHandle(h); }
        }

        static List<KeyValuePair<long, string>> Modules(IntPtr h)
        {
            var res = new List<KeyValuePair<long, string>>();
            var arr = new IntPtr[2048];
            int needed;
            if (!EnumProcessModulesEx(h, arr, arr.Length * IntPtr.Size, out needed, 3)) return res;
            var sb = new StringBuilder(1024);
            for (int i = 0; i < Math.Min(arr.Length, needed / IntPtr.Size); i++)
                if (GetModuleFileNameEx(h, arr[i], sb, 1024) > 0) res.Add(new KeyValuePair<long, string>(arr[i].ToInt64(), sb.ToString()));
            return res;
        }

        static byte[] Read(IntPtr h, long address, int count)
        {
            var b = new byte[count];
            IntPtr read;
            if (!Native.ReadProcessMemory(h, new IntPtr(address), b, new IntPtr(count), out read)) return null;
            return read.ToInt64() == count ? b : null;
        }

        static bool Query(IntPtr h, long address, out Native.MBI m)
        {
            return Native.VirtualQueryEx(h, new IntPtr(address), out m, new IntPtr(Marshal.SizeOf(typeof(Native.MBI)))) != IntPtr.Zero;
        }

        static bool PeHeader(byte[] b)
        {
            if (b == null || b.Length < 0x200 || b[0] != 0x4D || b[1] != 0x5A) return false;
            int pe = BitConverter.ToInt32(b, 0x3C);
            return pe >= 0x40 && pe < b.Length - 6 && b[pe] == 0x50 && b[pe + 1] == 0x45 && b[pe + 2] == 0 && b[pe + 3] == 0;
        }

        static int ManualMaps(ScanContext ctx, IntPtr h, int pid, string label)
        {
            var reported = new HashSet<long>();
            long addr = 0;
            while (true)
            {
                ctx.Token.ThrowIfCancellationRequested();
                Native.MBI m;
                if (!Query(h, addr, out m)) break;
                long size = m.RegionSize.ToInt64(), start = m.BaseAddress.ToInt64();
                if (size <= 0) break;
                if (m.State == MemCommit && m.Type != MemImage && (m.Protect & 0xF0) != 0 && (m.Protect & 0x100) == 0)
                {
                    long alloc = m.AllocationBase.ToInt64();
                    foreach (long candidate in new[] { alloc, start })
                    {
                        if (reported.Contains(alloc) || !PeHeader(Read(h, candidate, 0x1000))) continue;
                        reported.Add(alloc);
                        ctx.Add("Enjeksiyon: gizli (manual map) DLL", "bellek: enjekte DLL " + label + " @0x" + candidate.ToString("X"), "PID " + pid, 95,
                            "modul listesinde GORUNMEYEN calistirilabilir bellekte program (PE) basligi var (" + (size >> 10) + " KB bolge). Java'ya gizlice DLL enjekte edildiginin guclu gostergesi.", null, "Evet");
                    }
                }
                addr = start + size;
                if (addr < 0) break;
            }
            return reported.Count;
        }

        static int Threads(ScanContext ctx, IntPtr h, int pid, string label)
        {
            int found = 0;
            using (var p = Process.GetProcessById(pid))
                foreach (ProcessThread t in p.Threads)
                {
                    IntPtr th = OpenThread(0x0040, false, t.Id);
                    if (th == IntPtr.Zero) continue;
                    try
                    {
                        IntPtr start;
                        if (NtQueryInformationThread(th, 9, out start, IntPtr.Size, IntPtr.Zero) != 0 || start == IntPtr.Zero) continue;
                        Native.MBI m;
                        if (!Query(h, start.ToInt64(), out m) || m.State != MemCommit || m.Type == MemImage) continue;
                        if (++found > 3) continue;
                        ctx.Add("Enjeksiyon: modul disi thread", "bellek: gizli thread " + label + " tid " + t.Id, "PID " + pid, 85,
                            "thread hicbir DLL'e ait olmayan bellekten baslamis (adres 0x" + start.ToInt64().ToString("X") + "): enjekte kod calisiyor olabilir.", null, "Evet");
                    }
                    finally { Native.CloseHandle(th); }
                }
            return found;
        }

        static int ModuleCheck(ScanContext ctx, List<KeyValuePair<long, string>> modules, string label, string commandLine)
        {
            int found = 0;
            bool instrument = false;
            foreach (var m in modules)
            {
                string path = m.Value;
                if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path.Substring(4);
                string leaf = Util.Leaf(path);
                if (leaf.Equals("instrument.dll", StringComparison.OrdinalIgnoreCase)) instrument = true;
                var hit = Sig.Hit(leaf, false);
                if (hit == null)
                {
                    if (Util.SysPath(path) || Util.Has(path, @"\Program Files")) continue;
                    string zone = Util.Zone(path);
                    if (zone == "system" || GameDirs.IsMatch(path) || KnownNative.IsMatch(leaf)) continue;
                    if (Util.Signed(path)) continue;
                }
                found++;
                int score = hit != null ? 85 : Util.Zone(path) == "user" ? 65 : 45;
                ctx.Add("Enjeksiyon: Java icinde DLL", "java modulu: " + leaf.ToLowerInvariant() + " " + label, path, score,
                    "calisan Java icine yuklenmis DLL: " + (hit != null ? "hile ismi: " + hit.Name : "imzasiz ve oyun/launcher klasoru disinda"), null, File.Exists(path) ? "Evet" : "Hayir");
            }
            // instrument.dll yuklu ama komut satirinda agent yok -> sonradan attach edilmis
            if (instrument && commandLine.Length > 0 && commandLine.IndexOf("-javaagent", StringComparison.OrdinalIgnoreCase) < 0)
                ctx.Add("Enjeksiyon: sonradan Java agent", "java agent (attach) " + label, "attach " + label, 55,
                    "Java acildiktan SONRA agent baglanmis (instrument.dll yuklu, komut satirinda -javaagent yok). Bazi hileler boyle enjekte olur; profiler/bazi modlar da yapabilir.", null, "Evet");
            return found;
        }

        static readonly string[,] Targets =
        {
            { "opengl32.dll", "wglSwapBuffers" }, { "opengl32.dll", "glClear" }, { "opengl32.dll", "glDrawElements" }, { "opengl32.dll", "glBegin" },
            { "gdi32.dll", "SwapBuffers" }, { "ws2_32.dll", "send" }, { "ws2_32.dll", "WSASend" }, { "user32.dll", "GetCursorPos" }
        };

        // hook'un atladigi adres; cozulemezse 0
        static long JumpTarget(IntPtr h, long at)
        {
            var b = Read(h, at, 16);
            if (b == null) return 0;
            if (b[0] == 0xE9) return at + 5 + BitConverter.ToInt32(b, 1);
            if (b[0] == 0xEB) return at + 2 + (sbyte)b[1];
            int i = b[0] == 0x48 && b[1] == 0xFF ? 1 : 0;
            if (b[i] == 0xFF && b[i + 1] == 0x25)
            {
                var p = Read(h, at + i + 6 + BitConverter.ToInt32(b, i + 2), 8);
                return p == null ? 0 : BitConverter.ToInt64(p, 0);
            }
            if ((b[0] == 0x48 || b[0] == 0x49) && b[1] >= 0xB8 && b[1] <= 0xBF && ((b[10] == 0xFF && (b[11] & 0xF8) == 0xE0) || (b[10] == 0x41 && b[11] == 0xFF) || b[10] == 0x50))
                return BitConverter.ToInt64(b, 2);
            return 0;
        }

        static int Hooks(ScanContext ctx, IntPtr h, int pid, string label, List<KeyValuePair<long, string>> modules)
        {
            int found = 0;
            for (int i = 0; i < Targets.GetLength(0); i++)
            {
                string dll = Targets[i, 0], fn = Targets[i, 1];
                // hedef process bu DLL'i yuklemediyse atla
                if (!modules.Any(m => Util.Leaf(m.Value).Equals(dll, StringComparison.OrdinalIgnoreCase))) continue;
                IntPtr local = LoadLibraryEx(Path.Combine(Environment.SystemDirectory, dll), IntPtr.Zero, 0);
                if (local == IntPtr.Zero) continue;
                IntPtr addr = GetProcAddress(local, fn);
                if (addr == IntPtr.Zero) continue;
                var mine = new byte[12];
                Marshal.Copy(addr, mine, 0, mine.Length);
                var theirs = Read(h, addr.ToInt64(), 12);
                if (theirs == null || mine.SequenceEqual(theirs)) continue;

                long target = addr.ToInt64();
                string module = null;
                bool inImage = false;
                for (int hop = 0; hop < 5; hop++)
                {
                    long next = JumpTarget(h, target);
                    if (next == 0) break;
                    target = next;
                    Native.MBI m;
                    if (!Query(h, target, out m)) break;
                    if (m.Type != MemImage) continue;
                    var sb = new StringBuilder(1024);
                    if (GetMappedFileName(h, new IntPtr(target), sb, 1024) > 0) module = Util.ResolveDevice(sb.ToString());
                    inImage = true;
                    // ayni sistem DLL'i icindeki ic atlamalari izlemeye devam et
                    if (module != null && Util.Leaf(module).Equals(dll, StringComparison.OrdinalIgnoreCase)) { inImage = false; continue; }
                    break;
                }
                // imzali programlarin (Discord, Steam, OBS, NVIDIA, antivirus) hook'lari normaldir
                if (inImage && module != null && (Util.SysPath(module) || Util.Signed(module))) continue;
                if (target == addr.ToInt64()) continue;
                found++;
                bool graphics = dll != "ws2_32.dll";
                ctx.Add("Enjeksiyon: fonksiyon hook", "bellek: hook " + dll + "!" + fn + " " + label, module ?? "PID " + pid, inImage ? 75 : 60,
                    (graphics ? "cizim/fare fonksiyonu" : "ag gonderim fonksiyonu") + " degistirilmis ve " + (inImage ? "IMZASIZ module" : "bir DLL'e ait olmayan bellege") + " yonlendiriliyor (ESP/overlay/paket hilesi olabilir)" + (module != null ? ": " + module : ""), null, "Evet");
            }
            return found;
        }

#if TEST
        // kendi surecinde sahte "gizli DLL" olusturup dedektorun yakaladigini dogrular
        [DllImport("kernel32.dll")] static extern IntPtr VirtualAlloc(IntPtr a, IntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll")] static extern bool VirtualProtect(IntPtr a, IntPtr size, uint protect, out uint old);
        public static void SelfTest(ScanContext ctx)
        {
            var mem = VirtualAlloc(IntPtr.Zero, new IntPtr(0x2000), 0x3000, 0x04);
            Marshal.WriteInt16(mem, 0, 0x5A4D);
            Marshal.WriteInt32(mem, 0x3C, 0x80);
            Marshal.WriteInt32(mem, 0x80, 0x4550);
            uint old;
            VirtualProtect(mem, new IntPtr(0x2000), 0x20, out old);
            Inspect(ctx, Self.Pid, "selftest", "x");
        }
#endif
    }
}
