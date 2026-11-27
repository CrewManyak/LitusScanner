# LitusScanner derleme scripti. Ek kurulum gerekmez: Windows ile gelen .NET Framework derleyicisi (csc.exe) kullanilir.
#   powershell -ExecutionPolicy Bypass -File build.ps1
# Cikti: dist\LitusScanner.exe
param(
    [switch]$Test,          # test derlemesi: yonetici istemez, komut satiri test secenekleri acik
    [string]$OutDir = ''
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src = Join-Path $root 'src'
$obj = Join-Path $root 'obj'
if (-not $OutDir) { $OutDir = Join-Path $root 'dist' }
New-Item -ItemType Directory -Force $obj, $OutDir | Out-Null

$engine = Join-Path $root 'motor\HileKiran.ps1'

# ---- 1) imza listelerini orijinal scriptten cikar (tek kaynak: motor\HileKiran.ps1) ----
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($engine, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw "motor\HileKiran.ps1 ayristirilamadi: $($errors[0].Message)" }
$wanted = 'StrongNames', 'WeakNames', 'ClientRx', 'CamelRx', 'SubRx', 'ExtraRx', 'ClassNameRx', 'BrandRx', 'ModTermPat', 'PkgRx', 'BenignRx', 'LauncherRx', 'HeavyRx', 'CheatSites', 'mmCertain', 'mmBoth', 'mmFwOnly', 'mmPlainExtra', 'mmPatList', 'mmClusterNames'
$assigns = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] }, $true)
$sb = New-Object System.Text.StringBuilder
foreach ($name in $wanted) {
    $values = $null
    foreach ($a in $assigns) {
        if (($a.Left.Extent.Text -replace '^\$(script:)?', '') -ne $name) { continue }
        $found = @($a.Right.FindAll({ param($n) $n -is [System.Management.Automation.Language.StringConstantExpressionAst] -and $n.StringConstantType -eq 'SingleQuoted' }, $true) | Sort-Object { $_.Extent.StartOffset } | ForEach-Object { $_.Value })
        if ($found.Count -gt 0) { $values = $found; break }
    }
    if (-not $values) { throw "Imza listesi scriptte bulunamadi: $name" }
    # tek desen olan degiskenlerde yalnizca desen alinir
    if ($name -match 'Rx$|Pat$') { $values = @($values[0]) }
    [void]$sb.Append("##$name`n")
    foreach ($v in $values) { if ($v) { [void]$sb.Append("$v`n") } }
    Write-Host ("  imza {0,-16} {1,4} kayit" -f $name, $values.Count)
}

function Compress-To([byte[]]$bytes, [string]$path) {
    $fs = [IO.File]::Create($path)
    $gz = New-Object IO.Compression.GZipStream($fs, [IO.Compression.CompressionLevel]::Optimal)
    $gz.Write($bytes, 0, $bytes.Length)
    $gz.Dispose(); $fs.Dispose()
}
Add-Type -AssemblyName System.IO.Compression
Compress-To ([Text.Encoding]::UTF8.GetBytes($sb.ToString())) (Join-Path $obj 'imza.bin')
Compress-To ([IO.File]::ReadAllBytes($engine)) (Join-Path $obj 'motor.bin')

# ---- 2) simge ----
Add-Type -AssemblyName System.Drawing
$ico = Join-Path $obj 'app.ico'
$images = foreach ($size in 16, 32, 48, 256) {
    $bmp = New-Object Drawing.Bitmap($size, $size)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([Drawing.Color]::Transparent)
    $s = [single]($size / 64.0)
    $g.ScaleTransform($s, $s)
    $g.FillEllipse((New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb(255, 19, 19, 25))), 1, 1, 62, 62)
    $pen = New-Object Drawing.Pen([Drawing.Color]::FromArgb(255, 229, 56, 59), 6)
    $g.DrawEllipse($pen, 13, 13, 30, 30)
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.Width = 8
    $g.DrawLine($pen, 39, 39, 51, 51)
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , @($size, $ms.ToArray())
}
$fs = [IO.File]::Create($ico)
$w = New-Object IO.BinaryWriter($fs)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($i in $images) {
    $dim = [byte]($i[0] % 256)
    $w.Write($dim); $w.Write($dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$i[1].Length); $w.Write([uint32]$offset)
    $offset += $i[1].Length
}
foreach ($i in $images) { $w.Write([byte[]]$i[1]) }
$w.Dispose()

# ---- 3) derle ----
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe bulunamadi: $csc" }
$manifest = Join-Path $src 'app.manifest'
if ($Test) {
    $manifest = Join-Path $obj 'test.manifest'
    (Get-Content (Join-Path $src 'app.manifest') -Raw -Encoding UTF8).Replace('requireAdministrator', 'asInvoker') | Set-Content $manifest -Encoding UTF8
}
$out = Join-Path $OutDir 'LitusScanner.exe'
$target = if ($Test) { 'exe' } else { 'winexe' }
$cscArgs = @(
    '/nologo', "/target:$target", '/platform:x64', '/optimize+', '/codepage:65001', '/warn:4',
    "/out:$out", "/win32manifest:$manifest", "/win32icon:$ico",
    "/resource:$obj\imza.bin,imza.bin", "/resource:$obj\motor.bin,motor.bin", "/resource:$src\MainWindow.xaml,ui.xaml", "/resource:$src\report.html,rapor.html",
    "/r:$fw\WPF\PresentationFramework.dll", "/r:$fw\WPF\PresentationCore.dll", "/r:$fw\WPF\WindowsBase.dll",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Xaml.dll', '/r:System.Management.dll', '/r:System.ServiceProcess.dll',
    '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll', '/r:System.Web.Extensions.dll'
)
if ($Test) { $cscArgs += '/define:TEST' }
$cscArgs += @(Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName })
& $csc $cscArgs
if ($LASTEXITCODE -ne 0) { throw "Derleme basarisiz (csc cikis kodu $LASTEXITCODE)" }

$f = Get-Item $out
Write-Host ""
Write-Host ("Hazir: {0}  ({1:N0} KB)" -f $f.FullName, ($f.Length / 1KB)) -ForegroundColor Green
