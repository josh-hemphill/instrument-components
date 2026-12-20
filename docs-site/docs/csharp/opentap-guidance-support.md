# OpenTAP extended operations and host integration

The published `0.4.0-alpha.3` OpenTAP plugin supplies typed steps for the neutral SDK operation catalog and retains existing step types, settings, defaults and Phase I tables. Each selected factory and transport determines which operations the endpoint supports. Physical instruments and installed commercial VISA providers still require bench validation. [Operation and guidance matrix](https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.3/spec/opentap-guidance-coverage.json)

## Compose and commission at the owning host

The provider-free TapPackage contains the plugin, facade, abstractions and runtime. It does not contain device implementations or a VISA provider. Applications explicitly register independently distributed factories and freeze model, module/slot/probe/firmware, physical endpoint and route policy. Factory selection, registration and resource discovery must not probe or reset hardware.

Existing host seams remain `OpenTapDevices.Provider : IOpenTapDeviceProvider` and `DeviceInstrument.AttachDevice(handle, ownsHandle:false)`. The optional VISA package adds `OpenTapGpibDeviceProvider` for hosts with actual IVI `IGpibSession` allocation. It reuses `GpibMessageConnector`, bounded raw END/EOI framing, status-byte access, addressed clear and a host-injected `BusCoordinator`. Create/register the physical boards once, then share that coordinator across provider and registry instances. The provider validates resolved native board/primary/secondary attributes before payload and rejects a second alias session for an already-owned physical device. Per-endpoint `OpenTapGpibEndpoint` records freeze the scheme/address, passive identity, text terminator, END policy, maximum body size and optional presentation data. Unknown endpoints and invalid policies are refused before acquisition. The existing `OpenTapVisaDeviceProvider` remains a text-oriented alternative; installing a package does not upgrade it to GPIB.

Prefer the timed opener overload so the host receives the requested acquisition timeout; the single-argument compatibility delegate owns its separate acquisition policy. Native allocation cannot be forcibly preempted. The host supplies the session opener, external factory delegate, immutable bindings and (when needed) a separately owned matching system-controller interface session. It must participate in all I/O ownership, including diagnostics and generic commands. The coordinator is process-local. A UI and worker process need one physical owner or explicit cross-process admission. The plugin does not migrate the application's broker or create that owner automatically.

`AttachNativeDevice(nativeHandle, ownsHandle:false)` is an additive seam for genuine native async backends. OpenTAP executes synchronously while the adapter passes `TapThread.Current.AbortToken` to the SDK's actual native method and waits for its real task. It does not turn blocking VISA into native async. The protected synchronous `RequireHandle()` extension seam remains; custom native-capable resource extensions use `RequireCatalogExecutor()` or `Execute(request)`; typed custom steps use `ExecuteForResult(request)` and pass its immutable `Context` to `TypedResults`. Worker-handle attachment is intentionally absent: abandoning a worker's waiting task is not evidence that its native work drained. An application worker may own sync or native handles.

The legacy protected `RequireHandle()` returns the raw host handle and bypasses plugin call tracking; custom extensions using it must arrange their own borrowed-handle drain. Prefer the catalog executor. Borrowed attachment drains calls made through that resource and leaves the handle with its actual owner. Owned attachment closes once after actual completion, using an uncanceled close. Close does not clear, reset, disable outputs or open relays.

## Select operations and logical routes

`SupportsOperation`, `GetSupportedOperations`, `CapabilitiesKnown`, `SelectedDriverId` and `GeneratedOperationCatalog.RequiredFor(stepType)` support passive UI gating. An unbound resource has unknown capabilities. Every shipped step checks its exact operation requirements; a composite checks all constituents before its first dispatch. Missing capabilities are distinct from invalid arguments or missing transport/commissioning prerequisites discovered by the driver.

The legacy `SafeShutdownStep` still performs Shutdown then Reset when both are available. It now refuses an incomplete capability set before any mutation. New `ShutdownStep` and `ResetStep` provide individual actions. Successive SDK calls in a composite or procedure are not one atomic transaction and do not imply rollback. The SDK lease covers each complete operation; applications must separately arbitrate procedures whose staged settings or acquisition epochs span several operations.

