[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('M3.2','M3.3')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^ProjectEcho-win-x64-[A-Za-z0-9.-]+$')][string]$ReleaseName
)
# Publish the application and CaptureHost from source. Only the static distributable assets
# from the preceding Lite release are reused, after checking each against its manifest.
$ErrorActionPreference = 'Stop'
$lite = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$workspace = Split-Path -Parent $lite
if (!(Test-Path -LiteralPath (Join-Path $workspace 'ProjectEcho.slnx') -PathType Leaf)) { $workspace = $lite }
$artifacts = Join-Path $workspace 'artifacts'
$output = Join-Path $artifacts $ReleaseName
if ($Version -eq 'M3.3') {
    $baseline = Join-Path $artifacts 'ProjectEcho-win-x64-20261201-M3.2-Lite'
    $notes = Join-Path $lite 'docs/116_M3.3_LITE_RELEASE.md'
    $milestone = 'M3.3-Lite-20261204'
} else {
    $baseline = Join-Path $artifacts 'ProjectEcho-win-x64-20261128-M3.1-Lite'
    $notes = Join-Path $lite 'docs/112_M3.2_LITE_RELEASE.md'
    $milestone = 'M3.2-Lite-20261201'
}
foreach ($path in $output, "$output.zip", "$output.zip.sha256", "$output.manifest.sha256", "$output.package.json") {
    if (Test-Path -LiteralPath $path) { throw "Release output already exists: $path" }
}
function Assert-PlainPath([string]$path) {
    for ($ancestor = $path; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
        if ((Test-Path -LiteralPath $ancestor) -and ((Get-Item -Force -LiteralPath $ancestor).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Linked release path: $ancestor"
        }
    }
}
Assert-PlainPath $artifacts
Assert-PlainPath $baseline
$manifestPath = Join-Path $baseline 'release-manifest.json'
$expected = ((Get-Content -LiteralPath "$baseline.manifest.sha256" -Raw) -split '\s+')[0]
if ((Get-FileHash -LiteralPath $manifestPath).Hash -ne $expected) { throw 'Baseline manifest mismatch.' }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json

$launcher = Join-Path $workspace 'scripts/Dotnet.ps1'
$app = Join-Path $lite 'src/ProjectEcho.App/ProjectEcho.App.csproj'
$captureHostProject = Join-Path $lite 'src/ProjectEcho.CaptureHost/ProjectEcho.CaptureHost.csproj'
$source = Join-Path $workspace '.local/nuget-packages'
& $launcher -Arguments @('restore',$app,'-m:1','--locked-mode','--disable-parallel','-r','win-x64','--source',$source,'-p:NuGetAudit=false')
foreach ($target in @(@($app,$output), @($captureHostProject,(Join-Path $output 'CaptureHost')))) {
    & $launcher -Arguments @('publish',$target[0],'--no-restore','-c','Release','-m:1','-r','win-x64',
        '--self-contained','true','-p:PublishTrimmed=false','-p:PublishSingleFile=false','-p:UseSharedCompilation=false',
        '-p:DebugType=None','-p:DebugSymbols=false','-o',$target[1])
}
# All product and runtime binaries come from this publish. Reuse only verified,
# distributable ASR assets, licences and user documentation from the previous Lite.
foreach ($entry in $manifest.files) {
    $relative = $entry.path.Replace('\','/')
    if ($relative -notmatch '^(LICENSES/|Tools/whisper-(cpu|vulkan)/whisper-cli\.exe$|Models/ggml-base\.bin$|tests/audio_probe\.html$|(?:portable|bundled-whisper|THIRD_PARTY(?:\.asr)?)\.json$|[^/]+\.md$)') { continue }
    if ($relative -match '(^|/)(\.\.?|Data|DEBUG|profiles?|\.local)(/|$)' -or [IO.Path]::IsPathRooted($relative)) { throw 'Invalid static asset path.' }
    $old = [IO.Path]::GetFullPath((Join-Path $baseline $relative))
    $new = [IO.Path]::GetFullPath((Join-Path $output $relative))
    if (!$old.StartsWith($baseline + '\', [StringComparison]::OrdinalIgnoreCase) -or !$new.StartsWith($output + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Path escapes release.' }
    Assert-PlainPath $old
    if ((Get-FileHash -LiteralPath $old).Hash -ne $entry.sha256) { throw "Static asset hash mismatch: $relative" }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($new))
    [IO.File]::Copy($old, $new, $false)
}
Copy-Item -LiteralPath $notes -Destination (Join-Path $output "$Version-Lite.zh-CN.md")
$readme = Join-Path $output 'README.zh-CN.md'
if ($Version -eq 'M3.3') {
    $intro = "# ProjectEcho M3.3 Lite（Windows x64）`n`n完整解压到新目录，打开 ProjectEcho.exe。已有 M3.2 Lite 用户可选择原数据目录。`n`n[词级时间 JSON 与本版更新](M3.3-Lite.zh-CN.md) · [使用说明](使用说明.zh-CN.md)`n"
    [IO.File]::WriteAllText($readme, $intro)
} else {
    $intro = "# ProjectEcho M3.2 Lite（Windows x64）`n`n解压到新目录后打开 ProjectEcho.exe。M3.2 与 M3.1 Lite 的录音格式相同，可以直接沿用 M3.1 的数据目录；M3P Lite、M5F Pro 仍需独立的数据目录。详见 [M3.2 Lite 发行说明](M3.2-Lite.zh-CN.md)。`n`n"
    [IO.File]::WriteAllText($readme, $intro + [IO.File]::ReadAllText($readme))
}
$marker = Join-Path $output 'portable.json'
$portable = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json
$portable.milestone = $milestone
$portable | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $marker -Encoding utf8
& (Join-Path $workspace 'scripts/Update-PortableManifest.ps1') -PortableDirectory $output
$zip = [IO.Compression.ZipFile]::Open("$output.zip", [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $output -Recurse -File) {
        $relative = [IO.Path]::GetRelativePath($output, $file.FullName).Replace('\','/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$file.FullName,"$ReleaseName/$relative",[IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $zip.Dispose() }
$hash = (Get-FileHash -LiteralPath "$output.zip").Hash.ToLowerInvariant()
"$hash  $ReleaseName.zip" | Set-Content -LiteralPath "$output.zip.sha256" -Encoding utf8
[ordered]@{milestone=$portable.milestone; archiveSha256=$hash; archiveBytes=(Get-Item -LiteralPath "$output.zip").Length} |
    ConvertTo-Json | Set-Content -LiteralPath "$output.package.json" -Encoding utf8
Write-Host "Created $output.zip"
