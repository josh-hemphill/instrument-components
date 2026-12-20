# Identity and self-test support

The **0.4.0-alpha.4** Rust sync inventory lists 45 registrations for 43
distinct Keysight and Tektronix driver IDs. **31 of 43** IDs declare
`QueryIdentity`. **None declares `SelfTest`.** Matching a driver is passive.
Requesting identity contacts the device. A successful reply alone cannot
establish station health.

## Decide whether to request identity

1. Match the scheme, manufacturer, model and registration in the
   [Rust sync inventory](model-inventory.md). A descriptor lists possible
   operations. Check the execution mode separately.
2. Inspect the selected binding with the declared transport capabilities
   using `ScpiFactoryInspection::inspect_operations` in Rust or
   `IScpiFactoryInspection.InspectOperations` in C# where available.
   In Rust, inspect a concrete factory before converting it to
   `Arc<dyn DriverFactory>`. The `sync_factories` helpers return trait
   objects that hide this optional interface.
   Inspection opens no session and sends no bytes. If support is absent or
   unknown, block a required check before opening. Never substitute a
   generic probe.
3. For a supported, authorized check, require the common `QueryIdentity`
   operation at open. Confirm the opened session offers it before calling
   the typed method. Use a finite transport deadline. A timeout or partial
   reply leaves the session unusable until recovery establishes a clean
   message boundary.
4. Compare the returned `DeviceIdentity` with the commissioned endpoint's
   expected manufacturer, exact model and any required serial. Reject a
   mismatch or missing required field. For example, the generated 33210A
   profile can parse a reply naming a 33220A. OpenTAP's `IdentityQueryStep`
   publishes the reply and can pass without this comparison.

The SDK gives this operation the `Atomic` workflow role. Both sync and async
methods return the same identity fields. Verify support for each binding
and mode independently.

| SDK | Operation required at open | Sync method | Async method |
| --- | --- | --- | --- |
| Rust | `Operation::Catalog(CatalogOperation::QueryIdentity)` | `query_identity()` | `query_identity().await` |
| C# | `Operation.CatalogQueryIdentity` | `QueryIdentity()` | `QueryIdentityAsync()` |

## Choose the registration

