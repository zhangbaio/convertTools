#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
$publish = Join-Path (Split-Path -Parent $PSScriptRoot) 'publish-tiktok-client-update.ps1'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('tiktok-release-auth-test-' + [guid]::NewGuid().ToString('N'))
$feed = Join-Path $testRoot 'releases.win.json'
$wizard = Join-Path $testRoot 'TikTok.ShortDramaAssistant-Setup.exe'
$rawSetup = Join-Path $testRoot 'TikTok.ShortDramaAssistant-win-Setup.exe'
$password = ConvertTo-SecureString 'fixture-value' -AsPlainText -Force
$credential = [pscredential]::new('fixture-admin', $password)
$fixture = @{
    LoginFailure = $false
    LoginPage = $false
    LoginSession = $null
    SettingsCalled = $false
    SettingsFailure = 0
    SettingsConfigured = $true
    CurrentCalled = $false
    Quick = $false
    InstallerReused = $false
    FileDelta = $false
    FileDeltaUploads = [Collections.Generic.List[string]]::new()
    DeltaOnly = $false
    IndexLength = 0
    TestInstallerUpload = $false
    InstallerUploadPath = $null
}

function Send-FixtureStatus($Status) {
    $response = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]$Status)
    throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('Fixture HTTP failure', $response)
}

function Invoke-WebRequest($Uri, $Method, $ContentType, $Headers, $InFile) {
    if ($fixture.FileDelta) {
        $name = ([uri]$Uri).Segments[-1]
        if ($Method -eq 'PUT') { $fixture.FileDeltaUploads.Add($name); return }
        if ($Method -eq 'HEAD') {
            return @{ Headers = @{ 'Content-Length' = (Get-Item -LiteralPath (Join-Path $testRoot $name)).Length } }
        }
        throw 'Unexpected file delta request.'
    }
    if ($fixture.Quick) {
        if ($Method -eq 'HEAD') {
            $length = if ($Uri -eq 'https://release.test/get/index') { $fixture.IndexLength } else { 8 }
            return @{ Headers = @{ 'Content-Length' = "$length" } }
        }
        if ($Method -eq 'PUT' -and $Uri -ne 'https://release.test/put/setup') { return }
        throw 'Quick release attempted an installer upload.'
    }
    if ($fixture.TestInstallerUpload -and $Uri -eq 'https://release.test/put/setup' -and $Method -eq 'PUT') {
        $fixture.InstallerUploadPath = $InFile
    }
    throw 'Publication must stop before uploads in this test.'
}

