#Requires -Version 7.2
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$temp = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) "release-test-$([guid]::NewGuid())"))
try {
    $dir = [IO.Directory]::CreateDirectory((Join-Path $temp.FullName 'packaging')).FullName
    foreach ($name in 'tiktok-release-tool.xaml','tiktok-installer-version.txt','tiktok-release-credentials.ps1') {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $dir
    }
    # Use actual WPF controls without showing the window. All workers use local fixtures.
    $code = [IO.File]::ReadAllText((Join-Path $root 'tiktok-release-tool.ps1'))
    $code = $code.Substring(0, $code.IndexOf('$timer.Start()')).Replace(
        '$release = Invoke-RestMethod -Uri "$ServerUrl/api/client-update/current?fileDelta=1" -TimeoutSec 15',
        '$release = @{available=$true;version=$Version;setupUrl="https://fixture.invalid/setup"}')
    if ($code.Contains('Invoke-RestMethod')) { throw 'Unexpected network request.' }
    $entry = Join-Path $dir 'tool.ps1'
    [IO.File]::WriteAllText($entry, $code)
    Set-Content -LiteralPath (Join-Path $dir 'build-tiktok-client-update.ps1') -Value @'
param($ServerUrl,$Version,$OnProgress,[switch]$Quick,[switch]$FileDelta)
if (!$FileDelta -or $Quick) { throw 'wrong packaging mode' }
if ($Version -eq '1.0.1') { throw 'mock failure' }
$folder = Join-Path (Split-Path -Parent $PSScriptRoot) "artifacts/client-updates/$Version"
[void][IO.Directory]::CreateDirectory($folder)
@{version=$Version} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $folder 'file-delta.json')
if ($Version -ne '1.0.2') { Set-Content -LiteralPath (Join-Path $folder 'file-delta.zip') -Value 'fixture' }
& $OnProgress 100 '打包完成'
'@
    Set-Content -LiteralPath (Join-Path $dir 'publish-tiktok-client-update.ps1') -Value @'
param($ServerUrl,$Version,$ReleaseDir,$Notes,$Credential,$OnProgress,[switch]$Draft)
if ($Draft -or $Notes -cne '更新内容' -or $ServerUrl -ne 'https://fixture.invalid' -or
    $Credential.UserName -ne 'editor' -or !$Credential.Password.Length) { throw 'wrong publish arguments' }
Add-Content -LiteralPath (Join-Path $PSScriptRoot 'published.txt') -Value $Version
if ($Version -eq '1.0.3' -and @(Get-Content (Join-Path $PSScriptRoot 'published.txt')).Count -eq 1) { throw 'mock upload failure' }
& $OnProgress 96 '登记线上版本'
'@
    . $entry
    $ui.ServerUrl.Text = 'https://fixture.invalid'
    $ui.ReleaseNotes.Text = '更新内容'
    Set-OnlineRelease @{available=$true;version='0.9.9';setupUrl='https://fixture.invalid/setup'}
    $ui.FileDelta.IsChecked = $true
    foreach ($width in 760,920) {
        $pane = $window.Content
        $pane.Measure([Windows.Size]::new($width - 16, 660))
        $pane.Arrange([Windows.Rect]::new(0,0,($width - 16),660))
        $buttonRight = $ui.BuildAndPublish.TranslatePoint([Windows.Point]::new($ui.BuildAndPublish.ActualWidth,0),$pane).X
        $statusLeft = $ui.LocalPackage.TranslatePoint([Windows.Point]::new(0,0),$pane).X
        if ($ui.BuildAndPublish.ActualWidth -lt 80 -or $buttonRight -gt $statusLeft) { throw "button overlap at $width" }
    }
    $script:confirmations = 0
    function Read-AdminCredential($ServerUrl, $Version, $Draft, $BuildMode) {
        $script:confirmations++
        if ($Version -eq '1.0.0') { return }
        if ($script:confirmations -eq 5 -and $BuildMode -ne '已有产物') { throw 'expected packaged retry' }
        if ($BuildMode -notin '文件差分','已有产物') { throw 'missing confirmation mode' }
        [pscredential]::new('editor', (ConvertTo-SecureString 'fixture' -AsPlainText -Force))
    }
    foreach ($ver in '1.0.0','1.0.1','1.0.2','1.0.3','1.0.3','1.0.4') {
        $ui.ReleaseVersion.Text = $ver
        if (!$ui.BuildAndPublish.IsEnabled) { throw "unexpected disabled button $ver" }
        $ui.BuildAndPublish.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while ($null -ne $script:operation) {
            if ($ui.BuildAndPublish.IsEnabled -or [DateTime]::UtcNow -gt $deadline) { throw 'busy state or timeout' }
            Start-Sleep -Milliseconds 20
            Complete-ReleaseOperation
        }
        if ($script:confirmations -eq 4 -and !$ui.PublishRelease.IsEnabled) { throw $ui.ReleaseLog.Text }
        if ($script:confirmations -eq 5 -and $ui.OperationStatus.Text -ne '已发布 1.0.3') { throw $ui.ReleaseLog.Text }
    }
    $published = Get-Content -LiteralPath (Join-Path $dir 'published.txt')
    if (($published -join ',') -ne '1.0.3,1.0.3,1.0.4' -or $script:confirmations -ne 6 -or
        $ui.BuildAndPublish.IsEnabled -or $ui.OperationStatus.Text -ne '已发布 1.0.4') { throw $ui.ReleaseLog.Text }
    $account = [Windows.Controls.TextBox]::new()
    $password = [Windows.Controls.PasswordBox]::new()
    $remember = [Windows.Controls.CheckBox]::new()
    $hint = [Windows.Controls.TextBlock]::new()
    $saved = [pscredential]::new('editor', (ConvertTo-SecureString 'fixture' -AsPlainText -Force))
    Initialize-ReleasePassword $account $password $remember $hint $saved
    if (!$remember.IsChecked -or $password.Password -cne 'fixture') { throw 'autofill failed' }
    $account.Text = 'other'
    if ($password.Password.Length) { throw 'password leaked to another account' }
    $account.Text = 'editor'
    if ($password.Password -cne 'fixture') { throw 'autofill after switch failed' }
    $password.Clear()
    $saved.Password.Dispose()
    'PASS: WPF button, cancellation, failed/incomplete builds, publish retry, successful release and password autofill.'
}
finally {
    $temp.Delete($true)
}
