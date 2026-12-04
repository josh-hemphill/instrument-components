# Interval arming and unit-aware spectrum contracts

These additive APIs belong to the next source candidate after published `0.4.0-alpha.1`. Use a matching SDK, external driver and OpenTAP package cohort when released. Existing published packages do not contain these additions. No hardware validation is claimed.

- `CounterSetTimeIntervalStopDelay(seconds?)` configures the stop-event holdoff for time-interval measurements. `None`/`null` selects immediate stop eligibility. It is independent of frequency/period gate time and host acquisition deadlines. A backend may stage the setting and reapply it after configuring the measurement function.
- `SpectrumAnalyzerSetSweepTime(seconds)` already exists; support is selected by the external device capability set. An accepted setting is separate from full sweep completion and the host's bounded wait policy.
- `SpectrumAnalyzerSetReferenceLevel(level, SpectrumAmplitudeUnit)` explicitly selects dBm or dBV while programming the reference level. Existing `SetRefLevel(dbm)` retains its dBm meaning.
- `SpectrumAnalyzerFetchSpectrum()` returns `SpectrumCapture`, with neutral amplitude/reference fields and explicit `SpectrumAmplitudeUnit`. `ReportedSweepTimeSeconds` is optional device-reported metadata and may be display-quantized. It is not a measured elapsed duration or exact register guarantee.

`SpectrumCapture` owns bounded frequency/amplitude collections, preserves `PointSamples` versus `PeakBins`, and records bandwidth, vertical scale and impedance provenance. A dBV capture must not carry a dBm calibration impedance. No implicit dBm/dBV conversion occurs. Backends validate their own device-specific ranges, precision, readbacks and commissioning in external repositories.

Old `SpectrumTrace`, `FetchTrace`, MarkerY amplitudes and dBm-named result fields retain their dBm meaning. A backend must refuse a non-dBm native amplitude through those contracts. MarkerX retains Hz and is independent of the amplitude unit. New OpenTAP `SpectrumAnalyzerCaptureSpectrumStep` publishes `InstrumentComponents.Spectrum.v2` with `Amplitude`, `AmplitudeUnit` and `ReferenceLevel`; old `SpectrumAnalyzerFetchSpectrumStep` continues to publish `Spectrum.v1`. Preserve units and representation when migrating limits/exporters.

After an uncertain procedural transaction, normal operations remain quarantined. On explicit recovery from an unhealthy backend, both runtimes invalidate cached driver intent before preparing recovery, including when a Rust native future was dropped. Healthy device clear keeps each driver's existing intent policy. Addressed recovery must establish the clean device boundary; a generic abort does not imply it.

See the [consumer migration guide](../docs-site/docs/csharp/counter-spectrum-migration.md) and the external Keysight package's device specification for supported models and conservative precision limits. Protocol qualification, software tests, Windows execution and bench evidence are distinct delivery gates.
