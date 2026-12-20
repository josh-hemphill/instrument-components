# Owning clients and finite workflows (experimental)

This optional crate depends on `instrument-api` and `instrument-runtime`. Device
commands, protocol framing and acquisition qualification stay in external device
packages. No provider, serial library, VISA implementation or device factory is
bundled. The optional `instrument-analysis` crate provides validity-aware numeric
calculations independently of instrument sessions.

`SyncDeviceClient::open`, `AsyncDeviceClient::open_worker` and
`AsyncDeviceClient::open_native` open fresh private runtime handles. Generated
`as_dmm`, `as_switch`, `as_oscilloscope` and other catalog views all return through
the same nonwaiting logical admission. Clients cannot adopt or expose a raw
handle. `AsyncDeviceClient::invoke_blocking` is explicitly Worker-only.

```rust,no_run
use instrument_api::{Candidate, ConnectionOwnership, catalog::CatalogOperation,
    cancellation::CancellationFlag};
use instrument_runtime::{DriverRegistry, Selection};
use instrument_workflows::{DcPollingPlan, SyncDeviceClient, WorkflowOptions};
use std::time::Duration;

fn collect(registry: &DriverRegistry, candidate: &Candidate)
    -> instrument_workflows::WorkflowResult<()> {
    let client = SyncDeviceClient::open(registry, candidate, &Selection::default(),
        [CatalogOperation::DmmBeginVoltageDcPolling,
         CatalogOperation::DmmPollVoltageDc, CatalogOperation::DmmEndVoltageDcPolling],
        ConnectionOwnership::Owned)?;
    // Preconfigure a qualified driver with fixed DC range/NPLC, math and autozero
    // off. Begin verifies these facts. These booleans authorize exclusive control
    // and immediate zero-delay triggering; they do not configure or restore them.
    let plan = DcPollingPlan::new(10, Duration::from_millis(10), true, true,
        WorkflowOptions::new(Duration::from_secs(5))?)?;
    let report = client.poll_voltage_dc(&plan, CancellationFlag::default())?;
    let result = report.require_complete(); // a prefix is never a complete result
    client.close(false)?;
    result?;
    Ok(())
}
```

The finite helpers are `sample_series`, `poll_voltage_dc`, `capture_channels`,
`capture_channels_bounded` and `capture_zero_span`. Async clients expose equivalent async methods with `async`.
Manual `reserve` supports the same lifecycle policy and explicit bounded host
`delay`; dropping a reservation performs no hardware action. Unsupported split
acquisition families are refused before provider access. Use base runtime APIs
only outside these owning clients when another lifecycle is required.

* Scope capture performs one single/wait and bounded channel fetches. Its labels
  are **ExclusiveRecipeOnly** and **BackendEpochUnknown**: no physical simultaneity,
  identical axes, sample phase or hardware exclusivity is inferred. Independent
  handles, processes and front-panel changes are outside this client's exclusion.
* Polling performs exactly one qualified Poll operation per admitted sample and
  a fresh bounded End only when drained backend evidence permits it. A retained
  Worker success can permit End after caller cancellation; opaque sync/native
  hidden commits remain uncertain and are never replayed. Host brackets and fixed
  delay after completion do not establish uniform sample timing.
* Zero-span setup validates every request before I/O, programs reference unit
  first, and uses readiness plus one completed-epoch fetch. It never falls back
  to a fresh acquisition. Input impedance is backend-reported metadata, not an
  independent physical readback. dBm needs an explicit matching 50/75 ohm
  calibration declaration; 1 Mohm requires dBV. Failed/cancelled traces are not
  exposed as partial measurements; mismatched payloads are separately rejected
  diagnostic data. Readiness count and overall host time are independently finite.
* A dropped Native call destroys its SDK future before releasing its frontend
  claim. A dropped Worker call retains its actual terminal receipt and fence;
  `drain_pending` observes only abandoned calls and cannot clear quarantine or
  publish their values. Authorized addressed `retire_owned_state` or close is
  required to retire unresolved ownership. Ordinary recovery is not an unlock.

`request_close` fences immediately; `close` joins actual SDK cleanup. A request
alone is no resource-release proof. Native request-only close requires a later
join; Worker requests can already start actor cleanup. `close_receipt` separates
actual resource release from an observed SDK close outcome. Dropping a close
waiter preserves the fence and a later join can observe the terminal error. A
failed resource close is not certified release or electrical safety.

`WorkflowRequirements::inspect` is passive. Descriptor envelopes, optional host
declarations and actual private opened-client capabilities remain distinct.
Unknown inventory is not promoted to support. `run_cleanup`/`run_cleanup_async`
accept only finite addressed actions on current reservations: independent healthy
actions continue when another current target is unresolved; stale generations
reject the whole plan before traffic. Source-off readback dependencies are live
metadata claims, rechecked at Worker actor admission. This is not an electrical
interlock: an accepted provider action may finish after a later close. Form-C
contacts and analog-bus isolation require explicit application topology policy.

