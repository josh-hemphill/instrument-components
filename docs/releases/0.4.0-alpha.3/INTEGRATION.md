# Integrate the published 0.4.0-alpha.3 preview

Pin the main libraries, driver SDK, OpenTAP integrations and selected vendor
packages to **0.4.0-alpha.3**. The optional helper packages use **0.1.0-alpha.1**.
Physical hardware verification is pending.

| Release | Packages and assets |
| --- | --- |
| [Main library](https://github.com/josh-hemphill/instrument-components/releases/tag/v0.4.0-alpha.3) | Rust facade, core and optional VISA. NuGet facade, VISA, OpenTAP and OpenTAP.Visa. The GitHub asset is the managed provider-free `InstrumentComponents.OpenTap.0.4.0-alpha.3.TapPackage`. |
| [Driver SDK and helpers](https://github.com/josh-hemphill/instrument-components/releases/tag/driver-sdk-v0.4.0-alpha.3) | Rust API, runtime, SCPI and TestKit with their NuGet counterparts. Optional IO, Analysis and Workflows packages for both languages. The tool wheel ships with `SHA256SUMS`. |
| [Keysight](https://github.com/josh-hemphill/instrument-components-keysight/releases/tag/driver-v0.4.0-alpha.3) · [Keithley](https://github.com/josh-hemphill/instrument-components-keithley/releases/tag/driver-v0.4.0-alpha.3) · [Rigol](https://github.com/josh-hemphill/instrument-components-rigol/releases/tag/driver-v0.4.0-alpha.3) · [Siglent](https://github.com/josh-hemphill/instrument-components-siglent/releases/tag/driver-v0.4.0-alpha.3) · [Tektronix](https://github.com/josh-hemphill/instrument-components-tektronix/releases/tag/driver-v0.4.0-alpha.3) | `instrument-driver-{vendor}` and `InstrumentComponents.Drivers.{Vendor}`. Register the factories the application distributes. |

The release TapPackage SHA-256 is
`62d5bc254c16db7a1fa4bf45c8f7ee5803f7e3ac2e2a9349cea9712bcb2d96f8`.
Keep the TapPackage origin and digest together with the host's package locks.
Follow the [managed OpenTAP migration guide](../../../docs-site/docs/csharp/opentap-guidance-support.md)
for package isolation, installed plugin dependencies and saved-plan compatibility.
SDK and standalone application Native AOT results apply to the executables tested.
OpenTAP host validation exercised the managed plugin and its saved plans.

## Adopt typed operations where procedures own instrument state

- Bind the actual endpoint and commissioned factory once at the host's composition
  root. Use passive operation and numeric inventory inspection where supported.
  Keep unknown host facts distinct from confirmed absence. Check the effective
  opened capabilities before running a procedure.
- Use [Workflows](../../implementer-helpers.md) for configured DC polling, scalar
  series, owned scope groups and zero-span sequences. Preserve cancellation,
  ownership and cleanup outcomes. Keep station authorization and result limits
  with the application.
- Consume calibrated waveform, envelope, frequency-spectrum and zero-span time
  trace records. Preserve their axes, representation and units in exports. Use
  Analysis for arithmetic on those representations and IO for private bounded
  line protocols. Keep DUT grammar and physical routing in the host.
- For Keysight 33210A/33220A high impedance, use the driver's named finite
  sentinel in code. OpenTAP Set Load accepts `9.9e37`. For the 33120A, use the
  explicit commissioned fixed-load continuous-sine factory. Its output is live
  and the qualified subset does not grant shutdown.
  [Keysight release source and model details](https://github.com/josh-hemphill/instrument-components-keysight/blob/driver-v0.4.0-alpha.3/README.md)

## Verify the consuming application

Start with the [package-only Rust and C# example](../../../docs-site/docs/getting-started.md#run-without-hardware).
For an application upgrade, restore with fresh public package caches, round-trip
representative saved plans, and exercise the actual Worker, result export and
cancellation/cleanup paths. Retain existing result schemas for saved plans and
use typed result tables on migrated steps. Qualify commissioning and physical
behavior on a separate bench run.

The [SDK release](https://github.com/josh-hemphill/instrument-components/actions/runs/47902893637)
and [main release](https://github.com/josh-hemphill/instrument-components/actions/runs/48010633619)
record publication and software checks. The [five-vendor public composition](https://github.com/josh-hemphill/instrument-components-keysight/actions/runs/48018322119)
ran Rust default and async, .NET 8 and 10 Native AOT on Linux and Windows x64,
and the bench software self-test using the released packages.
