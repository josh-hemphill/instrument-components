# Local CI and PR workflow

This project uses a two-tier PR workflow (`staging` → `latest`) paired with a reproducible containerized local CI runner (`tools/local-ci.py`). The goal is to keep day-to-day iteration fast and low-cost while still running full cross-OS, multi-TFM, Native AOT, and rehearsal proofs before promoting changes to `latest` or cutting a release.

## Day-to-day development workflow

1. **Test locally in a container before pushing** using `python3 tools/local-ci.py`:
   - Linux OCI container (`podman` or `docker`) for Rust, Python/Node tooling, `.NET` 8/9/10, OpenTAP, `driver-sdk`, `instrument-mock`, `docs`, rehearsals, and vendor repos.
   - Windows KVM container (`ghcr.io/dockur/windows` via Podman/Docker on `/dev/kvm`) when you want local Windows MSVC / Native AOT / OpenTAP verification.
2. **Open iterative PRs targeting `staging`**:
   - PRs targeting `staging` run fast, path-filtered Ubuntu checks (~3–6 jobs in `instrument-components`, 1–3 jobs in vendor repositories) and automatically cancel superseded runs when you push follow-up commits.
   - Pushes to `staging` do not trigger redundant CI runs.
   - If you want an early full cross-OS run on a `staging` PR, add the `ci-full` label (or `ci-rehearsal` to run `stable-sdk` / `rehearsal` / `composition` matrices).
3. **Promote batched work with a PR from `staging` → `latest`**:
   - Any PR targeting `latest` automatically runs the full cross-OS (`ubuntu-latest`, `windows-latest`, `macos-latest`), `.NET 8/9/10`, Native AOT, OpenTAP guidance, rehearsal, and vendor bootstrap matrices without requiring labels.
   - `push` to `latest`, `workflow_dispatch`, and release tags (`workflow_call`) also run the full matrices so release qualification and cohort producer artifacts stay intact.

---

## Local Linux CI container

`containers/ci/Containerfile` builds an Ubuntu 24.04 OCI image pinning the Linux CI toolchains:

- Rust `stable` (`rustfmt`, `clippy`, `x86_64-pc-windows-gnu`), MSRV `1.85.0`, and VISA MSRV `1.93.0`
- .NET SDKs `8.0`, `9.0`, and `10.0`
- Node.js `26.x` and PowerShell `7.4` (`pwsh`)
- Python `3.12` with `jsonschema==4.26.0` and `mkdocs-material`
- `clang`, `lld`, `zlib1g-dev`, and `bubblewrap`

`tools/local-ci.py` auto-detects `podman` (including rootless SELinux hosts and git worktrees) or `docker` and stores Cargo, NuGet, and pip caches in a persistent volume (`instrument-components-ci-cache`) so repeat runs stay fast and leave host toolchains untouched.

```bash
# List all available suites and maintenance actions
python3 tools/local-ci.py --list

# Fast PR gate (Rust fmt/clippy/test/doc, tokio, cross-compile, tool tests, drift, .NET 8 mock & VISA Linux)
python3 tools/local-ci.py pr

# Individual CI suites
python3 tools/local-ci.py rust
python3 tools/local-ci.py dotnet
python3 tools/local-ci.py driver-sdk                 # add --framework all or --full for net8.0 + net10.0
python3 tools/local-ci.py opentap                    # add --full for all 4 Linux net8/10 x TAP 9.32.2/9.35.0 cells
python3 tools/local-ci.py mock
python3 tools/local-ci.py docs
python3 tools/local-ci.py mutation
python3 tools/local-ci.py rehearsal
python3 tools/local-ci.py stable-sdk

# Run checks against an external vendor driver repository
python3 tools/local-ci.py vendor --vendor-repo ../instrument-components-keysight
python3 tools/local-ci.py vendor --vendor-repo ../instrument-components-keysight --sdk-source

# Interactive shell and maintenance
python3 tools/local-ci.py shell
python3 tools/local-ci.py build-image --no-cache
python3 tools/local-ci.py clean-cache
```

