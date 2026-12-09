# 把 Velopack 产物直接传到管理系统签发的阿里云 OSS 地址，再发布为当前版本。
# 密钥留在管理系统，本脚本只拿两小时有效的上传地址。
# 先在发布目录生成升级包，例如：
#   vpk pack --packId TikTok.ShortDramaAssistant --packVersion 3.24.0 --packDir <publish目录> --mainExe TikTokPublisher.Desktop.exe --outputDir <本脚本的 ReleaseDir>
param(
    [Parameter(Mandatory = $true)][string]$ServerUrl,
    [PSCredential]$Credential,
    [Parameter(Mandatory = $true)][string]$ReleaseDir,
    [string]$Notes = "",
    [string]$Version = "",
    [scriptblock]$OnProgress = {},
    [switch]$Draft
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ServerUrl = $ServerUrl.TrimEnd("/")
$serverUri = [uri]$ServerUrl
if (-not $serverUri.IsAbsoluteUri -or $serverUri.Scheme -ne "https" -or $serverUri.UserInfo -or $serverUri.Query -or $serverUri.Fragment) {
    throw "ServerUrl 必须是 XINGE 的 HTTPS 地址。"
}
$releaseRoot = [System.IO.Path]::GetFullPath($ReleaseDir)
if (-not (Test-Path -LiteralPath $releaseRoot)) {
    throw "发布目录不存在：$releaseRoot"
}

$releaseIndexName = 'releases.win.json'
$fileDelta = Test-Path -LiteralPath (Join-Path $releaseRoot 'file-delta.json') -PathType Leaf
$feedFile = Join-Path $releaseRoot $(if ($fileDelta) { 'file-delta.json' } else { $releaseIndexName })
if (-not (Test-Path -LiteralPath $feedFile)) {
    throw "发布目录里没有 releases.win.json。先用 vpk pack 生成升级包。"
}

function Get-XingeHttpStatus([Exception]$Exception) {
    $response = $Exception.PSObject.Properties['Response']
    if ($response -and $response.Value) { return [int]$response.Value.StatusCode }
    return 0
}

if ($null -eq $Credential) { $Credential = Get-Credential -Message "登录 XINGE 发布客户端" }
if ($null -eq $Credential) { throw "已取消发布" }
& $OnProgress 5 '登录 XINGE 并检查发布配置'
$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$loginArgs = @{
    Uri = "$ServerUrl/api/login"
    Method = 'POST'
    WebSession = $session
    ContentType = 'application/json; charset=utf-8'
    MaximumRedirection = 0
    TimeoutSec = 20
    Body = (@{ username = $Credential.UserName; password = $Credential.GetNetworkCredential().Password } | ConvertTo-Json -Compress)
}
try {
    $login = Invoke-RestMethod @loginArgs
}
catch {
    $status = Get-XingeHttpStatus $_.Exception
    switch ($status) {
        401 { throw 'XINGE 登录失败，用户名或密码错误。' }
        0 { throw '连接 XINGE 登录接口失败，请检查服务器地址和网络。' }
        default { throw "XINGE 登录接口返回 HTTP $status，请检查服务器地址和服务状态。" }
    }
}
finally {
    $loginArgs.Remove('Body')
}
if (-not $login -or -not $login.PSObject.Properties['user'] -or -not $login.user) {
    throw 'XINGE 登录接口返回的会话信息无效，请检查服务器地址。'
}
try {
    $settings = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/settings" -WebSession $session -TimeoutSec 20
}
catch {
    $status = Get-XingeHttpStatus $_.Exception
    switch ($status) {
        401 { throw 'XINGE 未识别登录会话，请检查服务器配置。' }
        403 { throw '当前 XINGE 账号没有客户端发布权限，请使用管理员账号。' }
        404 { throw 'XINGE 服务器未提供客户端发布配置接口。' }
        0 { throw '连接 XINGE 发布配置接口失败，请检查网络。' }
        default { throw "读取 XINGE 发布配置失败（HTTP $status）。" }
    }
}
if (-not $settings -or -not $settings.PSObject.Properties['configured'] -or $settings.configured -isnot [bool]) {
    throw 'XINGE 发布配置接口返回的数据无效，请检查服务版本。'
}
if (-not $settings.configured) { throw "XINGE 尚未配置发布存储凭据。" }
if ($Draft -and (-not $settings.PSObject.Properties['supportsDraft'] -or -not $settings.supportsDraft)) {
    throw '当前 XINGE 服务不支持登记待发布版本。'
}
if ($fileDelta -and (-not $settings.PSObject.Properties['supportsFileDelta'] -or -not $settings.supportsFileDelta)) {
    throw 'The release server does not support file deltas.'
}
$currentSuffix = if ($fileDelta) { '?fileDelta=1' } else { '' }
$current = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/current$currentSuffix"
$feed = Get-Content -LiteralPath $feedFile -Raw | ConvertFrom-Json
if ($fileDelta -and [string]::IsNullOrWhiteSpace($Version)) { $Version = $feed.version }
if ([string]::IsNullOrWhiteSpace($Version)) {
    $full = @($feed.Assets) | Where-Object Type -eq "Full" |
        Sort-Object { [version]$_.Version } -Descending | Select-Object -First 1
    if ($null -eq $full) { throw "升级清单缺少完整包。" }
    $Version = [string]$full.Version
}
if ($current.available -and [version]$Version -le [version]$current.version) {
    throw "新版本必须高于当前发布版本 $($current.version)。"
}
$releaseId = [guid]::NewGuid().ToString("N")
$upload = @{ Done = 0; Total = $(if ($fileDelta) { 2 } else { @($feed.Assets).Count + 2 }); Bytes = 0L; TotalBytes = 0L }

function Send-ReleaseFile {
    param([Parameter(Mandatory = $true)][string]$Path, [string]$Name = [System.IO.Path]::GetFileName($Path), $Ticket)
    $ticketResponse = $Ticket
    if ($null -eq $ticketResponse) {
        $ticketResponse = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/upload-ticket" -Method POST -WebSession $session -ContentType "application/json" -Body (@{ fileName = $Name; releaseId = $releaseId } | ConvertTo-Json)
    }
    $fileTimer = [Diagnostics.Stopwatch]::StartNew()
    $headers = @{}
    foreach ($item in $ticketResponse.headers.PSObject.Properties) {
        if ($item.Name -notin @("host", "content-type")) { $headers[$item.Name] = [string]$item.Value }
    }
    Write-Host "上传 $Name"
    try {
        Invoke-WebRequest -Uri $ticketResponse.url -Method PUT -ContentType $ticketResponse.contentType -Headers $headers -InFile $Path | Out-Null
    } catch { throw "上传 $Name 失败，请检查 OSS 写入权限。" }
    try {
        $head = Invoke-WebRequest -Uri $ticketResponse.publicUrl -Method Head
        if ([long]($head.Headers["Content-Length"] | Select-Object -First 1) -ne (Get-Item -LiteralPath $Path).Length) {
            throw "对象大小不符"
        }
    } catch { throw "无法从公网下载 $Name，请检查发布前缀的访问配置。" }
    $length = (Get-Item -LiteralPath $Path).Length
    Write-Host ('{0}: {1:N1} MiB / {2:N1} s / {3:N1} MiB/s' -f $Name, ($length / 1MB), $fileTimer.Elapsed.TotalSeconds, ($length / 1MB / [Math]::Max(0.001, $fileTimer.Elapsed.TotalSeconds)))
    Complete-ReleaseFile $length
}

function Complete-ReleaseFile([long]$Length) {
    $upload.Done++
    $upload.Bytes += $Length
    $percent = 10 + [int][Math]::Floor(84 * $upload.Bytes / $upload.TotalBytes)
    & $OnProgress $percent ('{0:N1}/{1:N1} MiB ({2}/{3})' -f ($upload.Bytes / 1MB), ($upload.TotalBytes / 1MB), $upload.Done, $upload.Total)
}

function Get-ReleasePackageContentHash([string]$Path) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $records = [Collections.Generic.List[string]]::new()
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $nameHex = [Convert]::ToHexString([Text.Encoding]::UTF8.GetBytes($entry.FullName)).ToLowerInvariant()
            $stream = $entry.Open()
            try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant() }
            finally { $stream.Dispose() }
            $records.Add("${nameHex}:$hash")
        }
        if ($records.Count -eq 0) { throw 'Full package has no files.' }
        $records.Sort([StringComparer]::Ordinal)
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($records -join "`n"))))
    } finally { $archive.Dispose() }
}

