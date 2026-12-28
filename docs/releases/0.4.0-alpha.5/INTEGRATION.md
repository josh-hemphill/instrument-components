# Integrate the 0.4.0-alpha.5 prerelease

Use `0.4.0-alpha.5` for the core, driver SDK, OpenTAP packages, and every selected vendor driver. Use `0.1.0-alpha.3` for the optional IO, Analysis and Workflows helpers. Keep these versions together in the application lockfiles. [Previous published cohort](../0.4.0-alpha.4/INTEGRATION.md)

Every feature below is available for bench bring-up. None has been tested on physical hardware, so treat the first bench session as the test and report differences in the matching repository's issues.

## GPIB framing and clear timeouts

The Rust and C# VISA openers now disable termination-character detection and enable send END on GPIB instrument sessions, then read both settings back. A binary response can contain a line feed without ending early. A transport clear that times out now appears as `Error::Timeout` in Rust or `InstrumentTimeoutException` in C#. No application change is needed when using the openers. Applications that wrap their own session should follow the [framing guide](../../visa-session-framing.md).

## Scope polling, abort and pulse-width triggering

| Operation | Result |
| --- | --- |
| `OscilloscopePollSingle` | `false` while the acquisition is pending, `true` once its completion is verified |
| `OscilloscopeAbortAcquisition` | Stops and discards the pending acquisition |
| `OscilloscopeConfigurePulseWidthTrigger` | The pulse width the instrument actually selected, in seconds |

The Tektronix TDS1002 driver implements all three. Set its commissioning to `GpibPollAndPulseTriggerPreview` in Rust or C# to use them. The existing `QualifiedGpibNormalModeConfirmed` value keeps its earlier behavior and does not offer them. Read the [TDS1002 limits and bring-up checks](https://github.com/josh-hemphill/instrument-components-tektronix/blob/driver-v0.4.0-alpha.5/spec/poll-and-pulse.md) first. In particular, equal and not-equal pulse conditions are refused, and pulse trigger coupling can only be checked on the front panel.

The Workflows helpers add `BoundedScopeCapturePlan`, which polls and aborts within one overall deadline. OpenTAP adds a step for each operation. No other vendor driver implements these operations yet.

## Updating exhaustive Rust matches

This preview adds 11 variants to four exhaustive enums. A `match` that lists every `0.4.0-alpha.4` variant fails to compile with E0004 until these cases are added.

| Enum | Added cases |
| --- | --- |
| `CatalogOperation` | `OscilloscopePollSingle`, `OscilloscopeAbortAcquisition`, `OscilloscopeConfigurePulseWidthTrigger` |
| `CatalogRequest` | `OscilloscopePollSingle`, `OscilloscopeAbortAcquisition`, `OscilloscopeConfigurePulseWidthTrigger { .. }` |
| `ParameterKind` | `PulseTriggerSource`, `PulsePolarity`, `PulseWidthCondition` |
| `CatalogLifecycleRole` in Workflows | `ScopePoll`, `ScopeAbort` |

## TestKit reply limits

The .NET TestKit now counts UTF-8 bytes for bounded replies, matching Rust. A scripted reply containing characters such as `Ω` can exceed a limit it previously met.

## Package and bench qualification

Install from crates.io or NuGet and resolve exact versions before opening hardware. The package-only Linux and Windows x64 validation targets Rust sync/async and .NET 8/10 Native AOT applications. OpenTAP uses a separate managed host. Physical hardware verification remains pending. [Package-only example](../../../validation/public-preview)
