param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$BaselinePath,
    [Parameter(Mandatory)][string]$OutputDir,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)]$Baseline,
    [Parameter(Mandatory)][string]$BaseFeedUrl
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $PublishDir).FullName
$velopackFiles = @('sq.version', 'Squirrel.exe', 'TikTok.ShortDramaAssistant_ExecutionStub.exe')
$files = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')
    if ($relative -in $velopackFiles) { continue }
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Linked file: $relative" }
    $files.Add("lib/app/$relative", $file.FullName)
}
if (!$files.ContainsKey('lib/app/TikTokPublisher.Desktop.exe')) { throw 'Missing client executable.' }
$removed = [Collections.Generic.List[string]]::new()
$patchPath = Join-Path $OutputDir 'file-delta.zip'
$baseZip = [IO.Compression.ZipFile]::OpenRead($BaselinePath)
try {
    foreach ($entry in $baseZip.Entries) {
        $name = $entry.FullName
        if (!$name.StartsWith('lib/app/', [StringComparison]::Ordinal) -or $name.EndsWith('/') -or ($entry.Name -in $velopackFiles -and $name -ieq ('lib/app/' + $entry.Name))) { continue }
        if (!$files.ContainsKey($name)) { $removed.Add($name); continue }
        if ((Get-Item -LiteralPath $files[$name]).Length -ne $entry.Length) { continue }
        $stream = $entry.Open()
        try { $previousHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        if ((Get-FileHash -LiteralPath $files[$name]).Hash -eq $previousHash) { [void]$files.Remove($name) }
    }
} finally { $baseZip.Dispose() }
$patch = [IO.Compression.ZipFile]::Open($patchPath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($entry in $files.GetEnumerator()) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($patch, $entry.Value, $entry.Key, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $patch.Dispose() }
@{
    version = $Version
    baseVersion = $Baseline.Version
    baseFeedUrl = $BaseFeedUrl
    base = $Baseline
    removed = @($removed)
    patchSize = (Get-Item -LiteralPath $patchPath).Length
    patchSHA256 = (Get-FileHash -LiteralPath $patchPath).Hash
} | ConvertTo-Json -Depth 8 -Compress | Set-Content -Encoding utf8 -LiteralPath (Join-Path $OutputDir 'file-delta.json')
Write-Host "Changed: $($files.Count), removed: $($removed.Count)"
