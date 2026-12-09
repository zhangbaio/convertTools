function Get-TikTokReleaseAccountPath(
    [uri]$ServerUrl,
    [string]$Directory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TikTokReleaseTool/accounts')
) {
    $address = $ServerUrl.AbsoluteUri.TrimEnd('/')
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($address)))
    Join-Path $Directory "$hash.json"
}

function Read-TikTokReleaseAccount([string]$Path) {
    $account = [pscustomobject]@{ UserName = ''; Password = $null }
    if (-not [IO.File]::Exists($Path)) { return $account }

    try {
        $record = [IO.File]::ReadAllText($Path) | ConvertFrom-Json -AsHashtable
        if ($record -isnot [System.Collections.IDictionary]) { return $account }
        $account.UserName = [string]$record['userName']
        if ($account.UserName -and $record['password'] -is [string] -and $record['password']) {
            $account.Password = ConvertTo-SecureString -String $record['password'] -ErrorAction Stop
        }
    }
    catch {
        # An unreadable password must not prevent the user from signing in again.
    }
    return $account
}

function Save-TikTokReleaseAccount([string]$Path, [string]$UserName, [securestring]$Password = $null) {
    if ($Password -and -not $IsWindows) {
        throw '保存密码需要 Windows 当前用户加密。'
    }

    $record = @{
        userName = $UserName.Trim()
        password = if ($Password) { ConvertFrom-SecureString -SecureString $Password -ErrorAction Stop }
    }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    $tempPath = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($tempPath, ($record | ConvertTo-Json -Compress))
        [IO.File]::Move($tempPath, $Path, $true)
    }
    finally { [IO.File]::Delete($tempPath) }
}
