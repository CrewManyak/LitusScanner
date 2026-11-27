using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LitusScanner
{
    public class Row
    {
        public string Key { get; set; }
        public string Score { get; set; }
        public Brush Brush { get; set; }
        public string Title { get; set; }
        public string Path { get; set; }
        public string Sub { get; set; }
        public MergedItem Item;
        public SysIssue Issue;
    }

    public partial class MainWindow
    {
        public readonly Window Window;

        readonly ConcurrentQueue<Finding> newFindings = new ConcurrentQueue<Finding>();
        readonly ConcurrentQueue<SysIssue> newIssues = new ConcurrentQueue<SysIssue>();
        readonly ConcurrentQueue<string> newLines = new ConcurrentQueue<string>();
        readonly Dictionary<string, MergedItem> items = new Dictionary<string, MergedItem>();
        readonly List<SysIssue> issues = new List<SysIssue>();
        readonly HashSet<string> hidden = new HashSet<string>();
        readonly HashSet<string> announced = new HashSet<string>();

        ScanContext context;
        CancellationTokenSource cancel;
        ReportData report;
        volatile Tuple<double, string, string> progress;
        bool findingsDirty, systemDirty, running, refreshing;
        DateTime started, lastRefresh = DateTime.MinValue, lastToast = DateTime.MinValue;
        double shownProgress, targetProgress;
        readonly double[] shownCounts = new double[4];
        readonly int[] targetCounts = new int[4];
        readonly DispatcherTimer pump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        // yalnizca bir sey hareket ederken calisir
        readonly DispatcherTimer tween = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        readonly DispatcherTimer minecraft = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        readonly bool animate = SystemParameters.ClientAreaAnimation;

        T Get<T>(string name) where T : class
        {
            var o = Window.FindName(name) as T;
            if (o == null) throw new InvalidOperationException("Arayuz ogesi bulunamadi: " + name);
            return o;
        }

        static Brush B(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        void Click(string name, Action action) { Get<System.Windows.Controls.Primitives.ButtonBase>(name).Click += (s, e) => action(); }

        public MainWindow()
        {
            using (var s = Sig.Resource("ui.xaml")) Window = (Window)XamlReader.Load(s);

            var area = SystemParameters.WorkArea;
            if (Window.Height > area.Height) Window.Height = area.Height;
            if (Window.Width > area.Width) Window.Width = area.Width;

            Click("MinButton", () => Window.WindowState = WindowState.Minimized);
            Click("MaxButton", () => Window.WindowState = Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
            Click("CloseButton", () => Window.Close());
            Window.StateChanged += (s, e) =>
            {
                bool max = Window.WindowState == WindowState.Maximized;
                // cercevesiz pencere buyutulunce kenarlar ekran disina tasar
                Get<Grid>("Root").Margin = new Thickness(max ? 7 : 0);
                Get<Button>("MaxButton").Content = max ? "" : "";
            };

            foreach (var n in new[] { "NavScan", "NavFindings", "NavSystem", "NavTools", "NavFile", "NavReview", "NavLog" })
            {
                string page = "Page" + n.Substring(3);
                Get<RadioButton>(n).Checked += (s, e) => ShowPage(page);
            }
            Click("StartButton", () => { if (running) Stop(); else AskConsent(); });
            Click("ConsentCheck", () => Get<Button>("ConsentAccept").IsEnabled = Get<CheckBox>("ConsentCheck").IsChecked == true);
            Click("ConsentCancel", () => Get<Grid>("Consent").Visibility = Visibility.Collapsed);
            Click("ConsentAccept", () => { Get<Grid>("Consent").Visibility = Visibility.Collapsed; consented = true; Start(); });
            Click("SaveButton", Save);
            Get<TextBox>("SearchBox").TextChanged += (s, e) => RefreshFindings();
            foreach (var n in new[] { "FilterAll", "FilterCertain", "FilterHigh", "FilterCheck", "FilterLow" })
                Click(n, RefreshFindings);
            Get<ListBox>("List").SelectionChanged += (s, e) => ShowDetail(true);
            Get<ListBox>("SystemList").MouseDoubleClick += (s, e) => ShowIssue();
            Click("OpenFolderButton", () => OpenFolder(SelectedPath));
            Click("CopyButton", () => Copy(SelectedPath));
            Click("VtButton", VirusTotal);
            Click("AnalyzeButton", () => { var p = SelectedPath; Get<RadioButton>("NavFile").IsChecked = true; Analyze(p); });
            Click("HideButton", HideSelected);
            InitTools();
            InitFileAnalyzer();
            InitReview();

            Window.Closing += (s, e) =>
            {
                if (!running) return;
                if (MessageBox.Show(Window, "Tarama sürüyor. Durdurup çıkılsın mı?", "LitusScanner", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { e.Cancel = true; return; }
                cancel.Cancel();
                // alt surec (orijinal motor) kapatilsin diye kisa bekleme
                Thread.Sleep(800);
            };

            bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            Get<TextBlock>("AdminText").Text = admin ? "Yönetici olarak çalışıyor" : "Yönetici DEĞİL: sonuçlar eksik olur";

            DrawArc(0);
            pump.Tick += (s, e) => Pump();
            tween.Tick += (s, e) => Tween();
            minecraft.Tick += (s, e) => MinecraftStatus();
            minecraft.Start();
            MinecraftStatus();
        }

        // ================= gorunum ve animasyon =================
        void ShowPage(string page)
        {
            foreach (var p in new[] { "PageScan", "PageFindings", "PageSystem", "PageTools", "PageFile", "PageReview", "PageLog" })
                Get<Grid>(p).Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
            Enter(Get<Grid>(page), 0, 16);
            if (page == "PageReview") ShowReviewSummary();
            if (page == "PageFindings") RefreshFindings();
            if (page == "PageSystem") RefreshSystem();
            if (page == "PageLog") Get<TextBox>("LogBox").ScrollToEnd();
        }

        // yumusakca belirme: soldan/asagidan kayarak
        void Enter(UIElement e, double fromX, double fromY, int delayMs = 0)
        {
            if (!animate) return;
            var t = new TranslateTransform();
            e.RenderTransform = t;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var begin = TimeSpan.FromMilliseconds(delayMs);
            var duration = TimeSpan.FromMilliseconds(260);
            e.Opacity = 0;
            e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { BeginTime = begin });
            if (fromX != 0) t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, duration) { BeginTime = begin, EasingFunction = ease });
            if (fromY != 0) t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, duration) { BeginTime = begin, EasingFunction = ease });
        }

        void Radar(bool on)
        {
            var sweep = Get<Grid>("Sweep");
            var rotate = (RotateTransform)sweep.RenderTransform;
            var pulses = new[] { Get<Ellipse>("Pulse1"), Get<Ellipse>("Pulse2") };
            if (!on || !animate)
            {
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                sweep.BeginAnimation(UIElement.OpacityProperty, null);
                sweep.Opacity = on ? 1 : 0;
                foreach (var p in pulses)
                {
                    p.BeginAnimation(UIElement.OpacityProperty, null);
                    ((ScaleTransform)p.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    ((ScaleTransform)p.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    p.Opacity = 0;
                }
                return;
            }
            sweep.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(400)));
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(2.2)) { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(spin, 40);
            rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
            for (int i = 0; i < pulses.Length; i++)
            {
                var begin = TimeSpan.FromSeconds(i * 0.9);
                var duration = TimeSpan.FromSeconds(1.8);
                var scale = new DoubleAnimation(0.92, 1.22, duration) { RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin };
                var fade = new DoubleAnimation(0.55, 0, duration) { RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin };
                Timeline.SetDesiredFrameRate(scale, 30);
                Timeline.SetDesiredFrameRate(fade, 30);
                var st = (ScaleTransform)pulses[i].RenderTransform;
                st.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
                st.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
                pulses[i].BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }

        void DrawArc(double p)
        {
            var arc = Get<System.Windows.Shapes.Path>("Arc");
            if (p <= 0.001) { arc.Data = null; return; }
            const double c = 140, r = 125;
            double angle = Math.Min(p, 0.9999) * 2 * Math.PI;
            var end = new Point(c + r * Math.Sin(angle), c - r * Math.Cos(angle));
            var figure = new PathFigure { StartPoint = new Point(c, c - r) };
            figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, p > 0.5, SweepDirection.Clockwise, true));
            var g = new PathGeometry();
            g.Figures.Add(figure);
            arc.Data = g;
        }

        // halka ve sayaclar hedefe yumusakca yaklasir
        void Tween()
        {
            bool moving = false;
            double k = animate ? 0.18 : 1;
            if (Math.Abs(targetProgress - shownProgress) > 0.0005)
            {
                shownProgress += (targetProgress - shownProgress) * k;
                moving = true;
            }
            else shownProgress = targetProgress;
            DrawArc(shownProgress);
            if (running) Get<TextBlock>("PercentText").Text = "%" + (int)Math.Round(shownProgress * 100);
            else if (report != null)
            {
                // bittiginde halkanin ortasi hile olasiligini gosterir
                if (Math.Abs(scorePercent - shownScore) > 0.4)
                {
                    shownScore += (scorePercent - shownScore) * k;
                    moving = true;
                }
                else shownScore = scorePercent;
                Get<TextBlock>("PercentText").Text = "%" + (int)Math.Round(shownScore);
            }

            var names = new[] { "CountCertain", "CountHigh", "CountCheck", "CountSys" };
            for (int i = 0; i < 4; i++)
            {
                if (Math.Abs(targetCounts[i] - shownCounts[i]) > 0.4)
                {
                    shownCounts[i] += (targetCounts[i] - shownCounts[i]) * k;
                    moving = true;
                }
                else shownCounts[i] = targetCounts[i];
                Get<TextBlock>(names[i]).Text = ((int)Math.Round(shownCounts[i])).ToString();
            }
            if (!moving && !running) tween.Stop();
        }

        void UpdateCounts()
        {
            var visible = items.Values.Where(Visible).ToList();
            targetCounts[0] = visible.Count(i => i.Skor >= 85);
            targetCounts[1] = visible.Count(i => i.Skor >= 60 && i.Skor < 85);
            targetCounts[2] = visible.Count(i => i.Skor >= 30 && i.Skor < 60);
            targetCounts[3] = issues.Count(s => s.Skor >= 15);
            int main = visible.Count(i => i.Skor >= 30);
            Get<Border>("BadgeFindings").Visibility = main > 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("BadgeFindingsText").Text = main.ToString();
            Get<Border>("BadgeSystem").Visibility = targetCounts[3] > 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("BadgeSystemText").Text = targetCounts[3].ToString();
            tween.Start();
        }

        bool Visible(MergedItem i) { return !i.Benign && !hidden.Contains(i.Key); }

        // canli akis: yeni %30+ kayit sagdan kayarak girer
        void Feed(MergedItem m)
        {
            var panel = Get<StackPanel>("FeedPanel");
            var dock = new DockPanel();
            var badge = new Border { Background = B(Verdict.ScoreColor(m.Skor)), CornerRadius = new CornerRadius(6), Width = 42, Height = 20, Margin = new Thickness(0, 0, 10, 0) };
            badge.Child = new TextBlock { Text = "%" + m.Skor, Foreground = B("#09090D"), FontWeight = FontWeights.Black, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(badge, Dock.Left);
            dock.Children.Add(badge);
            dock.Children.Add(new TextBlock { Text = m.Ad, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Foreground = B("#C7C7D4") });
            var row = new Border { Background = B("#14141D"), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 4), Child = dock };
            panel.Children.Insert(0, row);
            while (panel.Children.Count > 6) panel.Children.RemoveAt(panel.Children.Count - 1);
            Enter(row, 40, 0);

            if (m.Skor >= 85 && (DateTime.Now - lastToast).TotalSeconds > 3)
            {
                lastToast = DateTime.Now;
                Toast(m.Ad);
            }
        }

        void Toast(string text)
        {
            Get<TextBlock>("ToastText").Text = text;
            var toast = Get<Border>("Toast");
            var move = (TranslateTransform)toast.RenderTransform;
            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(220)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromSeconds(3.5)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.FromSeconds(4)));
            toast.BeginAnimation(UIElement.OpacityProperty, fade);
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(40, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        void MinecraftStatus()
        {
            DateTime? since = null;
            bool open = false;
            foreach (var name in new[] { "javaw", "java" })
                foreach (var p in Process.GetProcessesByName(name))
                    using (p)
                    {
                        open = true;
                        try { if (!since.HasValue || p.StartTime < since) since = p.StartTime; }
                        catch (Win32Exception) { }
                        catch (InvalidOperationException) { }
                    }
            Get<Ellipse>("McDot").Fill = B(open ? "#4ADE80" : "#FF9F1C");
            Get<TextBlock>("McText").Text = open ? "Java / Minecraft açık" + (since.HasValue ? " (" + since.Value.ToString("HH:mm") + "'den beri)" : "") : "Minecraft kapalı";
        }

        // ================= tarama =================
        bool consented;
        double scorePercent, shownScore;

        void AskConsent()
        {
            bool deep = Get<RadioButton>("ModeQuick").IsChecked != true;
            var lines = new List<string>
            {
                "• Çalışan programlar, yüklü DLL'ler" + (Get<CheckBox>("MemoryCheck").IsChecked == true ? " ve Java belleği" : ""),
                "• Prefetch, BAM, UserAssist, silinen dosya kayıtları, geri dönüşüm kutusu",
                "• Mod klasörleri, oyun logları, indirilenler, masaüstü, belgeler" + (deep ? " ve tüm diskler" : ""),
                "• Tarayıcıların indirme ve ziyaret geçmişi (hile siteleri için)",
                "• Minecraft hesap ADLARI (şifre veya oturum anahtarı okunmaz), makro dosyaları, USB geçmişi",
                "• Servis, güvenlik ve sistem ayarları" + (deep ? ", Windows servislerinin belleği" : "")
            };
            Get<TextBlock>("ConsentList").Text = string.Join("\n", lines);
            Get<TextBlock>("ConsentNetwork").Text = "Hiçbir dosya silinmez veya değiştirilmez. Rapor bilgisayardan dışarı gönderilmez."
                + (Get<CheckBox>("OnlineCheck").IsChecked == true ? " Tek ağ kullanımı: mod dosyalarının SHA1 özeti Modrinth/Megabase'e sorulur." : " Ağ kullanılmaz.");
            Get<CheckBox>("ConsentCheck").IsChecked = false;
            Get<Button>("ConsentAccept").IsEnabled = false;
            Get<Grid>("Consent").Visibility = Visibility.Visible;
            Enter(Get<Border>("ConsentCard"), 0, 24);
        }

        void Start()
        {
            var options = new ScanOptions
            {
                Mode = Get<RadioButton>("ModeFull").IsChecked == true ? ScanMode.Ayrintili : Get<RadioButton>("ModeDeep").IsChecked == true ? ScanMode.Derin : ScanMode.Hizli,
                MemoryScan = Get<CheckBox>("MemoryCheck").IsChecked == true,
                OnlineCheck = Get<CheckBox>("OnlineCheck").IsChecked == true,
                PlayerName = Get<TextBox>("PlayerBox").Text.Trim(),
                Custom = CustomSearch.Parse(Get<TextBox>("CustomBox").Text)
            };
            scorePercent = shownScore = 0;
            Finding f; SysIssue si; string line;
            while (newFindings.TryDequeue(out f)) { }
            while (newIssues.TryDequeue(out si)) { }
            while (newLines.TryDequeue(out line)) { }
            items.Clear();
            issues.Clear();
            hidden.Clear();
            announced.Clear();
            ResetReview();
            report = null;
            progress = null;
            shownProgress = targetProgress = 0;
            Get<TextBox>("LogBox").Clear();
            Get<StackPanel>("FeedPanel").Children.Clear();

            cancel = new CancellationTokenSource();
            context = new ScanContext(options, cancel.Token);
            context.FindingAdded += x => newFindings.Enqueue(x);
            context.IssueAdded += x => newIssues.Enqueue(x);
            context.LogLine += x => newLines.Enqueue(x);
            context.ProgressChanged += (p, stage, detail) => progress = Tuple.Create(p, stage, detail);

            running = true;
            started = DateTime.Now;
            SetRunningUi(true);
            Get<TextBlock>("VerdictTitle").Text = "Taranıyor…";
            Get<TextBlock>("VerdictTitle").Foreground = B("#ECECF2");
            Get<TextBlock>("VerdictText").Text = ReportData.ModeName(options.Mode) + " çalışıyor. Minecraft'ı kapatma.";
            Get<TextBlock>("RadarLabel").Text = "taranıyor";
            Get<System.Windows.Shapes.Path>("Arc").Stroke = B("#FF3B4E");
            UpdateCounts();
            RefreshFindings();
            RefreshSystem();
            Radar(true);
            pump.Start();
            tween.Start();

            var ctx = context;
            Task.Factory.StartNew(() => Engine.Run(ctx), cancel.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .ContinueWith(t => Window.Dispatcher.BeginInvoke(new Action(() => Finished(ctx, t))));
        }

        void Stop()
        {
            cancel.Cancel();
            Get<TextBlock>("StartText").Text = "DURDURULUYOR…";
            Get<Button>("StartButton").IsEnabled = false;
        }

        void SetRunningUi(bool on)
        {
            Get<TextBlock>("StartText").Text = on ? "DURDUR" : "TEKRAR TARA";
            Get<TextBlock>("StartGlyph").Text = on ? "" : "";
            var b = Get<Button>("StartButton");
            b.Background = on ? B("#32324A") : (Brush)Window.FindResource("AccentGradient");
            b.IsEnabled = true;
            Get<Grid>("Options").IsEnabled = !on;
            Get<StackPanel>("Toggles").IsEnabled = !on;
            Get<Grid>("Inputs").IsEnabled = !on;
            Get<Button>("SaveButton").IsEnabled = !on && report != null;
        }

        void Finished(ScanContext ctx, Task task)
        {
            running = false;
            bool cancelled = cancel.IsCancellationRequested;
            do Pump(); while (!newFindings.IsEmpty || !newIssues.IsEmpty || !newLines.IsEmpty);
            pump.Stop();
            report = BuildReport(ctx, cancelled || task.IsFaulted);
            SetRunningUi(false);
            Radar(false);
            RefreshFindings();
            RefreshSystem();

            var score = Score.Compute(report.Items, report.Issues);
            int level = score.Level;
            string title = score.Title, text = score.Explain;
            string color = score.Color;
            scorePercent = score.Percent;
            shownScore = 0;
            if (report.Cancelled)
            {
                // yarida kesilen tarama "temiz" gosterilmez
                title = level == 0 ? "TARAMA YARIDA KALDI" : title + " (yarıda kaldı)";
                text = "Tarama tamamlanmadı; sonuçlar eksik. " + (task.IsFaulted && !cancelled ? "Hata: " + task.Exception.GetBaseException().Message : "");
                if (level == 0) color = "#8B8B9D";
            }
            else if (!ctx.JavaRunning) text += " Not: Minecraft kapalıydı; bellek ve enjeksiyon kontrolü yapılamadı.";
            Get<TextBlock>("VerdictTitle").Text = title;
            Get<TextBlock>("VerdictTitle").Foreground = B(color);
            Get<TextBlock>("VerdictText").Text = text;
            Get<System.Windows.Shapes.Path>("Arc").Stroke = B(color);
            Get<TextBlock>("RadarLabel").Text = report.Cancelled ? "yarıda kaldı" : "hile olasılığı";
            Get<TextBlock>("StageText").Text = report.Cancelled ? "Durduruldu" : "Tarama tamamlandı";
            Get<TextBlock>("DetailStatus").Text = ctx.FilesSeen.ToString("N0") + " dosya incelendi.";
            if (!report.Cancelled) targetProgress = 1;
            UpdateCounts();
            Enter(Get<TextBlock>("VerdictTitle"), 0, 14);
            System.Media.SystemSounds.Asterisk.Play();
        }

        ReportData BuildReport(ScanContext ctx, bool cancelled)
        {
            return new ReportData
            {
                Player = ctx.Options.PlayerName,
                Mode = ctx.Options.Mode,
                Started = started,
                Finished = DateTime.Now,
                Cancelled = cancelled,
                JavaRunning = ctx.JavaRunning,
                Files = ctx.FilesSeen,
                Items = items.Values.Where(i => !hidden.Contains(i.Key)).ToList(),
                Issues = issues.ToList(),
                Notes = ctx.Notes.ToList(),
                Usb = ctx.Usb.ToList(),
                Accounts = ctx.Accounts.ToList(),
                Custom = ctx.Options.Custom,
                Consent = consented,
                Online = ctx.Options.OnlineCheck,
                Hidden = items.Values.Where(i => hidden.Contains(i.Key)).Select(i => "%" + i.Skor + "  " + i.Ad + "  —  " + i.Yol).ToList()
            };
        }

        // arka plandan gelenleri arayuze aktar (toplu)
        void Pump()
        {
            Finding f;
            int n = 0;
            var touched = new List<MergedItem>();
            while (n++ < 3000 && newFindings.TryDequeue(out f))
            {
                string key = MergedItem.KeyOf(f);
                MergedItem m;
                if (!items.TryGetValue(key, out m)) items[key] = m = new MergedItem { Key = key };
                m.Absorb(f);
                touched.Add(m);
                findingsDirty = true;
            }
            foreach (var m in touched)
                if (Visible(m) && m.Skor >= 30 && announced.Add(m.Key)) Feed(m);
            SysIssue s;
            while (newIssues.TryDequeue(out s)) { issues.Add(s); systemDirty = true; }

            string line;
            var sb = new StringBuilder();
            n = 0;
            while (n++ < 500 && newLines.TryDequeue(out line)) sb.AppendLine(line);
            if (sb.Length > 0)
            {
                var box = Get<TextBox>("LogBox");
                if (box.Text.Length > 300000) box.Text = box.Text.Substring(box.Text.Length - 150000);
                box.AppendText(sb.ToString());
                if (box.IsVisible) box.ScrollToEnd();
            }

            if (running)
            {
                var p = progress;
                if (p != null)
                {
                    targetProgress = Math.Max(targetProgress, Math.Min(0.99, p.Item1));
                    Get<TextBlock>("StageText").Text = p.Item2;
                    Get<TextBlock>("DetailStatus").Text = p.Item3.Length > 0 ? p.Item3 : " ";
                }
                Get<TextBlock>("ElapsedText").Text = (DateTime.Now - started).ToString(@"hh\:mm\:ss");
                tween.Start();
            }

            if ((findingsDirty || systemDirty) && (DateTime.Now - lastRefresh).TotalMilliseconds > 800)
            {
                lastRefresh = DateTime.Now;
                UpdateCounts();
                // gorunmeyen sayfanin listesi yeniden kurulmaz
                if (findingsDirty && Get<Grid>("PageFindings").IsVisible) RefreshFindings();
                if (systemDirty && Get<Grid>("PageSystem").IsVisible) RefreshSystem();
                findingsDirty = systemDirty = false;
            }
        }

        // ================= bulgular =================
        static ScrollViewer FindScroll(DependencyObject o)
        {
            if (o is ScrollViewer) return (ScrollViewer)o;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
            {
                var s = FindScroll(VisualTreeHelper.GetChild(o, i));
                if (s != null) return s;
            }
            return null;
        }

        bool Filter(MergedItem i)
        {
            if (Get<RadioButton>("FilterLow").IsChecked == true) return !hidden.Contains(i.Key) && (i.Benign || i.Skor < 30);
            if (!Visible(i)) return false;
            if (Get<RadioButton>("FilterCertain").IsChecked == true) return i.Skor >= 85;
            if (Get<RadioButton>("FilterHigh").IsChecked == true) return i.Skor >= 60 && i.Skor < 85;
            if (Get<RadioButton>("FilterCheck").IsChecked == true) return i.Skor >= 30 && i.Skor < 60;
            return i.Skor >= 30;
        }

        void RefreshFindings()
        {
            string q = Get<TextBox>("SearchBox").Text.Trim();
            Func<string, bool> has = t => t != null && t.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;
            var rows = items.Values.Where(Filter)
                .Where(i => q.Length == 0 || has(i.Ad) || has(i.Yol) || i.Detaylar.Any(has) || i.Kaynaklar.Any(has))
                .OrderByDescending(i => i.Skor).ThenByDescending(i => i.Son)
                .Take(2000)
                .Select(i => new Row { Key = i.Key, Score = "%" + i.Skor, Brush = B(Verdict.ScoreColor(i.Skor)), Title = (confirmed.Contains(i.Key) ? "✔ " : "") + i.Ad, Path = i.Yol, Sub = (i.Live > 0 ? "● " + i.LiveText + "   " : "") + (i.Ago(started).Length > 0 ? i.Ago(started) + "   " : "") + string.Join("  •  ", i.Kaynaklar), Item = i })
                .ToList();

            // liste yenilenirken secim ve kaydirma yeri korunur
            var list = Get<ListBox>("List");
            var selected = list.SelectedItem as Row;
            var scroll = FindScroll(list);
            double offset = scroll == null ? 0 : scroll.VerticalOffset;
            refreshing = true;
            list.ItemsSource = rows;
            if (selected != null)
            {
                var again = rows.FirstOrDefault(r => r.Key == selected.Key);
                if (again != null) list.SelectedItem = again;
            }
            refreshing = false;
            if (scroll != null && offset > 0) scroll.ScrollToVerticalOffset(offset);
            ShowDetail(false);
            var empty = Get<TextBlock>("EmptyText");
            empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Text = q.Length > 0 ? "Aramayla eşleşen kayıt yok." : running ? "Taranıyor…" : report == null ? "Henüz tarama yapılmadı." : "Bu filtrede kayıt yok.";
        }

        void RefreshSystem()
        {
            var rows = issues.OrderByDescending(s => s.Skor)
                .Select(s => new Row { Key = s.Baslik + s.Durum, Score = "%" + s.Skor, Brush = B(Verdict.ScoreColor(s.Skor)), Title = s.Baslik, Path = s.Aciklama, Sub = (s.Zaman.HasValue ? Fmt.Date(s.Zaman) + "   " : "") + s.Durum, Issue = s })
                .ToList();
            Get<ListBox>("SystemList").ItemsSource = rows;
            Get<TextBlock>("SystemEmpty").Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void ShowIssue()
        {
            var r = Get<ListBox>("SystemList").SelectedItem as Row;
            if (r == null) return;
            var s = r.Issue;
            MessageBox.Show(Window, s.Aciklama + (s.Durum.Length > 0 ? "\n\nDurum: " + s.Durum : "") + (s.Zaman.HasValue ? "\nZaman: " + Fmt.Date(s.Zaman) + "  (" + Fmt.Ago(s.Zaman.Value, started) + ")" : "") + (s.Degisim.HasValue ? "\nSon değişim: " + Fmt.Date(s.Degisim) : "")
                + "\n\nNe yapmalı: Zamanı SS'in istendiği saatle karşılaştır. Oyuncuya bu değişikliğin sebebini sor. Tek başına hile kanıtı değildir.", s.Baslik);
        }

        Row Selected { get { return Get<ListBox>("List").SelectedItem as Row; } }
        string SelectedPath { get { return Selected == null ? "" : Selected.Item.Yol; } }
        string detailKey = "";

        void ShowDetail(bool byUser)
        {
            if (refreshing) return;
            var r = Selected;
            var sb = new StringBuilder();
            bool file = false, path = false;
            if (r == null)
            {
                Get<TextBlock>("DetailTitle").Text = "Bir kayıt seç";
                Get<TextBlock>("DetailScoreText").Text = "–";
                Get<Border>("DetailScore").Background = B("#32324A");
            }
            else
            {
                var i = r.Item;
                Get<TextBlock>("DetailTitle").Text = i.Ad;
                Get<TextBlock>("DetailScoreText").Text = "%" + i.Skor;
                Get<Border>("DetailScore").Background = B(Verdict.ScoreColor(i.Skor));
                if (i.Skor < 60) sb.AppendLine("Tek başına kanıt değil, doğrula.").AppendLine();
                sb.AppendLine("Konum: " + i.Yol);
                sb.AppendLine("Aktiflik: " + i.LiveText + (i.Ago(started).Length > 0 ? "  (" + i.Ago(started) + ")" : ""));
                sb.AppendLine("Durum: " + i.Durum);
                sb.AppendLine("Son çalıştırma / değişim: " + Fmt.Date(i.Son));
                sb.AppendLine("İlk görülme: " + Fmt.Date(i.Ilk));
                file = i.Yol.Length > 3 && File.Exists(i.Yol);
                if (file)
                {
                    string ext = Util.Ext(i.Yol);
                    if (ext == ".exe" || ext == ".dll")
                    {
                        string pub = Trust.Publisher(i.Yol);
                        sb.AppendLine("İmza: " + (pub.Length > 0 ? pub : "yok"));
                    }
                }
                sb.AppendLine("Kaynaklar: " + string.Join(", ", i.Kaynaklar));
                var guide = Guide.For(i.Kaynaklar, i.Detaylar);
                sb.AppendLine().AppendLine("── YETKİLİ REHBERİ ──");
                sb.AppendLine("Ne demek: " + guide.Meaning);
                sb.AppendLine("Nasıl doğrulanır: " + guide.Verify);
                sb.AppendLine("Yanlış alarm olabilir mi: " + guide.FalseAlarm);
                var terms = Guide.Glossary(i.Detaylar);
                if (terms.Count > 0)
                {
                    sb.AppendLine().AppendLine("── BULUNAN MODÜLLER ──");
                    foreach (var t in terms) sb.AppendLine(t.Key + ": " + t.Value);
                }
                sb.AppendLine().AppendLine("── TEKNİK DETAY ──");
                foreach (var d in i.Detaylar)
                    sb.AppendLine().AppendLine(d.Replace(" ;; ", "\n   - ").Replace("; ", "\n• ").Replace(" | ", "\n• "));
                path = i.Yol.Length > 0;
            }
            var box = Get<TextBox>("DetailBox");
            string key = r == null ? "" : r.Key;
            string text = sb.ToString();
            if (box.Text != text)
            {
                box.Text = text;
                if (key != detailKey) box.ScrollToHome();
            }
            if (byUser && r != null && key != detailKey) Enter(Get<Border>("DetailPanel"), 18, 0);
            detailKey = key;
            Get<Button>("OpenFolderButton").IsEnabled = path && r.Item.Yol.Length > 3 && r.Item.Yol[1] == ':';
            Get<Button>("CopyButton").IsEnabled = path;
            Get<Button>("VtButton").IsEnabled = file;
            Get<Button>("AnalyzeButton").IsEnabled = file;
            Get<Button>("HideButton").IsEnabled = r != null;
            Get<Button>("ConfirmButton").IsEnabled = r != null;
            Get<Button>("ConfirmButton").Content = r != null && confirmed.Contains(r.Key) ? "Doğrulamayı geri al" : "✔ Doğruladım";
        }

        void HideSelected()
        {
            var r = Selected;
            if (r == null) return;
            hidden.Add(r.Key);
            confirmed.Remove(r.Key);
            if (report != null && context != null) report = BuildReport(context, report.Cancelled);
            UpdateCounts();
            RefreshFindings();
        }

        // ================= ortak eylemler =================
        static void Shell(string arguments)
        {
            // explorer uzerinden acilir: tarayici yonetici yetkisiyle baslamaz
            Process.Start(System.IO.Path.Combine(Util.Windows, "explorer.exe"), arguments);
        }

        void OpenFolder(string p)
        {
            if (string.IsNullOrEmpty(p)) return;
            if (File.Exists(p)) { Shell("/select,\"" + p + "\""); return; }
            try
            {
                string d = Directory.Exists(p) ? p : System.IO.Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) Shell("\"" + d + "\"");
                else MessageBox.Show(Window, "Dosya ve klasörü artık yok.", "LitusScanner");
            }
            catch (ArgumentException) { MessageBox.Show(Window, "Bu kayıt bir dosya yolu değil.", "LitusScanner"); }
        }

        static void Copy(string text)
        {
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.COMException) { }
        }

        void VirusTotal()
        {
            try { Shell("https://www.virustotal.com/gui/file/" + Util.Sha256(SelectedPath)); }
            catch (IOException ex) { MessageBox.Show(Window, "Dosya okunamadı: " + ex.Message, "LitusScanner"); }
            catch (UnauthorizedAccessException ex) { MessageBox.Show(Window, "Dosya okunamadı: " + ex.Message, "LitusScanner"); }
        }

        bool SaveText(string fileName, string filter, Func<string> content, bool open)
        {
            var dlg = new SaveFileDialog { Filter = filter, FileName = fileName, InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
            if (dlg.ShowDialog(Window) != true) return false;
            try
            {
                File.WriteAllText(dlg.FileName, content(), new UTF8Encoding(true));
                if (open) Shell("\"" + dlg.FileName + "\"");
                return true;
            }
            catch (IOException ex) { MessageBox.Show(Window, "Yazılamadı: " + ex.Message, "LitusScanner"); }
            catch (UnauthorizedAccessException ex) { MessageBox.Show(Window, "Yazılamadı: " + ex.Message, "LitusScanner"); }
            return false;
        }

        void Save()
        {
            var d = CurrentReport();
            if (d == null) { MessageBox.Show(Window, "Önce bir tarama yap.", "LitusScanner"); return; }
            SaveText(ReportName(d) + ".html", "HTML rapor (*.html)|*.html", () => Report.Html(d), true);
        }
    }
}
