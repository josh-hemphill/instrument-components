# Instrument Components

**0.4.0-alpha.3** is the published software preview for the main libraries, driver SDK and all five vendor packages. The optional IO, Analysis and Workflows packages are published at **0.1.0-alpha.1** and target that SDK. Physical hardware verification is pending. [Main prerelease](https://github.com/josh-hemphill/instrument-components/releases/tag/v0.4.0-alpha.3) · [SDK and helpers prerelease](https://github.com/josh-hemphill/instrument-components/releases/tag/driver-sdk-v0.4.0-alpha.3)

The alpha.4 cohort packages the unit-aware HP 3585B scalar marker and the Tektronix AFG factories with matching SDK, driver and helper versions. [Alpha.4 integration and commissioning](docs/releases/0.4.0-alpha.4/INTEGRATION.md)

Rust and C# applications explicitly register independently packaged driver factories. The main libraries supply vendor-neutral contracts, serialized sessions, standards transports and managed OpenTAP integration. Core builds are independent of vendor packages. The neutral Rust SDK, facade and core support Rust 1.85. The optional Rust VISA provider requires Rust 1.93. Both minimum toolchains are checked in CI.

- [Install and run the public preview](docs-site/docs/getting-started.md)
- [Alpha.3 integration handoff and verification](docs/releases/0.4.0-alpha.3/INTEGRATION.md)
- [Optional implementer helpers](docs/implementer-helpers.md)
- [Driver SDK architecture](docs/device-driver-sdk.md)
- [Device package delivery and release history](docs/device-package-delivery.md)
- [Publisher setup automation](tools/publisher-setup/README.md)
- [Historical stable v0.1.1 source README](https://github.com/josh-hemphill/instrument-components/blob/v0.1.1/README.md)

Build without external device repositories:

```sh
cargo test --workspace --exclude instrument-visa --no-default-features
dotnet test dotnet/InstrumentComponents.sln -c Release
```

`instrument-visa` is an optional standards transport requiring a VISA installation when linked. No device packages, credentials, or hardware are needed for the software tests. Native package validation is `python tools/validate-driver-sdk.py`; it builds and executes fresh registry-form package consumers on the current x64 host. CI runs Windows/Linux with .NET 8 and 10. See the documentation for the distinction between artifact bootstrap, public registry validation, and hardware evidence.

See [VISA session framing](docs/visa-session-framing.md) for GPIB defaults, clear timeouts, session ownership and commissioning checks.
