param([switch]$Test, [switch]$Package, [switch]$BrowserTest, [switch]$Screenshots)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Keep command-line compilation independent of a local csc.rsp, and only build reviewed sources.
$root = $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$framework = Split-Path $compiler
$wpf = Join-Path $framework 'WPF'
$output = Join-Path $root 'dist'
$obj = Join-Path $root 'obj'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'The Windows .NET Framework 4.x compiler was not found.' }
if ($Test -or $Package -or $BrowserTest -or $Screenshots) {
    if (-not (Get-Command node -CommandType Application -ErrorAction SilentlyContinue)) { throw 'Node.js 22 or later is required for extension tests.' }
    $nodeVersion = & node --version
    if ($LASTEXITCODE -ne 0 -or $nodeVersion -notmatch '^v(\d+)\.' -or [int]$Matches[1] -lt 22) { throw 'Node.js 22 or later is required for extension tests.' }
}
foreach ($path in @($output, $obj, (Join-Path $root 'extension'), (Join-Path $root 'extension\icons'), (Join-Path $output 'docs'), (Join-Path $output 'extension'), (Join-Path $output 'extension\icons'))) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -Force -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Refusing to build through a link: $path" }
}
New-Item -ItemType Directory -Force -Path $output, $obj, (Join-Path $root 'extension\icons') | Out-Null

