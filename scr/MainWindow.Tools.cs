using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace LitusScanner
{
    // SS araclari ve dosya analizi sayfalari
    public partial class MainWindow
    {
        ToolDef tool;
        List<ToolRow> toolRows = new List<ToolRow>();
        CancellationTokenSource toolCancel;

        void InitTools()
        {
            var cards = Get<WrapPanel>("ToolCards");
            foreach (var t in Tools.All)
            {
                var def = t;
                var panel = new StackPanel();
                panel.Children.Add(new TextBlock { Text = def.Icon, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Foreground = B("#FF3B4E") });
                panel.Children.Add(new TextBlock { Text = def.Title, FontWeight = FontWeights.Bold, FontSize = 14, Margin = new Thickness(0, 7, 0, 2) });
                panel.Children.Add(new TextBlock { Text = def.Description, Foreground = B("#8B8B9D"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
                var card = new Button { Content = panel, Style = (Style)Window.FindResource("ToolCard") };
                card.Click += (s, e) => OpenTool(def);
                cards.Children.Add(card);
            }

            string win = Util.Windows, sys = Environment.SystemDirectory;
            var quick = new[]
            {
                Tuple.Create("Prefetch", win + "\\explorer.exe", "\"" + win + "\\Prefetch\""),
                Tuple.Create("Mods klasörü", win + "\\explorer.exe", "\"" + Util.AppData + "\\.minecraft\\mods\""),
                Tuple.Create("Recent", win + "\\explorer.exe", "shell:recent"),
                Tuple.Create("Temp", win + "\\explorer.exe", "\"" + System.IO.Path.GetTempPath().TrimEnd('\\') + "\""),
                Tuple.Create("İndirilenler", win + "\\explorer.exe", "shell:Downloads"),
                Tuple.Create("Olay görüntüleyici", sys + "\\mmc.exe", "\"" + sys + "\\eventvwr.msc\""),
                Tuple.Create("Hizmetler", sys + "\\mmc.exe", "\"" + sys + "\\services.msc\""),
                Tuple.Create("Görev yöneticisi", sys + "\\taskmgr.exe", "")
            };
            var panelQ = Get<WrapPanel>("QuickPanel");
            foreach (var q in quick)
            {
                var item = q;
                var b = new Button { Content = item.Item1, Margin = new Thickness(0, 0, 8, 8) };
                b.Click += (s, e) =>
                {
                    try { Process.Start(item.Item2, item.Item3); }
                    catch (Win32Exception ex) { MessageBox.Show(Window, "Açılamadı: " + ex.Message, "LitusScanner"); }
                };
                panelQ.Children.Add(b);
            }

            Click("ToolBack", () =>
            {
                if (toolCancel != null) toolCancel.Cancel();
                tool = null;
                Get<DockPanel>("ToolView").Visibility = Visibility.Collapsed;
                Get<DockPanel>("ToolHome").Visibility = Visibility.Visible;
                Enter(Get<DockPanel>("ToolHome"), -20, 0);
            });
            Click("ToolRefresh", LoadTool);
            Click("ToolRun", LoadTool);
            Get<TextBox>("ToolInput").KeyDown += (s, e) => { if (e.Key == Key.Enter) LoadTool(); };
            Click("ToolExport", ExportTool);
            Click("ToolFlagged", FilterTool);
            Get<TextBox>("ToolSearch").TextChanged += (s, e) => FilterTool();
            Get<DataGrid>("ToolGrid").MouseDoubleClick += (s, e) =>
            {
                var row = Get<DataGrid>("ToolGrid").SelectedItem as ToolRow;
                if (row != null && row.Path.Length > 0) OpenFolder(row.Path);
            };
        }

        void OpenTool(ToolDef def)
        {
            tool = def;
            Get<DockPanel>("ToolHome").Visibility = Visibility.Collapsed;
            Get<DockPanel>("ToolView").Visibility = Visibility.Visible;
            Enter(Get<DockPanel>("ToolView"), 24, 0);
            Get<TextBlock>("ToolTitle").Text = def.Title;
            Get<TextBlock>("ToolDescription").Text = def.Description;
            Get<TextBlock>("ToolHelp").Text = "Neye bakmalı: " + Tools.Help(def.Id);
            Get<TextBox>("ToolSearch").Text = "";
            Get<CheckBox>("ToolFlagged").IsChecked = false;
            Get<DockPanel>("ToolInputPanel").Visibility = def.Search != null ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("ToolHint").Text = def.Hint;
            Get<TextBox>("ToolInput").Text = "";
            toolRows = new List<ToolRow>();

            var grid = Get<DataGrid>("ToolGrid");
            grid.ItemsSource = null;
            grid.Columns.Clear();
            for (int i = 0; i < def.Columns.Length; i++)
            {
                var text = new Style(typeof(TextBlock));
                text.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
                text.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("Text") { RelativeSource = new RelativeSource(RelativeSourceMode.Self) }));
                // tarih sutunlari metne gore degil zamana gore siralanir
                bool time = i == 0 && (def.Columns[i].StartsWith("Zaman", StringComparison.Ordinal) || def.Columns[i].StartsWith("Son", StringComparison.Ordinal) || def.Columns[i].StartsWith("Silinme", StringComparison.Ordinal) || def.Columns[i] == "Oluşturma");
                bool modified = def.Columns[i] == "Değiştirilme" || def.Columns[i] == "Başlangıç";
                if (i == 0 && def.Columns[i] == "Değiştirilme") modified = true;
                grid.Columns.Add(new DataGridTextColumn
                {
                    Header = def.Columns[i],
                    Binding = new Binding("Cells[" + i + "]"),
                    SortMemberPath = time || modified ? "Time" : "Cells[" + i + "]",
                    Width = new DataGridLength(def.Widths[i]),
                    ElementStyle = text
                });
            }
            LoadTool();
        }

        void LoadTool()
        {
            if (tool == null) return;
            if (toolCancel != null) toolCancel.Cancel();
            var source = toolCancel = new CancellationTokenSource();
            var def = tool;
            string input = Get<TextBox>("ToolInput").Text;
            Get<DataGrid>("ToolGrid").ItemsSource = null;
            if (def.Search != null && input.Trim().Length == 0)
            {
                Get<ProgressBar>("ToolSpinner").Visibility = Visibility.Collapsed;
                Get<TextBlock>("ToolStatus").Text = "Aranacak dizeyi yazıp 'Ara'ya bas.";
                return;
            }
            Get<ProgressBar>("ToolSpinner").Visibility = Visibility.Visible;
            Get<TextBlock>("ToolStatus").Text = "Okunuyor…";
            Task.Factory.StartNew(() => def.Search != null ? def.Search(input, source.Token) : def.Load(source.Token), source.Token).ContinueWith(t => Window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (source != toolCancel || source.IsCancellationRequested) return;
                Get<ProgressBar>("ToolSpinner").Visibility = Visibility.Collapsed;
                if (t.IsFaulted)
                {
                    toolRows = new List<ToolRow>();
                    Get<TextBlock>("ToolStatus").Text = "Okunamadı: " + t.Exception.GetBaseException().Message;
                    return;
                }
                toolRows = t.Result;
                FilterTool();
                Enter(Get<DataGrid>("ToolGrid"), 0, 12);
            })));
        }

        List<ToolRow> Filtered()
        {
            string q = Get<TextBox>("ToolSearch").Text.Trim();
            bool flagged = Get<CheckBox>("ToolFlagged").IsChecked == true;
            return toolRows.Where(r => (!flagged || r.Flag) && (q.Length == 0 || r.Cells.Any(c => c != null && c.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0))).ToList();
        }

        void FilterTool()
        {
            var rows = Filtered();
            Get<DataGrid>("ToolGrid").ItemsSource = rows;
            Get<TextBlock>("ToolStatus").Text = rows.Count + " satır, " + rows.Count(r => r.Flag) + " işaretli.  Satıra çift tıklarsan dosyanın klasörü açılır.";
        }

        void ExportTool()
        {
            if (tool == null) return;
            var def = tool;
            SaveText("LitusScanner_" + def.Id + "_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".csv", "CSV (*.csv)|*.csv", () =>
            {
                Func<string, string> q = s =>
                {
                    s = s ?? "";
                    // tablo programlarinda formul olarak calismasin
                    if (s.Length > 0 && "=+-@".IndexOf(s[0]) >= 0) s = "'" + s;
                    return "\"" + s.Replace("\"", "\"\"") + "\"";
                };
                var sb = new StringBuilder();
                sb.AppendLine(string.Join(";", def.Columns.Select(q)) + ";\"İşaretli\"");
                foreach (var r in Filtered()) sb.AppendLine(string.Join(";", r.Cells.Select(q)) + ";\"" + (r.Flag ? "EVET" : "") + "\"");
                return sb.ToString();
            }, false);
        }

        // ---------------- dosya analizi ----------------
        void InitFileAnalyzer()
        {
            var zone = Get<Border>("DropZone");
            zone.DragOver += (s, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                zone.BorderBrush = B("#FF3B4E");
                e.Handled = true;
            };
            zone.DragLeave += (s, e) => zone.BorderBrush = B("#272735");
            zone.Drop += (s, e) =>
            {
                zone.BorderBrush = B("#272735");
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0) Analyze(files[0]);
            };
            Get<ListBox>("JarList").SelectionChanged += (s, e) => ShowJarEntry();
            Get<TextBox>("JarFilter").TextChanged += (s, e) => FilterJar();
            Click("JarTab", () => ShowFileTab(true));
            Click("SummaryTab", () => ShowFileTab(false));
            Click("PickFileButton", () =>
            {
                var dlg = new OpenFileDialog { Title = "Analiz edilecek dosya", Filter = "Tüm dosyalar (*.*)|*.*" };
                if (dlg.ShowDialog(Window) == true) Analyze(dlg.FileName);
            });
        }

        string jarPath;
        List<JarEntry> jarEntries = new List<JarEntry>();

        void ShowFileTab(bool jar)
        {
            Get<TextBox>("FileResult").Visibility = jar ? Visibility.Collapsed : Visibility.Visible;
            Get<Grid>("JarPanel").Visibility = jar ? Visibility.Visible : Visibility.Collapsed;
            if (jar) Enter(Get<Grid>("JarPanel"), 0, 10);
        }

        void FilterJar()
        {
            string q = Get<TextBox>("JarFilter").Text.Trim();
            Get<ListBox>("JarList").ItemsSource = jarEntries.Where(e => q.Length == 0 || e.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).Take(5000).ToList();
            Get<TextBox>("JarContent").Text = jarEntries.Count(e => e.Flag) + " dosyada hile izi var (listenin başında, kırmızı). Bir dosya seç.";
        }

        void ShowJarEntry()
        {
            var entry = Get<ListBox>("JarList").SelectedItem as JarEntry;
            if (entry == null || jarPath == null) return;
            var box = Get<TextBox>("JarContent");
            try { box.Text = JarViewer.Content(jarPath, entry.Name); }
            catch (IOException ex) { box.Text = "Okunamadı: " + ex.Message; }
            catch (InvalidDataException ex) { box.Text = "Okunamadı: " + ex.Message; }
            catch (NotSupportedException ex) { box.Text = "Okunamadı: " + ex.Message; }
            catch (UnauthorizedAccessException ex) { box.Text = "Okunamadı: " + ex.Message; }
            box.ScrollToHome();
        }

        void Analyze(string path)
        {
            var box = Get<TextBox>("FileResult");
            if (!File.Exists(path)) { box.Text = "Dosya bulunamadı: " + path; return; }
            var spinner = Get<ProgressBar>("FileSpinner");
            spinner.Visibility = Visibility.Visible;
            box.Text = "Analiz ediliyor: " + path;
            bool online = Get<CheckBox>("OnlineCheck").IsChecked == true;
            jarPath = null;
            jarEntries = new List<JarEntry>();
            Get<RadioButton>("SummaryTab").IsChecked = true;
            ShowFileTab(false);
            Get<RadioButton>("JarTab").IsEnabled = false;
            Task.Factory.StartNew(() => Util.Magic(path) == "PK" ? JarViewer.Entries(path) : null).ContinueWith(t => Window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (t.IsFaulted || t.Result == null) return;
                jarPath = path;
                jarEntries = t.Result;
                Get<RadioButton>("JarTab").IsEnabled = true;
                Get<TextBox>("JarFilter").Text = "";
                FilterJar();
            })));
            Task.Factory.StartNew(() => FileAnalyzer.Analyze(path, online, CancellationToken.None)).ContinueWith(t => Window.Dispatcher.BeginInvoke(new Action(() =>
            {
                spinner.Visibility = Visibility.Hidden;
                box.Text = t.IsFaulted ? "Analiz edilemedi: " + t.Exception.GetBaseException().Message : t.Result;
                box.ScrollToHome();
                Enter(box, 0, 14);
            })));
        }

