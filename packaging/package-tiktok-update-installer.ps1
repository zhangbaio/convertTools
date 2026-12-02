[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$')]
    [string]$Version,
    [Parameter(Mandatory = $true)][string]$ReleaseDir,
    [string]$InnoSetupCompiler
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tiktok-windows-packaging.ps1')

$directory = (Get-Item -LiteralPath $ReleaseDir).FullName
$payload = Join-Path $directory 'TikTok.ShortDramaAssistant-win-Setup.exe'
$full = Join-Path $directory "TikTok.ShortDramaAssistant-$Version-full.nupkg"
$icon = Get-TikTokInstallerIcon
if (-not (Test-Path -LiteralPath $payload -PathType Leaf) -or -not (Test-Path -LiteralPath $full -PathType Leaf)) {
    throw "目录缺少 $Version 的 Velopack 安装包或完整更新包。"
}
if (-not (Test-Path -LiteralPath $icon -PathType Leaf)) { throw "找不到安装包图标：$icon" }
$compiler = Resolve-InnoSetupCompiler $InnoSetupCompiler
if (-not $compiler) { throw '找不到 Inno Setup 6，请安装后重试，或指定 -InnoSetupCompiler。' }

$installer = Join-Path $directory 'TikTok.ShortDramaAssistant-Setup.exe'
if (Test-Path -LiteralPath $installer) { throw "安装向导已存在：$installer" }
$temporaryName = '.tiktok-setup-' + [Guid]::NewGuid().ToString('N')
$temporaryFile = Join-Path $directory "$temporaryName.exe"
$script = Join-Path $PSScriptRoot 'tiktok-update-installer.iss'
try {
    & $compiler "/O$directory" "/F$temporaryName" "/DAppVersion=$Version" "/DAppIconFile=$icon" "/DInstallerPayload=$payload" $script
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $temporaryFile -PathType Leaf)) {
        throw '生成中文安装向导失败，请检查 Inno Setup 日志。'
    }
    [IO.File]::Move($temporaryFile, $installer)
    Write-Host "中文安装向导已生成 $installer"
}
finally {
    if (Test-Path -LiteralPath $temporaryFile -PathType Leaf) { Remove-Item -LiteralPath $temporaryFile -Force }
}