# App / tray / extension icon: gradient tile with two ink waves (the "layers").
Add-Type -AssemblyName System.Drawing
function New-LogoPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 256.0
    $r = 66 * $s; $max = $size - 1
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tile.AddArc(0, 0, $r, $r, 180, 90); $tile.AddArc($max - $r, 0, $r, $r, 270, 90)
    $tile.AddArc($max - $r, $max - $r, $r, $r, 0, 90); $tile.AddArc(0, $max - $r, $r, $r, 90, 90); $tile.CloseFigure()
    $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $size, $size), [System.Drawing.Color]::FromArgb(255, 99, 102, 241), [System.Drawing.Color]::FromArgb(255, 34, 211, 238))
    $g.FillPath($fill, $tile)
    foreach ($wave in @(@(120, 128, 26), @(255, 176, 30))) {
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb($wave[0], 255, 255, 255)), ([Math]::Max(1.4, $wave[2] * $s))
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round; $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $y = $wave[1]
        $g.DrawBezier($pen, 62 * $s, $y * $s, 100 * $s, ($y - 58) * $s, 150 * $s, ($y + 22) * $s, 196 * $s, ($y - 36) * $s)
        $pen.Dispose()
    }
    $fill.Dispose(); $tile.Dispose()
    $g.Dispose()
    $memory = New-Object System.IO.MemoryStream
    $bmp.Save($memory, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    $bytes = $memory.ToArray(); $memory.Dispose()
    return , $bytes
}
$sizes = @(16, 24, 32, 48, 64, 256)
$images = @(); foreach ($size in $sizes) { $images += , (New-LogoPng $size) }
$icon = Join-Path $obj 'usugami.ico'
$writer = New-Object System.IO.BinaryWriter ([System.IO.File]::Create($icon))
$writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dimension = [byte]($sizes[$i] % 256)
    $writer.Write($dimension); $writer.Write($dimension); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([UInt16]1); $writer.Write([UInt16]32); $writer.Write([UInt32]$images[$i].Length); $writer.Write([UInt32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $writer.Write($image) }
$writer.Close()
# Rewrite source icons only when their pixels changed, so a plain build leaves the working tree clean.
foreach ($size in @(16, 32, 48, 128)) {
    $iconPath = Join-Path $root "extension\icons\icon-$size.png"
    $bytes = New-LogoPng $size
    $current = if (Test-Path -LiteralPath $iconPath) { [System.IO.File]::ReadAllBytes($iconPath) } else { $null }
    if ($null -eq $current -or [Convert]::ToBase64String($current) -ne [Convert]::ToBase64String($bytes)) { [System.IO.File]::WriteAllBytes($iconPath, $bytes) }
}

$references = @('System.dll', 'System.Core.dll', 'System.Xaml.dll', 'System.Xml.dll', 'System.Xml.Linq.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Security.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$references += @('PresentationCore.dll', 'PresentationFramework.dll', 'WindowsBase.dll') | ForEach-Object { '/reference:' + (Join-Path $wpf $_) }
$sources = @('Bridge.cs', 'Checks.cs', 'Documents.cs', 'LocalData.cs', 'ScreenShot.cs', 'Usugami.cs') | ForEach-Object { Join-Path $root "src\$_" }
& $compiler /nologo /noconfig /target:winexe /platform:anycpu /optimize+ /codepage:65001 ("/win32manifest:" + (Join-Path $root 'app.manifest')) ("/win32icon:" + $icon) ("/resource:" + $icon + ",Usugami.usugami.ico") ("/out:" + (Join-Path $output 'Usugami.exe')) $references $sources
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
foreach ($file in @('README.md', 'LICENSE', 'SECURITY.md')) { Copy-Item -LiteralPath (Join-Path $root $file) -Destination $output -Force }
$docsOut = Join-Path $output 'docs'
New-Item -ItemType Directory -Force -Path $docsOut | Out-Null
$docImages = @('docs\toolbar.png', 'docs\usage.png', 'docs\scroll.png', 'docs\pairing.png')
$guides = @()
if (Get-Command ConvertFrom-Markdown -ErrorAction SilentlyContinue) {
    # The guide is a static, offline view of the same Markdown. Include no scripts or remote assets.
    $template = [IO.File]::ReadAllText((Join-Path $root 'docs\guide.html'))
    foreach ($name in @('README', 'SECURITY')) {
        $body = (ConvertFrom-Markdown -LiteralPath (Join-Path $root "$name.md")).Html
        # Markdig generates section-N for Japanese headings. Use the actual heading text for local links.
        $body = $body -creplace '<h2 id="[^"]+">([^<>]+)</h2>', '<h2 id="$1">$1</h2>'
        $body = $body.Replace('href="SECURITY.md"', 'href="SECURITY.html"')
        $title = [regex]::Match($body, '<h1[^>]*>([^<>]+)</h1>').Groups[1].Value
        $links = foreach ($heading in [regex]::Matches($body, '<h2 id="([^"]+)">')) {
            '<a href="#{0}">{0}</a>' -f $heading.Groups[1].Value
        }
        $html = $template.Replace('@@title@@', $title).Replace('@@navigation@@', ($links -join [Environment]::NewLine)).Replace('@@body@@', $body)
        [IO.File]::WriteAllText((Join-Path $output "$name.html"), $html, [Text.UTF8Encoding]::new($false))
        $guides += "$name.html"
    }
} elseif ($Package) {
    throw 'Use PowerShell 7 to generate the offline HTML guides for the release package.'
}
$extensionOut = Join-Path $output 'extension'
$extensionFiles = @('manifest.json', 'background.js', 'bridge.js', 'content.js', 'options.html', 'options.js', 'options.css', 'icons\icon-16.png', 'icons\icon-32.png', 'icons\icon-48.png', 'icons\icon-128.png')
New-Item -ItemType Directory -Force -Path (Join-Path $extensionOut 'icons') | Out-Null
foreach ($name in $extensionFiles) {
    Copy-Item -LiteralPath (Join-Path $root "extension\$name") -Destination (Join-Path $extensionOut $name) -Force
}
Write-Host "Built: $output\Usugami.exe"

if ($BrowserTest -or $Screenshots) {
    $harness = Join-Path $obj 'DesktopHarness.exe'
    & $compiler /nologo /noconfig /target:exe /main:Usugami.DesktopHarness /platform:anycpu /optimize+ /codepage:65001 ("/resource:" + $icon + ",Usugami.usugami.ico") ("/out:" + $harness) $references $sources (Join-Path $root 'tests\DesktopHarness.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the desktop integration test.' }
    $options = @()
    if ($Screenshots) { $options += '--screenshots' }
    & node (Join-Path $root 'tests\browser.test.cjs') $options
    if ($LASTEXITCODE -ne 0) { throw 'Browser integration tests failed.' }
}

foreach ($name in $docImages) { Copy-Item -LiteralPath (Join-Path $root $name) -Destination $docsOut -Force }

if (($BrowserTest -or $Screenshots) -and $guides.Count -gt 0) {
    & node (Join-Path $root 'tests\guide.test.cjs') $output
    if ($LASTEXITCODE -ne 0) { throw 'Offline guide tests failed.' }
}

if ($Test -or $Package) {
    $testOutput = Join-Path $output 'self-test.txt'
    if (Test-Path -LiteralPath $testOutput) { Remove-Item -LiteralPath $testOutput -Force }
    $process = Start-Process -FilePath (Join-Path $output 'Usugami.exe') -ArgumentList '--self-test' -WindowStyle Hidden -PassThru
    try {
        if (-not $process.WaitForExit(60000)) { $process.Kill(); throw 'Self-test timed out after 60 seconds.' }
        if (Test-Path -LiteralPath $testOutput) { Get-Content -LiteralPath $testOutput -Encoding UTF8 } else { throw 'Self-test did not produce a report.' }
        if ($process.ExitCode -ne 0) { throw 'Self-test failed.' }
    } finally { $process.Dispose() }
    & node (Join-Path $root 'tests\extension.test.cjs')
    if ($LASTEXITCODE -ne 0) { throw 'Extension tests failed.' }
}
if ($Package) {
    # Only distribute files built here. Never include a local browser profile, test outputs or unpacked-extension metadata.
    $zip = Join-Path $output 'Usugami-windows.zip'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $entries = @('Usugami.exe', 'README.md', 'LICENSE', 'SECURITY.md') + $guides + $docImages + @($extensionFiles | ForEach-Object { "extension\$_" })
    $temporary = Join-Path $obj ('package-' + [Guid]::NewGuid().ToString('N') + '.zip')
    if (($entries | Sort-Object -Unique).Count -ne $entries.Count) { throw 'Duplicate release entries.' }
    foreach ($entry in $entries) {
        $full = Join-Path $output $entry
        if ((Get-Item -LiteralPath $full).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing to package a link: $entry" }
    }
    $archive = [IO.Compression.ZipFile]::Open($temporary, 'Create')
    try {
        foreach ($entry in $entries) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $output $entry), $entry.Replace('\','/'))
        }
    } finally { $archive.Dispose() }
    # Read the archive back and compare every entry, including the exact documentation and screenshots.
    $archive = [IO.Compression.ZipFile]::OpenRead($temporary)
    try {
        if ($archive.Entries.Count -ne $entries.Count) { throw 'Unexpected release archive contents.' }
        foreach ($entry in $entries) {
            $item = $archive.GetEntry($entry.Replace('\','/'))
            if ($null -eq $item) { throw "Missing archive entry: $entry" }
            $inputStream = $item.Open()
            try { $inside = (Get-FileHash -Algorithm SHA256 -InputStream $inputStream).Hash }
            finally { $inputStream.Dispose() }
            $built = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $output $entry)).Hash
            if ($inside -ne $built) { throw "Archive entry differs from build: $entry" }
        }
        Write-Host "Verified $($entries.Count) release files."
    } finally { $archive.Dispose() }
    if (Test-Path -LiteralPath $zip) { [IO.File]::Replace($temporary, $zip, [System.Management.Automation.Language.NullString]::Value) } else { [IO.File]::Move($temporary, $zip) }
    $digest = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$zip.sha256", "$digest  Usugami-windows.zip" + [char]10, [Text.Encoding]::ASCII)
    Write-Host "Packaged: $zip"
}
