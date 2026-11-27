using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace LitusScanner
{
    // Orijinal HileKiran.ps1 motorunu (exe icine gomulu) gizli bir PowerShell surecinde calistirir,
    // bulgu listelerini JSON olarak geri alir. Script mantigi degistirilmez.
    public static class LegacyEngine
    {
        // Script'in sorularina otomatik cevap + sonuc disa aktarma
        const string Boot = @"
param([string]$HkBootEngine, [string]$HkBootOut)
function Read-Host { param([Parameter(ValueFromRemainingArguments=$true)]$Soru) if ((""$Soru"") -match 'TUM DISKTE|taransin mi') { return $env:HK_CEVAP } return '' }
function Hk-Export {
    function T($d) { if ($d) { try { return ([datetime]$d).ToString('yyyy-MM-dd HH:mm:ss') } catch {} } return '' }
    $f = @(foreach ($x in $script:HkFnd) {
        $not = [string]$x.Not
        try { $k = ([string]$x.Yol).ToLower(); if ($k -and $script:ClassHitMap -and $script:ClassHitMap.ContainsKey($k)) { $not += ' | HILE BULUNAN CLASS/DOSYALAR: ' + (@($script:ClassHitMap[$k] | Select-Object -First 25) -join ' ;; ') } } catch {}
        @{ Kaynak = [string]$x.Kaynak; Ad = [string]$x.Ad; Yol = [string]$x.Yol; Skor = [int]$x.Skor; Son = (T $x.Son); Ilk = (T $x.Ilk); Var = [string]$x.Var; Silinme = (T $x.Silinme); Not = $not; Benign = [bool]$x.Benign }
    })
    $s = @(foreach ($x in $script:Sys) { @{ Baslik = [string]$x.Baslik; Skor = [int]$x.Skor; Aciklama = [string]$x.Aciklama; Zaman = (T $x.Zaman); Durum = [string]$x.Durum; Degisim = (T $x.Degisim) } })
    $json = ConvertTo-Json -InputObject @{ F = $f; S = $s } -Depth 4 -Compress
    [IO.File]::WriteAllText($HkBootOut, $json, (New-Object Text.UTF8Encoding($false)))
}
try { . $HkBootEngine } finally { Hk-Export }
";

        public static void Run(ScanContext ctx)
        {
            string dir = SecureTempDir();
            try
            {
                string engine = Path.Combine(dir, "HileKiran.ps1");
                string boot = Path.Combine(dir, "calistir.ps1");
                string output = Path.Combine(dir, "sonuc.json");
                File.WriteAllBytes(engine, Sig.Gunzip("motor.bin"));
                File.WriteAllText(boot, Boot, new UTF8Encoding(true));

                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + boot + "\" -HkBootEngine \"" + engine + "\" -HkBootOut \"" + output + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = dir
                };
                psi.EnvironmentVariables["HK_AV"] = "0";
                psi.EnvironmentVariables["HK_CEVAP"] = "E";
                psi.EnvironmentVariables["HK_NONET"] = ctx.Options.OnlineCheck ? "0" : "1";
                // gorev dizini yerine sistemin kendi modul yolu kullanilsin
                psi.EnvironmentVariables.Remove("PSModulePath");

                double step = 0.35;
                var stepRx = new Regex(@"^(.*?)\s+\[genel %(\d+)\]$");
                var errors = new StringBuilder();
                using (var p = new Process { StartInfo = psi })
                {
                    p.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data == null) return;
                        var m = stepRx.Match(e.Data);
                        if (m.Success)
                        {
                            step = 0.35 + 0.65 * int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) / 100.0;
                            ctx.Stage("Orijinal motor: " + Trim(m.Groups[1].Value), step, step);
                        }
                        else if (e.Data.Trim().Length > 0)
                        {
                            ctx.Log(e.Data);
                            ctx.Progress(0, Trim(e.Data.Trim()));
                        }
                    };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null && errors.Length < 4000) errors.AppendLine(e.Data); };
                    p.Start();
                    p.StandardInput.Close();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    try
                    {
                        while (!p.WaitForExit(300)) ctx.Token.ThrowIfCancellationRequested();
                        p.WaitForExit();
                    }
                    catch (OperationCanceledException)
                    {
                        KillTree(p.Id);
                        throw;
                    }
                }
                if (File.Exists(output)) Import(ctx, File.ReadAllText(output, Encoding.UTF8));
                else ctx.Note("Orijinal motor sonuç üretemedi (antivirüs engellemiş olabilir). " + errors.ToString().Trim());
            }
            finally
            {
                try { Directory.Delete(dir, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        static string Trim(string s) { return s.Length > 90 ? s.Substring(0, 90) + "…" : s; }

        // Yonetici olarak calisacak script'i yetkisiz programlarin degistirememesi icin
        // yalnizca Administrators + SYSTEM erisimli klasor
        static string SecureTempDir()
        {
            string dir = Path.Combine(Util.Windows, "Temp", "hk_motor_" + Guid.NewGuid().ToString("N"));
            bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            if (!admin) throw new UnauthorizedAccessException("Ayrıntılı tarama için yönetici izni gerekli.");
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(dir, acl);
            return dir;
        }

        static void KillTree(int pid)
        {
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Process WHERE ParentProcessId=" + pid))
                using (var col = s.Get())
                    foreach (ManagementObject o in col) KillTree(Convert.ToInt32(o["ProcessId"]));
                using (var p = Process.GetProcessById(pid)) p.Kill();
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        static string Str(IDictionary d, string key)
        {
            return d.Contains(key) && d[key] != null ? Convert.ToString(d[key]) : "";
        }

        static DateTime? Date(IDictionary d, string key)
        {
            DateTime t;
            return DateTime.TryParseExact(Str(d, key), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : (DateTime?)null;
        }

        public static void Import(ScanContext ctx, string json)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var root = js.Deserialize<Dictionary<string, object>>(json);
            int nf = 0, ns = 0;
            var findings = root.ContainsKey("F") ? root["F"] as IEnumerable : null;
            if (findings != null)
                foreach (IDictionary d in findings)
                {
                    ctx.Add(new Finding
                    {
                        Kaynak = "Motor: " + Str(d, "Kaynak"), Ad = Str(d, "Ad"), Yol = Str(d, "Yol"),
                        Skor = Convert.ToInt32(d["Skor"]), Son = Date(d, "Son"), Ilk = Date(d, "Ilk"),
                        Var = Str(d, "Var"), Silinme = Date(d, "Silinme"), Not = Str(d, "Not"),
                        Benign = Convert.ToBoolean(d["Benign"])
                    });
                    nf++;
                }
            var sys = root.ContainsKey("S") ? root["S"] as IEnumerable : null;
            if (sys != null)
                foreach (IDictionary d in sys)
                {
                    ctx.AddSys(new SysIssue
                    {
                        Baslik = Str(d, "Baslik"), Skor = Convert.ToInt32(d["Skor"]), Aciklama = Str(d, "Aciklama"),
                        Zaman = Date(d, "Zaman"), Durum = Str(d, "Durum"), Degisim = Date(d, "Degisim")
                    });
                    ns++;
                }
            ctx.Note("Orijinal motordan " + nf + " iz ve " + ns + " sistem uyarısı alındı.");
        }
    }
}
