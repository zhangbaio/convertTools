#Requires -Version 7.2
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'tiktok-release-credentials.ps1')
Add-Type -AssemblyName PresentationFramework

function Read-ToolWindow([string]$Xaml) {
    $reader = [System.Xml.XmlReader]::Create([System.IO.StringReader]::new($Xaml))
    try { [System.Windows.Markup.XamlReader]::Load($reader) }
    finally { $reader.Dispose() }
}

$window = Read-ToolWindow (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'tiktok-release-tool.xaml') -Raw)
$ui = @{}
foreach ($name in @(
    'ServerUrl', 'RefreshVersion', 'OnlineVersion', 'CopySetupUrl', 'ReleaseVersion', 'ReleaseNotes',
    'FullRelease', 'FileDelta', 'QuickRelease', 'BuildRelease', 'BuildAndPublish', 'PublishRelease', 'DraftRelease', 'OpenReleaseFolder', 'LocalPackage', 'ReleaseLog',
    'OperationStatus', 'OperationProgress', 'OperationPercent', 'PackedVersions', 'NoPackedVersions'
)) {
    $ui[$name] = $window.FindName($name)
}

$script:operation = $null
$script:setupUrl = ''
$script:onlineVersion = $null
$versionPattern = '^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$'
$releaseRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/client-updates'
$script:suggestedVersion = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'tiktok-installer-version.txt') -TotalCount 1).Trim()
$ui.ReleaseVersion.Text = $script:suggestedVersion

function Write-ReleaseLog([string]$Message) {
    if ([string]::IsNullOrWhiteSpace($Message)) { return }
    $ui.ReleaseLog.AppendText("[$([DateTime]::Now.ToString('HH:mm:ss'))] $Message$([Environment]::NewLine)")
    $ui.ReleaseLog.ScrollToEnd()
}

function Get-ReleaseFolder {
    $version = $ui.ReleaseVersion.Text.Trim()
    if ($version -cmatch $versionPattern) { Join-Path $releaseRoot $version }
}

function Test-LocalPackage([string]$Directory, [string]$Version) {
    if (-not $Directory) { return $false }
    $feedPath = Join-Path $Directory 'releases.win.json'
    $fullName = "TikTok.ShortDramaAssistant-$Version-full.nupkg"
    try {
        $fileDeltaManifest = Join-Path $Directory 'file-delta.json'
        if (Test-Path -LiteralPath $fileDeltaManifest -PathType Leaf) {
            $delta = Get-Content -LiteralPath $fileDeltaManifest -Raw | ConvertFrom-Json
            return $delta.version -eq $Version -and (Test-Path -LiteralPath (Join-Path $Directory 'file-delta.zip') -PathType Leaf)
        }
        if (-not (Test-Path -LiteralPath $feedPath -PathType Leaf) -or
            -not (Test-Path -LiteralPath (Join-Path $Directory $fullName) -PathType Leaf) -or
            -not (Get-ChildItem -LiteralPath $Directory -Filter '*Setup.exe' -File | Select-Object -First 1)) {
            return $false
        }
        $feed = Get-Content -LiteralPath $feedPath -Raw | ConvertFrom-Json
        return [bool]($feed.Assets | Where-Object {
            $_.Type -eq 'Full' -and $_.Version -eq $Version -and $_.FileName -ceq $fullName
        } | Select-Object -First 1)
    }
    catch { return $false }
}

function Update-PackedVersions {
    $versions = @(
        Get-ChildItem -LiteralPath $releaseRoot -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -cmatch $versionPattern -and (Test-LocalPackage $_.FullName $_.Name) } |
            Sort-Object { [version]$_.Name } -Descending |
            Select-Object -ExpandProperty Name
    )
    $ui.PackedVersions.ItemsSource = $versions
    $ui.PackedVersions.Visibility = if ($versions.Count) { 'Visible' } else { 'Collapsed' }
    $ui.NoPackedVersions.Visibility = if ($versions.Count) { 'Collapsed' } else { 'Visible' }
}