function Show-UploadFile([string]$Name) {
    $percent = 10 + [int][Math]::Floor(84 * $upload.Bytes / $upload.TotalBytes)
    & $OnProgress $percent "正在处理 $($upload.Done + 1)/$($upload.Total)：$Name"
}

$setupName = 'TikTok.ShortDramaAssistant-Setup.exe'
if ($fileDelta) {
    $patch = Get-Item -LiteralPath (Join-Path $releaseRoot 'file-delta.zip')
    if ($feed.version -ne $Version -or $patch.Length -ne [long]$feed.patchSize -or
        (Get-FileHash -LiteralPath $patch.FullName).Hash -ne $feed.patchSHA256) {
        throw 'File delta does not match its manifest.'
    }
    $upload.TotalBytes = $patch.Length + (Get-Item -LiteralPath $feedFile).Length
    Show-UploadFile $patch.Name
    Send-ReleaseFile -Path $patch.FullName
    Show-UploadFile 'file-delta.json'
    Send-ReleaseFile -Path $feedFile
    $payload = @{ releaseId = $releaseId; version = $Version; notes = $Notes; setupFile = $setupName; draft = [bool]$Draft; fileDelta = $true }
    $published = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/releases" -Method POST -WebSession $session -ContentType "application/json" -Body ($payload | ConvertTo-Json)
    & $OnProgress 100 "File delta $($published.version) registered"
    return $published
}

