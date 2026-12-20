#!/usr/bin/env python3
"""Run instrument-components CI suites locally in a reproducible OCI container.

Works with both Podman (including rootless + SELinux) and Docker.
Uses a persistent named cache volume for Cargo, NuGet, and pip caches so
repeated local runs stay fast while keeping host toolchains untouched.
"""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys

DEFAULT_IMAGE = "localhost/instrument-components-ci:latest"
DEFAULT_CACHE_VOLUME = "instrument-components-ci-cache"
DEFAULT_WINDOWS_IMAGE = "ghcr.io/dockur/windows:latest"
DEFAULT_WINDOWS_CONTAINER = "instrument-components-ci-windows"
DEFAULT_WINDOWS_VOLUME = "instrument-components-ci-windows-storage"
DEFAULT_WINDOWS_SSH_PORT = 2222
DEFAULT_WINDOWS_WEB_PORT = 8007
DEFAULT_WINDOWS_RDP_PORT = 3390
DEFAULT_WINDOWS_USER = "Docker"
REPO_ROOT = Path(__file__).resolve().parent.parent
CONTAINERFILE = REPO_ROOT / "containers" / "ci" / "Containerfile"
WINDOWS_OEM_DIR = REPO_ROOT / "containers" / "ci" / "windows" / "oem"
WINDOWS_RUN_SCRIPT = REPO_ROOT / "containers" / "ci" / "windows" / "run-suite.ps1"
WINDOWS_SUITES = {"pr", "rust", "dotnet", "driver-sdk", "opentap", "mock", "rehearsal", "shell"}

SUITE_DESCRIPTIONS: dict[str, str] = {
    "pr": "Fast PR gate: Rust fmt/clippy/test/doc, tokio, cross-compile, tool tests, drift, .NET 8 mock & VISA Linux",
    "rust": "Full Linux ci.yml Rust + Python/Node tools + package-core + cross-compile + tokio + MSRV 1.85/1.93",
    "dotnet": "Full Linux dotnet.yml: registry-drift, .NET 8 mock, .NET 10 compat + smoke pack, TapPackage (net9/net10), VISA Linux",
    "driver-sdk": "Linux driver-sdk.yml: helper MSRV 1.85, codegen drift, SDK/helper tests, source VISA/AOT, package-only & canonical SDK",
    "opentap": "Linux opentap-guidance.yml: schema/step drift and OpenTAP plugin runtime tests (net8/net10 x TAP 9.32.2/9.35.0)",
    "mock": "Linux instrument-mock.yml: Rust tests, .NET 10 parity, release build and verify.py",
    "docs": "Full docs.yml: install docs check, model-inventory diff, qualification tests, mkdocs build --strict",
    "mutation": "ci.yml procedure-mutation-controls negative control suite",
    "rehearsal": "Linux rehearsal.yml: synthetic candidate produce + consume",
    "stable-sdk": "Linux stable-sdk.yml: producer, rust-workspace, managed-workspace, consumer",
    "vendor": "External vendor driver repo checks (requires --vendor-repo; optional --sdk-source for validate-sibling-source.py)",
    "shell": "Open an interactive bash shell inside the CI container",
}


def detect_engine(preferred: str | None = None) -> tuple[str, bool]:
    """Return (executable_name, is_podman)."""
    candidate = preferred or os.environ.get("CONTAINER_ENGINE")
    if candidate:
        path = shutil.which(candidate)
        if not path:
            raise SystemExit(f"Container engine '{candidate}' was not found on PATH.")
        return candidate, _is_podman(candidate)

    for name in ("podman", "docker"):
        if shutil.which(name):
            return name, _is_podman(name)
    raise SystemExit(
        "Neither 'podman' nor 'docker' was found on PATH. Install one or set CONTAINER_ENGINE."
    )


def _is_podman(executable: str) -> bool:
    if Path(executable).name == "podman":
        return True
    try:
        out = subprocess.check_output(
            [executable, "--version"], text=True, stderr=subprocess.STDOUT
        )
    except (OSError, subprocess.CalledProcessError):
        return False
    return "podman" in out.lower()