Routing steps accept bounded logical channel lists/ranges, such as `911,2001-2003,5007`, including `a:b` syntax. They expand to 1–1024 unique positive `uint` IDs before dispatch. Empty/duplicate/reversed/oversized/malformed lists are refused without payload. Physical `s911` tokens belong to the commissioned device mapping, not this logical parser. `RoutePreview` uses optional immutable `OpenTapDevicePresentation` route descriptions, labels them host declared, and identifies unreported physical routes. It never infers slots or probes from aliases. Hosts can attach this presentation before Open or provide it through passive `IOpenTapPresentationProvider.Describe`, which is also used before opening by the resource preview. Presentation is scoped to the address/selection and retired on close, failed open or handle replacement. `ChannelSelections.Preview(text, presentation, full:true)` expands all bounded 1024 routes for a host review dialog; the step property intentionally shows only the first 64.

Standalone generator waveform/frequency/Vpp/offset/output and spectrum marker actions no longer require a legacy composite. New enum/quantity steps include explicit amplitude units and programming error, pulse/ramp controls, conditioned counter inputs and gate intent, digital clock/count operations, DMM integration/bandwidth/arm, scope acquisition/coupling/holdoff/position and typed spectrum controls. New setup steps do not enable outputs implicitly; output activation is a separate action. Legacy FGen Vpp/output defaults remain unchanged for saved plans. Device-specific limits and unsupported modes stay in the selected external package.

## Qualified device workflow details

These are the current external drivers' commissioned behaviors. Generic steps keep neutral contracts and let the selected driver enforce its own limits.

| Device area | Plan sequence and interpretation |
|---|---|
| 53132 input/gate | Configure input level, slope, AC/DC coupling, attenuation ratio and 100 kHz LPF for CH1/CH2. Select input and set gate, then use the staged typed frequency/period steps. Gate intent remains local until measurement: the qualified grid is 10 µs increments from 1 ms through 99.99 ms, then 1 ms from 100 ms through 1000 s. TI is separately qualified CH1→CH2; reversed/common-input and CH3 conditioning are unavailable. |
| HP 3585B spectrum | Native input-range number is not an independent attenuation-in-dB setter. Use start/stop/RBW/video/reference/vertical/impedance setup and typed FetchSpectrum; this driver starts a fresh full sweep for FetchTrace. Single/Wait remain explicit actions. ManualPoint is a bounded point, not a manual full sweep. Tracking-offset acceptance is neither calibration completion nor tracking output control. 50/75 Ω are qualified; 1 MΩ requires established calibration. |
| TDS1002 acquisition | Commission the actual module and probes. Use acquisition mode, trigger setup, Single→WaitSingle→Capture. PeakDetect needs at least 5 µs/div in the qualified driver and returns an envelope. Holdoff set invalidates owned completion; holdoff read preserves it. Autoset's supplied settle time is not OPC completion. Internal trigger level requires the commissioned centered, noninverted channel source; EXT/EXT5 bounds differ. Legacy source/slope strings remain serialized tokens (`CH1`, `CH2`, `EXT`, `EXT5`; `RISE`, `FALL`) validated by the selected factory. |
| 34401A DMM | Configure explicit DC range/NPLC or AC autorange/minimum bandwidth, arm immediate then read/fetch typed quantities. Continuous arm is submitted no-store intent, not an observed sample stream; it requires qualified firmware/options. AbortAndReset is an explicit recovery mutation; a returned acknowledgement is not a physical bench check. |

For custom typed steps, retain the provenance captured for the same dispatch even if the resource subsequently closes:

```csharp
var request = new DmmReadRequest();
var execution = instrument.ExecuteForResult(request);
TypedResults.PublishQuantity(Results, "DmmRead", execution.Reply.IntoQuantity(),
    request: request, context: execution.Context);
```

Public typed publishers validate intrinsic values, reply kind/unit and supplied request/tolerance context before publishing. SDK-backed generated steps pass the same request and captured provenance. They never relabel a completed device A reply using a later device B binding. Direct attachment freezes the resource address and driver selection; editing either before Open requires the host to replace the attached handle before applying commissioning or opening. Multi-call custom steps use `CaptureExecutor(requiredOperations)` to preflight and pin one target; closing it makes subsequent calls fail rather than dispatching against a replacement. Identity completion writes only its captured fields object, so a closed or reopened resource cannot receive an older device identity. Resource lifecycle mutations serialize; callbacks from an active operation cannot change that lifecycle. A failed owned disposal is reported, retires that binding once, and permits an explicit host-approved fresh attachment; it does not establish that the physical bus is healthy.

