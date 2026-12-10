# Integrate the 0.4.0-alpha.4 prerelease

Use `0.4.0-alpha.4` for the core, driver SDK, OpenTAP packages, and every selected vendor driver. Use `0.1.0-alpha.2` for the optional IO, Analysis and Workflows helpers. Keep these versions together in the application lockfiles. Vendor implementations are distributed independently and registered explicitly. [Previous published cohort](../0.4.0-alpha.3/INTEGRATION.md)

## HP 3585B marker amplitude

The extended Keysight factory returns `MarkerY` as the instrument's absolute amplitude with its actual `Quantity.Unit`, `Dbm` or `Dbv`. Select dBV with high-impedance I1 when no dBm calibration basis is available. With known I1 and a dBm display, the driver requires a retained I2 or I3 reference. Apply limits and export results in the returned physical unit. `MarkerX` reports Hz. The original scalar commissioning and `FetchTrace` retain their dBm contracts. OpenTAP publishes the returned symbol from its standalone and composite marker steps. For stored traces, verify the frequency range and vertical settings against those used when the trace was plotted. [Keysight protocol and commissioning](https://github.com/josh-hemphill/instrument-components-keysight/blob/driver-v0.4.0-alpha.4/spec/counter-spectrum-gaps.md#unit-aware-scalar-marker-follow-up)

## Tektronix function generators

The Tektronix package includes the exact-model AFG3022B and AFG31022 continuous-output factories. Register them with the bounded SCPI connector and explicitly commission one output channel per physical instrument. The package guide covers waveform, frequency, amplitude, offset, ramp symmetry, load scaling and output control. [AFG commissioning and command audit](https://github.com/josh-hemphill/instrument-components-tektronix/blob/driver-v0.4.0-alpha.4/spec/afg/README.md)

## Package and bench qualification

Install from crates.io or NuGet and resolve exact versions before opening hardware. The package-only Linux and Windows x64 validation targets Rust sync/async and .NET 8/10 Native AOT applications. OpenTAP uses a separate managed host. Physical hardware verification remains pending. [Package-only example](../../../validation/public-preview)
