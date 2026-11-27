using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LitusScanner
{
    // Jar/zip, exe/dll ve ayar dosyalarinin ICERIK taramasi (isimsiz / adi degistirilmis hileler icin)
    public static class ContentScan
    {
        static readonly Encoding Latin = Encoding.GetEncoding(28591);

        // ================= JAR =================
        class JarInfo
        {
            public HashSet<string> Terms = new HashSet<string>(), Brands = new HashSet<string>(), ObfMarks = new HashSet<string>();
            public List<string> Native = new List<string>(), HighEntropy = new List<string>(), Hits = new List<string>();
            public StringBuilder Meta = new StringBuilder();
            public HashSet<string> Custom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool Plugin, TimedOut;
            public string Pkg = "";
            public int Classes, Short, Scanned, Nested, Texts, BadMagic;
        }

        static readonly Regex RxPlugin = new Regex(@"^(plugin\.yml|bungee\.yml|paper-plugin\.yml|velocity-plugin\.json)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RxMeta = new Regex(@"^(fabric\.mod\.json|quilt\.mod\.json|mcmod\.info|META-INF/mods\.toml|META-INF/neoforge\.mods\.toml)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RxText = new Regex(@"\.(json|txt|cfg|toml|properties|yml|yaml)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RxObf = new Regex(@"ALLATORIxDEMO|Allatori|Zelix KlassMaster|Stringer Java|DashO|Paramorphism|Skidfuscator|qProtect|Branchlock|Binscure|JNIC|Superblaze|obfuscated by", RegexOptions.Compiled);
        static readonly Regex RxNative = new Regex(@"\.(dll|so|dylib|jnilib)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RxBlob = new Regex(@"\.(bin|dat|enc|data|pak|res|cache|key)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static byte[] Read(ZipArchiveEntry e)
        {
            using (var s = e.Open())
            {
                var b = new byte[e.Length];
                int off = 0;
                while (off < b.Length)
                {
                    int c = s.Read(b, off, b.Length - off);
                    if (c <= 0) break;
                    off += c;
                }
                if (off != b.Length) Array.Resize(ref b, off);
                return b;
            }
        }

        static void Matches(JarInfo r, string entry, byte[] data)
        {
            CustomSearch.Find(data, data.Length, r.Custom);
            var terms = new HashSet<string>();
            var brands = new HashSet<string>();
            TermMatcher.Collect(data, data.Length, terms, brands);
            if (terms.Count + brands.Count == 0) return;
            r.Terms.UnionWith(terms);
            r.Brands.UnionWith(brands);
            if (r.Hits.Count < 15) r.Hits.Add(entry + " <- " + Fmt.Join(terms.Concat(brands), 6));
        }

        static void Walk(ZipArchive z, JarInfo r, Stopwatch sw, int depth, ScanContext ctx)
        {
            foreach (var e in z.Entries)
            {
                ctx.Token.ThrowIfCancellationRequested();
                if (sw.Elapsed.TotalSeconds > 90) { r.TimedOut = true; return; }
                string n = e.FullName;
                if (RxPlugin.IsMatch(n)) r.Plugin = true;
                if (r.Native.Count < 5 && RxNative.IsMatch(n)) r.Native.Add(n);
                if (r.Pkg.Length == 0)
                {
                    var pm = Sig.Pkg.Match(n);
                    if (pm.Success) r.Pkg = pm.Groups[1].Value;
                }
                try
                {
                    if (n.EndsWith(".class", StringComparison.Ordinal))
                    {
                        r.Classes++;
                        if (Util.BaseName(n).Length <= 2) r.Short++;
                        if (r.Scanned < 4000 && e.Length > 0 && e.Length < 1048576)
                        {
                            r.Scanned++;
                            var b = Read(e);
                            if (b.Length >= 4 && !(b[0] == 0xCA && b[1] == 0xFE && b[2] == 0xBA && b[3] == 0xBE)) r.BadMagic++;
                            Matches(r, n, b);
                            if (r.Scanned <= 150)
                                foreach (Match m in RxObf.Matches(Latin.GetString(b))) r.ObfMarks.Add(m.Value);
                        }
                    }
                    else if (RxBlob.IsMatch(n) && e.Length > 20000 && e.Length < 4194304 && r.HighEntropy.Count < 3)
                    {
                        if (Entropy(Read(e)) > 7.9) r.HighEntropy.Add(n + " (" + e.Length + " bayt)");
                    }
                    else if (RxMeta.IsMatch(n) && e.Length < 65536) r.Meta.Append(' ').Append(Encoding.UTF8.GetString(Read(e)));
                    else if (depth < 2 && n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && e.Length > 0 && e.Length < 31457280 && r.Nested < 25)
                    {
                        r.Nested++;
                        using (var ms = new MemoryStream(Read(e)))
                        using (var inner = new ZipArchive(ms, ZipArchiveMode.Read))
                            Walk(inner, r, sw, depth + 1, ctx);
                    }
                    else if (RxText.IsMatch(n) && e.Length > 20 && e.Length < 262144 && r.Texts < 150)
                    {
                        r.Texts++;
                        Matches(r, n, Read(e));
                    }
                }
                catch (InvalidDataException) { }
                catch (NotSupportedException) { }
            }
        }

        public static void Jars(ScanContext ctx, IList<string> paths)
        {
            Util.Parallelize(ctx, paths, p => Jar(ctx, p), p => Util.Leaf(p));
        }

        static void Jar(ScanContext ctx, string path)
        {
            if (Self.Is(path, null)) return;
            var fi = new FileInfo(Native.Long(path));
            if (!fi.Exists || ((int)fi.Attributes & 0x00441000) != 0) return;
            string enc = EncryptionInfo(path);
            var r = new JarInfo();
            try
            {
                using (var fs = Util.Open(path))
                using (var z = new ZipArchive(fs, ZipArchiveMode.Read))
                    Walk(z, r, Stopwatch.StartNew(), 0, ctx);
            }
            catch (InvalidDataException) { if (enc.Length == 0) return; }
            if (r.Custom.Count > 0) CustomSearch.Report(ctx, "jar icerigi", "jar: " + fi.Name.ToLowerInvariant(), path, r.Custom, fi.LastWriteTime);
            if (r.Plugin) return; // sunucu eklentisi
            bool obf = r.Classes >= 20 && r.Short / (double)r.Classes >= 0.6;
            int score = 0;
            var why = new List<string>();
            int tc = r.Terms.Count;
            // 1-2 kelime mesru PvP istemcilerinde de gecer; cok sayida farkli modul adi ise ancak hilede olur
            if (tc >= 6) score += 100; else if (tc >= 4) score += 70; else if (tc == 3) score += 55; else if (tc == 2) score += 28; else if (tc == 1) score += 15;
            if (tc >= 6) why.Add("KESIN: tek jar icinde " + tc + " farkli hile modulu: " + Fmt.Join(r.Terms, 15));
            else if (tc > 0) why.Add("icerikte hile modulu stringleri (" + tc + " adet): " + Fmt.Join(r.Terms, 15));
            if (r.Brands.Count > 0) { score += 35; why.Add("icerikte bilinen hile istemcisi ismi: " + Fmt.Join(r.Brands, 8)); }
            if (r.Pkg.Length > 0) { score += 40; why.Add("bilinen hile istemcisi paket yolu: " + r.Pkg); }
            if (obf) { score += 25; why.Add("obfuscate edilmis gorunuyor (" + r.Short + "/" + r.Classes + " sinif adi 1-2 harf)"); }
            if (r.Nested > 0) why.Add("ic ice jar: " + r.Nested);
            if (r.TimedOut) why.Add("tarama sure sinirina takildi, sonuc kismi");
            if (enc.Length > 0) { score += 25; why.Add(enc); }
            if (r.BadMagic > 0) { score += 40; why.Add("class dosyalarinin " + r.BadMagic + " tanesi gecersiz (sifreli olabilir)"); }
            if (r.ObfMarks.Count > 0) { score += 15; why.Add("obfuscator imzasi: " + Fmt.Join(r.ObfMarks, 5)); }
            if (r.Native.Count > 0) { score += 10; why.Add("jar icinde yerel kutuphane: " + Fmt.Join(r.Native, 5)); }
            if (r.HighEntropy.Count > 0) { score += 15; why.Add("yuksek entropili veri dosyasi: " + Fmt.Join(r.HighEntropy, 3)); }
            var mh = Sig.Hit(r.Meta.ToString(), false);
            if (mh != null) { score += 40; why.Add("mod bilgisinde (fabric.mod.json vb.) hile ismi: " + mh.Name); }
            // obfuscation / yerel kutuphane / veri blob'u tek baslarina hile gostergesi degil
            if (tc == 0 && r.Brands.Count == 0 && r.Pkg.Length == 0 && mh == null) score = Math.Min(score, 25);
            // bircok farkli istemci adi: kara liste olabilir (ModScan ile ayni mantik)
            if (r.Brands.Count >= 4 && tc < 6 && r.Pkg.Length == 0) score = Math.Min(score, 45);
            if (score < 25) return;
            if (r.Hits.Count > 0) why.Add("iz bulunan dosyalar: " + string.Join(" ; ", r.Hits));
            ctx.Add("Jar/zip icerik taramasi", "jar: " + fi.Name.ToLowerInvariant(), path, Math.Min(100, score), string.Join("; ", why), fi.LastWriteTime, "Evet", fi.CreationTime);
        }

        // ================= EXE / DLL =================
        static readonly string[] JniN = { "JNI_GetCreatedJavaVMs", "GetCreatedJavaVMs", "jvmtiEnv", "AttachCurrentThread" };
        static readonly string[] McN = { "net/minecraft/client", "net.minecraft.client", "class_310", "class_746", "Lnet/minecraft/", "net/minecraft/class_", "com/mojang/blaze3d" };
        static readonly string[] Inj2 = { "CreateRemoteThread", "NtCreateThreadEx", "RtlCreateUserThread", "QueueUserAPC", "SetWindowsHookEx" };
        static readonly string[] Inj3 = { "javaw", "java.exe", "Minecraft" };
        static readonly Regex RxPack = new Regex(@"^\.?(upx\d|vmp\d|themida|winlice|enigma\d?|aspack|adata|petite|mpress\d|nsp\d|boom|perplex|pec\d?|yoda|rlpack|kkrunchy|neolite|molebox|obsidium|armadillo|svkp|ezip)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex KnownNative = new Regex(@"^(lwjgl|glfw|openal|jemalloc|stb|tinyfd|nanovg|nfd|jna|sqlite|libusb|vcruntime|msvcp|concrt|ucrtbase|api-ms)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static bool Any(string t, string[] needles, StringComparison c)
        {
            foreach (var n in needles) if (t.IndexOf(n, c) >= 0) return true;
            return false;
        }

        public static double Entropy(byte[] b)
        {
            int n = Math.Min(b.Length, 8388608);
            if (n == 0) return 0;
            var cnt = new long[256];
            for (int i = 0; i < n; i++) cnt[b[i]]++;
            double h = 0;
            foreach (var c in cnt)
                if (c > 0)
                {
                    double p = (double)c / n;
                    h -= p * Math.Log(p, 2);
                }
            return h;
        }

        static List<string> PeSections(byte[] b)
        {
            var r = new List<string>();
            if (b.Length < 256 || b[0] != 0x4D || b[1] != 0x5A) return r;
            int pe = BitConverter.ToInt32(b, 0x3C);
            if (pe < 0 || pe > b.Length - 24 || b[pe] != 0x50 || b[pe + 1] != 0x45) return r;
            int count = BitConverter.ToUInt16(b, pe + 6);
            int sec = pe + 24 + BitConverter.ToUInt16(b, pe + 20);
            for (int i = 0; i < count && i < 40; i++)
            {
                int o = sec + i * 40;
                if (o + 8 > b.Length) break;
                r.Add(Encoding.ASCII.GetString(b, o, 8).TrimEnd('\0'));
            }
            return r;
        }

        public static void Binaries(ScanContext ctx, IList<string> paths)
        {
            // en pahali asama: paralellik sinirli (bellek)
            var ordered = paths.Where(p => Util.Zone(p) != "system" && !KnownNative.IsMatch(Util.Leaf(p))).OrderByDescending(p => Util.Has(p, @"\Users\") ? 1 : 0).ToList();
            Util.Parallelize(ctx, ordered, p => Binary(ctx, p), p => Util.Leaf(p), Math.Min(6, Util.Threads));
        }

        static void Binary(ScanContext ctx, string path)
        {
            if (Self.Is(path, null)) return;
            var fi = new FileInfo(Native.Long(path));
            if (!fi.Exists || fi.Length > 41943040 || ((int)fi.Attributes & 0x00441000) != 0) return;
            if (fi.Length > 12582912 && Util.Signed(path)) return;
            var b = Util.ReadBytes(path, 41943040);
            string t = Latin.GetString(b);
            bool jni = Any(t, JniN, StringComparison.Ordinal);
            bool mc = Any(t, McN, StringComparison.Ordinal);
            var terms = new HashSet<string>();
            var brands = new HashSet<string>();
            TermMatcher.Collect(b, b.Length, terms, brands);
            bool inj = t.IndexOf("WriteProcessMemory", StringComparison.Ordinal) >= 0 && Any(t, Inj2, StringComparison.Ordinal) && Any(t, Inj3, StringComparison.OrdinalIgnoreCase);
            int score = 0;
            var why = new List<string>();
            if (terms.Count >= 3) score += 70; else if (terms.Count == 2) score += 50; else if (terms.Count == 1) score += 25;
            if (terms.Count > 0) why.Add("icerikte hile modulu stringleri: " + Fmt.Join(terms, 15));
            if (brands.Count > 0) { score += 35; why.Add("icerikte bilinen hile istemcisi ismi: " + Fmt.Join(brands, 8)); }
            if (jni && mc) { score += 40; why.Add("Minecraft sinif adlari + JNI/JVMTI: Java disindan oyuna baglanan program/DLL"); }
            if (inj) { score += 45; why.Add("enjektor belirtileri (WriteProcessMemory + uzak thread + javaw/Minecraft)"); }
            bool packed = false;
            if (b.Length >= 4096)
            {
                var pk = PeSections(b).Where(s => RxPack.IsMatch(s)).ToList();
                if (pk.Count > 0) { score += 25; packed = true; why.Add("paketleyici/koruyucu bolum adlari: " + string.Join(", ", pk)); }
                double ent = Entropy(b);
                if (ent > 7.4 && b.Length > 200000) { score += 15; packed = true; why.Add("yuksek entropi " + ent.ToString("0.00", CultureInfo.InvariantCulture) + " (paketlenmis/sifreli olabilir)"); }
            }
            // tek basina paketlenmis olmak (kurulum dosyalari) bulgu degil
            if (score < 25 || (packed && terms.Count + brands.Count == 0 && !inj && !(jni && mc) && score < 40)) return;
            bool signed = Util.Signed(path);
            if (signed && terms.Count < 3) return;
            ctx.Add("Dosya icerik taramasi (exe/dll)", fi.Name.ToLowerInvariant(), path, Math.Min(100, score), string.Join("; ", why) + " | " + (signed ? "imzali" : "imzasiz"), fi.LastWriteTime, "Evet", fi.CreationTime);
        }

        // ================= AYAR / METIN DOSYALARI =================
        public static void Configs(ScanContext ctx, IList<string> paths)
        {
            Util.Parallelize(ctx, paths, p =>
            {
                if (Self.Is(p, null)) return;
                var fi = new FileInfo(Native.Long(p));
                if (!fi.Exists || fi.Length > 3145728 || ((int)fi.Attributes & 0x00441000) != 0) return;
                var data = Util.ReadBytes(p, 3145728);
                var terms = new HashSet<string>();
                var brands = new HashSet<string>();
                TermMatcher.Collect(data, data.Length, terms, brands);
                var custom = new List<string>();
                CustomSearch.Find(data, data.Length, custom);
                if (custom.Count > 0) CustomSearch.Report(ctx, "dosya icerigi", fi.Name.ToLowerInvariant(), p, custom, fi.LastWriteTime);
                int score = terms.Count >= 3 ? 60 : terms.Count == 2 ? 45 : 0;
                // yalnizca marka adi (parola sozlukleri, arama onbellekleri...) yetmez: en az bir modul adi da gerekir
                if (brands.Count > 0 && terms.Count > 0) score += 35;
                if (score < 35) return;
                string note = "ayar dosyasi icinde";
                if (terms.Count > 0) note += " hile modulu isimleri: " + Fmt.Join(terms, 15);
                if (brands.Count > 0) note += " | istemci ismi: " + Fmt.Join(brands, 8);
                ctx.Add("Ayar dosyasi icerik taramasi", fi.Name.ToLowerInvariant(), p, Math.Min(100, score), note + " | hile istemcileri modul ayarlarini boyle dosyalara yazar; ayri bir mesru program da olabilir", fi.LastWriteTime, "Evet", fi.CreationTime);
            }, p => Util.Leaf(p));
        }

        // ================= SIFRELI ARSIV =================
        public static string EncryptionInfo(string path)
        {
            try
            {
                using (var fs = Util.Open(path))
                {
                    long len = fs.Length;
                    if (len < 32) return "";
                    var head = new byte[64];
                    int hn = fs.Read(head, 0, 64);
                    if (hn >= 4 && head[0] == 0x50 && head[1] == 0x4B) return ZipEnc(fs, len);
                    if (hn >= 20 && head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21) return RarEnc(head, hn);
                    if (hn >= 4 && head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC && head[3] == 0xAF)
                    {
                        var t = Tail(fs, len, 65536);
                        for (int i = 0; i + 3 < t.Length; i++)
                            if (t[i] == 0x06 && t[i + 1] == 0xF1 && t[i + 2] == 0x07 && t[i + 3] == 0x01) return "sifreli 7z (AES kodlayici bulundu)";
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return "";
        }

        static byte[] Tail(FileStream fs, long len, int max)
        {
            int n = (int)Math.Min(len, max);
            var t = new byte[n];
            fs.Seek(len - n, SeekOrigin.Begin);
            int got = 0;
            while (got < n)
            {
                int c = fs.Read(t, got, n - got);
                if (c <= 0) break;
                got += c;
            }
            return t;
        }

        static string ZipEnc(FileStream fs, long len)
        {
            var t = Tail(fs, len, 65557);
            int eocd = -1;
            for (int i = t.Length - 22; i >= 0; i--)
                if (t[i] == 0x50 && t[i + 1] == 0x4B && t[i + 2] == 5 && t[i + 3] == 6) { eocd = i; break; }
            if (eocd < 0) return "";
            uint size = BitConverter.ToUInt32(t, eocd + 12), off = BitConverter.ToUInt32(t, eocd + 16);
            if (size == 0xFFFFFFFF || off == 0xFFFFFFFF || size > 33554432 || (long)off + size > len) return "";
            var cd = new byte[size];
            fs.Seek(off, SeekOrigin.Begin);
            int got = 0;
            while (got < cd.Length)
            {
                int c = fs.Read(cd, got, cd.Length - got);
                if (c <= 0) break;
                got += c;
            }
            int pos = 0, n = 0, enc = 0, aes = 0;
            while (pos + 46 <= got && cd[pos] == 0x50 && cd[pos + 1] == 0x4B && cd[pos + 2] == 1 && cd[pos + 3] == 2 && n < 200000)
            {
                n++;
                if ((BitConverter.ToUInt16(cd, pos + 8) & 1) != 0) enc++;
                if (BitConverter.ToUInt16(cd, pos + 10) == 99) aes++;
                pos += 46 + BitConverter.ToUInt16(cd, pos + 28) + BitConverter.ToUInt16(cd, pos + 30) + BitConverter.ToUInt16(cd, pos + 32);
            }
            return enc > 0 || aes > 0 ? "sifreli zip: " + Math.Max(enc, aes) + "/" + n + " dosya sifreli" + (aes > 0 ? " (AES)" : "") : "";
        }

        static string RarEnc(byte[] b, int got)
        {
            if (b[4] == 0x1A && b[5] == 7 && b[6] == 1 && b[7] == 0)
            {
                int p = 12, shift = 0;
                while (p < got) { byte x = b[p++]; shift += 7; if ((x & 0x80) == 0 || shift > 28) break; }
                int type = 0;
                shift = 0;
                while (p < got) { byte y = b[p++]; type |= (y & 0x7F) << shift; shift += 7; if ((y & 0x80) == 0 || shift > 28) break; }
                if (type == 4) return "sifreli rar: basliklar sifreli (icerik listesi bile gorunmuyor)";
            }
            else if (b[4] == 0x1A && b[5] == 7 && b[6] == 0)
            {
                if (b[9] == 0x73 && ((b[10] | (b[11] << 8)) & 0x80) != 0) return "sifreli rar: basliklar sifreli";
            }
            return "";
        }
    }
}