!!! note "Git worktree support"
    When `tools/local-ci.py` is run from a Git worktree, it automatically detects the parent `.git` common directory and bind-mounts it read-only inside the container so `git diff --exit-code` and `git ls-files` work identically to a full clone.

---

## Local Windows CI container (`ghcr.io/dockur/windows`)

On Linux hosts with `/dev/kvm`, `tools/local-ci.py` can run Windows CI suites inside a dedicated `ghcr.io/dockur/windows:latest` Podman/Docker KVM container using non-conflicting localhost ports (`2222` SSH, `8007` web console, `3390` RDP) and its own persistent storage volume (`instrument-components-ci-windows-storage`):

```bash
# Start the Windows VM container (first boot provisions MSVC, Rust, .NET 8/9/10, Python 3.12, Node 26, OpenSSH via /oem)
python3 tools/local-ci.py win-up

# Check container state
python3 tools/local-ci.py win-status

# Run Windows suites over SSH against the read-only /data repo share (mirrored to local NTFS inside the VM)
python3 tools/local-ci.py --target windows pr
python3 tools/local-ci.py --target windows rust
python3 tools/local-ci.py --target windows dotnet
python3 tools/local-ci.py --target windows driver-sdk --framework net8.0
python3 tools/local-ci.py --target windows opentap --full
python3 tools/local-ci.py --target windows mock
python3 tools/local-ci.py --target windows rehearsal
python3 tools/local-ci.py --target windows shell

# Stop and remove the container while keeping the persistent VM storage volume
python3 tools/local-ci.py win-down
```

To target an existing Windows VM or container with OpenSSH enabled instead of launching a new one, pass `--win-host`, `--win-port`, and `--win-user` (or set `LOCAL_CI_WINDOWS_HOST`, `LOCAL_CI_WINDOWS_SSH_PORT`, and `LOCAL_CI_WINDOWS_USER`).

---

## GitHub Actions PR matrix tiers

All PR-triggered workflows across `instrument-components` and the five vendor driver repositories (`keithley`, `keysight`, `rigol`, `siglent`, `tektronix`) cancel superseded in-progress PR runs automatically.

| Workflow | PR targeting `staging` | PR targeting `latest` (or `ci-full`) |
|---|---|---|
| `ci.yml` | 3 Ubuntu jobs (`test`, `cross-compile`, `tokio`); skipped on `docs/**` & `docs-site/**` | Full matrix (`driver-sdk`, Windows/macOS `test`, `package-core`, MSRV `1.85`/`1.93`, mutation controls) |
| `dotnet.yml` | Path-filtered; 3 Ubuntu jobs (`registry-drift`, `build-test`, `build-visa-linux`) | Adds `.NET 10` (Linux + Windows), `TapPackage` (`net9.0`/`net10.0`), Windows VISA |
| `opentap-guidance.yml` | Path-filtered; 1 Ubuntu smoke job (`net8` / TAP `9.35.0`) | Full 8-cell Linux/Windows × `net8`/`net10` × TAP `9.32.2`/`9.35.0` matrix |
| `instrument-mock.yml` | Path-filtered; 1 Ubuntu job | Adds `windows-latest` replay |
| `stable-sdk.yml` | Skipped (use `ci-full` or `ci-rehearsal` to opt in) | Full 23-job stable SDK rehearsal when matching paths changed |
| `rehearsal.yml` & `public-preview.yml` | Path-filtered; 1 Ubuntu `net8.0` smoke consumer | Full 4-cell Linux/Windows × `net8.0`/`net10.0` matrix |
| Vendor `ci.yml` (`keithley`, `keysight`, `rigol`, `siglent`, `tektronix`) | Fast Ubuntu `release-identity`, `acceptance`, and `msrv` jobs | Adds 4-cell `driver-package-bootstrap` matrix |
| `keysight/composition.yml` | Skipped (use `ci-full` or `ci-rehearsal` to opt in) | Full 4-cell all-five composition & bench matrix |
