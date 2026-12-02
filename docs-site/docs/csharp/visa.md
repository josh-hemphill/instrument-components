# Optional VISA transport

VISA is an optional standards transport, supplied by `instrument-visa` or `InstrumentComponents.Visa`. Install a compatible x64 VISA runtime on the bench host. Core contracts, facade, drivers and software validation do not require it.

The application must explicitly adapt a VISA message session to the selected driver's connector, supply passive identity evidence, register the chosen driver packages and configure IO timeout before opening. The OpenTAP VISA companion includes `VisaScpiConnector` for sync/worker SCPI IO and a provider accepting a static factory callback. Native async requires an actual async connector; it is not inferred from a sync VISA session.

VISA enumeration is separate from driver selection. Opening does not automatically identify, probe, reset, retry or reconnect. Physical bench plans must document address, transport/runtime versions, device firmware, package hashes, safe wiring, physical units and expected ranges. Do not run hardware validation until preview software gates pass and the bench configuration has been reviewed.

## Shared GPIB boards

For the guarded device packages, use `GpibMessageConnector` with one application-owned `BusCoordinator` shared across all registries/connectors for the physical provider and board. Register a stable `BusKey(provider, board)` and explicit endpoint/primary/secondary bindings. The connector checks resolved VISA attributes, native END framing, status and addressed clear. It holds whole-operation leases, not just per-message locks. Different boards can progress independently. A separate coordinator per instrument cannot serialize a shared board.

The older OpenTAP `VisaScpiConnector` is text-only. It does not acquire these board leases or supply raw/EOI/addressed-clear capabilities. Inject a host `IOpenTapDeviceProvider` using the coordinated connector, or attach an explicitly owned handle. Read [the extended integration plan](extended-capability-migration.md) before enabling these operations. All active raw and typed callers must participate in the same board owner; a UI and worker in different processes need an explicit ownership boundary.

Cancellation rejects queued work and waits for native transfers to drain. An explicit matching system-controller interface callback may perform IFC after drain, but a blocking provider call is not forcibly preemptible. IFC does not erase per-device stream quarantine; use explicit addressed recovery. Close never implies output shutdown.
