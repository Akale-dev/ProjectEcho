[CmdletBinding()]
param([string[]]$Files = @('MainWindow.xaml', 'TranscriptionView.xaml'))
# Authoring aid for the App XAML: text is written as @@简体中文原文@@ and converted here to the
# {DynamicResource Loc…} key that UiText derives from the same source string. Strings that are not
# yet in any zh-CN*.json are reported so their translations can be added; nothing is invented.
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$app = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\ProjectEcho.App'
$known = @{}
foreach ($file in Get-ChildItem (Join-Path $app 'Localization\zh-CN*.json')) {
    $json = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
    foreach ($key in $json.Keys) { $known[$key] = $true }
}
$sha = [System.Security.Cryptography.SHA256]::Create()
$missing = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
foreach ($name in $Files) {
    $path = Join-Path $app $name
    $text = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8)
    $resolved = [regex]::Replace($text, '@@(.+?)@@', {
        param($match)
        $source = [System.Net.WebUtility]::HtmlDecode($match.Groups[1].Value)
        if (-not $known.ContainsKey($source)) { [void]$missing.Add($source) }
        $hash = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($source))) -replace '-', '').Substring(0, 16)
        '{DynamicResource Loc' + $hash + '}'
    })
    if ($resolved -ne $text) { [IO.File]::WriteAllText($path, $resolved, [Text.UTF8Encoding]::new($false)) }
}
$missing