#if TEST
        // ================= arayuzu PNG'ye cizme (yalnizca test derlemesi) =================
        public void Preview(string folder)
        {
            Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Window.Left = -3000;
            Window.ShowActivated = false;
            Window.ShowInTaskbar = false;
            Window.Width = 1280;
            Window.Height = 820;
            Window.Show();
            Snapshot(folder, "1-bos");

            context = new ScanContext(new ScanOptions(), CancellationToken.None);
            context.FindingAdded += x => newFindings.Enqueue(x);
            context.IssueAdded += x => newIssues.Enqueue(x);
            running = true;
            started = DateTime.Now.AddSeconds(-14);
            SetRunningUi(true);
            Radar(true);
            context.Add("Enjeksiyon: gizli (manual map) DLL", "bellek: enjekte DLL javaw (PID 1234)", "PID 1234", 95, "modul listesinde GORUNMEYEN calistirilabilir bellekte PE basligi var", DateTime.Now, "Evet");
            context.Add("Mod klasoru analizi", "mod: ornek-client-1.21.jar", @"C:\Users\Oyuncu\AppData\Roaming\.minecraft\mods\ornek-client-1.21.jar", 100, "KESIN HILE IZI (%100): paket yolu", DateTime.Now, "Evet");
            context.Add("Bellek stringi: hile modul isimleri", "bellek: javaw (PID 1234)", @"C:\Program Files\Java\bin\javaw.exe", 75, "hile modul isimleri: triggerbot, silentaim", DateTime.Now, "Evet");
            context.Add("Minecraft logu", "log: freecam | 3 log dosyasinda", @"C:\Users\Oyuncu\AppData\Roaming\.minecraft\logs\latest.log", 40, "satir: ornek | isim eslesmesi", DateTime.Now, "Evet");
            context.AddSys("Servis ELLE durdurulmuş (son 30 gün): SysMain", 40, "Servis, bilgisayar kapanmadan durdu.", DateTime.Now);
            progress = Tuple.Create(0.62, "Tüm disklerde dosya taraması", @"48.120 dosya  C:\Users\Oyuncu\Downloads");
            lastRefresh = DateTime.MinValue;
            Pump();
            shownProgress = targetProgress;
            for (int i = 0; i < 4; i++) shownCounts[i] = targetCounts[i];
            Tween();
            Snapshot(folder, "2-tarama");

            running = false;
            Radar(false);
            Get<RadioButton>("NavFindings").IsChecked = true;
            RefreshFindings();
            Get<ListBox>("List").SelectedIndex = 0;
            Snapshot(folder, "3-bulgular");

            Get<RadioButton>("NavTools").IsChecked = true;
            Snapshot(folder, "4-araclar");
            OpenTool(Tools.All.First(t => t.Id == "servis"));
            var until = DateTime.Now.AddSeconds(2);
            while (DateTime.Now < until) { Window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle); Thread.Sleep(50); }
            Snapshot(folder, "5-arac");
            Get<RadioButton>("NavFile").IsChecked = true;
            Snapshot(folder, "6-dosya");
            Window.Close();
        }

        void Wait(Func<bool> until, int maxSeconds)
        {
            var end = DateTime.Now.AddSeconds(maxSeconds);
            do
            {
                Window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Thread.Sleep(20);
            } while (!until() && DateTime.Now < end);
        }

        // gercek taramayi, araclari ve dosya analizini arayuz uzerinden calistirir
        public void LiveTest(string folder, string sample)
        {
            Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Window.Left = -3000;
            Window.ShowActivated = false;
            Window.ShowInTaskbar = false;
            Window.Show();
            Get<CheckBox>("OnlineCheck").IsChecked = false;
            Get<TextBox>("PlayerBox").Text = "DenemeOyuncu";
            Get<TextBox>("CustomBox").Text = "anchormacro, olmayanbirdize123";
            Action<string> press = n => Get<System.Windows.Controls.Primitives.ButtonBase>(n).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            press("StartButton");
            Snapshot(folder, "canli-onay");
            Console.WriteLine("onay ekrani: " + Get<Grid>("Consent").Visibility + ", kabul dugmesi acik=" + Get<Button>("ConsentAccept").IsEnabled + ", tarama basladi=" + running);
            Get<CheckBox>("ConsentCheck").IsChecked = true;
            press("ConsentCheck");
            press("ConsentAccept");
            Console.WriteLine("onay sonrasi: kabul=" + Get<Button>("ConsentAccept").IsEnabled + ", tarama basladi=" + running);
            Wait(() => false, 4);
            Snapshot(folder, "canli-1");
            Wait(() => !running && report != null, 240);
            Console.WriteLine("tarama: " + (report == null ? "BITMEDI" : Get<TextBlock>("VerdictTitle").Text + " | " + Get<TextBlock>("StageText").Text + " | kayit " + report.Items.Count + ", bypass " + report.Issues.Count + ", sure " + (report.Finished - report.Started).TotalSeconds.ToString("0") + " sn"));
            Wait(() => false, 2);
            Snapshot(folder, "canli-2");
            Console.WriteLine("sayaclar: " + Get<TextBlock>("CountCertain").Text + "/" + Get<TextBlock>("CountHigh").Text + "/" + Get<TextBlock>("CountCheck").Text + "/" + Get<TextBlock>("CountSys").Text + ", halka " + Get<TextBlock>("PercentText").Text);
            if (report != null)
            {
                File.WriteAllText(System.IO.Path.Combine(folder, "rapor.html"), Report.Html(report), new UTF8Encoding(true));
                foreach (var i in report.Items.Where(x => !x.Benign && x.Skor >= 30).OrderByDescending(x => x.Skor))
                    Console.WriteLine("   %" + i.Skor + " [" + i.LiveText + "] " + i.Ad);
                Console.WriteLine("   hesap adi sayisi: " + report.Accounts.Count);
            }
            Get<RadioButton>("NavFindings").IsChecked = true;
            foreach (var filter in new[] { "FilterLow", "FilterAll" })
            {
                Get<RadioButton>(filter).IsChecked = true;
                RefreshFindings();
                Console.WriteLine(filter + ": " + Get<ListBox>("List").Items.Count + " satir");
            }
            if (Get<ListBox>("List").Items.Count > 0)
            {
                Get<ListBox>("List").SelectedIndex = 0;
                Console.WriteLine("secili: " + Get<TextBlock>("DetailTitle").Text + " " + Get<TextBlock>("DetailScoreText").Text);
                int before = Get<ListBox>("List").Items.Count;
                HideSelected();
                Console.WriteLine("gizle: " + before + " -> " + Get<ListBox>("List").Items.Count + ", raporda gizli " + report.Hidden.Count + ", html " + Report.Html(report).Length);
            }
            Get<RadioButton>("NavSystem").IsChecked = true;
            Get<RadioButton>("NavTools").IsChecked = true;
            foreach (var t in Tools.All)
            {
                OpenTool(t);
                if (t.Search != null)
                {
                    Get<TextBox>("ToolInput").Text = "anchormacro";
                    LoadTool();
                }
                Wait(() => Get<ProgressBar>("ToolSpinner").Visibility != Visibility.Visible, 120);
                var grid = Get<DataGrid>("ToolGrid");
                // sutuna tiklayip siralamayi taklit et
                if (grid.Items.Count > 1)
                {
                    grid.Items.SortDescriptions.Clear();
                    grid.Items.SortDescriptions.Add(new SortDescription(grid.Columns[0].SortMemberPath, ListSortDirection.Ascending));
                    grid.UpdateLayout();
                }
                Console.WriteLine("arac " + t.Id + ": " + Get<TextBlock>("ToolStatus").Text.Split('.')[0]);
                if (t.Id == "java") Snapshot(folder, "canli-3");
            }
            Get<RadioButton>("NavFile").IsChecked = true;
            Analyze(sample);
            Wait(() => Get<ProgressBar>("FileSpinner").Visibility != Visibility.Visible, 60);
            Console.WriteLine("dosya analizi: " + Get<TextBox>("FileResult").Text.Split('\n').FirstOrDefault(l => l.StartsWith("Hile")));
            Snapshot(folder, "canli-4");
            if (Get<RadioButton>("JarTab").IsEnabled)
            {
                Get<RadioButton>("JarTab").IsChecked = true;
                ShowFileTab(true);
                Get<ListBox>("JarList").SelectedIndex = 0;
                Console.WriteLine("jar sekmesi: " + Get<ListBox>("JarList").Items.Count + " kayit, metin " + Get<TextBox>("JarContent").Text.Length + " karakter");
                Snapshot(folder, "canli-5");
            }
            else Console.WriteLine("jar sekmesi kapali");

            // yetkili sayfasi: karar, dogrulama, ozet, kanit paketi
            Get<RadioButton>("NavFindings").IsChecked = true;
            Get<RadioButton>("FilterAll").IsChecked = true;
            RefreshFindings();
            if (Get<ListBox>("List").Items.Count > 0)
            {
                Get<ListBox>("List").SelectedIndex = 0;
                press("ConfirmButton");
                Get<ListBox>("List").SelectedIndex = 0;
                Console.WriteLine("dogrula: " + ((Row)Get<ListBox>("List").SelectedItem).Title);
                Snapshot(folder, "canli-7");
            }
            Get<TextBox>("StaffBox").Text = "DenemeYetkili";
            Get<TextBox>("NotesBox").Text = "Deneme notu </script><b>x</b>";
            Get<RadioButton>("Decision3").IsChecked = true;
            foreach (var c in checklist.Take(4)) c.IsChecked = true;
            UpdateChecklist();
            Get<RadioButton>("NavReview").IsChecked = true;
            Console.WriteLine("--- ozet");
            Console.WriteLine(Get<TextBox>("SummaryBox").Text);
            Snapshot(folder, "canli-8");
            string zip = System.IO.Path.Combine(folder, "kanit.zip");
            if (File.Exists(zip)) File.Delete(zip);
            WriteEvidence(CurrentReport(), zip);
            using (var z = System.IO.Compression.ZipFile.OpenRead(zip))
            {
                Console.WriteLine("kanit paketi: " + string.Join(", ", z.Entries.Select(e => e.FullName + " (" + e.Length + ")")));
                using (var r = new StreamReader(z.GetEntry("rapor.html").Open())) File.WriteAllText(System.IO.Path.Combine(folder, "rapor.html"), r.ReadToEnd(), new UTF8Encoding(true));
            }
            Get<RadioButton>("NavTools").IsChecked = true;
            OpenTool(Tools.All.First(t => t.Id == "ortam"));
            Wait(() => Get<ProgressBar>("ToolSpinner").Visibility != Visibility.Visible, 30);
            Snapshot(folder, "canli-9");

            // durdur dugmesi
            Get<RadioButton>("NavScan").IsChecked = true;
            Snapshot(folder, "canli-6");
            Get<RadioButton>("ModeDeep").IsChecked = true;
            Start();
            Wait(() => false, 5);
            var stop = Stopwatch.StartNew();
            Stop();
            Wait(() => !running, 60);
            Console.WriteLine("durdurma: " + (running ? "DURMADI" : stop.Elapsed.TotalSeconds.ToString("0.0") + " sn, baslik: " + Get<TextBlock>("VerdictTitle").Text));
            Window.Close();
        }

        void Snapshot(string folder, string name)
        {
            var until = DateTime.Now.AddMilliseconds(900);
            while (DateTime.Now < until)
            {
                Window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Thread.Sleep(30);
            }
            Window.UpdateLayout();
            var root = (FrameworkElement)Window.Content;
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) dc.DrawRectangle(Window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            bmp.Render(dv);
            bmp.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var f = File.Create(System.IO.Path.Combine(folder, name + ".png"))) enc.Save(f);
        }
#endif
    }
}