## Consume the additive result schemas

New publishers snapshot and validate the complete record, then publish one versioned `ResultTable`. They preserve variable-length SDK records up to the SDK bounds. Tests include 2500 samples, 1250 envelope intervals and 1001 spectrum bins; these are representative device sizes, not universal parser restrictions.

| Table | Typed columns | Required interpretation |
|---|---|---|
| `InstrumentComponents.Waveform.v1` | `TimeSeconds`, `VoltageVolts` | Calibrated sample pairs; SDK representation is `Samples`. |
| `InstrumentComponents.Envelope.v1` | `IntervalStartSeconds`, `DurationSeconds`, `MinVoltageVolts`, `MaxVoltageVolts` | Each row is an interval containing two extrema. Their individual timestamps/order are not known. |
| `InstrumentComponents.Spectrum.v1` | `NominalFrequencyHz`, `AmplitudeDbm` | Read `Representation`: `PointSamples` and `PeakBins` are different. |
| `InstrumentComponents.Quantity.v1` | `Value`, `Unit`, `UnitSymbol`, `Status` | Actual SDK unit/status, including unknown and finite overload; invalid status fails the step. |
| `InstrumentComponents.Count.v1` | `Count` (`uint`) | Exact totalizer/count, without floating-point conversion. |
| `InstrumentComponents.Boolean.v1` | `Value` (`bool`) | Actual aggregate device result. |
| `InstrumentComponents.Amplitude.v1` | `ObservedValue`, `AmplitudeUnit` | Observed programmed setting in its explicit unit, not a measured electrical accuracy claim. |

Parameters include `SchemaVersion`, plugin-local `PublicationId`, `Operation`, `SelectedDriverId`, JSON `RequestedArguments`, and separate `HostDeclaredCommissioning`. Requested channel/gate/threshold/reset intent remains requested context. It must not be relabeled as observed metadata. The waveform SDK reply does not report a probe factor, provider acquisition ID, or distinguish Sample from Average; those fields are explicitly `Unreported`. Host claims remain separately sourced even if they describe a commissioned probe or requested acquisition mode. `PublicationId` does not prove freshness or a hardware epoch.

Spectrum parameters preserve start/stop, RBW, optional VBW/filter state, reference level, dB/div, representation, optional bin width and input/calibration impedances. Missing values are `Unreported`, not invented defaults. Amplitude programming preserves the actual unit plus requested value and accepted maximum programming error. Unit symbols include percent, NPLC and divisions. A typed DMM overload is machine readable and fails the verdict without a magnitude heuristic.

The original `PhaseIResults.Sample`, `Scalar` and `Identity` contracts and old ASCII trace steps stay unchanged. Use `OscilloscopeCaptureWaveformStep` and `SpectrumAnalyzerFetchSpectrumStep` for the new records. `SpectrumAnalyzerFetchTraceStep` remains the old ASCII publisher. `DmmReadQuantityStep`/`DmmFetchQuantityStep` add status-aware tables alongside the old steps. `CounterMeasureFrequencyQuantityStep`/`CounterMeasurePeriodQuantityStep` use the staged, no-argument SDK operations available on the qualified 53132; the distinct channel-shortcut steps require their own advertised operations. Applications must extend their result listener, view models and exports for these new table names, parameter sets and row representations.

## Optional single acquisition controls

`OscilloscopePollSingleStep` publishes one typed Boolean. False retains the pending
acquisition. True requires verified completion before guarded fetch.
`OscilloscopeAbortAcquisitionStep` requests verified stop and invalidation and
publishes no measurement. Both steps depend on a qualified procedural driver.
Preflight both capabilities along with Single and CaptureWaveform before arming
a bounded procedure. The individual steps do not schedule a poll loop or enforce
cross-step ownership. Use the owning bounded workflow for that policy. Keep
the existing WaitSingle step for blocking plans. A transport timeout is a fault.

## Cancellation and recovery

Sync calls check OpenTAP abort before and after the real call. A synchronous call already waiting inside a device/board queue or provider cannot be forcibly preempted and may still dispatch after the caller aborts. Its verified result is withheld after abort, and close waits for actual return. Use a true native backend when a queued per-plan cancellation must prevent traffic.

