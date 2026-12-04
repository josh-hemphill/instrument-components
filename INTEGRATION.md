# Instrument Components 0.4.0-alpha.2 application integration

This coordinated alpha follows 0.4.0-alpha.1 and includes the merged counter/spectrum corrections. Four other vendor implementations are unchanged; their exact SDK dependencies move with the cohort. This file is the release-specific application handoff; candidate/unpublished statements in the source README describe the source’s prepublication state. Consult COHORT.json alongside this guide for actual publication status, exact source/tag/workflow identities and registry/release archive digests. Do not treat a planned or partial inventory as released. `hardwareValidated` remains `false`.

## Install one coherent version

Use exact 0.4.0-alpha.2 versions for selected runtime packages and device implementations. Production core does not bundle device implementations; choose only the independent packages needed by your application, and register their factories at its build/composition root. TestKit and generator tooling are development dependencies.

```sh
cargo add 'instrument-components@=0.4.0-alpha.2'
cargo add 'instrument-driver-keysight@=0.4.0-alpha.2'
dotnet add package InstrumentComponents --version '[0.4.0-alpha.2]'
dotnet add package InstrumentComponents.Drivers.Keysight --version '[0.4.0-alpha.2]'
```

Replace/select the device package suffix with Keithley, Rigol, Siglent or Tektronix (Rust lowercase). Keysight also owns the qualified legacy HP families. Direct SDK integrations can select instrument-api/runtime/scpi and InstrumentComponents.Abstractions/Runtime/Scpi separately at the same exact version. The bracketed NuGet requirement is exact; retain it in PackageReference entries. Retain Cargo.lock, NuGet package locks and the release COHORT.json. Add .NET InstrumentComponents.Visa only in the owning transport application where required. For Rust standard VISA, retain the source manifest's documented MSRV/provider requirements (neutral SDK 1.85, standard VISA 1.93).

For a managed OpenTAP application:

```sh
dotnet add package InstrumentComponents.OpenTap --version '[0.4.0-alpha.2]'
# Optional host-owned GPIB/VISA integration:
dotnet add package InstrumentComponents.OpenTap.Visa --version '[0.4.0-alpha.2]'
```

The installable TapPackage is InstrumentComponents.OpenTap.0.4.0-alpha.2.TapPackage on the root release. It supplies plugin/facade/abstractions/runtime, not device implementations or a commercial VISA backend. The separately composed host still supplies factories/sessions/handles.

The generator wheel is instrument_driver_tools-0.4.0a2-py3-none-any.whl on the SDK release. Download its SHA256SUMS, verify its archive hash against COHORT.json and SHA256SUMS, then install the exact downloaded wheel with pip in a development environment. The wheel is distributed on GitHub, not claimed as a PyPI publication.

Download COHORT.json and COHORT.sha256 from this immutable handoff, the wheel and SHA256SUMS from the SDK release, and the TapPackage from the root release. In the directory containing those downloads, verify the ledger and wheel checksums:

```sh
sha256sum -c COHORT.sha256
sha256sum -c SHA256SUMS
python -m pip install ./instrument_driver_tools-0.4.0a2-py3-none-any.whl
```

Before installing the TapPackage, compare this command's SHA256 output with the matching `releaseAssets` entry in COHORT.json:

```sh
sha256sum ./InstrumentComponents.OpenTap.0.4.0-alpha.2.TapPackage
```

Then use the `tap` executable from the target OpenTAP installation:

```sh
tap package install ./InstrumentComponents.OpenTap.0.4.0-alpha.2.TapPackage
```

On Windows PowerShell, use `Get-FileHash` and compare COHORT.json with COHORT.sha256, the wheel with SHA256SUMS and COHORT.json, and the TapPackage with COHORT.json, before installing:

