function Resolve-InnoSetupCompiler([string]$CompilerPath) {
    if (-not [string]::IsNullOrWhiteSpace($CompilerPath)) {
        if (Test-Path -LiteralPath $CompilerPath -PathType Leaf) {
            return [System.IO.Path]::GetFullPath($CompilerPath)
        }
        throw "ISCC.exe was not found at: $CompilerPath"
    }

    $command = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }

    $locations = @(
        [Environment]::GetFolderPath('ProgramFiles')
        [Environment]::GetFolderPath('ProgramFilesX86')
        (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs')
    )
    foreach ($location in $locations) {
        if ($location) {
            $candidate = Join-Path $location 'Inno Setup 6/ISCC.exe'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
        }
    }
}

function Get-TikTokInstallerIcon {
    Join-Path (Split-Path -Parent $PSScriptRoot) 'src/TikTokPublisher/TikTokPublisher.Desktop/Assets/tiktok-shortdrama-logo.ico'
}
