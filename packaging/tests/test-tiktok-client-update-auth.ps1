#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
$publish = Join-Path (Split-Path -Parent $PSScriptRoot) 'publish-tiktok-client-update.ps1'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('tiktok-release-auth-test-' + [guid]::NewGuid().ToString('N'))
$feed = Join-Path $testRoot 'releases.win.json'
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
}

function Send-FixtureStatus($Status) {
    $response = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]$Status)
    throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('Fixture HTTP failure', $response)
}

function Invoke-WebRequest {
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
            [pscustomobject]@{ configured = $fixture.SettingsConfigured }
        }
        'https://release.test/api/client-update/current' {
            $fixture.CurrentCalled = $true
            @{ available = $true; version = '4.0.0' }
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
    Write-Output 'Client release authentication and preflight tests passed.'
}
finally {
    $password.Dispose()
    if (Test-Path -LiteralPath $feed -PathType Leaf) { Remove-Item -LiteralPath $feed }
    if (Test-Path -LiteralPath $testRoot -PathType Container) { [IO.Directory]::Delete($testRoot) }
}