Host clocks must be pure, monotonic and thread safe. Custom delays receive a
`WorkflowCancellation` and call its `check()` cooperatively; Sync combines the
explicit flag with captured ambient host authority, while async uses its explicit
argument. Read-only cloned Worker receipts cannot cancel their producer.
Primary failure stop evidence is retained through cleanup, so a later End stop
does not replace an earlier provider error. `require_complete` retains the original
primary error when available.

Async default delays require
Tokio with timers enabled; absence returns a typed error. Deadlines include
Worker queue time but cannot forcibly interrupt admitted native/provider calls;
actual transfer bounds and stop/drain behavior remain provider contracts. No
board transaction is held across host delays. Receipt `backend_started` describes
backend admission, never proof of wire traffic or successful physical execution.

The package is a source draft under Council review. Tests use synthetic providers;
platform package consumers, downstream adoption and hardware commissioning are
separate evidence. No bench qualification or current release is claimed here.

## Optional bounded scope capture

Keep `capture_channels` for single/wait/fetch. With a qualified procedural driver,
use a private client and verified channel inventory for the bounded alternative.

```rust,no_run
use instrument_api::cancellation::CancellationFlag;
use instrument_workflows::{BoundedScopeCapturePlan, ScopeAcquisition, ScopeCapturePlan,
    SyncDeviceClient, WorkflowOptions, WorkflowResult};
use std::time::Duration;

fn capture(client: &SyncDeviceClient, stop: CancellationFlag) -> WorkflowResult<ScopeAcquisition> {
    let options = WorkflowOptions::new(Duration::from_secs(5))?;
    let channels = ScopeCapturePlan::new([1], [1], options, 100_000, None, None)?;
    let plan = BoundedScopeCapturePlan::new(channels,
        Duration::from_millis(500), Duration::from_millis(10))?;
    let report = client.capture_channels_bounded(&plan, stop)?;
    report.require_complete().cloned()
}
```

Use `plan.requirements(mode)` to inspect before programming and reject unknown
support. Both sync and async clients verify Single, PollSingle, AbortAcquisition
and CaptureWaveform on the opened client before arming. The interval must be
at least 1 ms and no longer than the window, with at most a million polls.
The window starts after Single returns. Reserve a longer workflow timeout to
allow for arming and verified abort or fetch. Provider work can overrun a host
deadline. Respect the reported client health and recovery requirements.

Choose an interval longer than the worst status exchange measured on the
commissioned interface, with margin for scheduling. The interval cannot
shorten an exchange already in progress. Allow at least the required
response time plus two intervals for the window, with extra margin for
provider and queue delays. The overall timeout must also cover arming
and the complete stop verification or fetch.

The first poll must start before the window closes. A validated reply exactly
at the window edge is accepted while the outer budget remains. After a pending
reply, wait one interval and start another exchange only if at least one full
interval remains in both budgets at provider admission. Wait out any shorter
tail without a bus lease. If the remaining workflow budget caps the window,
a still-pending acquisition reaches the deadline without time for verified
stop. The client is quarantined. Otherwise the host requests verified stop
under the remaining workflow budget.

Manual polls and aborts use the reservation's original deadline. The
bounded workflow also uses that deadline for its abort, even after the
poll window closes. The runtime checks the remaining time and cancellation
after catalog lookup. A refused exchange leaves the acquisition pending
and does not authorize a fetch. Disposing the unresolved reservation
quarantines the client.

Direct runtime integrations can use `try_scope_before`
for PollSingle and AbortAcquisition only. A `ScopeDispatch`
result distinguishes a validated reply from a local refusal. Driver errors
still propagate. The caller must check reply time and retain ownership.

A refused poll can appear in the dispatch journal as never dispatched.
If cancellation coincides with expiry at provider admission, the journal
records expiry before dispatch and cancellation prevents the stop.
A late reply from an admitted exchange is a fault. Fractional delays may
round up on the system clock. A custom clock must advance monotonically
through the requested delay.

The final pending reply can precede the end of the window by nearly two
intervals, or longer with scheduling or admission delays. A trigger can
arrive after that observation and be discarded by the stop. Never treat
`PendingAborted` alone as proof of a missed trigger.

A completed report contains either `ScopeAcquisition::Captured` or
`ScopeAcquisition::PendingAborted`. The latter requires both a pending reply
and verified stop. It supplies no waveform or DUT verdict. Late replies,
transport failures and cancellation produce no accepted acquisition.
