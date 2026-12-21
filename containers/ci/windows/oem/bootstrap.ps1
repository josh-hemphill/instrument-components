# First-boot provisioning script for the ghcr.io/dockur/windows local CI VM.
# Executed automatically by install.bat (mounted at /oem -> C:\OEM).
$ErrorActionPreference = 'Stop'

function Write-Step([string]$Message) {
    Write-Host "==> $Message"
}

Write-Step "Enabling OpenSSH Server"
Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0 | Out-Null
Start-Service sshd
Set-Service -Name sshd -StartupType Automatic
if (-not (Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server (sshd)' `
        -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null
}

$authorizedKeys = Join-Path $PSScriptRoot 'authorized_keys'
if (Test-Path $authorizedKeys) {
    Write-Step "Installing SSH authorized_keys for Administrators"
    $sshDir = 'C:\ProgramData\ssh'
    New-Item -ItemType Directory -Force -Path $sshDir | Out-Null
    $target = Join-Path $sshDir 'administrators_authorized_keys'
    Copy-Item -Force $authorizedKeys $target
    icacls $target /inheritance:r /grant "Administrators:F" /grant "SYSTEM:F" | Out-Null
}

Write-Step "Installing CI toolchains via winget"
$packages = @(
    'Git.Git',
    'Microsoft.PowerShell',
    'Python.Python.3.12',
    'OpenJS.NodeJS',
    'Microsoft.DotNet.SDK.8',
    'Microsoft.DotNet.SDK.9',
    'Microsoft.DotNet.SDK.10',
    'Rustlang.Rustup',
    'Microsoft.VisualStudio.2022.BuildTools'
)
foreach ($id in $packages) {
    Write-Host "Installing $id..."
    if ($id -eq 'Microsoft.VisualStudio.2022.BuildTools') {
        winget install --id $id --exact --silent --accept-package-agreements --accept-source-agreements `
            --override "--quiet --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
    } else {
        winget install --id $id --exact --silent --accept-package-agreements --accept-source-agreements
    }
}

# Refresh PATH for newly installed tools
$env:Path = [System.Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
            [System.Environment]::GetEnvironmentVariable('Path', 'User') + ';' +
            "$env:USERPROFILE\.cargo\bin"

Write-Step "Configuring Git safe.directory and Rust toolchains"
git config --system safe.directory '*'
rustup toolchain install stable --component rustfmt,clippy
rustup default stable

Write-Step "Installing Python CI packages"
python -m pip install --upgrade pip
python -m pip install jsonschema==4.26.0

Write-Step "Setting PowerShell as default OpenSSH shell"
$pwshCmd = Get-Command pwsh.exe -ErrorAction SilentlyContinue
$pwsh = if ($pwshCmd) { $pwshCmd.Source } else { 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' }
New-ItemProperty -Path 'HKLM:\SOFTWARE\OpenSSH' -Name DefaultShell -Value $pwsh -PropertyType String -Force | Out-Null
Restart-Service sshd

Set-Content -Path 'C:\ci-bootstrap-complete.txt' -Value (Get-Date -Format 'o')
Write-Step "Windows local CI bootstrap complete"