function Update-Controls {
    $folder = Get-ReleaseFolder
    $exists = $folder -and (Test-Path -LiteralPath $folder)
    $version = $ui.ReleaseVersion.Text.Trim()
    $ready = Test-LocalPackage $folder $version
    $canRelease = $folder -and ($null -eq $script:onlineVersion -or [version]$version -gt $script:onlineVersion)
    $busy = $null -ne $script:operation
    $ui.LocalPackage.Text = if (-not $folder) { '请输入三段版本号' }
        elseif ($ready -and [version]$version -eq $script:onlineVersion) { '该版本已发布' }
        elseif (-not $canRelease) { '版本须高于线上版本' }
        elseif ($ready -and (Test-Path -LiteralPath (Join-Path $folder 'quick-release.json'))) { '已快速打包' }
        elseif ($ready) { '已打包' }
        elseif ($exists) { '产物不完整' }
        else { '未打包' }
    $ui.ServerUrl.IsEnabled = $ui.RefreshVersion.IsEnabled = $ui.ReleaseVersion.IsEnabled = $ui.ReleaseNotes.IsEnabled = -not $busy
    $ui.FullRelease.IsEnabled = -not $busy
    $ui.FileDelta.IsEnabled = $ui.QuickRelease.IsEnabled = -not $busy -and $null -ne $script:onlineVersion
    $ui.BuildRelease.IsEnabled = -not $busy -and $canRelease -and -not $exists
    $ui.PublishRelease.IsEnabled = -not $busy -and $canRelease -and $ready
    $ui.DraftRelease.IsEnabled = $ui.PublishRelease.IsEnabled
    $ui.BuildAndPublish.IsEnabled = $ui.BuildRelease.IsEnabled -or $ui.PublishRelease.IsEnabled
    $ui.OpenReleaseFolder.IsEnabled = $exists -or (Test-Path -LiteralPath $releaseRoot -PathType Container)
    $ui.CopySetupUrl.IsEnabled = [bool]$script:setupUrl
    $ui.PackedVersions.IsEnabled = -not $busy
    $ui.PackedVersions.SelectedItem = if ($ui.PackedVersions.Items.Contains($version)) { $version }
}

function Set-OnlineRelease($Release, [bool]$SuggestVersion = $false) {
    $script:setupUrl = ''
    $script:onlineVersion = $null
    if ($null -eq $Release) {
        $ui.OnlineVersion.Text = '等待查询'
    }
    elseif (-not $Release.available) {
        $ui.OnlineVersion.Text = '尚未发布'
    }
    else {
        $remoteVersion = [string]$Release.version
        $ui.OnlineVersion.Text = $remoteVersion
        if ([string]$Release.setupUrl -match '^https://') { $script:setupUrl = $Release.setupUrl }
        if ($remoteVersion -cmatch $versionPattern) { $script:onlineVersion = [version]$remoteVersion }
        if ($SuggestVersion -and $null -ne $script:onlineVersion -and
            $ui.ReleaseVersion.Text.Trim() -eq $script:suggestedVersion -and $script:suggestedVersion -cmatch $versionPattern) {
            $version = $script:onlineVersion
            if ($version -ge [version]$script:suggestedVersion -and $version.Build -lt 999999999) {
                $script:suggestedVersion = '{0}.{1}.{2}' -f $version.Major, $version.Minor, ($version.Build + 1)
                $ui.ReleaseVersion.Text = $script:suggestedVersion
            }
        }
    }
    Update-Controls
}

function Initialize-ReleasePassword($account, $password, $rememberPassword, $passwordHint, $saved) {
    $account.Text = $saved.UserName
    $rememberPassword.IsChecked = $null -ne $saved.Password -or -not $saved.UserName
    $updateSavedPassword = {
        $canUseSavedPassword = $null -ne $saved.Password -and $account.Text.Trim() -ceq $saved.UserName
        $password.Clear()
        if ($canUseSavedPassword) {
            $password.Password = [Net.NetworkCredential]::new('', $saved.Password).Password
        }
        $passwordHint.Visibility = if ($canUseSavedPassword) { 'Visible' } else { 'Collapsed' }
    }.GetNewClosure()
    & $updateSavedPassword
    $account.Add_TextChanged($updateSavedPassword)
}

