# GPIB framing in VISA sessions

Use the Rust or C# VISA session opener for normal connections. Both openers use the resolved interface and resource class, so an alias for a GPIB instrument has the same framing as its canonical address. Before the first transfer they disable termination-character detection and enable send END for GPIB `INSTR`. The SDK reads back both effective settings and rejects a mismatch, including a provider warning that leaves either setting unchanged. A binary response can then contain a line feed followed by additional bytes. Other interfaces and GPIB interface resources retain their existing transport behavior. A read can still end at its requested byte count.

A read, write or clear timeout appears as `Error::Timeout` in Rust or `InstrumentTimeoutException` in C#. Handle it as an uncertain operation. Inspect the station state and follow the device recovery policy before issuing more requests. A transport clear does not authorize a retry, revoke a reservation or prove an output is safe. Other clear failures retain the provider cause. Rust asynchronous writes wait for the last transfer to complete so the caller can distinguish a submission failure from a successful write. This check uses the pinned Tokio adapter and does not send extra bytes or flush the device.

## Wrapping an existing session

- In C#, `new VisaTransport(session)` takes ownership when construction succeeds. If it throws, close the caller's session. The opener closes a session it allocated if framing fails. When both setup and close fail, inspect the two inner exceptions in the aggregate cause.
- In Rust, use `VisaTransport::try_new` for a fresh instrument or `VisaAsyncTransport::try_new` for a fresh `AsyncInstrument`. The openers use these checked paths. On framing failure they close the owned session and retain any close error with the setup error. The infallible synchronous constructor retains a setup failure and rejects subsequent I/O.
- The existing `VisaAsyncTransport::new` accepts an **already configured** Tokio adapter. It preserves pending transfers and buffers. It cannot inspect or change that adapter's framing. Prefer the checked opener for a new GPIB connection. The upstream `AsyncInstrument` initializer enables newline termination. The checked path applies GPIB settings after initialization and keeps them across timeout updates and clears. If upstream initialization itself fails before returning the instrument, visa-rs owns the close and reports only its initialization error.
- Flush pending writes and drain outstanding transfers before a timeout change or clear. Direct access to raw VISA handles bypasses the transport's checks.

## Commissioning and rollback

Test the exact station provider, controller, firmware and address before deployment. With an isolated bench fixture, start with newline termination enabled and send END disabled. Check native attributes on open, after a timeout change and after an addressed clear. Verify that bytes following an embedded newline survive and that the last output byte asserts END. Check both sync and async paths, plus a non-GPIB control. Verify clear timeout classification and resource release after a failed setup. The static ABI fixture and mock IVI sessions exercise software behavior only.

Stop new work, drain outstanding transfers and close sessions before rolling back the application and its matched SDK packages together. Recheck the provider defaults before resuming operation.
