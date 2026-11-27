using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LitusScanner
{
    // Sadece okuma yapan Windows API cagrilari
    public static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern uint QueryDosDevice(string dev, StringBuilder target, int max);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegQueryInfoKey(SafeRegistryHandle hKey, StringBuilder cls, IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e, IntPtr f, IntPtr g, IntPtr h, IntPtr i, out long lastWrite);
        [DllImport("ntdll.dll")] static extern uint RtlGetCompressionWorkSpaceSize(ushort fmt, out uint ws, out uint fw);
        [DllImport("ntdll.dll")] static extern uint RtlDecompressBufferEx(ushort fmt, byte[] ub, uint ubs, byte[] cb, uint cbs, out uint fin, byte[] ws);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // ---------------- zaman ----------------
        [DllImport("kernel32.dll", EntryPoint = "GetTickCount64")] static extern ulong GetTickCount64();
        public static double TickCount() { return GetTickCount64(); }

        public static DateTime? FileTime(long v)
        {
            if (v <= 0) return null;
            try
            {
                var d = DateTime.FromFileTime(v);
                return d.Year < 2000 ? (DateTime?)null : d;
            }
            catch { return null; }
        }

        public static DateTime? KeyTime(Microsoft.Win32.RegistryKey key)
        {
            if (key == null) return null;
            long ft;
            try
            {
                if (RegQueryInfoKey(key.Handle, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out ft) != 0) return null;
            }
            catch { return null; }
            return FileTime(ft);
        }

        public static byte[] Xpress(byte[] comp, uint usize)
        {
            if (usize == 0 || usize > 64 * 1024 * 1024) return null;
            uint ws, fw, fin;
            if (RtlGetCompressionWorkSpaceSize(4, out ws, out fw) != 0) return null;
            var work = new byte[Math.Max(ws, fw)];
            var outb = new byte[usize];
            return RtlDecompressBufferEx(4, outb, usize, comp, (uint)comp.Length, out fin, work) == 0 ? outb : null;
        }

        // ---------------- hizli dizin gezme ----------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WIN32_FIND_DATA
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh;
            public uint AccessLow, AccessHigh;
            public uint WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow;
            public uint Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Alternate;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindFirstFileEx(string name, int infoLevel, out WIN32_FIND_DATA data, int searchOp, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool FindNextFile(IntPtr h, out WIN32_FIND_DATA data);
        [DllImport("kernel32.dll")] public static extern bool FindClose(IntPtr h);

        public static string Long(string path)
        {
            if (path.Length < 248 || path.StartsWith(@"\\", StringComparison.Ordinal)) return path;
            return @"\\?\" + path;
        }

        // ---------------- ADS (gizli veri akisi) ----------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FIND_STREAM_DATA { public long StreamSize; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string StreamName; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstStreamW(string f, int lvl, out FIND_STREAM_DATA d, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextStreamW(IntPtr h, out FIND_STREAM_DATA d);

        public static List<KeyValuePair<string, long>> Streams(string path)
        {
            var res = new List<KeyValuePair<string, long>>();
            FIND_STREAM_DATA d;
            IntPtr h = FindFirstStreamW(Long(path), 0, out d, 0);
            if (h == new IntPtr(-1)) return res;
            do
            {
                if (d.StreamName == "::$DATA") continue;
                string n = d.StreamName.TrimStart(':');
                if (n.EndsWith(":$DATA", StringComparison.Ordinal)) n = n.Substring(0, n.Length - 6);
                res.Add(new KeyValuePair<string, long>(n, d.StreamSize));
            } while (FindNextStreamW(h, out d));
            FindClose(h);
            return res;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);

        public static byte[] ReadStream(string path, string stream, int max)
        {
            using (var h = CreateFile(Long(path) + ":" + stream, 0x80000000, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                using (var fs = new FileStream(h, FileAccess.Read))
                {
                    var b = new byte[max];
                    int n = fs.Read(b, 0, max);
                    Array.Resize(ref b, n);
                    return b;
                }
            }
        }

        // ---------------- process bellegi (sadece okuma) ----------------
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint acc, bool inherit, int pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
        [StructLayout(LayoutKind.Sequential)]
        public struct MBI { public IntPtr BaseAddress; public IntPtr AllocationBase; public uint AllocationProtect; public IntPtr RegionSize; public uint State; public uint Protect; public uint Type; }
        [DllImport("kernel32.dll")] public static extern IntPtr VirtualQueryEx(IntPtr h, IntPtr a, out MBI m, IntPtr len);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr p, uint acc, out IntPtr tok);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LookupPrivilegeValue(string sys, string name, out long luid);
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct TokPriv { public int Count; public long Luid; public int Attr; }
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr tok, bool dis, ref TokPriv np, int len, IntPtr prev, IntPtr ret);

        public static void EnableDebugPrivilege()
        {
            IntPtr tok;
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out tok)) return;
            long luid;
            if (LookupPrivilegeValue(null, "SeDebugPrivilege", out luid))
            {
                var tp = new TokPriv { Count = 1, Luid = luid, Attr = 2 };
                AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            CloseHandle(tok);
        }

        // ---------------- overlay pencereleri ----------------
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

        public class OverlayWindow { public int Pid; public string Title; public int Width, Height; }

        public static List<OverlayWindow> Overlays()
        {
            var res = new List<OverlayWindow>();
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                int ex = GetWindowLong(h, -20);
                if ((ex & 0x80000) != 0 && (ex & 0x20) != 0 && (ex & 0x8) != 0)
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    var sb = new StringBuilder(256);
                    GetWindowText(h, sb, 256);
                    RECT r;
                    GetWindowRect(h, out r);
                    res.Add(new OverlayWindow { Pid = (int)pid, Title = sb.ToString(), Width = r.Right - r.Left, Height = r.Bottom - r.Top });
                }
                return true;
            }, IntPtr.Zero);
            return res;
        }

        // ---------------- USN gunlugu ----------------
        [StructLayout(LayoutKind.Sequential)]
        public struct USN_JOURNAL_DATA { public ulong JournalId; public long FirstUsn, NextUsn, LowestValidUsn, MaxUsn; public ulong MaximumSize, AllocationDelta; }
        [StructLayout(LayoutKind.Sequential)]
        public struct READ_USN_JOURNAL_DATA { public long StartUsn; public uint ReasonMask, ReturnOnlyOnClose; public ulong Timeout, BytesToWaitFor, JournalId; }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, int inSize, out USN_JOURNAL_DATA outBuf, int outSize, out int returned, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref READ_USN_JOURNAL_DATA inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr ov);

        // ---------------- dijital imza ----------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WINTRUST_FILE_INFO { public uint cbStruct; public string path; public IntPtr hFile; public IntPtr knownSubject; }
        [StructLayout(LayoutKind.Sequential)]
        struct WINTRUST_DATA { public uint cbStruct; public IntPtr policy; public IntPtr sip; public uint uiChoice; public uint revocation; public uint unionChoice; public IntPtr info; public uint stateAction; public IntPtr state; public IntPtr urlRef; public uint provFlags; public uint uiContext; public IntPtr sigSettings; }
        [DllImport("wintrust.dll")] static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WINTRUST_DATA data);
        [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr subsystem, string hashAlg, IntPtr policy, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)] static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr admin, SafeFileHandle file, ref uint size, byte[] hash, uint flags);
        [DllImport("wintrust.dll", SetLastError = true)] static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr admin, byte[] hash, uint size, uint flags, IntPtr prev);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct CATALOG_INFO { public uint cbStruct; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string file; }
        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)] static extern bool CryptCATCatalogInfoFromContext(IntPtr ctx, ref CATALOG_INFO info, uint flags);
        [DllImport("wintrust.dll")] static extern bool CryptCATAdminReleaseCatalogContext(IntPtr admin, IntPtr ctx, uint flags);
        [DllImport("wintrust.dll")] static extern bool CryptCATAdminReleaseContext(IntPtr admin, uint flags);

        static readonly Guid VerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        static bool Verify(uint unionChoice, IntPtr info)
        {
            var d = new WINTRUST_DATA();
            d.cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA));
            d.uiChoice = 2;
            d.unionChoice = unionChoice;
            d.info = info;
            d.stateAction = 1;
            d.provFlags = 0x1000; // sadece onbellek: aga cikma
            int r = WinVerifyTrust(new IntPtr(-1), VerifyV2, ref d);
            d.stateAction = 2;
            WinVerifyTrust(new IntPtr(-1), VerifyV2, ref d);
            return r == 0;
        }

        public static bool VerifyEmbedded(string path)
        {
            var fi = new WINTRUST_FILE_INFO { path = path };
            fi.cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO));
            IntPtr p = Marshal.AllocHGlobal((int)fi.cbStruct);
            try
            {
                Marshal.StructureToPtr(fi, p, false);
                return Verify(1, p);
            }
            finally
            {
                Marshal.DestroyStructure(p, typeof(WINTRUST_FILE_INFO));
                Marshal.FreeHGlobal(p);
            }
        }

        public static bool VerifyCatalog(string path)
        {
            IntPtr admin;
            if (!CryptCATAdminAcquireContext2(out admin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0)) return false;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    uint size = 64;
                    var hash = new byte[64];
                    if (!CryptCATAdminCalcHashFromFileHandle2(admin, fs.SafeFileHandle, ref size, hash, 0)) return false;
                    IntPtr cat = CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, IntPtr.Zero);
                    if (cat == IntPtr.Zero) return false;
                    try
                    {
                        var ci = new CATALOG_INFO();
                        ci.cbStruct = (uint)Marshal.SizeOf(typeof(CATALOG_INFO));
                        return CryptCATCatalogInfoFromContext(cat, ref ci, 0);
                    }
                    finally { CryptCATAdminReleaseCatalogContext(admin, cat, 0); }
                }
            }
            catch { return false; }
            finally { CryptCATAdminReleaseContext(admin, 0); }
        }

        // ---------------- tarayici gecmisi icin sqlite (Windows ile gelen winsqlite3) ----------------
        const string Sql = "winsqlite3.dll";
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] f, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr st, IntPtr tail);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr st);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr st);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_column_count(IntPtr st);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr st, int i);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_column_bytes(IntPtr st, int i);

        public static List<string[]> Query(string path, string sql, int max)
        {
            var rows = new List<string[]>();
            IntPtr db;
            if (sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out db, 2, IntPtr.Zero) != 0) { if (db != IntPtr.Zero) sqlite3_close(db); return rows; }
            IntPtr st;
            if (sqlite3_prepare_v2(db, Encoding.UTF8.GetBytes(sql + "\0"), -1, out st, IntPtr.Zero) != 0) { sqlite3_close(db); return rows; }
            int cc = sqlite3_column_count(st);
            while (rows.Count < max && sqlite3_step(st) == 100)
            {
                var r = new string[cc];
                for (int i = 0; i < cc; i++)
                {
                    IntPtr p = sqlite3_column_text(st, i);
                    if (p == IntPtr.Zero) { r[i] = ""; continue; }
                    var b = new byte[sqlite3_column_bytes(st, i)];
                    Marshal.Copy(p, b, 0, b.Length);
                    r[i] = Encoding.UTF8.GetString(b);
                }
                rows.Add(r);
            }
            sqlite3_finalize(st);
            sqlite3_close(db);
            return rows;
        }
    }
}
