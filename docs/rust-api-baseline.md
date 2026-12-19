# Published Rust API baseline and migration

**Review exhaustive matches on `instrument_api::catalog::Unit` before upgrading to
0.4.0-alpha.4.** The published API added two variants. An unchanged consumer
matching every alpha.3 variant fails with Rust error E0004 on alpha.4.

* `Dbv` represents an actual dBV reading. Compare thresholds and export data in
  the returned unit. Do not substitute dBm or convert without a calibration basis.
* `SpectrumLogAmplitude` describes a result dimension in the operation catalog.
  A marker quantity carries `Dbm` or `Dbv`. Reject unexpected units in code that
  requires an actual amplitude. Keep the legacy dBm trace path distinct.
  See the [HP 3585B commissioning rules](releases/0.4.0-alpha.4/INTEGRATION.md).

Update the SDK, facade and selected drivers together. Check direct imports and
facade reexports, including `instrument::prelude`. An unchanged facade signature
report can hide changes inside a reexported dependency.

## Published archive comparisons

The [checksum inventory](../spec/rust-api-baseline.json) covers 33 crates.io
archives from 15 packages. The audit compares alpha.3 to alpha.4 on the 0.4.0
line and alpha.1 to alpha.2 on the 0.1.0 helper line. Every row includes defaults
and every combination of the additional features listed. The audit leaves default
features enabled. These results are for Linux x86-64.

| Packages | Additional features | Comparisons | Observed public surface |
| --- | --- | ---: | --- |
| instrument-api | async | 2 | Both detect the two exhaustive enum additions |
| instrument-components, instrument-runtime, instrument-scpi, instrument-testkit | async | 8 | No direct API text change |
| instrument-core | async, record | 4 | No API text change |
| instrument-visa | cross-compile, driver-sdk, tokio | 8 | No API text change |
| instrument-driver-keithley, instrument-driver-keysight, instrument-driver-rigol, instrument-driver-siglent | async | 8 | No API text change. Keysight marker behavior still changed |
| instrument-driver-tektronix | async | 2 | Additive `afg` module for AFG3022B and AFG31022 |
| instrument-analysis | none | 1 | No API text change |
| instrument-io, instrument-workflows | async | 4 | No API text change |

Of 37 comparisons, 35 had no breaking diagnostic. Both failures concern the
same enum. The audit asks the checker to flag changes incompatible with a minor
update even across previews. This identifies migration work without inferring a
stable version number from the tool's suggested bump.

### Migrating from 0.1.1

Nine more comparisons cover the three crates with a previous stable release.
Five flagged breaking changes. They compare each release's defaults and only
feature switches available at both ends.