$quickMarker = Join-Path $releaseRoot 'quick-release.json'
$quick = Test-Path -LiteralPath $quickMarker -PathType Leaf
$deltaUploadOnly = $false
if ($quick) {
    $quickOptions = Get-Content -LiteralPath $quickMarker -Raw | ConvertFrom-Json
    $baseVersion = $quickOptions.baseVersion
    $deltaUploadOnly = $quickOptions.PSObject.Properties['deltaUploadOnly'] -and $quickOptions.deltaUploadOnly
    if ($deltaUploadOnly -and (-not $settings.PSObject.Properties['supportsDeltaRebuild'] -or -not $settings.supportsDeltaRebuild)) {
        throw 'The release server does not support rebuilding full packages.'
    }
    if (-not $current.available -or $current.version -ne $baseVersion -or -not $current.setupUrl) {
        throw 'Online installer changed. Rebuild the quick release.'
    }
    if (-not ($feed.Assets | Where-Object { $_.Type -eq 'Delta' -and $_.Version -eq $Version })) {
        throw 'Quick release requires a delta package.'
    }
    $setupHead = Invoke-WebRequest -Uri $current.setupUrl -Method Head
    $setupLength = [long]($setupHead.Headers['Content-Length'] | Select-Object -First 1)
    if ($setupLength -le 0) { throw 'Online installer size is unavailable.' }
} else {
    $setup = Get-Item -LiteralPath (Join-Path $releaseRoot $setupName) -ErrorAction SilentlyContinue
    if ($null -eq $setup -or $setup.PSIsContainer) {
        $setup = Get-ChildItem -LiteralPath $releaseRoot -Filter '*Setup.exe' -File | Select-Object -First 1
    }
    if ($null -eq $setup) { throw "缺少 Velopack Setup.exe。" }
    $setupLength = $setup.Length
}
$upload.TotalBytes = $setupLength + (Get-Item -LiteralPath $feedFile).Length
$uploadAssets = @($feed.Assets)
if ($deltaUploadOnly) {
    $fullPath = Join-Path $releaseRoot "TikTok.ShortDramaAssistant-$Version-full.nupkg"
    & $OnProgress 9 'Checking the original full package contents'
    $contentSHA = Get-ReleasePackageContentHash $fullPath
    $uploadAssets = @($uploadAssets | Where-Object { $_.Type -ne 'Full' -or $_.Version -ne $Version })
    $upload.Total = $uploadAssets.Count + 2
}
foreach ($asset in $uploadAssets) { $upload.TotalBytes += [long]$asset.Size }
foreach ($asset in $uploadAssets) {
    $name = [string]$asset.FileName
    if ($name -cnotmatch '^TikTok\.ShortDramaAssistant-[0-9]+\.[0-9]+\.[0-9]+-(full|delta)\.nupkg$') {
        throw "升级清单包含无效文件名。"
    }
    Show-UploadFile $name
    $ticket = $null
    $sha256 = $asset.PSObject.Properties['SHA256']
    if ($current.available -and $asset.Version -eq $current.version -and $asset.Version -ne $Version -and
        $asset.Type -eq 'Full' -and $sha256 -and $sha256.Value) {
        $ticket = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/upload-ticket" -Method POST -WebSession $session -ContentType "application/json" -Body (@{
            fileName = $name; releaseId = $releaseId; reuseVersion = $asset.Version; sha256 = $sha256.Value; size = $asset.Size
        } | ConvertTo-Json)
        if ($ticket.PSObject.Properties['reused'] -and $ticket.reused) {
            $head = Invoke-WebRequest -Uri $ticket.publicUrl -Method Head
            if ([long]($head.Headers["Content-Length"] | Select-Object -First 1) -ne [long]$asset.Size) {
                throw "Reused package size mismatch: $name"
            }
            Write-Host "Reused OSS package $name"
            Complete-ReleaseFile ([long]$asset.Size)
            continue
        }
    }
    if ($deltaUploadOnly -and $asset.Version -ne $Version) {
        throw "Could not reuse historical package $name. No full package was uploaded."
    }
    $file = Join-Path $releaseRoot $name
    if (!(Test-Path -LiteralPath $file)) {
        if (-not $current.available) { throw "缺少升级文件 $name" }
        Invoke-WebRequest -Uri ($current.feedUrl.TrimEnd("/") + "/" + $name) -OutFile $file
    }
    if ((Get-Item -LiteralPath $file).Length -ne [long]$asset.Size) { throw "$name 大小与升级清单不一致。" }
    $hashProperty = $asset.PSObject.Properties["SHA256"]
    if ($null -eq $hashProperty -or !$hashProperty.Value) { $hashProperty = $asset.PSObject.Properties["SHA1"] }
    if ($null -eq $hashProperty -or !$hashProperty.Value -or
        (Get-FileHash -LiteralPath $file -Algorithm $hashProperty.Name.ToUpperInvariant()).Hash -ne $hashProperty.Value) {
        throw "$name 哈希与升级清单不一致。"
    }
    Send-ReleaseFile -Path $file -Ticket $ticket
}
Show-UploadFile $setupName
if ($quick) {
    $reuse = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/upload-ticket" -Method POST -WebSession $session -ContentType "application/json" -Body (@{
        fileName = $setupName; releaseId = $releaseId; reuseVersion = $baseVersion
    } | ConvertTo-Json)
    if (-not $reuse.PSObject.Properties['reused'] -or -not $reuse.reused -or [long]$reuse.size -ne $setupLength) {
        throw 'Server could not reuse the online installer. Update the release server or build a full release.'
    }
    $head = Invoke-WebRequest -Uri $reuse.publicUrl -Method Head
    if ([long]($head.Headers['Content-Length'] | Select-Object -First 1) -ne $setupLength) {
        throw 'Reused installer size mismatch.'
    }
    Complete-ReleaseFile $setupLength
} else {
    Send-ReleaseFile -Path $setup.FullName -Name $setupName
}
$indexUploadName = if ($deltaUploadOnly) { 'rebuild.win.json' } else { $releaseIndexName }
Show-UploadFile $indexUploadName
Send-ReleaseFile -Path $feedFile -Name $indexUploadName
& $OnProgress 96 $(if ($Draft) { '登记待发布版本' } else { '登记线上版本' })
$releaseRequest = @{
    releaseId = $releaseId
    version = $Version
    notes = $Notes
    setupFile = $setupName
    draft = [bool]$Draft
}
if ($deltaUploadOnly) {
    $releaseRequest.rebuildFrom = $baseVersion
    $releaseRequest.contentSHA256 = $contentSHA
}
$deadline = [DateTimeOffset]::UtcNow.AddMinutes(65)
do {
    $published = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/releases" -Method POST -WebSession $session -ContentType "application/json" -Body ($releaseRequest | ConvertTo-Json)
    if ($published.PSObject.Properties['version']) { break }
    if (-not $deltaUploadOnly -or -not $published.PSObject.Properties['status'] -or $published.status -notin @('waiting_rebuild', 'rebuilding')) {
        throw 'The server did not acknowledge the release.'
    }
    if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Timed out waiting for the full package rebuild.' }
    & $OnProgress 97 'Server is rebuilding and verifying the full package'
    Start-Sleep -Seconds 10
} while ($true)
if ($Draft) { Write-Host "已登记 $($published.version)，请在 XINGE 客户端版本页确认发布。" }
else { Write-Host "已发布 $($published.version)，客户端下载目录：$($published.feedUrl)" }
