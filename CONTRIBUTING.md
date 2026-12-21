# Contributing

Thank you for contributing to instrument-components.

Dual-native work (Rust + C#) follows [docs/dual-native-plan.md](docs/dual-native-plan.md). Shared TOML is the contract; do not land behavior in only one language.

## Development setup

Install Node.js 26.x for the TypeScript tooling (`.node-version`). Scripts run
directly with `node path/to/script.ts` using built-in, unflagged type stripping;
no npm install or build step is needed. Keep script syntax erasable (no enums or
parameter properties), and retain `.ts` extensions in relative imports. Run the
release validator tests with `node --test tools/validate-release_test.ts`. Rust
generators also require `rustfmt` on PATH.

```bash
git clone https://github.com/josh-hemphill/instrument-components.git
cd instrument-components
cargo test --workspace --no-default-features
```

## Project layout

| Crate | Path | Role |
|---|---|---|
| `instrument-components` | `crates/instrument` | Public facade (lib name: `instrument`) |
| `instrument-core` | `crates/instrument-core` | Transport, SCPI, mocks — no VISA |
| `instrument-visa` | `crates/instrument-visa` | visa-rs backend |

## Test matrix

| Command | When |
|---|---|
| `cargo test --workspace --no-default-features` | CI gate — mock path, no VISA |
| `cargo test -p instrument-core --features async` | Async SCPI + mock transport |
| `cargo test -p instrument-components --features tokio --no-default-features` | Async facade + catalog |
| `cargo test -p instrument-components --features visa -- --ignored` | Local hardware tests (discover + IDN + DMM smoke) |
| `INSTRUMENT_RESOURCE=... cargo test -p instrument-components --features visa --test hardware dmm_measure_voltage_dc_smoke -- --ignored --nocapture --exact` | Self-hosted DMM smoke (Rust) |
| `INSTRUMENT_RESOURCE=... dotnet test dotnet/tests/InstrumentComponents.Visa.Tests --filter "FullyQualifiedName~DmmMeasureVoltageDcSmoke"` | Self-hosted DMM smoke (C#) |
| `INSTRUMENT_RESOURCE=... dotnet test dotnet/tests/InstrumentComponents.OpenTap.Visa.Tests --filter "FullyQualifiedName~OpenTapVisaDmmMeasureVoltageDcSmoke"` | Self-hosted OpenTAP VISA companion smoke |
| `dotnet test dotnet/tests/InstrumentComponents.OpenTap.Visa.Tests --filter "Category!=Hardware"` | OpenTAP VISA companion (no instruments) |
| `cargo check -p instrument-components --features visa,tokio` | Async + VISA compiles |
| `cargo clippy -p instrument-core --features async -- -D warnings` | Async clippy |
| `cargo check -p instrument-visa --features cross-compile --target x86_64-pc-windows-gnu` | Cross-compile repr check |
| `dotnet test dotnet/tests/InstrumentComponents.Tests` | C# mock path |
| `dotnet test dotnet/tests/InstrumentComponents.Visa.Tests --filter "Category!=Hardware"` | C# VISA package (no instruments) |

CI does **not** link against VISA (no NI-VISA on GitHub-hosted runners). Hardware verification is local or the `Hardware smoke` workflow (`workflow_dispatch`, runner labels `self-hosted` + `visa`). The release workflow requires **both** the Rust `CI` and `.NET` workflows. Do not treat a green GitHub-hosted PR as hardware evidence.

## Local containerized CI

You can run the Linux CI suites locally inside a reproducible OCI container (Ubuntu 24.04 with Rust `stable`/`1.85.0`/`1.93.0`, .NET `8`/`9`/`10`, Node `26`, Python `3.12`, `pwsh`, `clang`, and `bubblewrap`) using either Podman or Docker:

```bash
python3 tools/local-ci.py --list
python3 tools/local-ci.py pr          # fast Rust + tools + drift + .NET 8 gate
python3 tools/local-ci.py rust        # full Linux ci.yml Rust + MSRV suite
python3 tools/local-ci.py dotnet      # full Linux dotnet.yml (.NET 8/9/10 + TapPackage)
python3 tools/local-ci.py driver-sdk  # Linux driver-sdk.yml Native AOT & canonical proofs
python3 tools/local-ci.py opentap     # Linux opentap-guidance.yml (add --full for all 4 cells)
python3 tools/local-ci.py mock        # Linux instrument-mock.yml
python3 tools/local-ci.py docs        # full docs.yml checks + mkdocs build --strict
python3 tools/local-ci.py vendor --vendor-repo ../instrument-components-keysight
python3 tools/local-ci.py shell       # interactive shell in the CI container
```

Cargo, NuGet, and pip caches are stored in a persistent container volume (`instrument-components-ci-cache`) so repeat runs stay fast and leave host toolchains untouched.

### Local Windows CI via `ghcr.io/dockur/windows` (KVM container)

On Linux hosts with `/dev/kvm`, you can also run the Windows CI suites locally inside a dedicated `ghcr.io/dockur/windows` Podman/Docker container VM (using ports `2222`/`8007`/`3390` so it does not collide with `WinApps` on `8006`/`3389`):

```bash
python3 tools/local-ci.py win-up                     # boots Windows VM & auto-provisions toolchain via /oem
python3 tools/local-ci.py win-status                 # inspect container state
python3 tools/local-ci.py --target windows pr        # run Windows Rust + tool checks over SSH
python3 tools/local-ci.py --target windows dotnet    # run Windows .NET 8 VISA + .NET 10 compat checks
python3 tools/local-ci.py --target windows driver-sdk --framework net8.0
python3 tools/local-ci.py --target windows opentap --full
python3 tools/local-ci.py --target windows mock
python3 tools/local-ci.py win-down                   # stop container (keeps persistent VM storage volume)
```

You can also target an existing Windows VM/container with OpenSSH enabled by passing `--win-host`, `--win-port`, and `--win-user`.

## PR CI tiers and `staging` → `latest` promotion

To avoid spending dozens of cross-OS runner jobs on every iterative pull request commit:

- **Development PRs targeting `staging`** run fast, path-filtered Ubuntu checks and automatically cancel superseded in-progress PR runs.
- **Promotion PRs targeting `latest`** (e.g., `staging` → `latest`), **`push` to `latest`**, **release tags (`workflow_call`)**, and **`workflow_dispatch`** automatically run the full cross-OS and package-proof matrices (`driver-sdk`, Windows/macOS `test` cells, MSRV, `procedure-mutation-controls`, `.NET 10` / `TapPackage` / Windows VISA, full OpenTAP guidance matrix, Windows `instrument-mock`, and full `rehearsal` / `public-preview` / `stable-sdk` matrices).
- You can still add the `ci-full` label (or `ci-rehearsal` for `stable-sdk` / `rehearsal`) to a PR targeting `staging` whenever you want an early full run before promotion.

## Code style

```bash
cargo fmt --all
cargo clippy --workspace --no-default-features -- -D warnings
```

## Adding instrument models

The new driver SDK migration uses external device repositories; see
[SDK guide](docs/device-driver-sdk.md) and [delivery/setup](docs/device-package-delivery.md).
All eight typed class contracts, profile schema and tests are shared across Rust/C#.
Regenerate typed SDK contracts from `spec/driver-operations.json` with
`instrument-driver contracts`; regenerate external profiles/scenarios with
`instrument-driver generate` / `generate-tests`. CI uses `--check` for drift.
Do not add device exceptions to the new SDK. The instructions below describe
the legacy data path retained until the external-package cutover.

Edit `crates/instrument-core/data/model_registry.toml`:

```toml
[[entry]]
manufacturer = "Keysight Technologies"
model = "34401A"
kinds = ["Dmm"]

[[usb_entry]]
vid = "0957"
pid = "0607"
manufacturer = "Keysight Technologies"
model = "34401A"
kinds = ["Dmm"]
```

Then regenerate the C# embed:

```bash
node dotnet/tools/gen-registry.ts
```

Registry entries are **hints only** — capability probes and `*IDN?` can override.

## Shared SCPI / probe tables

Shared TOML is the source of truth for generic commands and CI dialect fixtures. Hardware vendor dialects for DMM/PSU live under `spec/vendors/`. Never hand-edit generated files (`scpi_commands.rs`, `ScpiCommands.cs`, `dialect.rs`, `DialectRegistry.cs`, `probes.rs`, `CapabilityProbes.cs`, `model_registry.json`).

Edit TOML under `crates/instrument-core/data/`, then:

```bash
node tools/gen-shared-tables.ts
node tools/gen-dialects.ts
node dotnet/tools/gen-registry.ts
```

This regenerates Rust `probes.rs` / `scpi_commands.rs` / `dialect.rs` and C# `CapabilityProbes.cs` / `ScpiCommands.cs` / `DialectRegistry.cs`. Codegen runs `rustfmt` on the Rust outputs and fails if a `generic_*` dialect profile drifts from `scpi_commands.toml` (`spec/generic-scpi-map.json`). CI fails on drift.

Typed classes that have a dialect profile (spectrum analyzer, power meter) emit the resolved dialect command, not a hardcoded generic string.

## Golden vectors

New class methods that emit SCPI need a row in `spec/scpi-vectors.json` (exact command string) or a shared transcript under `fixtures/` that drives the typed class and asserts **values**. Classifier changes need a row in `spec/classifier-cases.json`. Both languages load the same files — see `spec/README.md`.

## Pull requests

- Include tests for behavior changes (mock path preferred).
- Keep diffs focused — no drive-by refactors.
- Update `CHANGELOG.md` under `[Unreleased]` for user-visible changes.

## Publishing (maintainers)

Publish order on crates.io:

1. `instrument-core`
2. `instrument-visa`
3. `instrument-components`

Set `CARGO_REGISTRY_TOKEN` and `NUGET_API_KEY` in GitHub repository secrets. Tag `v*` triggers the release workflow, which waits on Rust **and** .NET CI.

Pre-first-publish: `cargo publish -p instrument-core --dry-run --allow-dirty` validates packaging. Dependent crates require `instrument-core` on crates.io before their dry-run verify step succeeds.
