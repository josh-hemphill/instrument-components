# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added in 0.4.0-alpha.5

- Verified oscilloscope polling, abort and pulse-width trigger operations in Rust, .NET, Workflows and OpenTAP. These add 11 variants to exhaustive Rust enums. See the [integration guide](docs/releases/0.4.0-alpha.5/INTEGRATION.md).

### Fixed in 0.4.0-alpha.5

- Set and verify GPIB framing in the VISA openers and report clear timeouts as timeouts.
- Count UTF-8 bytes for bounded replies in the .NET TestKit.

### Fixed

- Prepare post-alpha.1 corrections for strict SCPI block lengths, invalid C# ownership, retry-count saturation, ASCII catalog identity and retained checked-close outcomes. Published alpha.1 archives remain unchanged; delivery requires a new preview.
- Bound byte-session recovery drains, preserve async cancellation and require successful cleanup before retries. Add optional Rust/C# response payload limits and apply the existing 1 MiB policy in built-in VISA/bench message adapters.
- Derive package-feed, wheel and validation-harness identities from checked version declarations, with future-preview fixtures. Validate all five independent drivers and their static application against the corrected SDK producer.

### Added

- Document Keysight and Tektronix identity support and self-test exclusions in the [station health guide](docs-site/docs/identity-and-self-test.md).

Earlier step-count bullets below record implementation milestones. The current OpenTAP catalog contains **74 steps** across all eight instrument classes.

