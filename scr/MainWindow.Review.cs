using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace LitusScanner
{
    // Yetkili sayfasi: karar, not, kontrol listesi, ozet ve kanit paketi
    public partial class MainWindow
    {
        readonly HashSet<string> confirmed = new HashSet<string>();
        readonly List<CheckBox> checklist = new List<CheckBox>();

        void InitReview()
        {
            var panel = Get<StackPanel>("CheckList");
            for (int i = 0; i < Review.Steps.Length; i++)
            {
                var text = new TextBlock { Text = (i + 1) + ". " + Review.Steps[i], TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
                var box = new CheckBox { Content = text, Margin = new Thickness(0, 0, 0, 11) };
                box.Click += (s, e) => UpdateChecklist();
                checklist.Add(box);
                panel.Children.Add(box);
            }
            UpdateChecklist();
            Click("ConfirmButton", ConfirmSelected);
            Click("CopySummaryButton", CopySummary);
            Click("EvidenceButton", SaveEvidence);
            Click("ReviewSaveButton", Save);
        }

        void UpdateChecklist()
        {
            Get<TextBlock>("CheckCountText").Text = "SS kontrol listesi  " + checklist.Count(c => c.IsChecked == true) + "/" + checklist.Count;
        }

        void ResetReview()
        {
            confirmed.Clear();
            foreach (var c in checklist) c.IsChecked = false;
            Get<TextBox>("NotesBox").Text = "";
            Get<RadioButton>("Decision0").IsChecked = true;
            UpdateChecklist();
        }

        Review ReadReview()
        {
            var r = new Review { Staff = Get<TextBox>("StaffBox").Text.Trim(), Notes = Get<TextBox>("NotesBox").Text.Trim() };
            for (int i = 0; i < 4; i++)
                if (Get<RadioButton>("Decision" + i).IsChecked == true) r.Decision = i;
            for (int i = 0; i < checklist.Count; i++) r.Done[i] = checklist[i].IsChecked == true;
            return r;
        }

        // kaydetme / kopyalama anindaki guncel degerlendirme ile rapor
        ReportData CurrentReport()
        {
            if (report == null) return null;
            report.Review = ReadReview();
            report.Confirmed = new HashSet<string>(confirmed);
            return report;
        }

        void ConfirmSelected()
        {
            var r = Selected;
            if (r == null) return;
            if (!confirmed.Remove(r.Key)) confirmed.Add(r.Key);
            RefreshFindings();
        }

        void ShowReviewSummary()
        {
            var d = CurrentReport();
            Get<TextBox>("SummaryBox").Text = d == null ? "Önce bir tarama yap." : Summary.Text(d);
        }

        void CopySummary()
        {
            var d = CurrentReport();
            if (d == null) { MessageBox.Show(Window, "Önce bir tarama yap.", "LitusScanner"); return; }
            string text = Summary.Text(d);
            Get<TextBox>("SummaryBox").Text = text;
            Copy(text);
            Get<TextBlock>("ReviewStatus").Text = "Özet panoya kopyalandı (Windows kullanıcı adı gizlendi).";
        }

        // rapor + ozet + tablo + dosya ozetleri tek zip'te. Oyuncunun dosyalarinin kendisi KOPYALANMAZ.
        void SaveEvidence()
        {
            var d = CurrentReport();
            if (d == null) { MessageBox.Show(Window, "Önce bir tarama yap.", "LitusScanner"); return; }
            var dlg = new SaveFileDialog
            {
                Filter = "Kanıt paketi (*.zip)|*.zip",
                FileName = ReportName(d) + "_kanit.zip",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            };
            if (dlg.ShowDialog(Window) != true) return;
            try
            {
                WriteEvidence(d, dlg.FileName);
                Get<TextBlock>("ReviewStatus").Text = "Kanıt paketi kaydedildi.";
                Shell("/select,\"" + dlg.FileName + "\"");
            }
            catch (IOException ex) { MessageBox.Show(Window, "Yazılamadı: " + ex.Message, "LitusScanner"); }
            catch (UnauthorizedAccessException ex) { MessageBox.Show(Window, "Yazılamadı: " + ex.Message, "LitusScanner"); }
        }

        public static void WriteEvidence(ReportData d, string zipPath)
        {
            var hashes = new StringBuilder("SHA256  —  dosya (tarama anındaki dosyanın sonradan aynı olup olmadığını doğrulamak için)\r\n");
            foreach (var i in d.Items.Where(x => !x.Benign && x.Skor >= 30).OrderByDescending(x => x.Skor).Take(60))
            {
                if (i.Yol.Length < 4 || i.Yol[1] != ':') continue;
                try
                {
                    var f = new FileInfo(Native.Long(i.Yol));
                    if (f.Exists && f.Length < 200L << 20) hashes.AppendLine(Util.Sha256(i.Yol) + "  " + Summary.Mask(i.Yol));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            using (var fs = File.Create(zipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                Action<string, string> add = (name, content) =>
                {
                    using (var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(true))) w.Write(content);
                };
                add("rapor.html", Report.Html(d));
                add("ozet.txt", Summary.Text(d));
                add("bulgular.csv", Summary.Csv(d));
                add("dosya-ozetleri.txt", hashes.ToString());
            }
        }

        static string ReportName(ReportData d)
        {
            string who = new string(d.Player.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Replace(' ', '_');
            return "LitusScanner_Rapor_" + (who.Length > 0 ? who + "_" : "") + d.Started.ToString("yyyyMMdd_HHmm");
        }
    }
}
