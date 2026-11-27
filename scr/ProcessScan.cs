using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;

namespace LitusScanner
{
    public class ProcInfo
    {
        public int Id;
        public string Name = "";
        public string Path = "";
        public string CommandLine = "";
        public DateTime? Started;
        public bool IsJava { get { return Name.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase) || Name.Equals("java.exe", StringComparison.OrdinalIgnoreCase); } }
    }

    // Calisan process, Java komut satiri, yuklu moduller, overlay pencereleri
    public static class ProcessScan
    {
        static readonly HashSet<string> SysNames = new HashSet<string>(new[] { "svchost", "csrss", "lsass", "winlogon", "services", "smss", "wininit", "explorer", "dllhost", "conhost", "taskhostw", "sihost", "RuntimeBroker", "fontdrvhost", "spoolsv", "ctfmon", "audiodg", "dwm" }, StringComparer.OrdinalIgnoreCase);
        static readonly Regex ToolRx = new Regex(@"^(cheatengine|processhacker|systeminformer|x64dbg|x32dbg|ollydbg|extremeinjector|xenos|injector|dnspy|reclass|autohotkey|autoclick|tinytask|jitbit)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex AttachRx = new Regex(@"^(jattach|jcmd|jdb|jconsole|jhsdb|jvisualvm|visualvm)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex RemoteRx = new Regex(@"^(anydesk|teamviewer|rustdesk|parsecd|ultraviewer_desktop|supremo|ammyy|dwagent)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // bazi sistem surecleri yolu "\??\C:\..." veya "\\?\C:\..." biciminde bildirir
        public static string Clean(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            return path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path;
        }

        public static List<ProcInfo> List()
        {
            var res = new List<ProcInfo>();
            using (var s = new ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath, CommandLine, CreationDate FROM Win32_Process"))
            using (var col = s.Get())
                foreach (ManagementObject o in col)
                {
                    var p = new ProcInfo
                    {
                        Id = Convert.ToInt32(o["ProcessId"]),
                        Name = Convert.ToString(o["Name"]),
                        Path = Clean(Convert.ToString(o["ExecutablePath"])),
                        CommandLine = Convert.ToString(o["CommandLine"])
                    };
                    try { if (o["CreationDate"] != null) p.Started = ManagementDateTimeConverter.ToDateTime((string)o["CreationDate"]); }
                    catch { }
                    res.Add(p);
                }
            return res;
        }

        public static void Run(ScanContext ctx)
        {
            var procs = List();
            int i = 0;
            // etiketleme bulgulardan once hazir olmali
            foreach (var p in procs.Where(x => x.Path.Length > 0 && x.Id != Self.Pid)) ctx.RunningPaths[p.Path] = true;
            var javas = procs.Where(x => x.IsJava).ToList();
            ctx.JavaRunning = javas.Count > 0;
            ctx.JavaStart = javas.Min(x => x.Started);
            ctx.JavaCommandLines = string.Join(" ", javas.Select(x => x.CommandLine ?? ""));
            foreach (var j in javas)
            {
                var gd = Regex.Match(j.CommandLine ?? "", "--gameDir\\s+(?:\"([^\"]+)\"|(\\S+))");
                if (gd.Success) ctx.GameDirs[gd.Groups[1].Success ? gd.Groups[1].Value : gd.Groups[2].Value] = true;
            }
            foreach (var p in procs)
            {
                ctx.Token.ThrowIfCancellationRequested();
                ctx.Progress(++i / (double)(procs.Count + 1), p.Name);
                if (p.Id == Self.Pid || p.Name.Length == 0) continue;
                try { One(ctx, p); }
                catch (Exception ex) { ctx.Log("   (process atlandi: " + p.Name + ": " + ex.Message + ")"); }
            }
            ctx.JavaRunning = procs.Any(p => p.IsJava);
            if (!ctx.JavaRunning)
                ctx.Note("UYARI: Java/Minecraft şu an AÇIK DEĞİL. Bellek ve enjeksiyon kontrolü için oyun açıkken tekrar tara.");
            Overlays(ctx);
        }

        static void One(ScanContext ctx, ProcInfo p)
        {
            string baseName = Util.BaseName(p.Name);
            string path = p.Path ?? "";
            if (!p.IsJava && Util.Starts(path, Util.Windows + "\\") && !SysNames.Contains(baseName)) return;
            int score = 0;
            var why = new List<string>();
            if (path.Length > 0 && SysNames.Contains(baseName))
            {
                string norm = path.Trim().Trim('"');
                if (norm.StartsWith(@"\??\", StringComparison.Ordinal) || norm.StartsWith(@"\\?\", StringComparison.Ordinal)) norm = norm.Substring(4);
                try { norm = Path.GetFullPath(norm.Replace('/', '\\')); } catch { }
                if (!Util.Starts(norm, Util.Windows + "\\") && !Util.Signed(path)) { score += 65; why.Add("sistem process ismi taklidi (Windows klasorunde degil ve imzasiz)"); }
            }
            var hit = Sig.Hit(p.Name, true);
            if (hit != null && Sig.Score(hit, true) > 0) { score += Sig.Score(hit, true); why.Add("isim eslesmesi: " + hit.Name); }
            if (ToolRx.IsMatch(baseName)) { score += 40; why.Add("hile/enjeksiyon/makro araci ismi"); }
            if (AttachRx.IsMatch(baseName)) { score += 55; why.Add("araci ismi: calisan Java'ya agent enjekte edebilen/inceleyen JDK araci"); }
            if (RemoteRx.IsMatch(baseName))
                ctx.AddSys("Uzak erişim programı açık: " + p.Name, 20, "SS sırasında bilgisayara başka biri bağlanıp işlem yapabilir.", p.Started, path);
            if (Regex.IsMatch(path, @"(?i)\\Users\\[^\\]+\\(Downloads|Desktop|Documents)\\|\\Temp\\|\\Users\\Public\\"))
            {
                score += 25; why.Add("kullanici/temp klasorunden calisiyor");
                if (!Util.Signed(path)) { score += 15; why.Add("imzasiz"); }
            }
            if (score >= 20) ctx.Add("Calisan process", p.Name.ToLowerInvariant(), path, score, string.Join("; ", why) + " | PID " + p.Id, p.Started, "Evet");
            if (p.IsJava) Java(ctx, p);
        }

        static void Java(ScanContext ctx, ProcInfo p)
        {
            string cl = p.CommandLine ?? "";
            var gd = Regex.Match(cl, "--gameDir\\s+(?:\"([^\"]+)\"|(\\S+))");
            if (gd.Success) ctx.GameDirs[gd.Groups[1].Success ? gd.Groups[1].Value : gd.Groups[2].Value] = true;
            ctx.Note("Java PID " + p.Id + " (başladı: " + Fmt.Date(p.Started) + ")" + (gd.Success ? " oyun klasörü: " + (gd.Groups[1].Success ? gd.Groups[1].Value : gd.Groups[2].Value) : ""));

            foreach (Match am in Regex.Matches(cl, "-javaagent:(?:\"([^\"]+)\"|([^\\s\"]+))"))
            {
                string ap = am.Groups[1].Success ? am.Groups[1].Value : am.Groups[2].Value;
                int eq = ap.IndexOf('=');
                if (eq > 0) ap = ap.Substring(0, eq);
                // bilinen launcher klasorundeki agent olagandir
                int score = Regex.IsMatch(ap, @"(?i)\\(\.lunarclient|\.dawn|\.badlion|Badlion Client|ModrinthApp|com\.modrinth\.theseus|\.feather|PrismLauncher|labymod)\\") ? 12 : 30;
                string note = "-javaagent ile yuklenmis (oyuna dis kod yukler; Lunar/Badlion gibi launcherlar da kullanir)";
                var h = Sig.Hit(ap, false);
                if (h != null) { score += 35; note += " | isim: " + h.Name; }
                bool ex, rm;
                Util.PathInfo(ap, out ex, out rm);
                ctx.Add("Java komut satiri", "javaagent: " + Util.Leaf(ap).ToLowerInvariant(), ap, score, note, p.Started, ex ? "Evet" : "Hayir");
            }
            foreach (var flag in new[] { "-Xbootclasspath", "-agentpath", "-agentlib", "-noverify", "-Xverify:none", "-Djdk.attach.allowAttachSelf" })
                if (cl.IndexOf(flag, StringComparison.OrdinalIgnoreCase) >= 0)
                    ctx.Add("Java komut satiri", "javaparam: " + flag, "PID " + p.Id, 35, "Java baslatma parametresi: " + flag + " (dogrulamayi atlar / dis kod yukler)", p.Started, "Evet");
            // yuklu modul ve bellek kontrolu InjectScan'de
        }

        static readonly HashSet<string> OverlayOk = new HashSet<string>(new[] { "explorer", "dwm", "TextInputHost", "ShellExperienceHost", "SearchHost", "SearchApp", "StartMenuExperienceHost", "ApplicationFrameHost", "NVIDIA Overlay", "nvcontainer", "NVIDIA Share", "RTSS", "MSIAfterburner", "Discord", "steamwebhelper", "steam", "GameBar", "XboxGameBar", "GameBarPresenceWriter", "obs64", "Medal", "Overwolf", "OverwolfBrowser", "RadeonSoftware", "AMDRSSrcExt", "LockApp", "ScreenClippingHost", "SnippingTool", "PowerToys", "Lightshot", "Rainmeter", "ShareX" }, StringComparer.OrdinalIgnoreCase);

        static void Overlays(ScanContext ctx)
        {
            foreach (var o in Native.Overlays())
            {
                if (o.Pid == Self.Pid) continue;
                try
                {
                    using (var p = Process.GetProcessById(o.Pid))
                    {
                        if (OverlayOk.Contains(p.ProcessName)) continue;
                        string path = "";
                        try { path = p.MainModule.FileName; } catch { }
                        // magaza uygulamalari ve imzali programlarin saydam pencereleri olagandir
                        bool normalApp = Util.Has(path, @"\WindowsApps\") || (path.Length > 0 && Util.Signed(path));
                        ctx.Add("Overlay penceresi", "overlay: " + p.ProcessName.ToLowerInvariant(), path, normalApp ? 15 : 40,"saydam + hep ustte + tiklamayi gecirgen pencere (harici ESP/overlay olabilir). Baslik: " + o.Title + " boyut: " + o.Width + "x" + o.Height, null, "Evet");
                    }
                }
                catch (ArgumentException) { }
            }
        }
    }
}
