#Requires -Version 7.2
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path (Split-Path -Parent $PSScriptRoot) 'tiktok-release-credentials.ps1')

$fixture = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) "tiktok-release-accounts-$([guid]::NewGuid())"))
$primaryPath = Get-TikTokReleaseAccountPath -ServerUrl 'https://release.test/team' -Directory $fixture.FullName
$secondaryPath = Get-TikTokReleaseAccountPath -ServerUrl 'https://release.test/other' -Directory $fixture.FullName
$passwordText = 'fixture password 例'
$password = ConvertTo-SecureString -String $passwordText -AsPlainText -Force

try {
    $equivalentPath = Get-TikTokReleaseAccountPath -ServerUrl 'HTTPS://RELEASE.TEST:443/team/' -Directory $fixture.FullName
    if ($primaryPath -cne $equivalentPath -or $primaryPath -ceq $secondaryPath) {
        throw 'Saved accounts must be scoped to the normalized XINGE address.'
    }

    $empty = Read-TikTokReleaseAccount -Path $primaryPath
    if ($empty.UserName -or $null -ne $empty.Password) { throw 'Expected an empty account on first use.' }

    Save-TikTokReleaseAccount -Path $primaryPath -UserName ' editor '
    Save-TikTokReleaseAccount -Path $secondaryPath -UserName 'second-editor' -Password $password
    $accountOnly = Read-TikTokReleaseAccount -Path $primaryPath
    if ($accountOnly.UserName -cne 'editor' -or $null -ne $accountOnly.Password) {
        throw 'Saving a username must work without saving a password.'
    }

    $onDisk = [IO.File]::ReadAllText($secondaryPath)
    $record = $onDisk | ConvertFrom-Json
    if ($onDisk.Contains($passwordText) -or -not $record.password) {
        throw 'The stored password must be encrypted.'
    }
    $remembered = Read-TikTokReleaseAccount -Path $secondaryPath
    try {
        if ($remembered.UserName -cne 'second-editor' -or $null -eq $remembered.Password -or
            (ConvertFrom-SecureString -SecureString $remembered.Password -AsPlainText) -cne $passwordText) {
            throw 'The saved account did not reopen with its password.'
        }
    }
    finally {
        if ($null -ne $remembered.Password) { $remembered.Password.Dispose() }
    }

    [IO.File]::WriteAllText($secondaryPath, '{"userName":"second-editor","password":"invalid encrypted password"}')
    $unreadable = Read-TikTokReleaseAccount -Path $secondaryPath
    if ($unreadable.UserName -cne 'second-editor' -or $null -ne $unreadable.Password) {
        throw 'An unreadable password must still permit username autofill.'
    }

    Save-TikTokReleaseAccount -Path $secondaryPath -UserName 'second-editor' -Password $password
    Save-TikTokReleaseAccount -Path $secondaryPath -UserName 'second-editor'
    $forgotten = Read-TikTokReleaseAccount -Path $secondaryPath
    if ($forgotten.UserName -cne 'second-editor' -or $null -ne $forgotten.Password) {
        throw 'Turning off password persistence must clear the old password.'
    }
    if ((Read-TikTokReleaseAccount -Path $primaryPath).UserName -cne 'editor' -or
        $fixture.GetFiles('*.tmp').Length -ne 0) {
        throw 'Updating one address must keep the other account and clean up temporary files.'
    }

    Write-Output 'PASS: Local release accounts, Windows-encrypted passwords, and server isolation.'
}
finally {
    $password.Dispose()
    [IO.File]::Delete($primaryPath)
    [IO.File]::Delete($secondaryPath)
    $fixture.Delete()
}