The table covers the published Rust sync declarations. **Generic** uses
the profile parser in `instrument-scpi` 0.4.0-alpha.4. **Guarded** uses
the model-specific parsers in the [reviewed vendor sources](#evidence-boundaries).
**Unavailable** means that the registration omits `QueryIdentity`.

| Vendor | Registration | Models | `QueryIdentity` |
| --- | --- | --- | --- |
| Keysight | Commissioned | 33210A, 33220A | Guarded |
| Tektronix | Commissioned | AFG3022B, AFG31022 | Guarded |
| Keysight | Generated | 33210A, 33220A, 33522B, 33622A, 34410A, 34461A, 34465A, 34970A, 34972A, 53131A, 53220A, 53230A, DSOX2024A, DSOX3024T, E36312A, E3631A, E3640A, N6705C, N9010B, N9020B, N9030B, U2000A, U2001A, U2002A, U2004A | Generic |
| Tektronix | Generated | AFG31000, FCA3100, MDO3024, RSA306B | Generic |
| Keysight | Commissioned | 33120A, 34401A, 34980A, 53132A | Unavailable |
| Keysight (HP) | Commissioned | 3497A, 3585B, 5334A, 5334B, 8920A, 8920B, 8921A | Unavailable |
| Tektronix | Commissioned | TDS1002 | Unavailable |

**Generated profiles** parse four trimmed, comma-separated fields. Only
manufacturer and model must be nonempty. Serial and revision may be empty.
The generated 33210A and 33220A registrations offer identity alone.
Choose one registration per ID. To replace either generated profile with
its guarded factory, use `compose_factories` in Rust or `Drivers.Compose`
in C#. Registering both under the same ID causes a conflict.

**Guarded factories** require an exclusively held, commissioned `scpi` route
with a 256-byte reply bound. A higher host limit requires per-query
bounds. They check four nonempty fields on a standalone `*IDN?` and
compare manufacturer and exact model case-insensitively.

- **33210A and 33220A** require normal-mode output programming authorization.
  They accept Agilent or Keysight with or without “Technologies” and return
  the serial without comparing it. These aliases are compatibility rules.
  The parser splits on commas without trimming individual fields.
- **AFG3022B and AFG31022** require Basic continuous output programming
  authorization, one channel per endpoint and bounded queries. They trim
  each field and check TEKTRONIX and any supplied serial, matching the
  serial exactly. Firmware text alone establishes no compatibility.
  The identity request ends before any Basic mode check. Keep AFG31022B
  and the AFG31000 hint separate.

**Never send a generic probe to the HP 3585B.** `keysight.hp3585b` uses
the [pre-488.2 native HP-IB language](https://github.com/josh-hemphill/instrument-components-keysight/blob/4cd2ff00da6429113fb5eac8421f7695b02b2ee2/spec/legacy/3585B.md)
(`hpib`). Skip both identity and self-test. Commission the 5334A and 5334B
individually because their native identification can be ambiguous. Chassis
identity cannot establish the 34980A slot, module or routing.

## Why self-test stays unavailable

- **Original TDS1002** (also `TDS 1002`) has passive model hints only for
  identity. Programmer manual 071-1075-04, revision 04, pp. 2-143–144
  (PDF 163–164) leaves the exact reply and serial uncertain across TDS2CM,
  TDS2CMA and TDS2CMAX. The separate `ID?` example in user manual
  071-1064-00, revision 00, p. 147 (PDF 165) cannot resolve `*IDN?`.
  Never count a zero placeholder as a serial. Programmer p. 2-240 (PDF 260)
  says `*TST?` checks GPIB and always returns zero. Stored diagnostic
  results (pp. 2-96–97) also cannot prove a fresh instrument test.
- **AFG3022B** appears in Table i of programmer manual 077-0743-02
  (August 2015). The [identity entry](https://github.com/josh-hemphill/instrument-components-tektronix/blob/b4b4269841febe26b9c0436847edfb0982f6fe9a/spec/afg/afg3022b-commands.csv)
  refers to p. 2-28 (PDF 48), which uses an AFG3021 example. Page 2-104
  (PDF 124) describes `*TST?`, which can take minutes. Zero means pass
  and a nonzero integer is the test error code.
- **AFG31022** appears on pp. 1 and 37 of programmer manual 077-1488-03
  (November 2020, [identity entry](https://github.com/josh-hemphill/instrument-components-tektronix/blob/b4b4269841febe26b9c0436847edfb0982f6fe9a/spec/afg/afg31022-commands.csv)
  on PDF 49). Page 171 (PDF 183) gives the same result distinction for
  `*TST?`. Other commands can be blocked for minutes. Power must stay on.

Output programming permission does not authorize a disruptive test.
The AFG records leave the total deadline, load and output conditions,
test-specific status and recovery unresolved. Keep self-test disabled.
Before adding a self-test, establish the exact model and firmware,
separate disruption authorization, exclusive ownership and a bounded
total deadline. Verify the load and output conditions on each channel.
Preserve the bus response boundary throughout the test. Invalidate
previous setup at dispatch. Preserve device failure codes
and require status attributable to this test. A second command can
discard a pending reply. Quarantine the endpoint after a timeout,
interruption or malformed reply. Never retry automatically. Require
verified recovery and reconfiguration before reuse.

## Evidence boundaries

The locked Rust crates record source revisions `06974c5` (Keysight)
and `7146090` (Tektronix) in `.cargo_vcs_info.json`. The separate
[Keysight source](https://github.com/josh-hemphill/instrument-components-keysight/tree/4cd2ff00da6429113fb5eac8421f7695b02b2ee2)
and [Tektronix source](https://github.com/josh-hemphill/instrument-components-tektronix/tree/b4b4269841febe26b9c0436847edfb0982f6fe9a)
reviews cover revisions `4cd2ff0` and `b4b4269`. Both vendor manifests
declare `hardwareValidated: false`. Their SDK source pin is `9c52115`.
These source observations cannot establish package compatibility or
qualify .NET, async operation or hardware.

The [332x references](https://github.com/josh-hemphill/instrument-components-keysight/blob/4cd2ff00da6429113fb5eac8421f7695b02b2ee2/spec/extended-capabilities.md)
cite edition 4 of 9018-02202 (33210A) and 9018-04437 (33220A).
The available evidence lacks verified self-test pages and hashes for both.

These PDF hashes come from driver records. The AFG summaries rely on
command indexes. Verify original pages and hashes before qualification.

| Source | Recorded SHA-256 |
| --- | --- |
| [3585B 03585-90017](https://github.com/josh-hemphill/instrument-components-keysight/blob/4cd2ff00da6429113fb5eac8421f7695b02b2ee2/provenance/agilent-manual-sources.json), October 1990, serial 3008A00860 onward | `ac28f40bf94e7ef6f411f616d014d487b1ae3bf2043c1595f756fa118feab009` |
| [AFG3022B 077-0743-02](https://github.com/josh-hemphill/instrument-components-tektronix/blob/b4b4269841febe26b9c0436847edfb0982f6fe9a/spec/afg/afg3022b-evidence.md) | `3437d1422ba673d3c26f6529815d71085308f9b00666f14e1bcd076344e6b8a1` |
| [AFG31022 077-1488-03](https://github.com/josh-hemphill/instrument-components-tektronix/blob/b4b4269841febe26b9c0436847edfb0982f6fe9a/spec/afg/afg31022-evidence.md) | `8887b8681bc62a7397e2039bc9fd1786b72b370bd24723e07f10f1e35b9f0707` |
| [TDS1002 071-1075-04](https://github.com/josh-hemphill/instrument-components-tektronix/blob/b4b4269841febe26b9c0436847edfb0982f6fe9a/provenance/tds1002-manual-sources.json) | `659af48133a18ed9e0d5c3d16d5657a291edb15b3f71f69848473e9496d9d028` |
| [TDS1002 071-1064-00](https://github.com/josh-hemphill/instrument-components-tektronix/blob/b4b4269841febe26b9c0436847edfb0982f6fe9a/provenance/tds1002-manual-sources.json) | `4367b631e30b285bf3810b65df3bbf4a484ec8ebf9b1cbade60a7f03441a66f3` |
