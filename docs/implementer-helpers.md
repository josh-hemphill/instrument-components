# Implementer helper packages

IO, Analysis and Workflows are published as **0.1.0-alpha.2** for the
**0.4.0-alpha.4** SDK. Pin exact versions in the consuming app and restore using
its package lock. Use the [integration guide](releases/0.4.0-alpha.4/INTEGRATION.md)
for package versions and commissioning guidance. Physical hardware verification is pending.

| Responsibility | Rust | .NET | Dependency boundary |
| --- | --- | --- | --- |
| Bounded printable line exchange | `instrument-io` | `InstrumentComponents.IO` | Optional; no instrument implementation dependency |
| Unit-aware pure calculations | `instrument-analysis` | `InstrumentComponents.Analysis` | Optional, independently versioned; no transport |
| Owned typed lifecycles, recipes and cleanup | `instrument-workflows` | `InstrumentComponents.Workflows` | Optional; builds on neutral SDK/runtime |
| Device commands, framing and calibrated capture decoding | External manufacturer driver package | External manufacturer driver package | Applications compose factories explicitly |
| Routing topology, device authorization and procedure criteria | Application | Application | Remains specific to the station/procedure |

## Start from typed operations

Open a fresh owning workflow client with an explicit registry, endpoint and
selection. Core package builds and artifacts do not depend on external device
implementations. Compose only the factories your application distributes.

The .NET clients are `SyncDeviceClient` and `AsyncDeviceClient`; the latter opens
NativeAsync or WorkerAsync explicitly. Rust uses `SyncDeviceClient` and
`AsyncDeviceClient::open_native/open_worker` with the `async` feature. Neither
implementation bridges native asynchronous I/O through a blocking facade.
Blocking worker access is explicit. A provider must advertise each actual mode.

```csharp
// registry and candidate are supplied by the application's composition root.
using var client = SyncDeviceClient.Open(registry, candidate, selection);
var options = new WorkflowOptions(TimeSpan.FromSeconds(10));
var report = client.Sample(new ScalarSeriesPlan(
    new DmmMeasureVoltageDcRequest(null), Unit.Volt, 8,
    TimeSpan.FromMilliseconds(20), options), stop);
var observations = report.RequireComplete().Observations;
```

Choose an operation actually advertised by that endpoint. Atomic scalar series
can sample other supported quantities with an explicit matching unit. Polling DC
voltage uses a qualified Begin/Poll/End contract and is not an alias for repeated
configure-and-measure. Scope capture groups own Single/Wait/capture across all
requested channels and retain each channel's axis. Zero-span capture owns one
setup/Single/readiness/retained Fetch sequence with explicit unit, impedance,
ungated authority, readiness bounds and cleanup budget.

Sample brackets and delays use host monotonic time. Fixed delay occurs after
completion, so they do not guarantee sampling frequency or physical timing.
Overload remains a measurement outcome; it is not a valid gauge reading.

## Bounded scope capture in the source candidate

The published preview above predates the optional bounded scope workflow.
Keep the blocking recipe for those packages. In a matched source build,
`BoundedScopeCapturePlan` requires both polling and verified abort alongside
Single and CaptureWaveform. Reject unknown capabilities before programming.
The last pending status plus a verified stop yields `PendingAborted`, without
measurement or DUT verdict. The scope can still trigger between the last
observation and stop. Review the [operation contract](../spec/extended-capabilities.md#owned-single-acquisition-control)
and the [Rust](../crates/instrument-workflows/README.md#optional-bounded-scope-capture)
or [.NET](../dotnet/src/InstrumentComponents.Workflows/README.md#optional-bounded-scope-capture)
example. When rebuilding Rust consumers, update exhaustive matches on
the catalog enums and handle the new `ScopePoll` and `ScopeAbort` variants
of `instrument_workflows::CatalogLifecycleRole`.

## Own the complete lifecycle

Ordinary typed calls, recipes and manual reservations share one client admission
boundary. Use a reservation for a custom sequence that must keep session state
between typed calls; keep the private owning client and reservation until the
sequence has drained. Acquired polling/capture/sweep state is not released merely
because a caller stops awaiting it. Rust worker future drop retains a receipt and
quarantine until explicit drain; native future drop destroys the actual SDK future
before releasing its frontend permit. This does not claim a physical interrupt.

Check primary failure, backend ownership, actual terminal and cleanup separately.
A protocol shutdown outcome is distinct from resource release. Explicit finite
cleanup may use a fresh budget after the measurement stops, but transport/adapter
run authority can still refuse it. Cleanup is gated by live prerequisite claims;
an earlier command acknowledgment is not an electrical interlock. No helper
silently sends reset, interface clear, chassis-wide contact open or output enable.

Use resource-only close to retire an uncertain client. Addressed device clear
requires explicit authorization. Do not assume creating another independent
handle or process shares this client's ownership fence.

## Inspect without opening hardware

Workflow `Inspect` reports descriptor eligibility and explicit host facts, keeping
unknown fields distinct from known absence. `EvaluateOpened` uses the actual
owning client's capabilities and binding. Positive descriptor/host declarations
cannot override a negative effective opened capability.

`IScpiFactoryInspection` / `ScpiFactoryInspection` is an optional passive
message-factory seam. It selects a validated bound configuration and evaluates
initial candidate operations under a host-declared `MessageCapabilities` value.
It calls neither factory Open nor connector Open and prepares no commands.
Procedural factories reuse the real backend's Reset-aware availability predicate.
Generic profiles report selected profile membership with their existing global
response bound; they have no per-operation transport requirements. Request-specific
validation still happens at invocation. Inspector absence means Unknown; a
successful empty set means known unavailable. Mode eligibility is separate.

The result concerns fresh initial state. Input conditioning or later instrument
state can change requirements; evaluate actual opened capabilities at execution.
An illustrative model envelope never supplies commissioning or station authority.

## Keep binary transfers in the driver

Complete spectrum, waveform and envelope replies carry calibrated axes, units,
representation and metadata. Procedures consume these typed values instead of
reconstructing protocol blocks, offsets or instrument-specific trace records.
Envelopes and nominal sweep peak bins do not become point samples. Point subtraction
requires an explicit common-timebase assumption and exact matching axes; it does
not establish synchronization. Impedance-aware dBm/dBV conversion requires an
explicit impedance. Statistics operate in the selected numeric coordinates; a
dBm arithmetic mean is not a mean of linear power.

## Adapter and conformance obligations

The optional line sessions enforce bounded printable ASCII framing, exact partial
write progress, CRLF handling, surplus-byte checks and sticky quarantine after an
ambiguous boundary. They do not define a DUT grammar. The application supplies a
private typed codec and bounded byte-port implementation, with an explicit
one-reply-per-request contract. No adapter should discard input to manufacture
resynchronization. A cancelled asynchronous call must retain ownership until the
actual provider access and cancellation callbacks terminate.

TestKit scripted steps can attach checkpoints to pause actual provider attempts.
Use entry/release barriers to assert cancellation, contention and drain ordering,
not wall-clock sleeps. `AssertComplete` rejects pending provider calls, unconsumed
steps and transcript mismatches. Pending cancellation behavior is an explicit
fixture choice and test results are software contract evidence only.

Qualification requires package-only Rust default/async consumers and actual
Windows/Linux x64 .NET 8/10 Native AOT publication **and execution**, with strict
link/trim warnings and recorded package hashes. Managed OpenTAP/application
consumers require installed exact payload, saved-plan round trips and Worker
abort/results evidence. A project-reference build or cross-published binary
cannot substitute for those gates. Electrical validation remains a bench task.