function Read-AdminCredential([string]$ServerUrl, [string]$Version, [bool]$Draft, [string]$BuildMode = '') {
    $dialog = Read-ToolWindow @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Title="确认发布"
        Width="460" SizeToContent="Height" ResizeMode="NoResize" ShowInTaskbar="False"
        WindowStartupLocation="CenterOwner" FontFamily="Segoe UI, Microsoft YaHei UI" FontSize="14">
    <StackPanel Margin="22">
        <TextBlock x:Name="Destination" TextWrapping="Wrap" FontWeight="SemiBold" Margin="0,0,0,10" />
        <TextBlock x:Name="PublishExplanation" Text="发布后，这个版本将提供给连接此服务器的客户端。" TextWrapping="Wrap" Margin="0,0,0,12" />
        <Label Content="XINGE 管理员账号" Target="{Binding ElementName=Account}" Padding="0,0,0,4" />
        <TextBox x:Name="Account" Height="32" Padding="6,4" Margin="0,0,0,10" />
        <Label Content="密码" Target="{Binding ElementName=Password}" Padding="0,0,0,4" />
        <PasswordBox x:Name="Password" Height="32" Padding="6,4" />
        <TextBlock x:Name="PasswordHint" Text="已自动填入本机加密保存的密码。取消勾选并确认后将移除本机密码。"
                   Foreground="#536579" Visibility="Collapsed" TextWrapping="Wrap" Margin="0,5,0,0" />
        <CheckBox x:Name="RememberPassword" Content="在此电脑记住密码" Margin="0,8,0,0" />
        <TextBlock x:Name="InputError" Foreground="#9C2424" Margin="0,6,0,0" />
        <StackPanel Orientation="Horizontal" HorizontalAlignment="Right" Margin="0,10,0,0">
            <Button Content="取消" IsCancel="True" Width="82" Height="32" Margin="0,0,8,0" />
            <Button x:Name="Confirm" Content="确认发布" IsDefault="True" Width="94" Height="32" />
        </StackPanel>
    </StackPanel>
</Window>
'@
    $dialog.Owner = $window
    if ($Draft) {
        $dialog.Title = '登记待发布版本'
        $dialog.FindName('PublishExplanation').Text = '登记后，请到 XINGE 的「客户端版本」页面确认发布。'
        $dialog.FindName('Confirm').Content = '确认登记'
    }
    $dialog.FindName('Destination').Text = if ($Draft) { "将 $Version 登记为待发布，需在后台确认后才推送。" } else { "将 $Version 发布到 $ServerUrl" }
    if ($BuildMode) {
        $dialog.Title = '确认打包并发布'
        $dialog.FindName('PublishExplanation').Text = if ($BuildMode -eq '已有产物') {
            '此版本已打包，将直接发布已有产物，不会重新构建。'
        } else {
            "使用「$BuildMode」打包。产物检查通过后自动发布到 XINGE，客户端即可获取此版本。"
        }
        $dialog.FindName('Confirm').Content = if ($BuildMode -eq '已有产物') { '确认发布' } else { '打包并发布' }
    }
    $account = $dialog.FindName('Account')
    $password = $dialog.FindName('Password')
    $rememberPassword = $dialog.FindName('RememberPassword')
    $passwordHint = $dialog.FindName('PasswordHint')
    $accountPath = Get-TikTokReleaseAccountPath -ServerUrl $ServerUrl
    $saved = Read-TikTokReleaseAccount -Path $accountPath
    Initialize-ReleasePassword $account $password $rememberPassword $passwordHint $saved
    $dialog.FindName('Confirm').Add_Click({
        $userName = $account.Text.Trim()
        $secure = $password.SecurePassword
        if (-not $userName -or $secure.Length -eq 0) {
            $secure.Dispose()
            $dialog.FindName('InputError').Text = '请输入管理员账号和密码。'
            return
        }
        $dialog.Tag = [pscredential]::new($userName, $secure)
        $dialog.DialogResult = $true
    }.GetNewClosure())
    try {
        if ($account.Text) { [void]$password.Focus(); $password.SelectAll() }
        else { [void]$account.Focus() }
        if ($dialog.ShowDialog()) {
            $credential = $dialog.Tag
            try {
                $passwordToSave = if ($rememberPassword.IsChecked) { $credential.Password }
                Save-TikTokReleaseAccount -Path $accountPath -UserName $credential.UserName -Password $passwordToSave
            }
            catch { Write-ReleaseLog '未能在本机保存发布账号。下次可能需要重新输入。' }
            $credential
        }
    }
    finally {
        $password.Clear()
        if ($null -ne $saved.Password) { $saved.Password.Dispose() }
    }
}

