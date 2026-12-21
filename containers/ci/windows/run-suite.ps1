<#
.SYNOPSIS
Runs instrument-components Windows CI suites inside a dockur/windows container VM.
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('pr', 'rust', 'dotnet', 'driver-sdk', 'opentap', 'mock', 'rehearsal')]
    [string]$Suite,

    [ValidateSet('net8.0', 'net10.0', 'all')]
    [string]$Framework = 'net8.0',

    [switch]$Full,

    [string]$SharePath = '\\host.lan\Data',

    [string]$WorkRoot = 'C:\ci-work'
)

$ErrorActionPreference = 'Stop'

function Invoke-Checked([string]$Label, [scriptblock]$Block) {
    Write-Host "==> $Label"
    & $Block
    if ($LASTEXITCODE -ne 0) {
        throw "Step failed ($LASTEXITCODE): $Label"
    }
}

function Initialize-MsvcEnvironment {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) {
        throw "vswhere.exe not found; install Visual Studio Build Tools with VCTools workload."
    }
    $vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vsPath) {
        throw "MSVC C++ Build Tools installation not found."
    }
    $vcvars = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
    $envLines = cmd /c "`"$vcvars`" >nul && set"
    foreach ($line in $envLines) {
        if ($line -match '^([^=]+)=(.*)$') {
            [System.Environment]::SetEnvironmentVariable($matches[1], $matches[2], 'Process')
        }
    }
    $cl = (Get-Command cl.exe).Source
    $linker = Join-Path (Split-Path $cl) 'link.exe'
    if (-not (Test-Path $linker)) {
        throw "MSVC link.exe not found next to cl.exe."
    }
    $env:CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER = $linker
}

# Refresh PATH and configure persistent local NTFS caches
$env:Path = [System.Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
            [System.Environment]::GetEnvironmentVariable('Path', 'User') + ';' +
            "$env:USERPROFILE\.cargo\bin"
$env:CARGO_TARGET_DIR = Join-Path $WorkRoot 'cargo-target'
$env:DOTNET_NOLOGO = 'true'
$runnerTemp = Join-Path $WorkRoot "temp-$Suite"
if (Test-Path $runnerTemp) { Remove-Item -Recurse -Force $runnerTemp }
New-Item -ItemType Directory -Force -Path $runnerTemp | Out-Null
$env:RUNNER_TEMP = $runnerTemp

$repo = Join-Path $WorkRoot 'repo'
New-Item -ItemType Directory -Force -Path $repo | Out-Null

Write-Host "==> Mirroring $SharePath -> $repo"
robocopy $SharePath $repo /MIR /NFL /NDL /NJH /NJS /NC /NS /XD target bin obj .git .ruff_cache __pycache__ | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "robocopy failed with exit code $LASTEXITCODE"
}
$global:LASTEXITCODE = 0

Set-Location $repo

# Initialize disposable git repo if mirrored without .git so `git diff --exit-code` works
if (-not (Test-Path (Join-Path $repo '.git'))) {
    git init -q
    git config user.email 'local-ci@example.invalid'
    git config user.name 'Local CI'
    git add -A
    git commit -q -m 'local-ci snapshot'
}

$frameworks = if ($Full -or $Framework -eq 'all') { @('net8.0', 'net10.0') } else { @($Framework) }

switch ($Suite) {
    { $_ -in @('pr', 'rust') } {
        Invoke-Checked 'cargo fmt' { cargo fmt --all -- --check }
        Invoke-Checked 'cargo clippy' { cargo clippy --workspace --no-default-features -- -D warnings }
        Invoke-Checked 'cargo test' { cargo test --workspace --exclude instrument-visa --no-default-features }
        foreach ($script in @(
            'tools/test-release-package.py',
            'tools/test-release-assets.py',
            'tools/test-recover-sdk-assets.py',
            'tools/test-root-package-metadata.py',
            'tools/test-qualification-logs.py',
            'tools/test-recover-root-release.py',
            'tools/test-packaging-metadata.py',
            'tools/test-managed-opentap-evidence.py',
            'tools/test-driver-cohort.py',
            'tools/test-device-cohort.py',
            'tools/device-extraction-index.py',
            'tools/test-device-extraction-extensions.py',
            'tools/test-local-ci.py'
        )) {
            Invoke-Checked "python $script" { python $script }
        }
        Invoke-Checked 'publisher-setup tests' { python -m unittest discover -s tools/publisher-setup -p 'test_*.py' }
        Invoke-Checked 'validate-release_test.ts' { node --test tools/validate-release_test.ts }
        Invoke-Checked 'shared table drift' {
            node tools/gen-shared-tables.ts
            rustfmt crates/instrument-core/src/classifier/probes.rs
            git diff --exit-code -- crates/instrument-core/src/classifier/probes.rs dotnet/src/InstrumentComponents/Classifier/CapabilityProbes.cs
        }
        $env:RUSTDOCFLAGS = '-D warnings'
        Invoke-Checked 'cargo doc' { cargo doc --no-deps --workspace --no-default-features }
    }

    'dotnet' {
        Invoke-Checked 'Build VISA package (Windows / .NET 8)' {
            dotnet build dotnet/InstrumentComponents.sln -c Release
            dotnet test dotnet/tests/InstrumentComponents.Visa.Tests/InstrumentComponents.Visa.Tests.csproj -c Release --filter "Category!=Hardware" --no-build
            dotnet test dotnet/tests/InstrumentComponents.OpenTap.Visa.Tests/InstrumentComponents.OpenTap.Visa.Tests.csproj -c Release --filter "Category!=Hardware" --no-build
        }
        $env:DOTNET_ROLL_FORWARD = 'LatestMajor'
        Invoke-Checked '.NET 10 compatibility (Windows)' {
            dotnet build dotnet/InstrumentComponents.sln -c Release
            dotnet test dotnet/InstrumentComponents.sln -c Release --no-build --filter "Category!=Hardware"
            dotnet run --project dotnet/examples/OpenTapMockPlan/OpenTapMockPlan.csproj -c Release
            $feed = Join-Path $runnerTemp 'net10-packages'
            foreach ($name in @('InstrumentComponents.Abstractions', 'InstrumentComponents.Runtime', 'InstrumentComponents.Scpi', 'InstrumentComponents', 'InstrumentComponents.Visa')) {
                dotnet pack "dotnet/src/$name/$name.csproj" -c Release --no-build -o $feed
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            }
            $env:INSTRUMENT_COMPONENTS_PACKAGE_FEED = $feed
            dotnet restore dotnet/examples/PackageConsumerSmoke/PackageConsumerSmoke.csproj `
                --configfile dotnet/tools/package-consumer.NuGet.Config `
                --packages (Join-Path $runnerTemp 'net10-consumer-cache')
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            dotnet run --project dotnet/examples/PackageConsumerSmoke/PackageConsumerSmoke.csproj -c Release --no-restore
        }
    }

    'driver-sdk' {
        Initialize-MsvcEnvironment
        Invoke-Checked 'Install driver-tools' { python -m pip install --no-deps ./tools/driver-tools }
        Invoke-Checked 'SDK Rust & Runtime tests' {
            cargo fmt --all -- --check
            cargo test -p instrument-api -p instrument-scpi -p instrument-runtime -p instrument-testkit -p instrument-io -p instrument-analysis -p instrument-workflows --all-features
            dotnet test dotnet/tests/InstrumentComponents.Runtime.Tests -c Release
        }
        foreach ($fw in $frameworks) {
            Invoke-Checked "Driver SDK Windows proofs ($fw)" {
                dotnet test dotnet/tests/InstrumentComponents.Helpers.Tests -c Release --framework $fw
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                python tools/validate-visa-driver-sdk.py --mode source --output (Join-Path $runnerTemp "source-visa-$fw") --framework $fw
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                python tools/validate-source-aot.py --artifacts (Join-Path $runnerTemp "source-sdk-$fw") --framework $fw
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                python tools/validate-driver-sdk.py --artifacts (Join-Path $runnerTemp "sdk-$fw") --framework $fw
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                python tools/validate-root-packages.py --sdk-proof (Join-Path $runnerTemp "sdk-$fw") --output (Join-Path $runnerTemp "sdk-$fw/root-packages") --framework $fw
            }
        }
    }

    'opentap' {
        $runtimes = if ($Full) { @('8', '10') } elseif ($Framework -eq 'net10.0') { @('10') } else { @('8') }
        $taps = if ($Full) { @('9.32.2', '9.35.0') } else { @('9.35.0') }
        $candidate = (git rev-parse HEAD).Trim()
        Get-ChildItem dotnet -Recurse -Filter '*.csproj' | ForEach-Object {
            New-Item -ItemType Directory -Force (Join-Path $_.DirectoryName 'obj') | Out-Null
        }
        foreach ($runtime in $runtimes) {
            foreach ($tap in $taps) {
                Invoke-Checked "OpenTAP Windows net$runtime / TAP $tap" {
                    $proof = Join-Path $runnerTemp "opentap-net$runtime-tap$tap"
                    New-Item -ItemType Directory -Force $proof | Out-Null
                    $env:INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR = $runtime
                    $env:INSTRUMENT_COMPONENTS_RUNTIME_RECEIPT = Join-Path $proof 'runtime.json'
                    foreach ($part in @('OpenTap', 'OpenTap.Visa')) {
                        dotnet test "dotnet/tests/InstrumentComponents.$part.Tests/InstrumentComponents.$part.Tests.csproj" `
                            -c Release `
                            --artifacts-path (Join-Path $WorkRoot 'opentap-guidance-build') `
                            -p:OpenTapTestFramework="net$runtime.0" `
                            -p:OpenTapSdkVersion="$tap" `
                            --logger "trx;LogFileName=$part.trx" `
                            --results-directory (Join-Path $proof 'results')
                        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                    }
                    python tools/record-opentap-guidance-proof.py --output $proof --framework "net$runtime.0" --opentap-sdk $tap --candidate $candidate
                }
            }
        }
    }

    'mock' {
        Push-Location 'tools/instrument-mock'
        try {
            Invoke-Checked 'instrument-mock Windows replay' {
                cargo +stable test --locked
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                dotnet run --project parity -c Release
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                cargo +stable build --locked --release
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                python verify.py (Join-Path $env:CARGO_TARGET_DIR 'release\instrument-mock.exe')
            }
        } finally {
            Pop-Location
        }
    }

    'rehearsal' {
        Initialize-MsvcEnvironment
        Invoke-Checked 'rehearsal produce' { python validation/rehearsal/produce.py (Join-Path $runnerTemp 'build') }
        $bundle = Join-Path $runnerTemp 'build\candidate.tar.gz'
        $digest = (Get-FileHash -Algorithm SHA256 $bundle).Hash.ToLowerInvariant()
        foreach ($fw in $frameworks) {
            Invoke-Checked "rehearsal consume ($fw)" {
                python validation/rehearsal/consume.py $bundle $digest (Join-Path $runnerTemp "cell-$fw") $fw
            }
        }
    }
}

Write-Host "PASS Windows local CI suite: $Suite"
