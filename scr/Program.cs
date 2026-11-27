using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;

[assembly: AssemblyTitle("LitusScanner")]
[assembly: AssemblyProduct("LitusScanner")]
[assembly: AssemblyDescription("Minecraft hile ve iz tarayici (yalnizca okur)")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: AssemblyFileVersion("2.0.0.0")]
// uzun dosya yollari, modern TLS ve DPI davranisi icin hedef surum bildirilir (yoksa eski uyumluluk modunda calisir)
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
// P/Invoke DLL'leri yalnizca System32'den yuklensin (exe'nin yanina konan sahte DLL'lere karsi)
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace LitusScanner
{
    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            // Turkce kulturde 'I' eslesmesi bozulur: sabit kultur
            var inv = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = inv;
            Thread.CurrentThread.CurrentUICulture = inv;
            CultureInfo.DefaultThreadCurrentCulture = inv;
            CultureInfo.DefaultThreadCurrentUICulture = inv;

            try
            {
                Sig.Load();
#if TEST
                if (args.Length > 1 && args[0] == "--onizleme")
                {
                    var a = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    Directory.CreateDirectory(args[1]);
                    new MainWindow().Preview(args[1]);
                    return 0;
                }
                if (args.Length > 2 && args[0] == "--canli")
                {
                    var live = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    live.DispatcherUnhandledException += (s, e) => { Console.WriteLine("ARAYUZ HATASI: " + e.Exception); e.Handled = true; };
                    Directory.CreateDirectory(args[1]);
                    new MainWindow().LiveTest(args[1], args[2]);
                    return 0;
                }
                if (args.Length > 2 && args[0] == "--tara") return Headless(args);
                if (args.Length > 0 && args[0] == "--enjeksiyon") return Injection();
                if (args.Length > 1 && args[0] == "--ekstra") return Extras(args[1]);
                if (args.Length > 1 && args[0] == "--arac") return ToolTest(args[1]);
                if (args.Length > 1 && args[0] == "--dosya")
                {
                    foreach (var file in args.Skip(1))
                    {
                        var text = FileAnalyzer.Analyze(file, false, CancellationToken.None);
                        int at = text.IndexOf("──────── SONUÇ", StringComparison.Ordinal);
                        var lines = text.Substring(at).Split('\n').Select(l => l.TrimEnd()).Where(l => l.StartsWith("Hile") || l.StartsWith("["));
                        Console.WriteLine(Path.GetFileName(file) + " => " + string.Join(" / ", lines));
                    }
                    return 0;
                }
                if (args.Length > 1 && args[0] == "--motor") return Motor(args[1]);
#endif
                var app = new Application();
                app.DispatcherUnhandledException += (s, e) =>
                {
                    MessageBox.Show("Beklenmeyen hata: " + e.Exception.Message, "LitusScanner", MessageBoxButton.OK, MessageBoxImage.Error);
                    e.Handled = true;
                };
                app.Run(new MainWindow().Window);
                return 0;
            }
            catch (Exception ex)
            {
#if TEST
                Console.WriteLine(ex.ToString());
#else
                MessageBox.Show("LitusScanner başlatılamadı:\n" + ex.Message, "LitusScanner", MessageBoxButton.OK, MessageBoxImage.Error);
#endif
                return 1;
            }
        }

