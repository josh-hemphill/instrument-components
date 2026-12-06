# InstrumentComponents.IO
Optional bounded LF/CRLF printable-ASCII exchanges over explicitly supplied ports.
Providers own opening/configuration; this package has no VISA/SerialPort/device dependency.
Protocols must guarantee one reply per request and no unsolicited messages. Buffer
checks catch available stale/surplus bytes, not arbitrary future peer traffic.
An uncertain attempted exchange quarantines the session. Ordinary close/reopen/flush
does not prove peer resynchronization. Endpoint ownership and explicit confirmation
belong in the host. Native async ports must stop all host accesses before completion.
RequestClose fences/cancels; JoinClose proves terminal exchange/resource close.
Provider deadlines and OS close remain separate from a hard wall-clock guarantee.
Borrowed ownership never disposes the supplied port.


A reliable passive buffered-byte count is mandatory; unknown counts are refused.
Options limit printable body bytes, excluding LF/CRLF framing overhead. Native
async ports must honor each remaining-time bound even without cancellation.
PortCancellation.Register guards early and late callbacks and carries their
managed invocation context; callbacks must not intentionally discard that
context and join their own session from detached work. Use a provider-local CTS
bridged through Register for SDK APIs needing CancellationToken. Synchronous
ports have no hidden pool-dependent cancellation relay; blocking close releases
on its joining thread. Async resource release is independently owned so waiter
cancellation cannot claim release. Cancellation callback failures belong to the
exchange and remain available as diagnostics; a fresh successful resource close
does not rethrow an already-reported exchange failure.