```powershell
Get-FileHash .\COHORT.json -Algorithm SHA256
Get-FileHash .\instrument_driver_tools-0.4.0a2-py3-none-any.whl -Algorithm SHA256
Get-FileHash .\InstrumentComponents.OpenTap.0.4.0-alpha.2.TapPackage -Algorithm SHA256
python -m pip install .\instrument_driver_tools-0.4.0a2-py3-none-any.whl
tap.exe package install .\InstrumentComponents.OpenTap.0.4.0-alpha.2.TapPackage
```


## Immutable source and distribution links

- SDK: https://github.com/josh-hemphill/instrument-components/releases/tag/driver-sdk-v0.4.0-alpha.2
- Root/OpenTAP: https://github.com/josh-hemphill/instrument-components/releases/tag/v0.4.0-alpha.2
- Each device: https://github.com/josh-hemphill/instrument-components-VENDOR/releases/tag/driver-v0.4.0-alpha.2 (replace VENDOR with lowercase selected vendor).
- Migration: https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/docs-site/docs/csharp/extended-capability-migration.md
- OpenTAP bindings/results/recovery: https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/docs-site/docs/csharp/opentap-guidance-support.md
- All current step/operation mappings: https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/spec/opentap-guidance-coverage.json

These source guide files may call the snapshot unpublished; this release handoff and verified COHORT.json state actual publication. Examples for 0.3 elsewhere remain historical. No claim that a matching version by itself proves artifact identity; use retained publisher/consumer receipts and hashes.

## Application ownership and migration

1. Inspect actual app baseline, runtime, dependency locks, custom wrappers, saved TapPlans and result exports. Static factory registration/commissioning stays outside the neutral SDK and must not probe/reset hardware.
2. Establish one physical session owner. Share one BusCoordinator across all connectors/providers/diagnostic traffic accessing the same physical board. Physical provider/board identities must be canonical; address aliases do not create independent boards. Coordination is process-local, so UI/worker processes need one broker owner or explicit cross-process admission. A whole SDK operation is serialized; a procedure spanning several SDK requests still needs application arbitration.
3. Use DeviceInstrument.AttachDevice(handle, ownsHandle:false), genuine-native AttachNativeDevice, or session-local OpenTapDevices.Provider/IOpenTapDeviceProvider. Choose host-owned OpenTapGpibDeviceProvider only with truthful END/EOI/status/addressed-clear capabilities and matching physical bindings. The text-only provider is not automatically upgraded by installing a package. Await real completion/drain before close/rebind/disposal.
4. Gate UI/steps by advertised exact operations plus commissioned model/modules/options/probes/firmware/routes and transport prerequisites. Unbound capabilities are unknown. Routing list/range input uses logical positive uint IDs, including high numeric IDs; physical s-prefixed routes come from the device mapping. Whole-chassis authorization is explicit. New setup steps do not enable outputs implicitly; legacy saved defaults remain retained.
5. Prefer shipped qualified OpenTAP steps where their semantics match the procedure. The plugin supplies 174 steps covering 164 SDK operation IDs, not every operation on every instrument. Existing 85 step types/settings/defaults/Phase I Sample/Scalar/Identity tables remain. Audit application-specific wrappers and saved/reloaded plans before replacing them.
6. Extend result listeners/viewmodels/plots/limits/exports for InstrumentComponents.Waveform.v1, Envelope.v1, Spectrum.v1, Spectrum.v2, Quantity.v1, Count.v1, Boolean.v1, Amplitude.v1. Preserve actual unit/status/representation/provenance. Peak waveform intervals are not timestamped extrema; spectrum peak bins are not point samples. Scope probe/acquisition fields not returned by the SDK remain Unreported. Keep host-declared commissioning/requested arguments separately sourced. Publication IDs do not establish hardware freshness.
7. Distinguish abort intent from actual native completion. Sync I/O cannot be forcibly preempted; a real native backend supports truthful queued cancellation. Do not replay uncertain writes or silently reopen poisoned handles. DeviceClear, ClearStatus, Reset, Abort, AbortAndReset, CancelBus and AbortBusAsync have distinct scopes. Normal plan abort never automatically invokes bus-wide action. Board-wide action needs explicit host authorization and complete affected-device inventory. OpenAll on Form C selects COM-NC; acknowledgement does not prove electrical isolation.
8. Exercise direct and actual saved/reloaded plans, exported results, missing capability/no-write refusals, same-board contention/aliases, independent-board progress, cancellation/close/rebind races and explicit recovery. Use package-only workers on Windows/Linux x64. SDK Native AOT tests target .NET 8 and .NET 10 on Windows/Linux x64. The exact released TapPackage passed installed consumption on .NET 8 with OpenTAP 9.32.2. Separate packages built from the same reviewed source passed installed tests on .NET 9 with OpenTAP 9.32.2, and .NET 10 with OpenTAP 9.32.2 and 9.35.0. Those separate builds do not establish execution of the released archive on every host. Validate your application's exact matrix separately.

