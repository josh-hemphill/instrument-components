# Procedure feedback contracts

These are unreleased source additions to the independent driver SDK. Published alpha.2 packages do not contain them. Device commands and qualification remain in the external Keysight and Tektronix packages; no vendor implementation is bundled by this contract. Software fixtures do not establish hardware qualification.

## Counter events and chassis scope

`CounterSetRelativeTriggerLevel(event, percent)` selects a logical trigger detector and a finite percentage in [0,100]. A backend qualifies the detector inventory and percentage resolution. The existing `CounterMeasureTimeInterval(start_channel, stop_channel)` can describe a common physical source without merging the two logical trigger events. Staging input conditioning for an event clears that event's relative override.

`SwitchOpenAllAnalogBuses()` is a separate global capability from `SwitchOpenAll()`. Hosts must declare the intended chassis authority in the selected external binding. An installed module or a channel alias alone supplies no such authority. Success means command acceptance, not measured isolation. Batch selections refer to explicit logical inventory; numeric aliases do not imply physical addresses.

## DMM configuration ownership

`DmmSetAutoZero(Off|On|Once)`, `DmmReadAutoZero()`, `DmmSetDisplayEnabled(bool)`, `DmmReadDisplayEnabled()`, `DmmSetMathEnabled(bool)` and `DmmReadMathEnabled()` are separately advertised controls. Once performs a zero operation; a later read reports the resulting steady mode. These calls never imply hardware accuracy or a polling-rate guarantee.

`DmmBeginVoltageDcPolling(exclusive_control, zero_trigger_delay)` requires both explicit opt-ins and an actually exclusive transport. The backend proves an already configured fixed-range DC measurement, NPLC, disabled autozero/math, finite immediate single-reading trigger setup and zero trigger delay. It does not silently disable display, autozero or math. `DmmPollVoltageDc()` then returns one fresh finite reading per request without repeating setup guards. Its validity depends on exclusive, unchanged configuration; no concurrent front-panel, bus-controller or autonomous edits are permitted. Other configuration/read paths refuse while this ownership is active. `DmmEndVoltageDcPolling()` ends ownership without I/O. It does not restore trigger delay, autozero, display or prior settings. Failures and recovery invalidate polling ownership.

Timestamp each call before dispatch and after completion using the host monotonic clock. That interval bounds host observation; it is not an instrument timestamp or the instant a physical transition occurred.

## Scope editing and acquisition

`HorizontalView` is Main, Window or Zone. `OscilloscopeSetHorizontalView(view)`, `SetDelayedTimebaseScale(seconds_per_div)`, `ReadDelayedTimebaseScale()`, `SetHorizontalPosition(seconds)` and `ReadHorizontalPosition()` preserve the distinction between the editing timebase and the acquisition timebase. The existing main-scale read always returns MAIN in every view. Position and delayed-scale setters return observed quantities, not an unverified requested value. Backends qualify discrete scales, prospective transitions and acquisition-mode floors before changing settings.

`OscilloscopeSetProbeFactor(channel, factor)` restores a declared physical probe's display factor; it does not change the probe. `ReadProbeFactor(channel)` reports actual valid device state. Reset is the existing catalog `Reset` operation, distinct from clear-status and addressed device-clear. Reset does not repair a malformed output stream. Captures require a new owned Single/Wait epoch and live geometry/probe proof. The returned waveform retains calibrated preamble time and voltage coordinates, including delayed origins and envelope representation.

## Spectrum completion, time axis and budgets

`SpectrumAnalyzerWaitOpcWithTimeout(seconds)` and `SpectrumAnalyzerReadSweepComplete(timeout_seconds?)` use finite positive, exactly millisecond-representable host budgets up to 600 seconds in the qualified HP3585B backend. Per-request overrides take precedence over per-binding overrides, then factory defaults, then 60 seconds. A transport I/O deadline remains a separate bound. After runtime and board admission, the operation budget includes each transfer, decoding, settling, result validation, commit and lease completion. Queue admission uses the separate transport/board policy and cancellation. A bounded host call can finish one I/O later than the operation budget; it cannot return late success or issue a following command after observing expiry. Cancellation is checked between synchronous calls and passed to native calls. Board admission that proves no dispatch remains reusable on cancellation; unknown external backends retain conservative recovery behavior.

A sweep epoch is Idle, Pending, Complete or Consumed. `SingleSweep()` creates an owned Pending epoch. `ReadSweepComplete()` returns false without clearing acquisition while pending; true performs completion checks and retains Complete. Repeated completed reads and waits are cached successes. For a sweep longer than 600 seconds, poll individual bounded completion calls with application delays between calls, then fetch once. Application delays hold no board lease. Configuration/new sweeps cannot replace Pending state; the first mutation attempt, including its first-mutation callback, retires a Complete epoch even if cancellation, timeout or write failure follows. Read-only benign refusals preserve it.

`SpectrumAnalyzerCaptureTimeTrace(timeout_seconds?)` acquires a fresh zero-span record. `SpectrumAnalyzerFetchCompletedTimeTrace()` consumes one already completed owned zero-span epoch without normalizing or starting another sweep. Both return `SpectrumTimeTrace`, a distinct result from a frequency spectrum. The qualified HP3585B data contains 1001 positive-peak video bins with nominal anchors `bin_duration = display_reported_sweep_seconds / 1000`, then `i * bin_duration` for interior anchors and the exact reported duration for the last anchor, explicit `NominalSweepPositions` time basis and bin duration. These are nominal sweep positions, not sample-accurate times or absolute trigger timestamps. Metadata includes fixed carrier frequency, sweep time, amplitude unit, reference level, RBW/VBW, video filter, dB/div and physical/calibration impedance provenance. dBV does not invent a dBm calibration impedance. Frequency spectrum results continue to require a strictly increasing frequency axis. Ungated zero-span operation requires a separate endpoint commissioning assertion.

Rust and C# validate finite data, matching lengths, units, axis/metadata consistency and nominal bin geometry before acceptance. C# ownership boundaries copy mutable lists. Static SCPI profiles cannot fabricate procedural time-trace results. Generated requests, catalog capabilities and wrappers are shared across sync, worker and native async execution.

## OpenTAP and consumers

All 22 additions have capability-qualified generated steps, saved settings and exact argument dispatch. Boolean values, observed quantities and probe counts retain their types. Spectrum time traces publish `InstrumentComponents.SpectrumTime.v1` with unit-explicit amplitudes and provenance; they are not mislabeled frequency spectra. Abort propagates to the actual SDK operation and suppresses a late result.

See [application migration](../APPLICATION-MIGRATION.md). Model command details, refusals and manual-derived fixtures live in the corresponding external repository. Existing historical evidence remains immutable; current execution receipts identify their exact source inputs.