For native attachment, cancellation before SDK handle dispatch leaves the handle usable. Once a backend has been entered, token cancellation can conservatively require handle recovery even when the request was still waiting on the physical board and no payload was sent. The board ticket is removed and no result is published. The coordinator may remain physically unpoisoned while the handle requires recovery for its possible local state. The plugin does not clear that state, infer recovery from a bus snapshot or automatically reopen. Actual partial-I/O poison persists across close/reopen. These distinctions match the SDK contracts in both languages.

Per-device `DeviceClearStep`, `ClearStatusStep`, `ResetStep`, `AbortStep` and `AbortAndResetStep` have different scopes. The optional GPIB provider exposes `Snapshot`, `KnownEndpoints`, `CancelBus` and `AbortBusAsync` for host-owned administration. KnownEndpoints describes only this provider's commissioned endpoints, not every participant sharing the board. The host must use its complete board directory to describe affected devices and authorize a global action. Board actions require an explicit host authorization callback; default is refusal. CancelBus changes the board generation and rejects old work but does not fence new work or send IFC. AbortBusAsync delegates the coordinator's atomic fence/cancel/drain/IFC action. IFC requires the registered controller capability and may block beyond an I/O timeout; there is no hard-preemption promise. It does not replace per-device addressed recovery. Normal plan abort never invokes board cancellation automatically.

## Application cutover and acceptance

1. Pin the published SDK, drivers and OpenTAP packages to the same prerelease. Verify the selected TapPackage URL and SHA-256 alongside the dependency locks. OpenTAP is a JIT host; SDK Native AOT evidence does not make the plugin/app AOT compatible.
2. Establish the application's physical board owner and broker capabilities, then bind its composed handles/provider. Commission exact device options and logical routes. Keep raw and typed callers under the same ownership policy.
3. Replace custom SDK-to-step wrappers with the new plugin steps where semantics match; retain app-specific procedure arbitration and explicit output/system-clear policy. An OpenAll acknowledgement does not imply electrical isolation, especially for Form C COM–NC.
4. Add consumers for the new versioned tables. Keep existing saved plans and Phase I readers working; never force old ASCII/Scalar steps into new array semantics.
5. Execute exact command/value cases, direct and actual saved/reloaded plans, missing capabilities, typed malformed records, alias/board contention, blocked-call cancellation/close and exported results on the actual host versions. The verification matrix targets Windows/Linux x64 and .NET8/10 with OpenTAP9.32/9.35; only actual passing receipts establish support for a revision.
6. Commission a physical bench separately. Autoset caller settle is not OPC completion; counter TI routing, DMM no-store arm, fresh/stored spectrum behavior and Peak interval timing retain each driver's documented limits. No software test proves electrical safety, device behavior or EMI qualification.

For interval stop holdoff and unit-aware spectra, see [the migration guide](https://github.com/josh-hemphill/instrument-components/blob/latest/docs-site/docs/csharp/counter-spectrum-migration.md). Use the matching published SDK, driver and OpenTAP versions.

## Optional pulse-width trigger

The unreleased `OscilloscopeConfigurePulseWidthTriggerStep` requires a
procedural driver that explicitly supports this operation. Before programming,
check support for all steps on the opened resource. Configure in a clean
session with exclusive ownership, then arm Single and keep the same owner
through completion and capture or verified stop. The configuration step
selects Normal mode. Stop the plan or skip arming and capture unless the
configuration step passes. A failed configuration can leave the previous
trigger active. Existing edge trigger steps do not configure pulse width.

For a positive sync pulse longer than 10 ms on the first input select Channel1,
Positive, LongerThan and 0.010 s. Set the trigger level in volts for the
commissioned input. A maximum readback error of zero requires the exact
threshold. Allow a nonzero error only if the procedure can accept quantization.
The typed quantity table records the verified threshold in seconds and the
requested settings in `RequestedArguments`. Custom steps that use
`TypedResults.PublishQuantity` for this operation must supply the original
`OscilloscopeConfigurePulseWidthTriggerRequest` as `request`. The publisher
checks the readback against that request before emitting a table.
This setting cannot establish
that a pulse occurred. Qualify the instrument, record geometry and actual
trigger behavior separately before use.
