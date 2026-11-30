[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$ServerUrl,
    [switch]$NoBundleDependencies
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
if ($Version -cnotmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$') {
    throw "请使用三段数字版本号，例如 3.24.0。"
}
$current = Invoke-RestMethod -Uri ($ServerUrl.TrimEnd("/") + "/api/client-update/current")
if ($current.available -and [version]$Version -le [version]$current.version) {
    throw "新版本必须高于当前发布版本 $($current.version)。"
}
$root = Split-Path -Parent $PSScriptRoot
$release = Join-Path $root "artifacts/client-updates/$Version"
if (Test-Path -LiteralPath $release) { throw "发布目录已存在 $release，请移到其他位置后重新构建。" }
New-Item -ItemType Directory -Path $release | Out-Null
$vpk = (Get-Command vpk -ErrorAction Stop).Source
if ($current.available) {
    & $vpk download http --url $current.feedUrl --outputDir $release --channel win
    if ($LASTEXITCODE) { throw "下载增量基线失败。" }
}
& (Join-Path $PSScriptRoot "package-tiktok-installer.ps1") -Version $Version -SkipInstallerCompile -NoBundleDependencies:$NoBundleDependencies
$publish = Join-Path $root "artifacts/publish/TikTokPublisher"
& $vpk pack --packId TikTok.ShortDramaAssistant --packVersion $Version --channel win --runtime win-x64 --packDir $publish --mainExe TikTokPublisher.Desktop.exe --outputDir $release
if ($LASTEXITCODE) { throw "Velopack 打包失败。" }
Write-Host "升级包已生成 $release"