#if TEST
        // --tara hizli|derin rapor.html [--offline]
        static int Headless(string[] args)
        {
            var options = new ScanOptions { Mode = args[1] == "derin" ? ScanMode.Derin : ScanMode.Hizli, OnlineCheck = !args.Contains("--offline") };
            if (args.Length > 4 && args[args.Length - 2] == "--dize") options.Custom = CustomSearch.Parse(args[args.Length - 1]);
            var ctx = new ScanContext(options, CancellationToken.None);
            var items = new Dictionary<string, MergedItem>();
            ctx.FindingAdded += f =>
            {
                lock (items)
                {
                    string k = MergedItem.KeyOf(f);
                    MergedItem m;
                    if (!items.TryGetValue(k, out m)) items[k] = m = new MergedItem { Key = k };
                    m.Absorb(f);
                }
            };
            ctx.LogLine += l => { if (l.StartsWith("▶") || l.Contains("sn)") || l.Contains("atlandi") || l.Contains("okunamadi") || l.Contains("TAMAMLANAMADI") || l.Contains("incelendi")) Console.WriteLine(l); };
            var started = DateTime.Now;
            Engine.Run(ctx);
            var data = new ReportData { Mode = options.Mode, Started = started, Finished = DateTime.Now, JavaRunning = ctx.JavaRunning, Files = ctx.FilesSeen, Items = items.Values.ToList(), Issues = ctx.Issues, Notes = ctx.Notes, Usb = ctx.Usb, Accounts = ctx.Accounts, Online = options.OnlineCheck, Custom = options.Custom };
            var score = Score.Compute(data.Items, data.Issues);
            Console.WriteLine("SKOR %" + score.Percent + " " + score.Title + " | " + string.Join(" / ", score.Reasons.Select(r => r.Key + " " + r.Value.ToString("+0;-0;0"))));
            File.WriteAllText(args[2], Report.Html(data), new UTF8Encoding(true));
            Console.WriteLine("SURE " + (DateTime.Now - started).TotalSeconds.ToString("0") + " sn, dosya " + ctx.FilesSeen + ", kayit " + items.Count + ", sistem " + ctx.Issues.Count);
            foreach (var g in items.Values.SelectMany(i => i.Kaynaklar).GroupBy(k => k).OrderByDescending(g => g.Count())) Console.WriteLine("  " + g.Key + ": " + g.Count());
            Console.WriteLine("seviye " + Verdict.Level(data.Items, data.Issues) + ", %85+ " + data.Items.Count(i => !i.Benign && i.Skor >= 85) + ", %60+ " + data.Items.Count(i => !i.Benign && i.Skor >= 60 && i.Skor < 85));
            return 0;
        }

        // --enjeksiyon: oz-test (sahte gizli DLL) + calisan Java kontrolu + bellek taramasi
        static int Injection()
        {
            var ctx = new ScanContext(new ScanOptions(), CancellationToken.None);
            ctx.LogLine += l => Console.WriteLine(l);
            ctx.FindingAdded += f => Console.WriteLine("BULGU %" + f.Skor + " [" + f.Kaynak + "] " + f.Ad + " | " + (f.Not.Length > 300 ? f.Not.Substring(0, 300) : f.Not));
            Console.WriteLine("--- oz-test (beklenen: gizli DLL 1)");
            InjectScan.SelfTest(ctx);
            Console.WriteLine("--- java");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            InjectScan.Run(ctx);
            Console.WriteLine("enjeksiyon " + sw.Elapsed.TotalSeconds.ToString("0.0") + " sn");
            sw.Restart();
            MemoryScan.Run(ctx, false);
            Console.WriteLine("bellek " + sw.Elapsed.TotalSeconds.ToString("0.0") + " sn");
            return 0;
        }

        // --arac <id|hepsi>: SS araclarinin satir sayilarini yazar
        static int ToolTest(string id)
        {
            foreach (var t in Tools.All.Where(x => id == "hepsi" || x.Id == id))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var rows = t.Load(CancellationToken.None);
                    bool ok = rows.All(r => r.Cells.Length == t.Columns.Length);
                    Console.WriteLine(t.Id + ": " + rows.Count + " satir, " + rows.Count(r => r.Flag) + " isaretli, " + sw.ElapsedMilliseconds + " ms" + (ok ? "" : "  SUTUN SAYISI HATALI"));
                }
                catch (Exception ex) { Console.WriteLine(t.Id + ": " + ex.GetType().Name + ": " + ex.Message); }
            }
            return 0;
        }

        // --ekstra <klasor>: makro / hesap ayristiricilarini ornek dosyalarla, jar goruntuleyiciyi ve skoru dogrular
        static int Extras(string dir)
        {
            var macros = Macros.Scan(Path.Combine(dir, "local"), Path.Combine(dir, "roaming"), Path.Combine(dir, "common"), Path.Combine(dir, "programs"), Path.Combine(dir, "profile"), CancellationToken.None);
            foreach (var m in macros) Console.WriteLine("makro: " + m.Software + " | " + m.Name + " | supheli=" + m.Clicky);
            Accounts.Parse(File.ReadAllText(Path.Combine(dir, "accounts.json")), "test", DateTime.Now, (n, s, t) => Console.WriteLine("hesap adayi: " + n));
            string jar = Path.Combine(dir, "ornek.jar");
            var entries = JarViewer.Entries(jar);
            Console.WriteLine("jar: " + entries.Count + " kayit, " + entries.Count(e => e.Flag) + " isaretli");
            Console.WriteLine(JarViewer.Content(jar, entries[0].Name).Replace("\r", "").Replace("\n", " / "));

            Func<string, int, string, MergedItem> item = (source, points, note) =>
            {
                var i = new MergedItem { Key = source + points };
                var f = new Finding { Kaynak = source, Ad = source, Skor = points, Not = note };
                Trust.Classify(f);
                i.Absorb(f);
                return i;
            };
            var none = new List<SysIssue>();
            Console.WriteLine("skor bos: " + Score.Compute(new MergedItem[0], none).Percent);
            Console.WriteLine("skor yalniz bypass: " + Score.Compute(new MergedItem[0], new[] { new SysIssue { Skor = 55 } }).Percent);
            Console.WriteLine("skor tek log: " + Score.Compute(new[] { item("Minecraft logu", 40, "isim eslesmesi") }, none).Percent);
            Console.WriteLine("skor kesin mod + bellek: " + Score.Compute(new[] { item("Mod klasoru analizi", 100, "KESIN"), item("Bellek stringi: x", 84, "hile modul") }, none).Percent);
            Console.WriteLine("skor yalniz bellek: " + Score.Compute(new[] { item("Bellek stringi: x", 100, "hile modul") }, none).Percent);
            Console.WriteLine("hardlink adlari: " + string.Join(" , ", HardLinks.Names(Path.Combine(dir, "bag-1.jar")).Select(Util.Leaf)));
            Console.WriteLine("hesap adi sayisi (gercek loglar): " + Accounts.Find(CancellationToken.None).Select(a => a.Name.ToLowerInvariant()).Distinct().Count());
            foreach (var r in Tools.All.First(t => t.Id == "dize").Search("Anchor Macro", CancellationToken.None).GroupBy(r => r.Cells[1].Split(' ')[0]))
                Console.WriteLine("dize araci: " + r.Key + " " + r.Count() + " sonuc");
            Console.WriteLine("imza kontrolu: kendisi=" + Util.Signed(Self.ExePath) + " notepad=" + Util.Signed(Path.Combine(Environment.SystemDirectory, "notepad.exe")));
            Console.WriteLine("kacis: " +(Report.Json(new ReportData { Player = "</script><img src=x>", Started = DateTime.Now, Finished = DateTime.Now }).Contains("<") ? "HATA" : "tamam"));
            return 0;
        }

        // motor sonuc aktarimini dogrulama: --motor sonuc.json
        static int Motor(string jsonPath)
        {
            var ctx = new ScanContext(new ScanOptions(), CancellationToken.None);
            LegacyEngine.Import(ctx, File.ReadAllText(jsonPath, Encoding.UTF8));
            Console.WriteLine("iz " + ctx.Findings.Count + ", sistem " + ctx.Issues.Count);
            foreach (var n in ctx.Notes) Console.WriteLine(n);
            return 0;
        }
#endif
    }
}
