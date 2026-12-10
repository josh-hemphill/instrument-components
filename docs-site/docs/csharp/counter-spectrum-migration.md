# Counter arming and spectrum units

The published `0.4.0-alpha.3` SDK, Keysight driver and OpenTAP packages include these counter and spectrum changes. The changes first shipped in `0.4.0-alpha.2`. Use the exact same prerelease across SDK, driver and OpenTAP. Hardware validation remains pending.

Basic 53132A time interval already exists as `MeasureTimeInterval(1, 2)`. The new setting controls how long to ignore stop events after the start event:

```csharp
counter.SetTimeIntervalStopDelay(0.00101);
var interval = counter.MeasureTimeInterval(1, 2);
counter.SetTimeIntervalStopDelay(null); // restore immediate on the next TINT
```

A qualifying stop edge is still required after the holdoff expires. `SetGateTime` affects frequency/period independently. Set a bounded host transfer deadline that covers the intended delay, expected interval and overhead. The Keysight implementation uses a conservative common-revision range of 1ms–10s, with 10µs increments below 100ms and 1ms increments thereafter. Newer fine-resolution/event/external-arm modes remain unsupported. Commission the counter explicitly and use an exclusive host session/shared-board coordinator.

The 3585B extended factory now supports the existing sweep-time operation. Configure frequency span and bandwidths first because later changes may recouple sweep time:

```csharp
analyzer.SetSweepTime(2.0);
analyzer.SetReferenceLevel(-20.0, SpectrumAmplitudeUnit.Dbv);
var spectrum = analyzer.FetchSpectrum();
// Read spectrum.Amplitudes and ReferenceLevel using spectrum.AmplitudeUnit.
```

Use a commissioned extended factory and establish the input impedance/calibration state before capture. The host sweep deadline remains independent: the factory defaults to 60s and permits up to 600s. Longer native times can be programmed, but a full capture can time out under that deadline. Sweep acceptance checks native status and consistency with its displayed time. Long displayed times are quantized; identical displays do not prove identical stored durations. Native UNCAL/error status is refused, without an electrical accuracy claim.

The reference setter accepts only the conservatively qualified remote three-digit format; for example `-138` can be representable while `-137.9` is refused. Device-specific live range still applies. The unit-aware capture supplies full native dBV peak bins. Both the typed capture and the current source's scalar marker support absolute logarithmic units.

In OpenTAP use **Set Time Interval Stop Delay**, **Set Reference Level and Unit**, and **Capture Unit-aware Spectrum**. The capture table is `InstrumentComponents.Spectrum.v2`: `NominalFrequencyHz` and `Amplitude` columns, plus `AmplitudeUnit` (`dBm`/`dBV`), `ReferenceLevel`, `ReportedSweepTimeSeconds`, representation, bandwidth and provenance metadata. Apply limits in the reported unit and retain peak-bin semantics.

Existing **Spectrum Analyzer Fetch Spectrum** and `FetchTrace()` remain dBm and publish `Spectrum.v1` with `AmplitudeDbm`/`ReferenceLevelDbm`. The published alpha.3 extended HP 3585B driver requires dBm for scalar marker reads. With the coordinated SDK and driver source update, `MarkerY()` still returns a `Quantity` and accepts native `Dbm` or `Dbv` from the extended factory. Read `Quantity.Unit` before applying limits or exporting. The typed and composite OpenTAP steps publish the returned physical unit. Static profiles without an explicit unit and the commissioned dBm-only factory continue to supply dBm. The driver preserves the selected absolute Trace A/B and refuses relative A−B. A refusal after display normalization requires addressed recovery. With I1 and no retained dBm calibration, select dBV explicitly for a voltage-referenced reading. The source update awaits a coordinated public release and bench verification.

C# async views expose the same operations with `Async` suffixes. Rust uses `set_time_interval_stop_delay(Some(...))`/`None`, `set_reference_level(..., SpectrumAmplitudeUnit::Dbv)` and `fetch_spectrum()` with equivalent async views. Failed or cancelled wire operations quarantine the session. Explicit recovery invalidates uncertain cached intent, so reapply configuration after recovery.

Native VISA uses blocking I/O and worker execution. Genuine native async requires an explicitly supplied compliant connector; the async view alone does not establish that transport mode.
