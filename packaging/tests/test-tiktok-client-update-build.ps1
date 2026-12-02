#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$testName = "tiktok-client-update-test-$([guid]::NewGuid().ToString('N'))"
$tempRoot = [IO.Path]::GetTempPath()
$fixture = Join-Path $tempRoot $testName
$scripts = Join-Path $fixture 'packaging'
$build = Join-Path $scripts 'build-tiktok-client-update.ps1'
$outputs = Join-Path $fixture 'artifacts/client-updates'
$release = Join-Path $outputs '8.0.1'
$compiler = Join-Path $fixture 'ISCC.exe'
$originalPath = $env:PATH
$originalFailure = $env:TIKTOK_TEST_PACK_FAILURE

function Invoke-RestMethod($Uri) {
    if ($Uri -ne 'https://release.test/api/client-update/current') { throw "Unexpected request $Uri" }
    @{ available = $false }
}

function Assert-BuildFailure([string]$ExpectedError) {
    $failure = $null
    try { & $build -Version '8.0.1' -ServerUrl 'https://release.test' -InnoSetupCompiler $compiler }
    catch { $failure = $_ }
    if ($null -eq $failure -or $failure.Exception.Message -notlike "*$ExpectedError*") {
        throw "Expected build failure containing '$ExpectedError', received '$failure'"
    }
}

try {
    New-Item -ItemType Directory -Path $scripts | Out-Null
    $source = Split-Path -Parent $PSScriptRoot
    $scriptNames = @('build-tiktok-client-update.ps1', 'tiktok-windows-packaging.ps1')
    foreach ($name in $scriptNames) { Copy-Item -LiteralPath (Join-Path $source $name) -Destination $scripts }
    $assets = Join-Path $fixture 'src/TikTokPublisher/TikTokPublisher.Desktop/Assets'
    New-Item -ItemType Directory -Path $assets | Out-Null
    Set-Content -LiteralPath (Join-Path $assets 'tiktok-shortdrama-logo.ico') -Value 'fixture icon'
    Set-Content -LiteralPath $compiler -Value 'fixture compiler'
    Set-Content -LiteralPath (Join-Path $scripts 'package-tiktok-installer.ps1') -Value @'
param($Version, [switch]$SkipInstallerCompile, [switch]$NoBundleDependencies, [scriptblock]$OnProgress)
if ($Version -ne '8.0.1' -or -not $SkipInstallerCompile) { throw 'Incorrect installer arguments' }
& $OnProgress 38 '编译客户端'
'@
    Set-Content -LiteralPath (Join-Path $scripts 'package-tiktok-update-installer.ps1') -Value @'
param($ReleaseDir, $Version, $InnoSetupCompiler)
if ($Version -ne '8.0.1' -or -not (Test-Path -LiteralPath $InnoSetupCompiler -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $ReleaseDir 'TikTok.ShortDramaAssistant-win-Setup.exe') -PathType Leaf)) {
    throw 'Incorrect installation wizard arguments'
}
Set-Content -LiteralPath (Join-Path $ReleaseDir 'TikTok.ShortDramaAssistant-Setup.exe') -Value 'wizard'
if ($env:TIKTOK_TEST_PACK_FAILURE -eq '3') { throw 'Fixture installer build failed' }
'@
    $mockVelopack = @'
@echo off
if "%~1"=="--legacyConsole" shift
if not "%~1"=="pack" exit /b 2
set "TIKTOK_TEST_ICON="
:scan
if "%~1"=="" exit /b 3
if "%~1"=="--icon" goto icon
if "%~1"=="--outputDir" goto output
shift
goto scan
:icon
if not exist "%~2" exit /b 8
set "TIKTOK_TEST_ICON=found"
shift
shift
goto scan
:output
if not defined TIKTOK_TEST_ICON exit /b 9
echo [12:00:00 INF] Starting: Building release 8.0.1
echo [12:00:01 INF] Complete: Building release 8.0.1
echo package>"%~2\TikTok.ShortDramaAssistant-8.0.1-full.nupkg"
if "%TIKTOK_TEST_PACK_FAILURE%"=="1" exit /b 7
if "%TIKTOK_TEST_PACK_FAILURE%"=="2" exit /b 0
echo {}>"%~2\releases.win.json"
echo setup>"%~2\TikTok.ShortDramaAssistant-win-Setup.exe"
exit /b 0
'@
    [IO.File]::WriteAllLines((Join-Path $scripts 'vpk.cmd'), ($mockVelopack -split '\r?\n'))
    $env:PATH = "$scripts;$originalPath"
    $env:TIKTOK_TEST_PACK_FAILURE = '1'

    Assert-BuildFailure 'Velopack 打包失败'
    if ((Test-Path -LiteralPath $release) -or (Get-ChildItem -LiteralPath $outputs -Filter '.building-*' -Directory -Force)) {
        throw 'Failed build left a partial release.'
    }

    $env:TIKTOK_TEST_PACK_FAILURE = '2'
    Assert-BuildFailure 'Velopack 产物不完整'
    if (Test-Path -LiteralPath $release) { throw 'An incomplete release was made available.' }

    $env:TIKTOK_TEST_PACK_FAILURE = '3'
    Assert-BuildFailure 'Fixture installer build failed'
    if (Test-Path -LiteralPath $release) { throw 'A failed wizard build was made available.' }

    $env:TIKTOK_TEST_PACK_FAILURE = '0'
    $progress = [System.Collections.Generic.List[string]]::new()
    & $build -Version '8.0.1' -ServerUrl 'https://release.test' -InnoSetupCompiler $compiler -OnProgress {
        param($Percent, $Stage)
        $progress.Add("$Percent $Stage")
    }
    $expectedProgress = '10 查询线上版本,38 编译客户端,64 启动 Velopack,64 生成完整包,68 已完成：生成完整包,95 校验 Velopack 产物,97 生成中文安装向导'
    if (($progress -join ',') -ne $expectedProgress) { throw "Incorrect build progress $progress" }
    $package = Join-Path $release 'TikTok.ShortDramaAssistant-8.0.1-full.nupkg'
    if (-not (Test-Path -LiteralPath $package -PathType Leaf)) { throw 'Retry did not produce a release.' }
    if (-not (Test-Path -LiteralPath (Join-Path $release 'TikTok.ShortDramaAssistant-Setup.exe') -PathType Leaf)) {
        throw 'Release is missing the installation wizard.'
    }
    Assert-BuildFailure '发布目录已存在'
    if ((Get-Content -LiteralPath $package -Raw).Trim() -ne 'package') { throw 'Existing release was altered.' }

    $lock = [IO.File]::Open((Join-Path $outputs '.build.lock'), 'Open', 'ReadWrite', 'None')
    try { Assert-BuildFailure '已有客户端更新包正在打包' }
    finally { $lock.Dispose() }

    Write-Output 'Client update build tests passed.'
}
finally {
    $env:PATH = $originalPath
    $env:TIKTOK_TEST_PACK_FAILURE = $originalFailure
    if (Test-Path -LiteralPath $fixture -PathType Container) {
        $resolved = (Resolve-Path -LiteralPath $fixture).ProviderPath
        if ($resolved -eq (Join-Path (Resolve-Path -LiteralPath $tempRoot).ProviderPath $testName)) {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
