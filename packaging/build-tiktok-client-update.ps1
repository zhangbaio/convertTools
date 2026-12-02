[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$ServerUrl,
    [switch]$NoBundleDependencies,
    [scriptblock]$OnProgress = {},
    [string]$InnoSetupCompiler
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot 'tiktok-windows-packaging.ps1')
if ($Version -cnotmatch '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$') {
    throw "请使用三段数字版本号，例如 3.24.0。"
}
& $OnProgress 10 '查询线上版本'
$current = Invoke-RestMethod -Uri ($ServerUrl.TrimEnd("/") + "/api/client-update/current")
if ($current.available -and [version]$Version -le [version]$current.version) {
    throw "新版本必须高于当前发布版本 $($current.version)。"
}
$root = Split-Path -Parent $PSScriptRoot
$releaseRoot = Join-Path $root 'artifacts/client-updates'
$release = Join-Path $releaseRoot $Version
$vpk = (Get-Command vpk -ErrorAction Stop).Source
$icon = Get-TikTokInstallerIcon
if (-not (Test-Path -LiteralPath $icon -PathType Leaf)) { throw "找不到安装包图标：$icon" }
$compiler = Resolve-InnoSetupCompiler $InnoSetupCompiler
if (-not $compiler) { throw '找不到 Inno Setup 6，请安装后重新打包。' }
New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
try {
    $lock = [IO.File]::Open((Join-Path $releaseRoot '.build.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
} catch [IO.IOException] {
    throw '已有客户端更新包正在打包，请等待完成后再试。'
}
$stagingName = ".building-$Version-$([Guid]::NewGuid().ToString('N'))"
$staging = Join-Path $releaseRoot $stagingName
try {
    if (Test-Path -LiteralPath $release) { throw "发布目录已存在 $release，请移到其他位置后重新构建。" }
    New-Item -ItemType Directory -Path $staging | Out-Null
    if ($current.available) {
        & $OnProgress 15 "下载差分基线 $($current.version)"
        & $vpk download http --url $current.feedUrl --outputDir $staging --channel win
        if ($LASTEXITCODE) { throw "下载增量基线失败。" }
    }
    $installerArgs = @{
        Version = $Version
        SkipInstallerCompile = $true
        NoBundleDependencies = $NoBundleDependencies
        OnProgress = $OnProgress
    }
    & (Join-Path $PSScriptRoot "package-tiktok-installer.ps1") @installerArgs
    $publish = Join-Path $root "artifacts/publish/TikTokPublisher"
    $packArgs = @('pack', '--packId', 'TikTok.ShortDramaAssistant', '--packVersion', $Version,
        '--channel', 'win', '--runtime', 'win-x64', '--packDir', $publish,
        '--mainExe', 'TikTokPublisher.Desktop.exe', '--icon', $icon, '--outputDir', $staging)
    & $OnProgress 64 '启动 Velopack'
    if ($PSBoundParameters.ContainsKey('OnProgress')) {
        $completed = 0
        $active = [System.Collections.Generic.List[string]]::new()
        & $vpk --legacyConsole @packArgs | ForEach-Object {
            $_
            if ($_ -is [string] -and $_ -match '\] (?<Event>Starting|Complete): (?<Task>.+)$') {
                $stage = switch -Wildcard ($Matches.Task) {
                    'Pre-process steps' { '准备压缩文件' }
                    'Code-sign application' { '检查代码签名' }
                    'Building portable package' { '生成便携包' }
                    'Building release *' { '生成完整包' }
                    'Building setup package' { '生成安装包' }
                    'Building delta *' { '生成差分包' }
                    'Post-process steps' { '生成更新清单' }
                    default { $Matches.Task }
                }
                if ($Matches.Event -eq 'Starting') {
                    $active.Add($stage)
                }
                else {
                    [void]$active.Remove($stage)
                    $completed++
                }
                $label = if ($active.Count) { $active -join '、' } else { "已完成：$stage" }
                & $OnProgress ([Math]::Min(94, 64 + 4 * $completed)) $label
            }
        }
    }
    else {
        & $vpk @packArgs
    }
    if ($LASTEXITCODE) { throw "Velopack 打包失败。" }
    & $OnProgress 95 '校验 Velopack 产物'
    if (-not (Test-Path -LiteralPath (Join-Path $staging 'releases.win.json') -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $staging "TikTok.ShortDramaAssistant-$Version-full.nupkg") -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $staging 'TikTok.ShortDramaAssistant-win-Setup.exe') -PathType Leaf)) {
        throw 'Velopack 产物不完整，请检查打包日志。'
    }
    & $OnProgress 97 '生成中文安装向导'
    & (Join-Path $PSScriptRoot 'package-tiktok-update-installer.ps1') -ReleaseDir $staging -Version $Version -InnoSetupCompiler $compiler
    [IO.Directory]::Move($staging, $release)
    Write-Host "升级包已生成 $release"
} finally {
    try {
        if (Test-Path -LiteralPath $staging -PathType Container) {
            $resolvedRoot = (Resolve-Path -LiteralPath $releaseRoot).ProviderPath
            $resolvedStaging = (Resolve-Path -LiteralPath $staging).ProviderPath
            if ($resolvedStaging -eq (Join-Path $resolvedRoot $stagingName)) {
                Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
            }
        }
    } finally {
        $lock.Dispose()
    }
}