$worker = {
    param($Action, $PackageDir, $ServerUrl, $Version, $ReleaseDir, $Notes, $Credential, $Messages, $Quick, $FileDelta)

    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'
    $PSStyle.OutputRendering = 'PlainText'

    function Read-OnlineRelease {
        $release = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/current?fileDelta=1" -TimeoutSec 15
        if ($release.available -isnot [bool] -or
            ($release.available -and ($release.version -isnot [string] -or $release.setupUrl -isnot [string]))) {
            throw '更新接口返回的版本信息无效。'
        }
        $release
    }

    if ($Action -eq 'Query') { return Read-OnlineRelease }

    $reportProgress = {
        param([int]$Percent, [string]$Stage)
        $Messages.Enqueue(@{ Percent = $Percent; Stage = $Stage })
    }.GetNewClosure()

    $runOperation = {
        if ($Action -eq 'Build') {
            if (-not $FileDelta -and -not (Get-Command vpk -CommandType Application -ErrorAction SilentlyContinue)) {
                $toolDir = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.dotnet/tools'
                if (($env:PATH -split ';') -notcontains $toolDir) { $env:PATH = "$toolDir;$env:PATH" }
                if (-not (Get-Command vpk -CommandType Application -ErrorAction SilentlyContinue)) {
                    $dotnetPath = Join-Path (Split-Path -Parent $PackageDir) '.dotnet/dotnet.exe'
                    if (-not (Test-Path -LiteralPath $dotnetPath -PathType Leaf)) {
                        $dotnetPath = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
                    }
                    & $reportProgress 4 '安装 Velopack 1.2.161'
                    Write-Host '正在安装 Velopack 1.2.161…'
                    & $dotnetPath tool install --global vpk --version 1.2.161
                    if ($LASTEXITCODE -ne 0) { throw '安装 Velopack 失败，请检查 .NET SDK 和 NuGet 连接。' }
                }
            }
            & (Join-Path $PackageDir 'build-tiktok-client-update.ps1') -ServerUrl $ServerUrl -Version $Version -OnProgress $reportProgress -Quick:$Quick -FileDelta:$FileDelta
        }
        else {
            $publishArgs = @{
                ServerUrl = $ServerUrl
                Version = $Version
                ReleaseDir = $ReleaseDir
                Notes = $Notes
                Credential = $Credential
                OnProgress = $reportProgress
                Draft = $Action -eq 'Draft'
            }
            & (Join-Path $PackageDir 'publish-tiktok-client-update.ps1') @publishArgs
        }
    }

    $previousConsoleEncoding = $null
    try {
        if ($Action -eq 'Build') {
            # PowerShell decodes redirected native output using Console.OutputEncoding.
            $previousConsoleEncoding = [Console]::OutputEncoding
            $previousDotnetUtf8 = $env:DOTNET_CLI_FORCE_UTF8_ENCODING
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            $env:DOTNET_CLI_FORCE_UTF8_ENCODING = '1'
        }
        & $runOperation *>&1 | ForEach-Object { $Messages.Enqueue([string]$_) }
    }
    finally {
        if ($null -ne $previousConsoleEncoding) {
            $env:DOTNET_CLI_FORCE_UTF8_ENCODING = $previousDotnetUtf8
            [Console]::OutputEncoding = $previousConsoleEncoding
        }
    }

    if ($Action -in @('Publish', 'Draft')) {
        & $reportProgress 98 '刷新线上版本'
        try { Read-OnlineRelease }
        catch { $Messages.Enqueue('发布已登记。读取线上版本失败，可点击「刷新线上版本」。') }
    }
}

