#Requires -Version 7.2
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$releaseToolPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'tiktok-release-tool.ps1'
$tokens = $null
$parseErrors = $null
$script = [System.Management.Automation.Language.Parser]::ParseFile($releaseToolPath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) { throw ($parseErrors | Out-String) }
$assignment = $script.Find({
    param($node)
    $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -eq '$worker'
}, $false)
$workerExpression = $assignment.Right.Find({
    param($node)
    $node -is [System.Management.Automation.Language.ScriptBlockExpressionAst]
}, $false)
$worker = $workerExpression.ScriptBlock.GetScriptBlock().ToString()

$fixture = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) "tiktok-release-encoding-$([guid]::NewGuid())"))
$fixtureBuild = Join-Path $fixture.FullName 'build-tiktok-client-update.ps1'
$previousEncoding = [Console]::OutputEncoding
$previousDotnetUtf8 = $env:DOTNET_CLI_FORCE_UTF8_ENCODING
try {
    Set-Content -LiteralPath $fixtureBuild -Encoding utf8 -Value @'
param($ServerUrl, $Version, $OnProgress)
$emitNativeOutput = {
    $stdout = [Text.Encoding]::UTF8.GetBytes('warning CS0162: 检测到无法访问的代码' + [Environment]::NewLine)
    $stderr = [Text.Encoding]::UTF8.GetBytes('标准错误中的中文诊断' + [Environment]::NewLine)
    [Console]::OpenStandardOutput().Write($stdout, 0, $stdout.Length)
    [Console]::OpenStandardError().Write($stderr, 0, $stderr.Length)
}
$command = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($emitNativeOutput.ToString()))
& ([Environment]::ProcessPath) -NoProfile -NonInteractive -EncodedCommand $command
if ($LASTEXITCODE -ne 0) { throw '模拟构建失败' }
Write-Output ('DOTNET_CLI_FORCE_UTF8_ENCODING=' + $env:DOTNET_CLI_FORCE_UTF8_ENCODING)
if ($Version -eq '1.0.1') { throw '模拟构建失败' }
'@

    $run = {
        param($Worker, $Fixture, $Version, $Messages)
        function Get-Command {
            [CmdletBinding()]
            param([string]$Name, [string]$CommandType)
            if ($Name -eq 'vpk') { return 'fixture vpk' }
            throw "Unexpected dependency lookup: $Name"
        }
        & ([scriptblock]::Create($Worker)) 'Build' $Fixture 'https://fixture.invalid' $Version '' '' $null $Messages
    }

    [Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
    [Console]::OutputEncoding = [Text.Encoding]::GetEncoding(936)
    $env:DOTNET_CLI_FORCE_UTF8_ENCODING = '0'
    foreach ($version in '1.0.0', '1.0.1') {
        $messages = [System.Collections.Concurrent.ConcurrentQueue[object]]::new()
        $pipeline = [powershell]::Create()
        try {
            [void]$pipeline.AddScript($run.ToString()).AddArgument($worker).AddArgument($fixture.FullName).
                AddArgument($version).AddArgument($messages)
            [void]$pipeline.EndInvoke($pipeline.BeginInvoke())
            if ($version -eq '1.0.1') { throw 'Expected the build fixture to fail.' }
        }
        catch {
            if ($version -ne '1.0.1' -or $_.Exception.GetBaseException().Message -ne '模拟构建失败') { throw }
        }
        finally { $pipeline.Dispose() }

        foreach ($expected in @('warning CS0162: 检测到无法访问的代码', '标准错误中的中文诊断', 'DOTNET_CLI_FORCE_UTF8_ENCODING=1')) {
            if ($messages.ToArray() -cnotcontains $expected) {
                throw "Missing expected message '$expected'. Observed: $($messages.ToArray() -join ' | ')"
            }
        }
        if ([Console]::OutputEncoding.CodePage -ne 936 -or $env:DOTNET_CLI_FORCE_UTF8_ENCODING -cne '0') {
            throw 'The build did not restore the previous encoding settings.'
        }
    }
    Write-Output 'PASS: Chinese stdout and stderr survive packaging, and encoding is restored on success and failure.'
}
finally {
    [Console]::OutputEncoding = $previousEncoding
    $env:DOTNET_CLI_FORCE_UTF8_ENCODING = $previousDotnetUtf8
    [IO.File]::Delete($fixtureBuild)
    $fixture.Delete()
}
