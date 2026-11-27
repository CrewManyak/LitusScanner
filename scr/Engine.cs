using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace LitusScanner
{
    // Tarama modlarini adim adim yoneten katman
    public static class Engine
    {
        class Step
        {
            public string Name;
            public double Weight;
            public Action Body;
            public Step(string name, double weight, Action body) { Name = name; Weight = weight; Body = body; }
        }

        public static void Run(ScanContext ctx)
        {
            var mode = ctx.Options.Mode;
            bool deep = mode != ScanMode.Hizli;
            Util.ResetDrives();
            Browser.DownloadIndex.Clear();
            CustomSearch.Set_(ctx.Options.Custom);

            var steps = new List<Step>
            {
                new Step("Bypass tespiti: servisler, ayarlar, olay günlükleri", 4, () => SystemScan.Run(ctx)),
                new Step("Çalışan programlar, Java, modüller, overlay", 3, () => ProcessScan.Run(ctx))
            };
            // oyun acikken en degerli kanit: enjeksiyon ve bellek en basta
            if (ctx.Options.MemoryScan)
                steps.Add(new Step("Enjeksiyon kontrolü: gizli DLL, thread, hook, agent", 4, () => InjectScan.Run(ctx)));
            if (ctx.Options.MemoryScan)
                steps.Add(new Step(deep ? "Bellek taraması: Java ve şüpheli programlar" : "Bellek taraması: Java / Minecraft", deep ? 14 : 18, () => MemoryScan.Run(ctx, deep)));
            steps.Add(new Step("Tarayıcı indirme ve ziyaret geçmişi", 3, () => Browser.Run(ctx)));
            steps.Add(new Step("Çalıştırma geçmişi: Prefetch, BAM, UserAssist, çöp kutusu", 8, () => HistoryScan.Run(ctx, deep)));
            steps.Add(new Step("NTFS günlüğü: silinen ve adı değiştirilen dosyalar", 7, () => UsnScan.Run(ctx)));
            // dosya gezme once: buldugu mod klasorleri mod analizine de girer
            steps.Add(new Step(deep ? "Tüm disklerde dosya taraması" : "İndirilenler, Masaüstü, Belgeler, Temp, AppData", deep ? 22 : 30, () => FileScan.Run(ctx, deep ? FileScan.DeepRoots() : FileScan.QuickRoots(), deep)));
            steps.Add(new Step("Mod klasörü analizi", 14, () => ModScan.Run(ctx)));
            steps.Add(new Step("Makrolar, hesap adları, servis ve ortam kontrolü", 3, () => { Macros.Run(ctx); Accounts.Run(ctx); Environment_.Run(ctx); }));
            if (deep)
            {
                steps.Add(new Step("Windows servis belleğinde çalıştırma izleri", 5, () => ServiceTraces.Run(ctx)));
                steps.Add(new Step("System32 imza kontrolü", 5, () => SystemFiles.Run(ctx)));
                steps.Add(new Step("Hard link kontrolü", 2, () => HardLinks.Run(ctx)));
            }
            if (deep)
            {
                steps.Add(new Step("Jar/zip içerik taraması", 14, () => ContentScan.Jars(ctx, ctx.JarCandidates.Keys.ToList())));
                steps.Add(new Step("Program (exe/dll) içerik taraması", 14, () => ContentScan.Binaries(ctx, ctx.BinCandidates.Keys.ToList())));
                steps.Add(new Step("Ayar dosyası içerik taraması", 4, () => ContentScan.Configs(ctx, ctx.CfgCandidates.Keys.ToList())));
            }
            steps.Add(new Step("Minecraft logları", 4, () => LogScan.Run(ctx, deep)));
            if (deep)
            {
                steps.Add(new Step("Başlangıç kayıtları, görevler, PowerShell geçmişi", 2, () => TraceScan.Persistence(ctx)));
                steps.Add(new Step("Defender tespit geçmişi ve USB", 2, () => { TraceScan.Defender(ctx); TraceScan.Usb(ctx); }));
            }

            // Ayrintilida yerel motor ilk %35'i, orijinal motor kalani kullanir
            double end = mode == ScanMode.Ayrintili ? 0.35 : 1.0;
            double total = steps.Sum(s => s.Weight), done = 0;
            foreach (var s in steps)
            {
                ctx.Token.ThrowIfCancellationRequested();
                ctx.Stage(s.Name, done / total * end, (done + s.Weight) / total * end);
                var sw = Stopwatch.StartNew();
                try { s.Body(); }
                catch (OperationCanceledException) { throw; }
                catch (AggregateException ae)
                {
                    if (ae.Flatten().InnerExceptions.Any(e => e is OperationCanceledException)) throw new OperationCanceledException();
                    ctx.Note("ADIM TAMAMLANAMADI: " + s.Name + " — " + ae.Flatten().InnerExceptions[0].Message);
                }
                catch (Exception ex) { ctx.Note("ADIM TAMAMLANAMADI: " + s.Name + " — " + ex.Message); }
                ctx.Log("   (" + sw.Elapsed.TotalSeconds.ToString("0.0") + " sn)");
                done += s.Weight;
            }

            if (mode == ScanMode.Ayrintili)
            {
                ctx.Stage("Orijinal HileKiran motoru (50+ ek kontrol)", 0.35, 1.0);
                LegacyEngine.Run(ctx);
            }
            ctx.Stage("Tarama tamamlandı", 1, 1);
        }
    }
}