* **instrument-components** (one comparison). The old default included VISA.
  Remove the old facade features `visa`, `tokio`, `record` and `cross-compile`.
  Choose transports separately. Replace `DeviceCatalog::from_devices` and
  embedded classes with explicitly registered factories, host-supplied candidates
  and `DeviceCatalog::new`. Check the [Rust composition example](../docs-site/docs/getting-started.md#rust-composition).
* **instrument-core** (four comparisons). Replace `dialect`, `scpi_commands`,
  `InstrumentSession::dialect_for` and `AsyncInstrumentSession::dialect_for`
  usage with driver capabilities. Update
  `ConnectOptions` literals to supply `max_response_bytes` or use struct update
  syntax with `Default::default()`. The raw default of `None` leaves the payload
  unbounded. Set an explicit limit for bounded callers.
* **instrument-visa** (four comparisons). No breaking diagnostic with defaults,
  `tokio`, `cross-compile` or both. The Tokio reports show changed auto-trait
  bounds on `VisaAsyncTransport`. The new `driver-sdk` feature has no 0.1.1
  counterpart. Check provider behavior separately.

## Reproduce the audit

Use Python 3.12+, rustup with stable Cargo and nightly rustc/rustdoc, and a
native Linux x86-64 build environment. The recorded run used Cargo 1.100.1,
nightly 1.102.0 (781473635, 2026-12-17) and the tool versions below. Different
nightly JSON formats may require a matching compiler. The full run fetches and
builds published crates with their packaged lockfiles. The unit tests run offline.
No connected instrument or live VISA session is used.

```sh
python3 tools/test_rust_api_baseline.py -v
cargo +stable install --locked --root "$PWD/target/graduation-tools" \
  cargo-public-api@0.53.0 cargo-semver-checks@0.52.0
export PATH="$PWD/target/graduation-tools/bin:$PATH"
out="$(mktemp -d)/baseline"
python3 tools/rust_api_baseline.py "$out"
cat "$out/report.json"
```

Choose a fresh output path outside Cargo workspaces. The runner verifies each
archive before unpacking. It records tool versions, build logs, rustdoc JSON,
public API listings, separate tool diagnostics, unified diffs and semver logs.
The `consumer` directory
contains the unchanged exhaustive match and both compiler logs. The runner
requires a successful alpha.3 build and E0004 naming both new variants on alpha.4.

A zero exit means all 46 comparisons reproduced the expected diagnostic
categories. Inspect `findings` for breaks and `changed` for textual differences.
The runner checks the two exact added variant names. For the legacy comparisons,
it checks lint categories, so inspect the corresponding `.semver` and `.diff`
files for individual symbols. It fails on missing or extra categories, unexpected
tool exits or incomplete checks. Preserve the logs on failure.

## Check the public Marker Y contract

The [facade consumer](../crates/instrument/tests/marker_contract.rs) matches
every current unit exhaustively. Review its label table when the enum changes.
Marker Y metadata names a dimension. Only dBm and dBV are valid physical
units for this quantity. The consumer checks public reply validation directly.
Its synthetic executor validates before returning a reply, while the typed
methods forward requests and extract quantities. This does not exercise a
driver, runtime lease, transport or instrument.

Run from the repository root. The first pair uses workspace source. The second
pair uses the identical consumer outside the workspace with the published
facade. Check the temporary lockfile for registry sources and exact alpha.4
versions of the facade, API and runtime. Expect two passing tests per build
without async and three with async.

```sh
cargo +stable test --locked -p instrument-components --test marker_contract --no-default-features
cargo +stable test --locked -p instrument-components --test marker_contract --all-features

consumer="$(mktemp -d)"
mkdir "$consumer/tests"
cp crates/instrument/tests/marker_contract.rs "$consumer/tests/"
cat > "$consumer/Cargo.toml" <<'TOML'
[package]
name = "marker-consumer"
version = "0.0.0"
edition = "2021"
[features]
async = ["instrument/async"]
[dependencies]
instrument = { package = "instrument-components", version = "=0.4.0-alpha.4" }
tokio = { version = "1", features = ["rt", "macros"] }
TOML
cargo +stable test --manifest-path "$consumer/Cargo.toml" --no-default-features
cargo +stable test --manifest-path "$consumer/Cargo.toml" --locked --all-features
```

## Check strict TestKit replay

Run the [public connector scenarios](../crates/instrument-testkit/tests/replay.rs)
from the workspace root. The second command repeats the five synchronous
cases and adds five native async cases.

```sh
cargo +stable test --locked -p instrument-testkit --test replay --no-default-features
cargo +stable test --locked -p instrument-testkit --test replay --all-features
```

For a single-session replay, check each operation result, the event sequence,
one open and one close attempt, and `Script::assert_complete()`. A scripted
failure consumes a step. Even a failed close counts as an attempt, so completion
alone cannot establish successful cleanup. A wrong command or raw byte bound
leaves a violation even after the queue empties. An invalid text bound or zero
status deadline fails before consuming a step. Text limits count UTF-8 bytes.

These tests exercise in-memory Rust scripts only. They provide no evidence
about transport framing, hardware cleanup or cross-language equivalence.

### Compare bounded text with .NET TestKit

In this checkout, both TestKits count the UTF-8 bytes of a bounded reply.
For example, `Ω` fits two bytes. A one-byte limit consumes the query and
returns a parse error. Invalid limits fail before consuming the query.
The .NET implementation also rejects unpaired UTF-16 surrogates on bounded
reads. Raw and unbounded reads keep their existing behavior.

The published .NET TestKit 0.4.0-alpha.4 counts UTF-16 code units instead.
Use the source project to test the correction. The public event strings for
status reads still differ (`status:` in .NET and `status` in Rust). Compare
the operation separately from its event label.

From the repository root with the .NET 8 runtime available, run

```sh
dotnet test dotnet/tests/InstrumentComponents.Runtime.Tests -c Release --filter FullyQualifiedName~ScriptByteBoundsTests
cargo +stable test --locked -p instrument-testkit --test replay --all-features
```

These tests cover scripted replies only. They do not establish encoding
or framing behavior for a physical transport.

## Before stable publication

Proposed policy for the first stable minor line: keep internal versions aligned
and reserve breaking changes for the next minor. Treat the current exhaustive
enum as closed for compatible patches. Adding `#[non_exhaustive]` also breaks
existing matches and would require an explicit migration before freezing the API.

This historical run cannot qualify a new candidate. Compare the final packaged
candidate against these published inputs, review any reexports and manifest
feature changes, and run downstream consumers, MSRV, Windows and Linux checks.
The [post-alpha.4 GPIB changes](visa-session-framing.md) need their own provider
tests. Signature checks cannot establish wire behavior, physical qualification
or .NET parity.