function Invoke-RestMethod($Uri, $Method, $WebSession, $ContentType, $Body, $TimeoutSec, $MaximumRedirection) {
    switch ($Uri) {
        'https://release.test/api/login' {
            $payload = $Body | ConvertFrom-Json
            if ($Method -ne 'POST' -or $ContentType -ne 'application/json; charset=utf-8' -or
                $MaximumRedirection -ne 0 -or $payload.username -ne 'fixture-admin' -or $payload.password -ne 'fixture-value') {
                throw 'Incorrect login request'
            }
            $fixture.LoginSession = $WebSession
            if ($fixture.LoginFailure) { Send-FixtureStatus 401 }
            if ($fixture.LoginPage) { return '<html>Login</html>' }
            [pscustomobject]@{ user = @{ role = 'admin' } }
        }
        'https://release.test/api/client-update/settings' {
            $fixture.SettingsCalled = $true
            if ($null -eq $WebSession -or -not [object]::ReferenceEquals($fixture.LoginSession, $WebSession)) {
                throw 'The login session was not reused'
            }
            if ($fixture.SettingsFailure) { Send-FixtureStatus $fixture.SettingsFailure }
            [pscustomobject]@{ configured = $fixture.SettingsConfigured; supportsDeltaRebuild = $true; supportsFileDelta = $true }
        }
        'https://release.test/api/client-update/current?fileDelta=1' {
            if (-not $fixture.FileDelta) { throw 'Unexpected file delta capability' }
            return @{ available = $true; version = '4.0.1' }
        }
        'https://release.test/api/client-update/current' {
            $fixture.CurrentCalled = $true
            if ($fixture.Quick) { @{ available = $true; version = '4.0.0'; setupUrl = 'https://release.test/setup' } }
            elseif ($fixture.TestInstallerUpload) { @{ available = $false } }
            else { @{ available = $true; version = '4.0.0' } }
        }
        'https://release.test/api/client-update/upload-ticket' {
            if ($fixture.FileDelta) {
                $name = ($Body | ConvertFrom-Json).fileName
                if ($name -notin @('file-delta.zip','file-delta.json')) { throw 'File delta attempted to upload a full package.' }
                return [pscustomobject]@{ url = "https://release.test/put/$name"; publicUrl = "https://release.test/get/$name"; contentType = 'application/octet-stream'; headers = [pscustomobject]@{} }
            }
            if ($fixture.Quick) {
                $request = $Body | ConvertFrom-Json
                if ($fixture.DeltaOnly -and $request.fileName -like '*-full.nupkg') { throw 'Delta-only must not request a full upload.' }
                if ($request.fileName -eq 'TikTok.ShortDramaAssistant-Setup.exe') {
                    if ($request.reuseVersion -ne '4.0.0') { throw 'Incorrect installer version.' }
                    $fixture.InstallerReused = $true
                    return [pscustomobject]@{ reused = $true; size = 8; publicUrl = 'https://release.test/reused/setup' }
                }
                $public = if ($request.fileName -in @('releases.win.json','rebuild.win.json')) { 'https://release.test/get/index' } else { 'https://release.test/get/package' }
                return [pscustomobject]@{ url = 'https://release.test/put/package'; publicUrl = $public; contentType = 'application/octet-stream'; headers = [pscustomobject]@{} }
            }
            if (-not $fixture.TestInstallerUpload -or
                ($Body | ConvertFrom-Json).fileName -ne 'TikTok.ShortDramaAssistant-Setup.exe') {
                throw 'Unexpected installer upload ticket'
            }
            @{
                url = 'https://release.test/put/setup'
                contentType = 'application/octet-stream'
                headers = [pscustomobject]@{}
            }
        }
        'https://release.test/api/client-update/releases' {
            if ($fixture.FileDelta) {
                $request = $Body | ConvertFrom-Json
                if (-not $request.fileDelta -or $request.PSObject.Properties['rebuildFrom']) { throw 'File delta requested server rebuild.' }
                return [pscustomobject]@{ version = '4.0.2' }
            }
            if (-not $fixture.Quick -or -not $fixture.InstallerReused) { throw 'Unexpected release registration.' }
            if ($fixture.DeltaOnly) {
                $request = $Body | ConvertFrom-Json
                if ($request.rebuildFrom -ne '4.0.0' -or $request.contentSHA256 -notmatch '^[a-fA-F0-9]{64}$') { throw 'Missing rebuild validation fields.' }
            }
            [pscustomobject]@{ version = '4.0.1'; setupUrl = 'https://release.test/reused/setup'; feedUrl = 'https://release.test/feed' }
        }
        default { throw 'Unexpected release request' }
    }
}

function Assert-Preflight($Expected, [bool]$ShouldReadSettings, [bool]$ShouldReadCurrent = $false) {
    $fixture.SettingsCalled = $false
    $fixture.CurrentCalled = $false
    $result = $null
    try { & $publish -ServerUrl 'https://release.test' -ReleaseDir $testRoot -Version '4.0.0' -Credential $credential }
    catch { $result = $_.Exception.Message }
    if ($result -notlike "*$Expected*" -or $fixture.SettingsCalled -ne $ShouldReadSettings -or
        $fixture.CurrentCalled -ne $ShouldReadCurrent) {
        throw "Unexpected preflight result. Expected '$Expected', received '$result'."
    }
}

