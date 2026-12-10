# Interval arming and unit-aware spectrum contracts

The interval and full-spectrum APIs below were introduced after `0.4.0-alpha.1`. The scalar marker follow-up requires a matching SDK, external driver and OpenTAP package cohort. Hardware validation remains pending.

- `CounterSetTimeIntervalStopDelay(seconds?)` configures the stop-event holdoff for time-interval measurements. `None`/`null` selects immediate stop eligibility. It is independent of frequency/period gate time and host acquisition deadlines. A backend may stage the setting and reapply it after configuring the measurement function.
- `SpectrumAnalyzerSetSweepTime(seconds)` already exists; support is selected by the external device capability set. An accepted setting is separate from full sweep completion and the host's bounded wait policy.
- `SpectrumAnalyzerSetReferenceLevel(level, SpectrumAmplitudeUnit)` explicitly selects dBm or dBV while programming the reference level. Existing `SetRefLevel(dbm)` retains its dBm meaning.
- `SpectrumAnalyzerFetchSpectrum()` returns `SpectrumCapture`, with neutral amplitude/reference fields and explicit `SpectrumAmplitudeUnit`. `ReportedSweepTimeSeconds` is optional device-reported metadata and may be display-quantized. It is not a measured elapsed duration or exact register guarantee.

`SpectrumCapture` owns bounded frequency/amplitude collections, preserves `PointSamples` versus `PeakBins`, and records bandwidth, vertical scale and impedance provenance. A dBV capture must not carry a dBm calibration impedance. No implicit dBm/dBV conversion occurs. Backends validate their own device-specific ranges, precision, readbacks and commissioning in external repositories.

`SpectrumTrace`, `FetchTrace` and dBm-named result fields retain their dBm meaning. A backend must refuse a non-dBm native amplitude through those contracts. `MarkerX` retains Hz.

The published alpha.3 extended HP 3585B driver supplied a dBm-only `MarkerY`. With the matching SDK and driver source update, `MarkerY` retains its operation ID and `Quantity` result and carries the native absolute `Dbm` or `Dbv` unit. The catalog uses `SpectrumLogAmplitude` to validate the result. A backend returns the concrete unit and preserves the native number. Read the actual `Quantity.Unit` when choosing a limit or export format.

OpenTAP `SpectrumAnalyzerCaptureSpectrumStep` publishes `InstrumentComponents.Spectrum.v2` with `Amplitude`, `AmplitudeUnit` and `ReferenceLevel`. `SpectrumAnalyzerFetchSpectrumStep` continues to publish `Spectrum.v1`. Preserve units and representation when migrating limits and exporters.

After an uncertain procedural transaction, normal operations remain quarantined. On explicit recovery from an unhealthy backend, both runtimes invalidate cached driver intent before preparing recovery, including when a Rust native future was dropped. Healthy device clear keeps each driver's existing intent policy. Addressed recovery must establish the clean device boundary; a generic abort does not imply it.

See the [consumer migration guide](../docs-site/docs/csharp/counter-spectrum-migration.md) and the external Keysight package's device specification for supported models and conservative precision limits. Protocol qualification, software tests, Windows execution and bench evidence are distinct delivery gates.
