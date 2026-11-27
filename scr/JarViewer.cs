using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace LitusScanner
{
    public class JarEntry
    {
        public string Name { get; set; }
        public bool Flag { get; set; }
        public long Size;
    }

    // Jar icine bakma: sinif listesi ve her sinifin sabit havuzundaki metinler (dekompile etmez, hicbir seyi calistirmaz)
    public static class JarViewer
    {
        const int MaxEntry = 4 * 1024 * 1024;

        static byte[] Read(ZipArchiveEntry e)
        {
            if (e.Length > MaxEntry) return null;
            using (var s = e.Open())
            using (var ms = new MemoryStream())
            {
                var buf = new byte[65536];
                int n;
                // bildirilen boyuttan bagimsiz sinir (sisirilmis arsivlere karsi)
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > MaxEntry) return null;
                    ms.Write(buf, 0, n);
                }
                return ms.ToArray();
            }
        }

        static bool Suspicious(byte[] data)
        {
            var terms = new HashSet<string>();
            var brands = new HashSet<string>();
            TermMatcher.Collect(data, data.Length, terms, brands);
            return terms.Count + brands.Count > 0;
        }

        public static List<JarEntry> Entries(string path)
        {
            var res = new List<JarEntry>();
            using (var fs = Util.Open(path))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                int scanned = 0;
                foreach (var e in zip.Entries.Take(20000))
                {
                    if (e.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    bool flag = Sig.Hit(e.FullName, false) != null;
                    if (!flag && scanned < 3000 && e.Length < 262144)
                    {
                        scanned++;
                        try
                        {
                            var b = Read(e);
                            flag = b != null && Suspicious(b);
                        }
                        catch (InvalidDataException) { }
                        catch (NotSupportedException) { }
                    }
                    res.Add(new JarEntry { Name = e.FullName, Size = e.Length, Flag = flag });
                }
            }
            return res.OrderByDescending(e => e.Flag).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // class dosyasinin sabit havuzundaki UTF8 kayitlari
        public static List<string> ClassStrings(byte[] b)
        {
            var res = new List<string>();
            if (b == null || b.Length < 10 || b[0] != 0xCA || b[1] != 0xFE || b[2] != 0xBA || b[3] != 0xBE) return res;
            int count = (b[8] << 8) | b[9];
            int p = 10;
            for (int i = 1; i < count && p < b.Length; i++)
            {
                int tag = b[p++];
                int skip;
                switch (tag)
                {
                    case 1:
                        if (p + 2 > b.Length) return res;
                        int len = (b[p] << 8) | b[p + 1];
                        p += 2;
                        if (p + len > b.Length) return res;
                        res.Add(Encoding.UTF8.GetString(b, p, len));
                        skip = len;
                        break;
                    case 7: case 8: case 16: case 19: case 20: skip = 2; break;
                    case 15: skip = 3; break;
                    case 3: case 4: case 9: case 10: case 11: case 12: case 17: case 18: skip = 4; break;
                    case 5: case 6: skip = 8; i++; break;
                    default: return res;
                }
                p += skip;
            }
            return res;
        }

        public static string Content(string path, string entry)
        {
            using (var fs = Util.Open(path))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var e = zip.GetEntry(entry);
                if (e == null) return "Kayıt bulunamadı.";
                var b = Read(e);
                if (b == null) return "Dosya 4 MB'den büyük, gösterilmiyor.";
                var sb = new StringBuilder();
                sb.AppendLine(entry + "   (" + e.Length.ToString("N0") + " bayt)");
                var terms = new HashSet<string>();
                var brands = new HashSet<string>();
                TermMatcher.Collect(b, b.Length, terms, brands);
                if (terms.Count + brands.Count > 0) sb.AppendLine("⚠ Hile izi: " + string.Join(", ", terms.Concat(brands)));
                sb.AppendLine();
                if (entry.EndsWith(".class", StringComparison.OrdinalIgnoreCase))
                {
                    var strings = ClassStrings(b);
                    sb.AppendLine(strings.Count == 0 ? "Geçerli bir Java sınıfı değil (şifrelenmiş olabilir)." : "Sınıftaki metinler (" + strings.Count + "):");
                    foreach (var s in strings.Where(x => x.Length > 1).Take(3000)) sb.AppendLine(s);
                }
                else
                {
                    if (b.Take(2000).Count(c => c == 0) > 4) sb.AppendLine("İkili dosya, metin olarak gösterilmiyor.");
                    else sb.AppendLine(Encoding.UTF8.GetString(b, 0, Math.Min(b.Length, 200000)));
                }
                return sb.ToString();
            }
        }
    }
}
