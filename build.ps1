$ErrorActionPreference = "Stop"

$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = Join-Path $projectRoot "src"
$distDir = Join-Path $projectRoot "dist"
$outExe = Join-Path $distDir "LumaDock.exe"
$manifest = Join-Path $srcDir "app.manifest"
$iconFile = Join-Path $srcDir "app.ico"
$assemblyInfo = Join-Path $srcDir "AssemblyInfo.cs"

$appVersion = "1.0.0"
if (Test-Path $assemblyInfo) {
    $m = [regex]::Match((Get-Content $assemblyInfo -Raw), 'AssemblyInformationalVersion\("([^"]+)"\)')
    if ($m.Success) { $appVersion = $m.Groups[1].Value }
}
$versionedExe = Join-Path $distDir ("LumaDock-v{0}.exe" -f $appVersion)

if (!(Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir | Out-Null
}

# Generate a clean 64x64 Fluent Sun/Moon split icon for the EXE if missing
Add-Type -AssemblyName System.Drawing
$size = 64
$bmp = New-Object System.Drawing.Bitmap($size, $size)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)

# Rounded dark-slate badge with warm sun/moon half-circle emblem
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$r = 14
$d = $r * 2
$path.AddArc(2, 2, $d, $d, 180, 90)
$path.AddArc($size - 2 - $d, 2, $d, $d, 270, 90)
$path.AddArc($size - 2 - $d, $size - 2 - $d, $d, $d, 0, 90)
$path.AddArc(2, $size - 2 - $d, $d, $d, 90, 90)
$path.CloseFigure()

$bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.Point(0, 0)),
    (New-Object System.Drawing.Point($size, $size)),
    [System.Drawing.Color]::FromArgb(255, 45, 52, 66),
    [System.Drawing.Color]::FromArgb(255, 24, 28, 36)
)
$g.FillPath($bgBrush, $path)

# Contrast split circle (light/dark emblem)
$outerPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 245, 245, 245), 3.5)
$g.DrawEllipse($outerPen, 16, 16, 32, 32)
$halfBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 245, 245, 245))
$g.FillPie($halfBrush, 16, 16, 32, 32, 270, 180)

$g.Dispose()
$bgBrush.Dispose()
$outerPen.Dispose()
$halfBrush.Dispose()
$path.Dispose()

# Save as PNG-compressed ICO (supported natively by Windows Vista+/Win10/Win11)
$pngStream = New-Object System.IO.MemoryStream
$bmp.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
$pngBytes = $pngStream.ToArray()
$pngStream.Dispose()
$bmp.Dispose()

$icoStream = New-Object System.IO.FileStream($iconFile, [System.IO.FileMode]::Create)
$bw = New-Object System.IO.BinaryWriter($icoStream)
$bw.Write([uint16]0)                 # Reserved
$bw.Write([uint16]1)                 # Type: ICO
$bw.Write([uint16]1)                 # Image count
$bw.Write([byte]$size)               # Width
$bw.Write([byte]$size)               # Height
$bw.Write([byte]0)                   # Color count
$bw.Write([byte]0)                   # Reserved
$bw.Write([uint16]1)                 # Planes
$bw.Write([uint16]32)                # Bit count
$bw.Write([uint32]$pngBytes.Length)  # Data size
$bw.Write([uint32]22)                # Offset (6 + 16)
$bw.Write($pngBytes)
$bw.Dispose()
$icoStream.Dispose()

$csc = Get-ChildItem "C:\Windows\Microsoft.NET\Framework64\v4*" -Filter csc.exe -Recurse -ErrorAction SilentlyContinue |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $csc) {
    throw "未找到 .NET Framework 4 编译器 csc.exe"
}

$sources = Get-ChildItem $srcDir -Filter "*.cs" | ForEach-Object { $_.FullName }

Write-Host "Using compiler: $csc"
Write-Host "Building $outExe ..."

$wpfDir = Join-Path (Split-Path -Parent $csc) "WPF"

& $csc `
    /nologo `
    /target:winexe `
    /optimize+ `
    /platform:anycpu `
    /utf8output `
    /win32manifest:$manifest `
    /win32icon:$iconFile `
    /out:$outExe `
    /reference:System.dll `
    /reference:System.Drawing.dll `
    /reference:System.Management.dll `
    /reference:System.Windows.Forms.dll `
    /reference:"$(Join-Path $wpfDir 'WindowsBase.dll')" `
    /reference:"$(Join-Path $wpfDir 'UIAutomationClient.dll')" `
    /reference:"$(Join-Path $wpfDir 'UIAutomationTypes.dll')" `
    $sources

if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}

Copy-Item -Path $outExe -Destination $versionedExe -Force

$sizeKB = [Math]::Round((Get-Item $outExe).Length / 1KB, 1)
Write-Host "Build succeeded (v$appVersion): $outExe ($sizeKB KB)"
Write-Host "Versioned copy: $versionedExe"