## Device behavior to retain in the UI

- 34980A: qualified 34922A/34937A/34950A logical routing/backplane/batch/global-open/digital clock contracts; actual installed inventory/route map and whole-chassis scope are host-commissioned.
- 33210A/33220A: explicit Vpp/Vrms/dBm programming/readback and programming-error tolerance, pulse/ramp controls within each model's limits. Observed setting is not measured electrical accuracy.
- 53132A: ordinary CH1->CH2 TINT remains; SetTimeIntervalStopDelay stages a separate optional 1 ms–10 s stop-event holdoff, reapplied/read back after CONF:TINT. None restores immediate. This is neither the frequency/period gate nor the host transfer deadline. Do not advertise fine/event/external arms, reversed/common-input or unsupported CH3 conditioning.
- 34401A: explicit DC range/NPLC, AC autorange/bandwidth, finite typed reading/fetch and qualified immediate continuous no-store arm. Continuous arm is not a reading stream.
- HP 3585B: sweep-time programming and display-derived duration, explicit dBm/dBV reference programming and new unit-aware FetchSpectrum→Spectrum.v2. Old FetchTrace/Spectrum.v1 and MarkerY amplitudes remain dBm; MarkerX remains Hz. Inspect AmplitudeUnit for rendering/export/limits and retain dBV as voltage ratio, not power. Short precise readback mismatches are refused; long coarse observations do not prove exact stored duration. Native input-range numbers are not an independent attenuation-dB setting. Tracking-offset acceptance is not tracking output/calibration completion.
- TDS1002: actual commissioned communications module/probes, Sample/Average 2500 calibrated pairs, PeakDetect 1250 intervals at qualified timebases, Single/Wait/Capture, trigger/holdoff and Autoset caller settle. Caller settle is not OPC completion. CM/CMA/CMAX support is the qualified non-B model subset, not EMI qualification.

Additional HP 5334A/B, 3497A, 8920A/B, 8921A and other device support remains constrained by each independent driver's advertised operation and commissioned-option contracts; installing the package never qualifies an unadvertised model/mode.

## Evidence limits and application acceptance

The software preview is hardware-unvalidated. Public package consumption, generated Rust/C# sync/async parity, .NET Native AOT execution and managed OpenTAP install/plan/result tests establish software behavior only. Physical instruments, installed commercial VISA providers, electrical safety, original CM EMI and rendered-editor UI remain unvalidated. OpenTAP is a managed JIT host; SDK Native AOT proof does not make the plugin or wrapping UI Native AOT compatible.

Each wrapping application should deliver its own gap matrix, exact dependency/artifact manifest, ownership/commissioning integration, result-schema migration, executable acceptance receipts and separately planned bench evidence. Use the Council for substantial implementation areas and final application integration review.

## Counter/spectrum API cutover

Use the [versioned correction guide](https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/docs-site/docs/csharp/counter-spectrum-migration.md). OpenTAP keeps the old Fetch Spectrum step/v1 and adds a distinct Capture Unit-aware Spectrum step/v2 plus stop-delay and explicit reference-unit steps. Preserve schema/units when migrating saved plans and consumers. New malformed-metadata and exact sweep-boundary cases are part of 123 shared gap fixtures. These are synthetic software evidence, not a bench claim.