function Start-ReleaseOperation([string]$Action) {
    if ($null -ne $script:operation) { return }
    $target = $null
    $serverUrl = $ui.ServerUrl.Text.Trim().TrimEnd('/')
    if (-not [uri]::TryCreate($serverUrl, [UriKind]::Absolute, [ref]$target) -or $target.Scheme -ne 'https' -or
        $target.UserInfo -or $target.Query -or $target.Fragment) {
        Write-ReleaseLog '请输入有效的 XINGE HTTPS 地址。'
        $ui.ServerUrl.Focus() | Out-Null
        return
    }
    $version = $ui.ReleaseVersion.Text.Trim()
    $notes = $ui.ReleaseNotes.Text.Trim()
    $folder = Get-ReleaseFolder
    $credential = $null
    $thenPublish = $false
    $buildMode = ''
    if ($Action -eq 'BuildAndPublish') {
        if (-not $folder -or ($null -ne $script:onlineVersion -and [version]$version -le $script:onlineVersion)) {
            Write-ReleaseLog '请输入高于线上版本的三段版本号。'
            return
        }
        $thenPublish = -not (Test-Path -LiteralPath $folder)
        $buildMode = if (-not $thenPublish) { '已有产物' }
            elseif ($ui.FileDelta.IsChecked) { '文件差分' }
            elseif ($ui.QuickRelease.IsChecked) { '快速发布' }
            else { '全量基准' }
        $Action = if ($thenPublish) { 'Build' } else { 'Publish' }
    }
    if ($thenPublish -or $Action -in @('Publish', 'Draft')) {
        if (-not $thenPublish -and -not (Test-LocalPackage $folder $version)) {
            Write-ReleaseLog "版本 $version 的产物不完整，请先完成打包。"
            Update-Controls
            return
        }
        if ([Text.Encoding]::UTF8.GetByteCount($notes) -gt 16000) {
            Write-ReleaseLog '更新说明超过 16,000 字节，请缩短后再发布。'
            return
        }
        $credential = Read-AdminCredential $serverUrl $version ($Action -eq 'Draft') $buildMode
        if ($null -eq $credential) { return }
    }

    Start-ReleaseWorker $Action $serverUrl $version $folder $notes $credential $thenPublish
}

function Start-ReleaseWorker($Action, $serverUrl, $version, $folder, $notes, $credential, [bool]$thenPublish) {
    $messages = [System.Collections.Concurrent.ConcurrentQueue[object]]::new()
    $pipeline = [powershell]::Create()
    $workerCredential = if ($Action -ne 'Build') { $credential }
    [void]$pipeline.AddScript($worker.ToString()).AddArgument($Action).AddArgument($PSScriptRoot).AddArgument($serverUrl).
        AddArgument($version).AddArgument($folder).AddArgument($notes).AddArgument($workerCredential).AddArgument($messages).AddArgument([bool]$ui.QuickRelease.IsChecked).AddArgument([bool]$ui.FileDelta.IsChecked)
    try { $pending = $pipeline.BeginInvoke() }
    catch {
        $pipeline.Dispose()
        if ($null -ne $credential) { $credential.Password.Dispose() }
        Write-ReleaseLog "无法启动操作。$($_.Exception.Message)"
        return
    }
    $script:operation = @{
        Action = $Action
        ThenPublish = $thenPublish
        ServerUrl = $serverUrl
        Notes = $notes
        Version = $version
        Folder = $folder
        Pipeline = $pipeline
        Pending = $pending
        Messages = $messages
        Credential = $credential
    }
    $ui.OperationProgress.Value = 0
    $ui.OperationProgress.IsIndeterminate = $Action -eq 'Query'
    $ui.OperationProgress.Visibility = 'Visible'
    $ui.OperationPercent.Text = if ($Action -eq 'Query') { '' } else { '阶段进度 0%' }
    $ui.OperationStatus.Text = switch ($Action) {
        'Query' { '正在查询线上版本…' }
        'Build' { "正在打包 $version…" }
        'Publish' { "正在发布 $version…" }
        'Draft' { "正在登记 $version…" }
    }
    Write-ReleaseLog "$($ui.OperationStatus.Text) $serverUrl"
    Update-Controls
}

function Update-ReleaseMessages($Task) {
    $message = $null
    while ($Task.Messages.TryDequeue([ref]$message)) {
        if ($message -is [hashtable]) {
            $percent = [Math]::Max($ui.OperationProgress.Value, $message.Percent)
            $ui.OperationProgress.Value = $percent
            $ui.OperationPercent.Text = "阶段进度 $percent%"
            $ui.OperationStatus.Text = $message.Stage
        }
        else {
            Write-ReleaseLog $message
        }
    }
}

