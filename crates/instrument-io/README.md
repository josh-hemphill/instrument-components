# instrument-io (experimental)

Optional vendor-neutral printable ASCII single-reply line exchange. It does not
replace driver-specific END/EOI, IEEE blocks, SCPI framing, or binary acquisition.
There are no vendor, VISA, OpenTAP, Tokio, or worker dependencies. `async` enables
genuine native futures; blocking and async are separate port contracts.

```rust
# use instrument_io::*;
# use instrument_api::cancellation::CancellationFlag;
# use std::time::Duration;
# fn example(port: impl BoundedBytePort) -> instrument_io::Result<()> {
let options = LineOptions {
    maximum_request_bytes: 128,
    maximum_reply_bytes: 512,
    one_reply_per_request: true,
};
let mut session = LineSession::owned(port, options)?;
let body = session.exchange("STATUS?", Duration::from_secs(2), &CancellationFlag::default())?;
// Product-specific parsing stays in the application's typed DUT client.
# let _ = body;
# Ok(()) }
```

The caller opens/configures the port before transferring ownership. Owned
construction consumes the port, including on validation failure: it closes and
destroys it before returning an error, preserving any cleanup error. Use
`BorrowedPort::new(&mut port)` to retain external resource ownership; the exclusive
borrow lasts until session drop. Borrowed wrapper close does not close the port.
`LineControl.status().closed` describes completion of this session's close policy,
not release of an externally owned borrowed resource or electrical safety.

A mutable session borrow excludes competing exchanges and joins. Cloneable
`LineControl` only fences and queries; it cannot invoke or access the port.
`request_close` performs no callbacks or I/O. A granted transfer may already be
in flight; no later permit or result is accepted. Caller cancellation uses the
existing atomic SDK flag, and async ports receive the caller+close `PortStop`.
There are no cancellation callbacks that can reenter their session.

Provider transfers must honor the remaining time bound, return positive partial
progress, and stop **all host/buffer accesses** before returning. Native futures
must also stop those accesses when dropped. A background SDK worker that outlives
its future violates this contract; use an explicitly owned, drain-aware worker
adapter instead. Resource-only `close` must be synchronous/nonblocking. A provider
requiring blocking close is outside this native port contract; do not hide it
inside an async signature. `join_close` first requires exclusive mutable ownership
(the native exchange must have completed or been dropped), then closes and destroys
the owned port exactly once. Failures remain available through the retained control.
Close and destruction panics are contained separately; opaque foreign panic payloads
are deliberately retained rather than running potentially panicking destructors
before recording failure. Panic-abort builds and provider process termination are
not recoverable.

Payload limits are 1..1,000,000 bytes, excluding the LF/CRLF terminator, and the
whole exchange deadline is positive and at most 600 seconds. LF and fragmented
CRLF are accepted. Printable payloads only; embedded command delimiters, malformed
CR, stale pre-write bytes, surplus post-LF bytes, zero progress and late results
are refused. A reliable passive buffered-byte count is required; unknown is
unsupported. Failed attempted exchanges and uncertain framing quarantine the
session. Partial writes continue only the remaining suffix; there is no replay.
An unpolled native future is untouched. Dropping a polled transfer quarantines
before another operation can be admitted.

The protocol must guarantee exactly one reply and no unsolicited frames. A local
zero-buffer check cannot detect a delayed stale reply arriving afterward. Flush,
close/reopen, silence and successful OS release do not prove a new peer boundary.
The application must retain endpoint tombstones and require explicit supervised
boundary confirmation before opening a fresh session after uncertainty. Product
negative replies or payload parse failures are separate from line framing.

`MonotonicClock` supports deterministic deadline testing. These are host behavior
checks, not hardware timing, firmware compatibility or bench qualification.

Rust `mem::forget` need not run a future destructor. An admitted but forgotten
exchange therefore retains `active=true`: join refuses without touching the port,
and session Drop deliberately retains the owned port and its unknown lifecycle.
No release receipt is fabricated. Native port implementations must remain memory
safe when their future is forgotten (Drop is never a Rust memory-safety guarantee):
SDK callbacks need independently owned stable host allocations, not raw pointers
to a movable port. Borrowed port ownership still belongs to its external owner,
who must retain the endpoint fence and must not reuse/drop an active external SDK
resource until independently proven quiescent. Owned private app clients avoid
that external ownership bypass.
