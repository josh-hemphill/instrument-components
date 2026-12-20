# InstrumentComponents.Workflows (experimental)

Optional owning clients and bounded recipes over the neutral driver SDK. Device
commands, parsing, protocol guards and hardware qualification remain in drivers.
This package is under implementation and has not passed final release review.

## Optional bounded scope capture

Keep `CaptureChannels` for the blocking single/wait/fetch sequence. To opt into a
bounded wait, use a qualified procedural driver on a privately owned client.
The following example assumes a verified channel inventory and preconfiguration.

```csharp
var capture = new ScopeCapturePlan([1], [1], new WorkflowOptions(TimeSpan.FromSeconds(5)));
var plan = new BoundedScopeCapturePlan(capture, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(10));
var report = await client.CaptureChannelsBoundedAsync(plan, cancellationToken);
var result = report.RequireComplete();
```

Use `plan.Requirements(mode)` to inspect the intended endpoint before programming.
Treat unknown support as unavailable. Both the synchronous `CaptureChannelsBounded`
and async methods check effective support for Single, PollSingle, AbortAcquisition
and CaptureWaveform before arming. The interval must be at least 1 ms and no longer
than the polling window, with at most a million polls. The window begins after
Single returns. Reserve a longer overall timeout for arming and verified stop or fetch.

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

Direct runtime integrations can use `TryScopeBefore` and `TryScopeBeforeAsync`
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

`ScopeAcquisition.Captured` carries the validated group. `ScopeAcquisition.PendingAborted`
means the last accepted poll was pending and the explicit stop was verified.
It supplies no waveform or DUT verdict. Failure, cancellation and late replies
produce no accepted acquisition. Respect the reported client health and recovery
requirements. A host deadline cannot preempt a provider call already in progress.