function Complete-ReleaseOperation {
    $task = $script:operation
    if ($null -eq $task) { return }
    $completed = $task.Pending.IsCompleted
    Update-ReleaseMessages $task
    if (-not $completed) { return }
    $continuePublish = $false
    try {
        $result = $task.Pipeline.EndInvoke($task.Pending)
        if ($task.Action -in @('Query', 'Publish', 'Draft') -and $result.Count -gt 0) {
            Set-OnlineRelease $result[0] ($task.Action -eq 'Query')
        }
        elseif ($task.Action -eq 'Publish') {
            Set-OnlineRelease @{ available = $true; version = $task.Version; setupUrl = '' }
        }
        $ui.OperationStatus.Text = switch ($task.Action) {
            'Query' { "线上版本 $($ui.OnlineVersion.Text)" }
            'Build' {
                if (-not (Test-LocalPackage $task.Folder $task.Version)) { throw '打包结束，但产物不完整。' }
                "已打包 $($task.Version)"
            }
            'Publish' { "已发布 $($task.Version)" }
            'Draft' { "已登记 $($task.Version)，请在后台确认发布" }
        }
        if ($task.Action -ne 'Query') {
            $ui.OperationProgress.Value = 100
            $ui.OperationPercent.Text = '阶段进度 100%'
        }
        Write-ReleaseLog $ui.OperationStatus.Text
        $continuePublish = $task.ThenPublish
    }
    catch {
        $registrationStarted = $task.Action -eq 'Publish' -and $ui.OperationProgress.Value -ge 96
        $ui.OperationStatus.Text = switch ($task.Action) {
            'Query' { '查询失败' }
            'Build' { '打包失败' }
            'Publish' { if ($registrationStarted) { '发布未确认' } else { '发布失败' } }
            'Draft' { '登记未确认，请查看后台版本列表' }
        }
        Write-ReleaseLog $_.Exception.GetBaseException().Message
        if ($registrationStarted) {
            Write-ReleaseLog '如在提交后断线，请先刷新线上版本，再决定是否重试。'
        }
    }
    finally {
        if ($task.Action -eq 'Query') {
            $ui.OperationProgress.IsIndeterminate = $false
            $ui.OperationProgress.Visibility = 'Collapsed'
        }
        $task.Pipeline.Dispose()
        $script:operation = $null
        if ($continuePublish) {
            Start-ReleaseWorker Publish $task.ServerUrl $task.Version $task.Folder $task.Notes $task.Credential $false
        }
        elseif ($null -ne $task.Credential) { $task.Credential.Password.Dispose() }
        if ($task.Action -in @('Build', 'Query')) { Update-PackedVersions }
        Update-Controls
    }
}

$ui.ServerUrl.Add_TextChanged({ Set-OnlineRelease $null })
$ui.ReleaseVersion.Add_TextChanged({ Update-Controls })
$ui.PackedVersions.Add_SelectionChanged({
    $version = $ui.PackedVersions.SelectedItem
    if ($version -and $version -ne $ui.ReleaseVersion.Text.Trim()) {
        $ui.ReleaseVersion.Text = $version
    }
})
$ui.RefreshVersion.Add_Click({ Start-ReleaseOperation Query })
$ui.BuildRelease.Add_Click({ Start-ReleaseOperation Build })
$ui.BuildAndPublish.Add_Click({ Start-ReleaseOperation BuildAndPublish })
$ui.PublishRelease.Add_Click({ Start-ReleaseOperation Publish })
$ui.DraftRelease.Add_Click({ Start-ReleaseOperation Draft })
$ui.CopySetupUrl.Add_Click({
    try {
        [System.Windows.Clipboard]::SetText($script:setupUrl)
        Write-ReleaseLog '已复制安装链接。'
    }
    catch { Write-ReleaseLog "无法复制安装链接。$($_.Exception.Message)" }
})
$ui.OpenReleaseFolder.Add_Click({
    $folder = Get-ReleaseFolder
    if (-not $folder -or -not (Test-Path -LiteralPath $folder -PathType Container)) { $folder = $releaseRoot }
    try { Invoke-Item -LiteralPath $folder }
    catch { Write-ReleaseLog "无法打开产物目录。$($_.Exception.Message)" }
})
$window.Add_Closing({
    param($sender, $eventArgs)
    if ($null -ne $script:operation) {
        $eventArgs.Cancel = $true
        Write-ReleaseLog '请等待当前操作完成，再关闭窗口。'
    }
})
$timer = [System.Windows.Threading.DispatcherTimer]::new()
$timer.Interval = [TimeSpan]::FromMilliseconds(150)
$timer.Add_Tick({ Complete-ReleaseOperation })
$window.Add_ContentRendered({ Start-ReleaseOperation Query })
Update-PackedVersions
Update-Controls
$timer.Start()
try { [void]$window.ShowDialog() }
finally { $timer.Stop() }