def image_exists(engine: str, image: str) -> bool:
    result = subprocess.run(
        [engine, "image", "inspect", image],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    return result.returncode == 0


def build_image(engine: str, image: str, no_cache: bool = False) -> None:
    cmd = [
        engine,
        "build",
        "-f",
        str(CONTAINERFILE),
        "-t",
        image,
    ]
    if no_cache:
        cmd.append("--no-cache")
    cmd.append(str(CONTAINERFILE.parent))
    print(f"+ {shlex.join(cmd)}", flush=True)
    subprocess.run(cmd, check=True)


def ensure_cache_volume(engine: str, volume: str) -> None:
    inspect = subprocess.run(
        [engine, "volume", "inspect", volume],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    if inspect.returncode != 0:
        subprocess.run([engine, "volume", "create", volume], check=True)


def detect_worktree_git_common_dir(repo_root: Path) -> Path | None:
    """If repo_root is a git worktree, return the parent .git common dir to mount."""
    dot_git = repo_root / ".git"
    if not dot_git.is_file():
        return None
    content = dot_git.read_text(encoding="utf-8").strip()
    if not content.startswith("gitdir:"):
        return None
    gitdir_raw = content.split(":", 1)[1].strip()
    gitdir = Path(gitdir_raw)
    if not gitdir.is_absolute():
        gitdir = (repo_root / gitdir).resolve()
    else:
        gitdir = gitdir.resolve()
    commondir_file = gitdir / "commondir"
    if commondir_file.is_file():
        common = (gitdir / commondir_file.read_text(encoding="utf-8").strip()).resolve()
        if common.is_dir():
            return common
    if gitdir.parent.name == "worktrees" and gitdir.parent.parent.is_dir():
        return gitdir.parent.parent.resolve()
    return gitdir if gitdir.is_dir() else None


def build_run_command(
    *,
    engine: str,
    is_podman: bool,
    image: str,
    cache_volume: str,
    repo_root: Path,
    command: list[str],
    interactive: bool = False,
    extra_mounts: list[tuple[Path, str, str]] | None = None,
    extra_env: dict[str, str] | None = None,
    enable_bwrap: bool = False,
) -> list[str]:
    cmd = [engine, "run", "--rm"]
    if interactive:
        cmd.extend(["-it"])
    if is_podman:
        cmd.extend(["--userns=keep-id", "--security-opt", "label=disable"])
        if enable_bwrap:
            cmd.extend(["--security-opt", "seccomp=unconfined"])
    else:
        if hasattr(os, "getuid"):
            cmd.extend(["--user", f"{os.getuid()}:{os.getgid()}"])
        if enable_bwrap:
            cmd.extend(["--security-opt", "seccomp=unconfined"])

    cmd.extend(["-v", f"{repo_root.resolve()}:/workspace"])
    cmd.extend(["-v", f"{cache_volume}:/cache"])
    seen_mounts: set[tuple[str, str]] = set()
    worktree_common = detect_worktree_git_common_dir(repo_root)
    if worktree_common is not None:
        key = (str(worktree_common), str(worktree_common))
        seen_mounts.add(key)
        cmd.extend(["-v", f"{worktree_common}:{worktree_common}:ro"])
    for host_path, container_path, mode in extra_mounts or []:
        resolved = host_path.resolve()
        mount_spec = f"{resolved}:{container_path}"
        if mode:
            mount_spec += f":{mode}"
        cmd.extend(["-v", mount_spec])
        extra_common = detect_worktree_git_common_dir(resolved)
        if extra_common is not None:
            key = (str(extra_common), str(extra_common))
            if key not in seen_mounts:
                seen_mounts.add(key)
                cmd.extend(["-v", f"{extra_common}:{extra_common}:ro"])

    env_map = {
        "CARGO_TARGET_DIR": "/cache/target",
        "RUNNER_TEMP": "/tmp/local-ci",
        "HOME": "/tmp/local-ci-home",
    }
    if extra_env:
        env_map.update(extra_env)
    for key, value in env_map.items():
        cmd.extend(["-e", f"{key}={value}"])

    cmd.extend(["-w", "/workspace", image])
    cmd.extend(command)
    return cmd


def build_windows_up_command(
    *,
    engine: str,
    is_podman: bool,
    image: str,
    container_name: str,
    storage_volume: str,
    repo_root: Path,
    oem_dir: Path,
    version: str = "11",
    ram_size: str = "8G",
    cpu_cores: str = "4",
    disk_size: str = "64G",
    ssh_port: int = DEFAULT_WINDOWS_SSH_PORT,
    web_port: int = DEFAULT_WINDOWS_WEB_PORT,
    rdp_port: int = DEFAULT_WINDOWS_RDP_PORT,
) -> list[str]:
    """Build command to launch a ghcr.io/dockur/windows KVM container."""
    cmd = [
        engine,
        "run",
        "-d",
        "--name",
        container_name,
        "--device=/dev/kvm",
        "--cap-add=NET_ADMIN",
        "-p",
        f"127.0.0.1:{ssh_port}:22",
        "-p",
        f"127.0.0.1:{web_port}:8006",
        "-p",
        f"127.0.0.1:{rdp_port}:3389/tcp",
        "-p",
        f"127.0.0.1:{rdp_port}:3389/udp",
        "-e",
        f"VERSION={version}",
        "-e",
        f"RAM_SIZE={ram_size}",
        "-e",
        f"CPU_CORES={cpu_cores}",
        "-e",
        f"DISK_SIZE={disk_size}",
        "-v",
        f"{storage_volume}:/storage",
        "-v",
        f"{repo_root.resolve()}:/data:ro",
        "-v",
        f"{oem_dir.resolve()}:/oem:ro",
    ]
    if is_podman:
        cmd.extend(["--security-opt", "label=disable"])
    cmd.append(image)
    return cmd


def build_windows_ssh_command(
    *,
    suite: str,
    host: str = "127.0.0.1",
    port: int = DEFAULT_WINDOWS_SSH_PORT,
    user: str = DEFAULT_WINDOWS_USER,
    framework: str = "net8.0",
    full: bool = False,
    ssh_identity: Path | None = None,
) -> list[str]:
    """Build SSH command targeting the dockur/windows container VM."""
    cmd = [
        "ssh",
        "-p",
        str(port),
        "-o",
        "StrictHostKeyChecking=no",
        "-o",
        "UserKnownHostsFile=/dev/null",
    ]
    if ssh_identity is not None:
        cmd.extend(["-i", str(ssh_identity)])
    target = f"{user}@{host}"
    if suite == "shell":
        cmd.append(target)
        return cmd

    ps_args = [
        "powershell.exe",
        "-NoProfile",
        "-ExecutionPolicy",
        "Bypass",
        "-File",
        r"\\host.lan\Data\containers\ci\windows\run-suite.ps1",
        "-Suite",
        suite,
        "-Framework",
        framework,
    ]
    if full:
        ps_args.append("-Full")
    cmd.extend([target, " ".join(ps_args)])
    return cmd


def stage_windows_oem(pubkey: Path | None) -> Path:
    """Create a staged OEM directory combining repo scripts and optional SSH pubkey."""
    stage = Path.home() / ".cache" / "instrument-components-ci" / "windows-oem"
    stage.mkdir(parents=True, exist_ok=True)
    for src in WINDOWS_OEM_DIR.iterdir():
        if src.is_file():
            shutil.copy2(src, stage / src.name)
    key_path = pubkey
    if key_path is None:
        for candidate in (
            Path.home() / ".ssh" / "id_ed25519.pub",
            Path.home() / ".ssh" / "id_rsa.pub",
        ):
            if candidate.is_file():
                key_path = candidate
                break
    dest_key = stage / "authorized_keys"
    if key_path is not None and key_path.is_file():
        shutil.copy2(key_path, dest_key)
    elif dest_key.exists():
        dest_key.unlink()
    return stage


def _bootstrap_prefix() -> str:
    return (
        "set -euo pipefail\n"
        "mkdir -p /cache/cargo /cache/nuget /cache/dotnet /cache/pip /cache/xdg /cache/target "
        "/tmp/local-ci /tmp/local-ci-home\n"
    )


def suite_script(
    suite: str,
    *,
    framework: str = "net8.0",
    full: bool = False,
    sdk_source: bool = False,
) -> str:
    prefix = _bootstrap_prefix()
    if suite == "pr":
        return prefix + """
echo "==> Rust format, clippy, unit tests, docs"
cargo fmt --all -- --check
cargo clippy --workspace --no-default-features -- -D warnings
cargo test --workspace --exclude instrument-visa --no-default-features
cargo check -p instrument-visa --features cross-compile --target x86_64-pc-windows-gnu
cargo check -p instrument-components --all-features
cargo check -p instrument-visa --features cross-compile,tokio
cargo clippy -p instrument-core --features async -- -D warnings
cargo test -p instrument-core --features async
cargo test -p instrument-components --all-features
RUSTDOCFLAGS="-D warnings" cargo doc --no-deps --workspace --no-default-features

echo "==> Python & Node tooling checks"
python tools/test-release-package.py
python tools/test-release-assets.py
python tools/test-recover-sdk-assets.py
python tools/test-root-package-metadata.py
python tools/test-qualification-logs.py
python tools/test-recover-root-release.py
python tools/test-packaging-metadata.py
python tools/test-managed-opentap-evidence.py
python tools/test-driver-cohort.py
python tools/test-device-cohort.py
python tools/device-extraction-index.py
python tools/test-device-extraction-extensions.py
python tools/test-local-ci.py
python -m unittest discover -s tools/publisher-setup -p 'test_*.py'
node --test tools/validate-release_test.ts

echo "==> Shared data & OpenTAP drift"
node tools/gen-shared-tables.ts
node tools/validate-opentap-operations.ts
node tools/gen-opentap-steps.ts
rustfmt crates/instrument-core/src/classifier/probes.rs
git diff --exit-code -- \
  spec/opentap-operations.json \
  spec/opentap-operations.schema.json \
  dotnet/src/InstrumentComponents.OpenTap/Steps/Generated/ \
  crates/instrument-core/src/classifier/probes.rs \
  dotnet/src/InstrumentComponents/Classifier/CapabilityProbes.cs

echo "==> .NET 8 mock build & tests + VISA Linux"
dotnet restore dotnet/InstrumentComponents.sln
dotnet build dotnet/InstrumentComponents.sln --no-restore -c Release
dotnet test dotnet/tests/InstrumentComponents.Tests/InstrumentComponents.Tests.csproj --no-build -c Release
dotnet test dotnet/tests/InstrumentComponents.Visa.Tests/InstrumentComponents.Visa.Tests.csproj --no-build -c Release --filter "Category!=Hardware"
dotnet test dotnet/tests/InstrumentComponents.OpenTap.Tests/InstrumentComponents.OpenTap.Tests.csproj --no-build -c Release
dotnet test dotnet/tests/InstrumentComponents.OpenTap.Visa.Tests/InstrumentComponents.OpenTap.Visa.Tests.csproj --no-build -c Release --filter "Category!=Hardware"
dotnet run --project dotnet/examples/OpenTapMockPlan/OpenTapMockPlan.csproj -c Release
dotnet run --project dotnet/examples/MockFixtureCi/MockFixtureCi.csproj -c Release
dotnet run --project dotnet/examples/MockFixtureCiAsync/MockFixtureCiAsync.csproj -c Release
"""

    if suite == "rust":
        return prefix + """
cargo fmt --all -- --check
cargo clippy --workspace --no-default-features -- -D warnings
cargo test --workspace --exclude instrument-visa --no-default-features
python tools/test-release-package.py
python tools/test-release-assets.py
python tools/test-recover-sdk-assets.py
python tools/test-root-package-metadata.py
python tools/test-qualification-logs.py
python tools/test-recover-root-release.py
python tools/test-packaging-metadata.py
python tools/test-managed-opentap-evidence.py
python tools/test-driver-cohort.py
python tools/test-device-cohort.py
python tools/device-extraction-index.py
python tools/test-device-extraction-extensions.py
python tools/test-local-ci.py
python -m unittest discover -s tools/publisher-setup -p 'test_*.py'
node --test tools/validate-release_test.ts
node tools/gen-shared-tables.ts
rustfmt crates/instrument-core/src/classifier/probes.rs
git diff --exit-code -- crates/instrument-core/src/classifier/probes.rs dotnet/src/InstrumentComponents/Classifier/CapabilityProbes.cs
RUSTDOCFLAGS="-D warnings" cargo doc --no-deps --workspace --no-default-features
cargo publish -p instrument-core --dry-run --allow-dirty
cargo check -p instrument-visa --features cross-compile --target x86_64-pc-windows-gnu
cargo check -p instrument-components --all-features
cargo check -p instrument-visa --features cross-compile,tokio
cargo clippy -p instrument-core --features async -- -D warnings
cargo test -p instrument-core --features async
cargo test -p instrument-components --all-features
cargo +1.93.0 check --workspace --all-features --locked
cargo +1.85.0 check -p instrument-api -p instrument-runtime -p instrument-scpi -p instrument-testkit -p instrument-components -p instrument-core --all-features --locked
"""

    if suite == "dotnet":
        return prefix + """
echo "==> Shared data drift check"
node tools/gen-shared-tables.ts
node tools/validate-opentap-operations.ts
node tools/gen-opentap-steps.ts
git diff --exit-code -- spec/opentap-operations.json spec/opentap-operations.schema.json dotnet/src/InstrumentComponents.OpenTap/Steps/Generated/
rustfmt crates/instrument-core/src/classifier/probes.rs
git diff --exit-code -- dotnet/src/InstrumentComponents/Classifier/CapabilityProbes.cs crates/instrument-core/src/classifier/probes.rs

echo "==> Build and test (mock)"
dotnet restore dotnet/InstrumentComponents.sln
dotnet build dotnet/InstrumentComponents.sln --no-restore -c Release
dotnet test dotnet/tests/InstrumentComponents.Tests/InstrumentComponents.Tests.csproj --no-build -c Release
dotnet test dotnet/tests/InstrumentComponents.Visa.Tests/InstrumentComponents.Visa.Tests.csproj --no-build -c Release --filter "Category!=Hardware"
dotnet test dotnet/tests/InstrumentComponents.OpenTap.Tests/InstrumentComponents.OpenTap.Tests.csproj --no-build -c Release
dotnet test dotnet/tests/InstrumentComponents.OpenTap.Visa.Tests/InstrumentComponents.OpenTap.Visa.Tests.csproj --no-build -c Release --filter "Category!=Hardware"
dotnet run --project dotnet/examples/OpenTapMockPlan/OpenTapMockPlan.csproj -c Release

echo "==> .NET 10 compatibility"
export DOTNET_ROLL_FORWARD=LatestMajor
for name in InstrumentComponents.Abstractions InstrumentComponents.Runtime InstrumentComponents.Scpi InstrumentComponents InstrumentComponents.Visa; do
  dotnet pack "dotnet/src/$name/$name.csproj" -c Release --no-build -o "$RUNNER_TEMP/net10-packages"
done
INSTRUMENT_COMPONENTS_PACKAGE_FEED="$RUNNER_TEMP/net10-packages" \
  dotnet restore dotnet/examples/PackageConsumerSmoke/PackageConsumerSmoke.csproj \
    --configfile dotnet/tools/package-consumer.NuGet.Config \
    --packages "$RUNNER_TEMP/net10-consumer-cache"
dotnet run --project dotnet/examples/PackageConsumerSmoke/PackageConsumerSmoke.csproj -c Release --no-restore

echo "==> OpenTAP package verification (net9.0 & net10.0)"
dotnet build dotnet/src/InstrumentComponents.OpenTap/InstrumentComponents.OpenTap.csproj -c Release -p:CreateOpenTapPackage=true
node tools/verify-opentap-package.ts
packages=(dotnet/src/InstrumentComponents.OpenTap/bin/Release/net8.0/*.TapPackage)
test "${#packages[@]}" -eq 1
python tools/validate-opentap-release.py --package "${packages[0]}" --runtime dotnet/src/InstrumentComponents.OpenTap/bin/Release/net8.0 --output "$RUNNER_TEMP/opentap-installed-9.0" --framework net9.0
python tools/validate-opentap-release.py --package "${packages[0]}" --runtime dotnet/src/InstrumentComponents.OpenTap/bin/Release/net8.0 --output "$RUNNER_TEMP/opentap-installed-10.0" --framework net10.0
python tools/validate-opentap-release.py --package "${packages[0]}" --runtime dotnet/src/InstrumentComponents.OpenTap/bin/Release/net8.0 --output "$RUNNER_TEMP/opentap-installed-10.0-host935" --framework net10.0 --host-opentap-version 9.35.0

echo "==> VISA Linux examples"
dotnet build dotnet/src/InstrumentComponents.Visa/InstrumentComponents.Visa.csproj -c Release
dotnet run --project dotnet/examples/MockFixtureCi/MockFixtureCi.csproj -c Release
dotnet run --project dotnet/examples/MockFixtureCiAsync/MockFixtureCiAsync.csproj -c Release
"""

    if suite == "driver-sdk":
        frameworks = "net8.0 net10.0" if full or framework == "all" else framework
        return prefix + f"""
echo "==> Helper Rust MSRV 1.85"
cargo +1.85.0 check --locked -p instrument-io -p instrument-analysis -p instrument-workflows -p instrument-testkit
cargo +1.85.0 check --locked -p instrument-io -p instrument-analysis -p instrument-workflows -p instrument-testkit --all-features

echo "==> Install driver-tools in ephemeral venv"
python -m venv --system-site-packages "$RUNNER_TEMP/tools-venv"
export PATH="$RUNNER_TEMP/tools-venv/bin:$PATH"
python -m pip install --no-deps ./tools/driver-tools

echo "==> Validate release metadata and deterministic generated contracts"
python tools/validate-sdk-release.py
python tools/validate-helpers-release.py
python tools/generate-helper-roles.py --check
python tools/generate-helper-numeric-oracle.py --check
python tools/generate-publication-policy.py --check
python tools/generate-unit-symbols.py --check
instrument-driver contracts --input spec/driver-operations.json --rust-output crates/instrument-api/src --dotnet-output dotnet/src/InstrumentComponents.Abstractions --check
instrument-driver generate --input validation/scpi/profiles.json --output-dir validation/scpi/generated --contract-major 1 --check
instrument-driver generate-tests --input spec/driver-scpi-cases.json --output-dir validation/scpi/generated --check
instrument-driver generate --input validation/scpi/choice-profiles.json --output-dir validation/scpi/choice-generated --contract-major 1 --module choice_profiles --namespace GeneratedChoice --check
instrument-driver generate-tests --input spec/driver-choice-cases.json --output-dir validation/scpi/choice-generated --module choice_cases --namespace GeneratedChoice --check
python -m unittest discover -s tools/driver-tools/tests
python tools/test-dotnet-cohort.py

echo "==> SDK and helper regression gates"
cargo fmt --all -- --check
cargo clippy -p instrument-api -p instrument-runtime -p instrument-scpi -p instrument-testkit -p instrument-io -p instrument-analysis -p instrument-workflows --all-features --all-targets -- -D warnings
cargo test -p instrument-api -p instrument-scpi -p instrument-runtime -p instrument-testkit -p instrument-io -p instrument-analysis -p instrument-workflows
cargo test -p instrument-api -p instrument-scpi -p instrument-runtime -p instrument-testkit -p instrument-io -p instrument-analysis -p instrument-workflows --all-features
cargo test --manifest-path validation/driver-sdk/rust-tests/Cargo.toml --features async
cargo test --manifest-path validation/scpi/rust-tests/Cargo.toml --features async
cargo clippy --manifest-path validation/scpi/rust-tests/Cargo.toml --all-features --all-targets -- -D warnings
dotnet test dotnet/tests/InstrumentComponents.Runtime.Tests -c Release

for fw in {frameworks}; do
  echo "==> Native & package-only proofs for $fw"
  dotnet test dotnet/tests/InstrumentComponents.Helpers.Tests -c Release --framework "$fw"
  python tools/validate-visa-driver-sdk.py --mode source --output "$RUNNER_TEMP/source-visa-$fw" --framework "$fw"
  python tools/validate-source-aot.py --artifacts "$RUNNER_TEMP/source-sdk-$fw" --framework "$fw"
  python tools/validate-driver-sdk.py --artifacts "$RUNNER_TEMP/sdk-$fw" --framework "$fw"
  python tools/validate-root-packages.py --sdk-proof "$RUNNER_TEMP/sdk-$fw" --output "$RUNNER_TEMP/sdk-$fw/root-packages" --framework "$fw"
done

if [ -d "$RUNNER_TEMP/sdk-net8.0" ]; then
  for fw in {frameworks}; do
    echo "==> Canonical SDK proof for $fw"
    python tools/validate-canonical-sdk.py --artifacts "$RUNNER_TEMP/sdk-net8.0" --output "$RUNNER_TEMP/canonical-$fw" --framework "$fw"
  done
fi
"""

    if suite == "opentap":
        if full:
            runtimes = "8 10"
            taps = "9.32.2 9.35.0"
        else:
            runtimes = "8" if framework == "net8.0" else "10"
            taps = "9.35.0"
        return prefix + f"""
echo "==> Validate OpenTAP schema, operations, and generated steps"
python tools/validate-opentap-schema.py
node tools/validate-opentap-operations.ts
python tools/test-opentap-guidance-manifest.py
node tools/gen-opentap-steps.ts
git diff --exit-code -- dotnet/src/InstrumentComponents.OpenTap/Steps/Generated

candidate="$(git rev-parse HEAD)"
for runtime in {runtimes}; do
  for tap in {taps}; do
    echo "==> OpenTAP plugin tests: net$runtime / TAP $tap"
    proof="$RUNNER_TEMP/opentap-guidance-net$runtime-tap$tap"
    mkdir -p "$proof"
    export INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR="$runtime"
    export INSTRUMENT_COMPONENTS_RUNTIME_RECEIPT="$proof/runtime.json"
    for part in OpenTap OpenTap.Visa; do
      dotnet test "dotnet/tests/InstrumentComponents.$part.Tests/InstrumentComponents.$part.Tests.csproj" \
        -c Release \
        --artifacts-path "/cache/opentap-guidance-build" \
        -p:OpenTapTestFramework="net$runtime.0" \
        -p:OpenTapSdkVersion="$tap" \
        --logger "trx;LogFileName=$part.trx" \
        --results-directory "$proof/results" 2>&1 | tee "$proof/$part.log"
    done
    python tools/record-opentap-guidance-proof.py \
      --output "$proof" \
      --framework "net$runtime.0" \
      --opentap-sdk "$tap" \
      --candidate "$candidate"
  done
done
"""

    if suite == "mock":
        return prefix + """
cd tools/instrument-mock
cargo +stable test --locked
dotnet run --project parity -c Release
cargo +stable build --locked --release
python verify.py "$CARGO_TARGET_DIR/release/instrument-mock"
"""

    if suite == "docs":
        return prefix + """
python tools/check_install_docs.py
python tools/test_check_install_docs.py
(
  cd validation/model-inventory
  cargo test --locked
  cargo run --quiet --locked > "$RUNNER_TEMP/model-inventory.md"
  diff -u ../../docs-site/docs/model-inventory.md "$RUNNER_TEMP/model-inventory.md"
)
python tools/test_model_qualification.py -v
(
  cd docs-site
  mkdocs build --strict -d "$RUNNER_TEMP/docs-site"
)
"""

    if suite == "mutation":
        return prefix + """
python tools/run-procedure-mutation-controls.py \
  --repository . \
  --plan validation/procedure-mutation-controls.json \
  --output "$RUNNER_TEMP/mutation-controls" \
  --target "$RUNNER_TEMP/mutation-target"
"""

    if suite == "rehearsal":
        frameworks = "net8.0 net10.0" if full or framework == "all" else framework
        return prefix + f"""
python validation/rehearsal/test_rehearsal.py -v
python validation/rehearsal/produce.py "$RUNNER_TEMP/rehearsal-build"
digest="$(sha256sum "$RUNNER_TEMP/rehearsal-build/candidate.tar.gz" | cut -d' ' -f1)"
for fw in {frameworks}; do
  echo "==> Rehearsal consume ($fw)"
  python validation/rehearsal/consume.py \
    "$RUNNER_TEMP/rehearsal-build/candidate.tar.gz" "$digest" \
    "$RUNNER_TEMP/rehearsal-$fw" "$fw"
done
"""

    if suite == "stable-sdk":
        frameworks = "net8.0 net10.0" if full or framework == "all" else framework
        return prefix + f"""
python validation/stable-sdk/test_rehearse.py -v
python validation/stable-sdk/test_root_packages.py -v
python validation/installed-driver/test_verify.py -v
python validation/installed-driver/test_stable.py -v
python validation/stable-sdk/rehearse.py produce "$RUNNER_TEMP/stable-sdk"
digest="$(cat "$RUNNER_TEMP/stable-sdk/digest")"
python validation/stable-sdk/test_rust_workspace.py -v
python validation/stable-sdk/rust_workspace.py "$RUNNER_TEMP/stable-sdk/feed/candidate.json" "$RUNNER_TEMP/stable-rust-workspace"
python validation/stable-sdk/test_managed_workspace.py -v
python validation/stable-sdk/managed_workspace.py "$RUNNER_TEMP/stable-sdk/feed/candidate.json" "$RUNNER_TEMP/stable-managed"
for fw in {frameworks}; do
  echo "==> Stable SDK consumer ($fw)"
  python validation/stable-sdk/rehearse.py consume "$RUNNER_TEMP/stable-consume-$fw" \
    --framework "$fw" \
    --feed "$RUNNER_TEMP/stable-sdk/feed" \
    --digest "$digest"
done
"""

    if suite == "vendor":
        if sdk_source:
            frameworks = "net8.0 net10.0" if full or framework == "all" else framework
            return prefix + f"""
for fw in {frameworks}; do
  echo "==> Sibling source SDK proof ($fw)"
  python /workspace/tools/validate-sibling-source.py \
    --framework "$fw" \
    --output "$RUNNER_TEMP/sibling-source-$fw" \
    --repository /vendor
done
"""
        return prefix + """
cd /vendor
echo "==> Vendor release-identity"
if [ -f validation/driver_release.py ]; then
  tag="$(python -c "import json, pathlib; print('driver-v' + json.loads(pathlib.Path('driver-package.json').read_text())['version'])")"
  python validation/driver_release.py --tag "$tag"
fi
if [ -f validation/test_driver_release.py ]; then
  python validation/test_driver_release.py -v
fi

echo "==> Vendor acceptance checks"
if [ -f spec/acceptance/compose.py ]; then
  python spec/acceptance/compose.py --check
fi
if [ -f spec/acceptance/build-afg-oracle.py ]; then
  python spec/acceptance/build-afg-oracle.py --check
fi
if [ -f spec/afg/check-audit.py ]; then
  python spec/afg/check-audit.py
fi
if [ -f spec/acceptance/reproduce-tds1002.py ]; then
  python spec/acceptance/reproduce-tds1002.py
fi
if [ -f spec/acceptance/trigger-boundaries.py ]; then
  python spec/acceptance/trigger-boundaries.py --check
fi
if [ -f validation/composition/test-qualification-logs.py ]; then
  python validation/composition/test-qualification-logs.py
fi
if [ -f validation/composition/test_staging_inputs.py ]; then
  python validation/composition/test_staging_inputs.py
fi

echo "==> Vendor Rust unit tests (stable + MSRV 1.85)"
cargo +stable test --lib
cargo +stable test --lib --all-features
cargo +1.85.0 test --lib
cargo +1.85.0 test --lib --all-features
"""

    raise ValueError(f"Unknown suite: {suite}")


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Run instrument-components CI suites locally inside an OCI container.",
    )
    parser.add_argument(
        "suite",
        nargs="?",
        choices=[
            "build-image",
            "clean-cache",
            "win-up",
            "win-down",
            "win-status",
            *SUITE_DESCRIPTIONS.keys(),
        ],
        help="Suite or action to run (use --list to inspect all suites).",
    )
    parser.add_argument(
        "--target",
        choices=["linux", "windows"],
        default="linux",
        help="Execution target: Linux OCI container (default) or dockur/windows container VM over SSH.",
    )
    parser.add_argument(
        "--win-image",
        default=os.environ.get("LOCAL_CI_WINDOWS_IMAGE", DEFAULT_WINDOWS_IMAGE),
        help=f"Windows KVM container image for win-up (default: {DEFAULT_WINDOWS_IMAGE}).",
    )
    parser.add_argument(
        "--win-container",
        default=os.environ.get("LOCAL_CI_WINDOWS_CONTAINER", DEFAULT_WINDOWS_CONTAINER),
        help=f"Windows container name (default: {DEFAULT_WINDOWS_CONTAINER}).",
    )
    parser.add_argument(
        "--win-volume",
        default=os.environ.get("LOCAL_CI_WINDOWS_VOLUME", DEFAULT_WINDOWS_VOLUME),
        help=f"Persistent storage volume for the Windows VM (default: {DEFAULT_WINDOWS_VOLUME}).",
    )
    parser.add_argument(
        "--win-version",
        default="11",
        help="dockur/windows VERSION value (default: 11).",
    )
    parser.add_argument("--win-ram", default="8G", help="Windows VM RAM_SIZE (default: 8G).")
    parser.add_argument("--win-cpus", default="4", help="Windows VM CPU_CORES (default: 4).")
    parser.add_argument("--win-disk", default="64G", help="Windows VM DISK_SIZE (default: 64G).")
    parser.add_argument(
        "--win-host",
        default=os.environ.get("LOCAL_CI_WINDOWS_HOST", "127.0.0.1"),
        help="SSH host for --target windows (default: 127.0.0.1).",
    )
    parser.add_argument(
        "--win-port",
        type=int,
        default=int(os.environ.get("LOCAL_CI_WINDOWS_SSH_PORT", str(DEFAULT_WINDOWS_SSH_PORT))),
        help=f"SSH port for --target windows / win-up (default: {DEFAULT_WINDOWS_SSH_PORT}).",
    )
    parser.add_argument(
        "--win-web-port",
        type=int,
        default=DEFAULT_WINDOWS_WEB_PORT,
        help=f"Web console port for win-up (default: {DEFAULT_WINDOWS_WEB_PORT}; avoids WinApps 8006).",
    )
    parser.add_argument(
        "--win-rdp-port",
        type=int,
        default=DEFAULT_WINDOWS_RDP_PORT,
        help=f"RDP port for win-up (default: {DEFAULT_WINDOWS_RDP_PORT}; avoids WinApps 3389).",
    )
    parser.add_argument(
        "--win-user",
        default=os.environ.get("LOCAL_CI_WINDOWS_USER", DEFAULT_WINDOWS_USER),
        help=f"SSH username for --target windows (default: {DEFAULT_WINDOWS_USER}).",
    )
    parser.add_argument(
        "--ssh-pubkey",
        type=Path,
        help="SSH public key to inject into /oem/authorized_keys during win-up.",
    )
    parser.add_argument(
        "--ssh-identity",
        type=Path,
        help="SSH private key passed to ssh -i for --target windows.",
    )
    parser.add_argument(
        "--list",
        action="store_true",
        help="List all available local CI suites and exit.",
    )
    parser.add_argument(
        "--engine",
        choices=["podman", "docker"],
        help="Container engine override (default: auto-detect podman then docker, or $CONTAINER_ENGINE).",
    )
    parser.add_argument(
        "--image",
        default=os.environ.get("LOCAL_CI_IMAGE", DEFAULT_IMAGE),
        help=f"OCI image tag to build/run (default: {DEFAULT_IMAGE}).",
    )
    parser.add_argument(
        "--cache-volume",
        default=os.environ.get("LOCAL_CI_CACHE_VOLUME", DEFAULT_CACHE_VOLUME),
        help=f"Named volume for Cargo/NuGet/pip caches (default: {DEFAULT_CACHE_VOLUME}).",
    )
    parser.add_argument(
        "--rebuild",
        action="store_true",
        help="Force rebuilding the CI container image before running the suite.",
    )
    parser.add_argument(
        "--no-cache",
        action="store_true",
        help="Pass --no-cache when building the CI container image.",
    )
    parser.add_argument(
        "--framework",
        choices=["net8.0", "net10.0", "all"],
        default="net8.0",
        help="Target .NET framework for matrix suites (default: net8.0).",
    )
    parser.add_argument(
        "--full",
        action="store_true",
        help="Run the full Linux matrix for the selected suite (all frameworks/TAP versions).",
    )
    parser.add_argument(
        "--vendor-repo",
        type=Path,
        help="Path to an external vendor driver repository (required for the 'vendor' suite).",
    )
    parser.add_argument(
        "--sdk-source",
        action="store_true",
        help="For 'vendor' suite: validate the vendor repo against local SDK source via tools/validate-sibling-source.py.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Print the container command and script without executing.",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    if args.list or not args.suite:
        print("Available local CI suites:")
        for name, desc in SUITE_DESCRIPTIONS.items():
            print(f"  {name:<12} {desc}")
        print("\nMaintenance & Windows container actions:")
        print("  build-image  Build or update the local Linux CI OCI image")
        print("  clean-cache  Remove the persistent Cargo/NuGet/pip cache volume")
        print("  win-up       Start dedicated ghcr.io/dockur/windows KVM container (ports 2222/8007/3390)")
        print("  win-down     Stop and remove the Windows CI container (keeps storage volume)")
        print("  win-status   Check Windows CI container and bootstrap status")
        print("\nTip: pass --target windows with pr, rust, dotnet, driver-sdk, opentap, mock, rehearsal, or shell.")
        return 0

    if args.suite in {"win-up", "win-down", "win-status"}:
        engine, is_podman = detect_engine(args.engine)
        if args.suite == "win-down":
            cmd = [engine, "rm", "-f", args.win_container]
            print(f"+ {shlex.join(cmd)}", flush=True)
            if not args.dry_run:
                subprocess.run(cmd, check=False)
            return 0
        if args.suite == "win-status":
            cmd = [
                engine,
                "ps",
                "-a",
                "--filter",
                f"name=^{args.win_container}$",
            ]
            print(f"+ {shlex.join(cmd)}", flush=True)
            if not args.dry_run:
                subprocess.run(cmd, check=False)
            return 0
        oem_dir = stage_windows_oem(args.ssh_pubkey) if not args.dry_run else WINDOWS_OEM_DIR
        cmd = build_windows_up_command(
            engine=engine,
            is_podman=is_podman,
            image=args.win_image,
            container_name=args.win_container,
            storage_volume=args.win_volume,
            repo_root=REPO_ROOT,
            oem_dir=oem_dir,
            version=args.win_version,
            ram_size=args.win_ram,
            cpu_cores=args.win_cpus,
            disk_size=args.win_disk,
            ssh_port=args.win_port,
            web_port=args.win_web_port,
            rdp_port=args.win_rdp_port,
        )
        print(f"+ {shlex.join(cmd)}", flush=True)
        if args.dry_run:
            return 0
        ensure_cache_volume(engine, args.win_volume)
        subprocess.run(cmd, check=True)
        print(
            f"Started {args.win_container}. Web console: http://127.0.0.1:{args.win_web_port} "
            f"| RDP: 127.0.0.1:{args.win_rdp_port} | SSH: {args.win_user}@127.0.0.1:{args.win_port}"
        )
        return 0

    if args.target == "windows":
        if args.suite not in WINDOWS_SUITES:
            raise SystemExit(
                f"Suite '{args.suite}' is not supported with --target windows. "
                f"Supported: {', '.join(sorted(WINDOWS_SUITES))}"
            )
        ssh_cmd = build_windows_ssh_command(
            suite=args.suite,
            host=args.win_host,
            port=args.win_port,
            user=args.win_user,
            framework=args.framework,
            full=args.full,
            ssh_identity=args.ssh_identity,
        )
        print(f"+ {shlex.join(ssh_cmd)}", flush=True)
        if args.dry_run:
            return 0
        return subprocess.run(ssh_cmd).returncode

    engine, is_podman = detect_engine(args.engine)

    if args.suite == "clean-cache":
        cmd = [engine, "volume", "rm", "-f", args.cache_volume]
        print(f"+ {shlex.join(cmd)}", flush=True)
        if not args.dry_run:
            subprocess.run(cmd, check=True)
        return 0

    if args.suite == "build-image":
        if args.dry_run:
            print(f"Would build {args.image} from {CONTAINERFILE} using {engine}")
            return 0
        build_image(engine, args.image, no_cache=args.no_cache)
        return 0

    extra_mounts: list[tuple[Path, str, str]] = []
    if args.suite == "vendor":
        if not args.vendor_repo:
            raise SystemExit("The 'vendor' suite requires --vendor-repo /path/to/driver-repo.")
        if not args.vendor_repo.is_dir():
            raise SystemExit(f"Vendor repository directory not found: {args.vendor_repo}")
        extra_mounts.append((args.vendor_repo, "/vendor", ""))

    if not args.dry_run:
        if args.rebuild or not image_exists(engine, args.image):
            build_image(engine, args.image, no_cache=args.no_cache)
        ensure_cache_volume(engine, args.cache_volume)

    if args.suite == "shell":
        run_cmd = build_run_command(
            engine=engine,
            is_podman=is_podman,
            image=args.image,
            cache_volume=args.cache_volume,
            repo_root=REPO_ROOT,
            command=["/bin/bash"],
            interactive=True,
            extra_mounts=extra_mounts,
            enable_bwrap=True,
        )
        print(f"+ {shlex.join(run_cmd)}", flush=True)
        if args.dry_run:
            return 0
        return subprocess.run(run_cmd).returncode

    script = suite_script(
        args.suite,
        framework=args.framework,
        full=args.full,
        sdk_source=args.sdk_source,
    )
    run_cmd = build_run_command(
        engine=engine,
        is_podman=is_podman,
        image=args.image,
        cache_volume=args.cache_volume,
        repo_root=REPO_ROOT,
        command=["/bin/bash", "-lc", script],
        interactive=False,
        extra_mounts=extra_mounts,
        enable_bwrap=args.suite in {"driver-sdk", "stable-sdk"},
    )
    if args.dry_run:
        print(f"+ {shlex.join(run_cmd[:-1])} <script>")
        print(script)
        return 0

    print(f"+ Running suite '{args.suite}' in {args.image} ({engine})", flush=True)
    return subprocess.run(run_cmd).returncode


if __name__ == "__main__":
    raise SystemExit(main())
