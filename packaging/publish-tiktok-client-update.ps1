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
$feedFile = Join-Path $releaseRoot $releaseIndexName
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
$current = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/current"
$feed = Get-Content -LiteralPath $feedFile -Raw | ConvertFrom-Json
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
$upload = @{ Done = 0; Total = @($feed.Assets).Count + 2 }

function Send-ReleaseFile {
    param([Parameter(Mandatory = $true)][string]$Path, [string]$Name = [System.IO.Path]::GetFileName($Path))
    $ticketResponse = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/upload-ticket" -Method POST -WebSession $session -ContentType "application/json" -Body (@{ fileName = $Name; releaseId = $releaseId } | ConvertTo-Json)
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
    $upload.Done++
    & $OnProgress (10 + [int][Math]::Floor(84 * $upload.Done / $upload.Total)) "已校验 $($upload.Done)/$($upload.Total) 个文件"
}

function Show-UploadFile([string]$Name) {
    $percent = 10 + [int][Math]::Floor(84 * $upload.Done / $upload.Total)
    & $OnProgress $percent "正在处理 $($upload.Done + 1)/$($upload.Total)：$Name"
}

$setupName = 'TikTok.ShortDramaAssistant-Setup.exe'
$setup = Get-Item -LiteralPath (Join-Path $releaseRoot $setupName) -ErrorAction SilentlyContinue
if ($null -eq $setup -or $setup.PSIsContainer) {
    $setup = Get-ChildItem -LiteralPath $releaseRoot -Filter '*Setup.exe' -File | Select-Object -First 1
}
if ($null -eq $setup) { throw "缺少 Velopack Setup.exe。" }
foreach ($asset in $feed.Assets) {
    $name = [string]$asset.FileName
    if ($name -cnotmatch '^TikTok\.ShortDramaAssistant-[0-9]+\.[0-9]+\.[0-9]+-(full|delta)\.nupkg$') {
        throw "升级清单包含无效文件名。"
    }
    Show-UploadFile $name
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
    Send-ReleaseFile -Path $file
}
Show-UploadFile $setupName
Send-ReleaseFile -Path $setup.FullName -Name $setupName
Show-UploadFile $releaseIndexName
Send-ReleaseFile -Path $feedFile
& $OnProgress 96 $(if ($Draft) { '登记待发布版本' } else { '登记线上版本' })
$published = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/releases" -Method POST -WebSession $session -ContentType "application/json" -Body (@{
    releaseId = $releaseId
    version = $Version
    notes = $Notes
    setupFile = $setupName
    draft = [bool]$Draft
} | ConvertTo-Json)
if ($Draft) { Write-Host "已登记 $($published.version)，请在 XINGE 客户端版本页确认发布。" }
else { Write-Host "已发布 $($published.version)，客户端下载目录：$($published.feedUrl)" }