try {
    New-Item -ItemType Directory -Path $testRoot | Out-Null
    Set-Content -LiteralPath $feed -Value '{"Assets":[]}'
    $fixture.LoginFailure = $true
    Assert-Preflight '用户名或密码错误' $false
    $fixture.LoginFailure = $false
    $fixture.LoginPage = $true
    Assert-Preflight '会话信息无效' $false
    $fixture.LoginPage = $false

    $fixture.SettingsFailure = 401
    Assert-Preflight '未识别登录会话' $true
    $fixture.SettingsFailure = 403
    Assert-Preflight '没有客户端发布权限' $true
    $fixture.SettingsFailure = 404
    Assert-Preflight '未提供客户端发布配置接口' $true
    $fixture.SettingsFailure = 503
    Assert-Preflight 'HTTP 503' $true
    $fixture.SettingsFailure = 0
    $fixture.SettingsConfigured = $false
    Assert-Preflight '尚未配置发布存储凭据' $true
    $fixture.SettingsConfigured = $true
    Assert-Preflight '必须高于当前发布版本' $true $true

    $fixture.TestInstallerUpload = $true
    Set-Content -LiteralPath $wizard -Value 'wizard'
    Set-Content -LiteralPath $rawSetup -Value 'original Velopack installer'
    Assert-Preflight '上传 TikTok.ShortDramaAssistant-Setup.exe 失败' $true $true
    if ($fixture.InstallerUploadPath -ne $wizard) { throw 'Expected the wizard to take precedence.' }
    Remove-Item -LiteralPath $wizard
    Assert-Preflight '上传 TikTok.ShortDramaAssistant-Setup.exe 失败' $true $true
    if ($fixture.InstallerUploadPath -ne $rawSetup) { throw 'Expected legacy Velopack installer fallback.' }
    $fixture.Quick = $true
    $marker = Join-Path $testRoot 'quick-release.json'
    $quickFiles = @($marker)
    Set-Content -LiteralPath $marker -Value '{"baseVersion":"4.0.0"}'
    $assets = foreach ($type in @('Full', 'Delta')) {
        $name = "TikTok.ShortDramaAssistant-4.0.1-$($type.ToLowerInvariant()).nupkg"
        $path = Join-Path $testRoot $name
        $quickFiles += $path
        Set-Content -LiteralPath $path -Value '12345678' -NoNewline
        @{ Type = $type; Version = '4.0.1'; FileName = $name; Size = 8; SHA256 = (Get-FileHash -LiteralPath $path).Hash }
    }
    @{ Assets = @($assets) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $feed
    $fixture.IndexLength = (Get-Item -LiteralPath $feed).Length
    & $publish -ServerUrl 'https://release.test' -ReleaseDir $testRoot -Version '4.0.1' -Credential $credential | Out-Null
    if (-not $fixture.InstallerReused) { throw 'Quick release did not reuse the online installer.' }
    $fullPath = Join-Path $testRoot 'TikTok.ShortDramaAssistant-4.0.1-full.nupkg'
    Remove-Item -LiteralPath $fullPath
    $archive = [IO.Compression.ZipFile]::Open($fullPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $entry = $archive.CreateEntry('fixture.txt')
        $writer = [IO.StreamWriter]::new($entry.Open())
        try { $writer.Write('fixture') } finally { $writer.Dispose() }
    } finally { $archive.Dispose() }
    $full = $assets | Where-Object Type -eq 'Full'
    $full.Size = (Get-Item -LiteralPath $fullPath).Length
    $full.SHA256 = (Get-FileHash -LiteralPath $fullPath).Hash
    @{ Assets = @($assets) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $feed
    $fixture.IndexLength = (Get-Item -LiteralPath $feed).Length
    $fixture.DeltaOnly = $true
    $fixture.InstallerReused = $false
    Set-Content -LiteralPath $marker -Value '{"baseVersion":"4.0.0","deltaUploadOnly":true}'
    & $publish -ServerUrl 'https://release.test' -ReleaseDir $testRoot -Version '4.0.1' -Credential $credential | Out-Null
    if (-not $fixture.InstallerReused) { throw 'Delta-only release did not reuse the installer.' }
    $fixture.FileDelta = $true
    $filePatch = Join-Path $testRoot 'file-delta.zip'
    $fileIndex = Join-Path $testRoot 'file-delta.json'
    $quickFiles += @($filePatch, $fileIndex)
    Set-Content -LiteralPath $filePatch -Value 'file delta fixture'
    @{ version = '4.0.2'; patchSize = (Get-Item $filePatch).Length; patchSHA256 = (Get-FileHash $filePatch).Hash } |
        ConvertTo-Json | Set-Content -LiteralPath $fileIndex
    & $publish -ServerUrl 'https://release.test' -ReleaseDir $testRoot -Version '4.0.2' -Credential $credential | Out-Null
    if (($fixture.FileDeltaUploads -join ',') -ne 'file-delta.zip,file-delta.json') { throw 'Incorrect file-delta uploads.' }
    Write-Output 'Client release authentication, preflight and installer selection tests passed.'
}
finally {
    $password.Dispose()
    foreach ($file in (@($feed, $wizard, $rawSetup) + @(Get-Variable quickFiles -ValueOnly -ErrorAction SilentlyContinue))) {
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file }
    }
    if (Test-Path -LiteralPath $testRoot -PathType Container) { [IO.Directory]::Delete($testRoot) }
}
