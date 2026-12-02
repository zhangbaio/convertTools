#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$testName = "tiktok-client-update-test-$([guid]::NewGuid().ToString('N'))"
$tempRoot = [IO.Path]::GetTempPath()
$fixture = Join-Path $tempRoot $testName
$scripts = Join-Path $fixture 'packaging'
$build = Join-Path $scripts 'build-tiktok-client-update.ps1'
$outputs = Join-Path $fixture 'artifacts/client-updates'
$release = Join-Path $outputs '8.0.1'
$originalPath = $env:PATH
$originalFailure = $env:TIKTOK_TEST_PACK_FAILURE

function Invoke-RestMethod($Uri) {
    if ($Uri -ne 'https://release.test/api/client-update/current') { throw "Unexpected request $Uri" }
    @{ available = $false }
}

function Assert-BuildFailure([string]$ExpectedError) {
    $failure = $null
    try { & $build -Version '8.0.1' -ServerUrl 'https://release.test' }
    catch { $failure = $_ }
    if ($null -eq $failure -or $failure.Exception.Message -notlike "*$ExpectedError*") {
        throw "Expected build failure containing '$ExpectedError', received '$failure'"
    }
}

try {
    New-Item -ItemType Directory -Path $scripts | Out-Null
    Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'build-tiktok-client-update.ps1') -Destination $build
    Set-Content -LiteralPath (Join-Path $scripts 'package-tiktok-installer.ps1') -Value @'
param($Version, [switch]$SkipInstallerCompile, [switch]$NoBundleDependencies, [scriptblock]$OnProgress)
if ($Version -ne '8.0.1' -or -not $SkipInstallerCompile) { throw 'Incorrect installer arguments' }
& $OnProgress 38 '编译客户端'
'@
    $mockVelopack = @'
@echo off
if "%~1"=="--legacyConsole" shift
if not "%~1"=="pack" exit /b 2
:scan
if "%~1"=="" exit /b 3
if "%~1"=="--outputDir" goto output
shift
goto scan
:output
echo [12:00:00 INF] Starting: Building release 8.0.1
echo [12:00:01 INF] Complete: Building release 8.0.1
echo package>"%~2\TikTok.ShortDramaAssistant-8.0.1-full.nupkg"
if "%TIKTOK_TEST_PACK_FAILURE%"=="1" exit /b 7
if "%TIKTOK_TEST_PACK_FAILURE%"=="2" exit /b 0
echo {}>"%~2\releases.win.json"
echo setup>"%~2\TikTok.ShortDramaAssistant-Setup.exe"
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

    $env:TIKTOK_TEST_PACK_FAILURE = '0'
    $progress = [System.Collections.Generic.List[string]]::new()
    & $build -Version '8.0.1' -ServerUrl 'https://release.test' -OnProgress {
        param($Percent, $Stage)
        $progress.Add("$Percent $Stage")
    }
    $expectedProgress = '10 查询线上版本,38 编译客户端,64 启动 Velopack,64 生成完整包,68 已完成：生成完整包,96 校验打包产物'
    if (($progress -join ',') -ne $expectedProgress) { throw "Incorrect build progress $progress" }
    $package = Join-Path $release 'TikTok.ShortDramaAssistant-8.0.1-full.nupkg'
    if (-not (Test-Path -LiteralPath $package -PathType Leaf)) { throw 'Retry did not produce a release.' }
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