- Independently packaged driver SDK: eight typed instrument classes, optional SCPI interpreter, Rust/C# generator and development TestKit, with Windows/Linux x64 .NET 8/10 Native AOT gates. All five device families were published as `0.2.0-alpha.1` from immutable source tags; this branch contains later unpublished corrections. Physical hardware validation remains pending.
- Experimental vendor-neutral Rust/.NET driver contracts and sync/native-async/worker runtimes, shared matching/lifecycle scenarios, cancellation and thread-affine ownership checks, and an isolated synthetic-package Native AOT proof (see `docs/device-driver-sdk.md`). The facade now composes explicit driver factories and shared typed handles. All 47 identity hints plus USB and 83 operations have moved into five external driver packages; no old-constructor compatibility is promised.
- Contributor contract for HardwareTest / OpenTAP consumption (`docs/opentap-consumer.md`): session injection, OpenTAP pack with all eight instrument types, and explicit non-goals
- C# `IScpiIo` message session plus `InstrumentSession.FromIo` so a host can inject Write/Query without wrapping VISA as `ITransport`
- `QueryIdn` / `OutputOff` / `Reset` on all eight typed classes (`IInstrumentIdentity`, `IInstrumentShutdown`)
- OpenTAP pack `InstrumentComponents.OpenTap` with all eight instrument types, injected sessions, and pack-safe VisaAddress discovery
- Thin OpenTAP function steps that publish Phase I `Sample` / `Scalar` (and Identity) tables for every class
- Golden OpenTAP public-contract catalogs and real `.TapPlan` round-trips for all eight instruments and 17 function steps (no broker / VISA)
- Shared OpenTAP `InstrumentBoundStep<T>` with Editor validation, units, and formatted step names for all 17 function steps
- OpenTAP operation catalog (`spec/opentap-operations.json`) covering the shipped 17 steps as a stable TapPlan contract
- Shared OpenTAP sample-loop and optional-limit primitives so scalar steps apply inclusive limits consistently
- Generated OpenTAP DMM steps (AC/current/resistance, configure, INIT/FETC/READ/*TRG) from `spec/opentap-operations.json`
- Generated OpenTAP Base-capability steps for the remaining classes (PSU set/read/OVP, FGen duty/burst, scope timebase/trigger/run, switch `IsClosed`, counter gate/totalize, power-meter configure/initiate/fetch, spec-an center/span/RBW/trace/sweep)
- OpenTAP generated-step TapPlan setting round-trips and mixed-plan Phase I value coverage across all eight classes
- User-facing OpenTAP pack guide and `OpenTapMockPlan` example that executes typed steps on injected mock SCPI
- OpenTAP `.TapPackage` create/verify/install smoke on net9 (`CreateOpenTapPackage`, plugin + core DLLs, no VISA)
- Optional `IOpenTapScpiIoProvider` seam so OpenTAP `Open()` can obtain SCPI I/O without `AttachSession` (pack still never references VISA)
- Optional `InstrumentComponents.OpenTap.Visa` companion that registers a VISA `IOpenTapScpiIoProvider` without the main pack importing IVI
- OpenTAP VISA companion disposes the transport if SCPI session construction fails after the resource manager opens

### Changed

- Crate metadata (`homepage`, `documentation`) and rustdoc links use GitHub Pages at `josh-hemphill.github.io/instrument-components` so the next crates.io publish no longer lists `instrument-components-rs`
- Roadmap and OpenTAP consumer docs: Stream F is merged (#11); G/H are independent. The OpenTAP contract stays contributor planning in `docs/` (not in MkDocs yet).

### Fixed

- Dispose discovery sessions and failed owned constructions; clean up unsupported VISA session types and propagate cancellation.
- Preserve the first SCPI error-queue entry and prevent unsupported/timed-out completion waits from reporting success in Rust and C#.
- Offload and serialize C# async transport/opening calls; serialize complete queries and share health synchronization across catalog references.
- Attempt all configured/tracked PSU outputs during shutdown and report unknown physical channel counts explicitly; add OpenTAP Output Channels.
- Reject nonfinite OpenTAP scalar/sample/trace values and settings, publish DMM acquisition units from configured functions, and clean up failed reattachment.
- Validate capability reply shapes and additional PSU evidence; preserve fragmented block terminators and large mock replies in both languages.
- Correct SOCKET ports, recorder ownership, PSU parse errors, Rust VISA write timeout mapping, and typed VISA error classification.
- Fail explicitly for unsupported N6705 remote-sense ON/OFF instead of emitting an invalid fallback.
- Validate release tag/package/dependency agreement, make duplicate publication fail, serialize hardware suites, and correct package-facing links.
- Update xUnit test dependencies to remove legacy HTTP and regex vulnerability advisories.


- OpenTAP pack Release builds keep `CreateOpenTapPackage` off unless `-p:CreateOpenTapPackage=true` (OpenTAP's props otherwise run `tap` and need net9)
- Failed OpenTAP `Open()` disposes provider-created SCPI I/O so a retry does not reuse a stale VISA session
- Queries retry the write+read pair after a timed-out read, flushing stale data first
- Framed reads do not reconnect; query retry flushes first, then reconnects once
- C# zero-byte reads time out without a second failure record or reconnect
- `*OPC?` / `SYST:ERR?` probes cache support only for real OPC (`1`/`+1`) and SCPI error-queue (`code,message`) replies
- Framed reads treat a successful 0-byte `read` as timeout instead of spinning
- Rust async sessions restore I/O timeout if the query/flush future is dropped (cancel)
- `reconnect_on_failure` documents that VISA reconnect is unsupported; retry still runs
- Canonical GitHub and GitHub Pages URLs are `josh-hemphill/instrument-components` (not the misspelled `instrument-componenets-rs`)
- Docs and examples depend on `0.1` plus git/`latest` for unreleased async APIs, not a non-existent `0.2` crate
- Generated dialect and SCPI tables now match `cargo fmt` so CI's format check passes
- Discovery connect options now apply to sessions opened from the resulting catalog
- Reconnect diagnostics are recorded only when reconnect succeeds
- C# SCPI number parse/format is culture-invariant
- C# `ProbeSystErr` treats transport failure as unsupported
- C# `ResetOnConnect` issues `*CLS`/`*RST` like Rust
- C# VISA `SharedLock` fails closed (`Ivi.Visa` has no shared-lock access mode)
- C# `VisaTransport` disposes the underlying VISA session
- C# `VisaSessionOpener.Open` preserves `InstrumentUnsupportedException` for `SharedLock` (map access mode before the VISA open try)
- C# `SyncAsAsyncTransport` disposes the inner sync transport so async sessions close native VISA handles
- SCPI sessions restore I/O timeout after short probe/flush/query timeouts (ResetOnConnect no longer leaves a 500ms VISA timeout)
- C# async SCPI cleanup restores I/O timeout without the caller cancellation token, so a cancelled flush/query cannot leave a short VISA timeout
- C# I/O timeout restore is best-effort: it cannot fail `ResetOnConnect` session create or hide a successful probe/query

### Added

- Shared dual-native contracts under `spec/` (`scpi-vectors.json`, `classifier-cases.json`, `vendors/*.json`) loaded by Rust and C# tests
- Transcript fixtures now drive typed-class actions and assert measured values
- Golden DMM/PSU transcripts (`fixtures/dmm_dmm6500.json`, `fixtures/psu_n6705c.json`) plus Keithley DMM6500 and Keysight N6705C vendor dialects
- DMM6500 / N6705C dialect globs match live `*IDN?` shapes (`MODEL DMM6500`, Agilent N6705C)
- Self-hosted `Hardware smoke` workflow (`workflow_dispatch`) that measures DC voltage on one DMM via `INSTRUMENT_RESOURCE`
- Hardware smoke logs the resolved dialect id, asserts `keithley_dmm6500` for DMM6500 IDNs, and rejects overload-scale readings
- C# examples: `DmmMeasure`, `ManualTcpip`, `DiscoverAsync`
- Dual-native reliability plan (`docs/dual-native-plan.md`)
- Release workflow requires the .NET CI workflow before crates.io or NuGet publish
- Full async API behind `tokio` feature: `AsyncScpiSession`, `AsyncInstrumentSession`, `AsyncDiscovery`, `AsyncDeviceCatalog`, `AsyncDeviceRef`
- Async typed classes: `AsyncDmm`, `AsyncDcPowerSupply`, `AsyncFunctionGenerator`, `AsyncOscilloscope`, `AsyncSwitch`, `AsyncCounter`, `AsyncPowerMeter`, `AsyncSpectrumAnalyzer`
- Sync typed classes: `Oscilloscope`, `Switch`, `Counter`, `PowerMeter`, `SpectrumAnalyzer` (in addition to DMM / PSU / FGen)
- Class depth APIs: DMM AC/Ω/temp + INIT/FETC/READ/*TRG; PSU OVP/sense/channel count; scope trigger/measure; FGen duty/burst; switch path labels; counter gate/channel
- Dialect profiles + codegen (`tools/gen-dialects.ts`) for vendor SCPI variance including power meter and spectrum analyzer
- Curated model registry growth (≥40 models across classes) with PowerMeter / SpectrumAnalyzer hints
- Readonly capability probes for PowerMeter and SpectrumAnalyzer
- `VisaAsyncTransport` and `VisaAsyncSessionOpener` for async VISA I/O
- `MockTransport` async impl and `MockAsyncSessionOpener` for CI
- Shared SCPI protocol helpers (`scpi/protocol.rs`) used by sync and async sessions
- Shared TOML tables + codegen for SCPI commands and capability probes (Rust + C#)
- Examples: `mock_fixture_ci_async`, `discover_async`; C# examples under `dotnet/examples/`
- Async integration tests and CI tokio job coverage
- Docs: `docs/roadmap.md`, `docs/parity-checklist.md`, `docs/capability-matrix.md`, `docs/dotnet-getting-started.md`, `docs/visa-async-csharp.md`

### Changed

- Remaining catalog classes (DMM, PSU, FGen, oscilloscope, switch, counter) emit dialect-resolved SCPI, falling back to `scpi_commands` / `ScpiCommands` when the profile has no usable template
- Dialect codegen unescapes TOML `\"` so quoted SCPI (counter `channel_select`) matches the instrument string
- Dialect fallback ignores extra optional vars when required placeholders are filled; leftover `{ident}` on no-arg `try_command` falls back like C#
- Spectrum analyzer and power meter classes emit SCPI from the resolved dialect profile (Rigol DSA `:TRAC?` vs generic `:TRAC:DATA?`)
- Vendor dialect profiles are matched before catch-all `generic_*` rows; glob patterns like `*U20*` match a substring
- `tools/gen-dialects.ts` loads `spec/vendors/*.json` hardware dialects after CI TOML fixtures and before `generic_*`
- C# `InstrumentComponents.Visa` targets `net8.0` (Linux-capable builds via `IviFoundation.Visa`; runtime still needs a vendor VISA install)

## [0.1.0] - 2026-06-06

### Added

- `instrument-components` facade with `instrument` lib name for VISA instrument control
- `instrument-core`: `Transport`, `ScpiSession`, mock fixtures, layered classifier, diagnostics
- `instrument-visa`: NI-VISA / Keysight backend via visa-rs 0.7.0-alpha.1
- Auto-discovery for USB, GPIB, serial; manual TCPIP addresses
- Typed classes: `Dmm`, `DcPowerSupply`, `FunctionGenerator` (SI units)
- `ProbePolicy` for tiered capability probing during discovery
- `DeviceHealth` polling and `CommsObserver` push diagnostics
- Stable `DeviceId` for instrument replacement workflows
- Feature flags: `visa` (default), `tokio`, `cross-compile`, `record`
- Examples: discover, dmm_measure, mock_fixture_ci, assign_instruments
- Documentation in `docs/` and CONTRIBUTING guide

### Notes

- Depends on `visa-rs` 0.7.0-alpha.1 (pre-release)
- Async APIs shipped in Unreleased (enable `tokio`); originally noted as planned for a later minor

[0.1.0]: https://github.com/josh-hemphill/instrument-components/releases/tag/v0.1.0
