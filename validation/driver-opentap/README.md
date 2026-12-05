# External driver adoption proof

This managed host composes independently packed SDK, OpenTAP and external driver
packages. It runs actual external factories over manufacturer-derived scripted
transfers. It exercises direct plans, saved settings and reloaded plans, sync host
provider opens, genuine native handles, and real shared-board coordination. Core
builds and packages have no dependency on external implementations. The host is
an optional validation payload exported by the SDK workflow, not product code.

An external repository opts in with `validation/opentap/selected-cases.json`,
`intermediate-results.json` and `denied-capability.json`, its existing generated
procedure fixtures, and a `ProcedureProof.Factory` adapter accepting optional
sync/native connectors. Optional `AdoptionExtensions.cs` supplies extra actual
host scenarios. Selected case IDs must be unique and all present. Every emitted
result is checked in order, including independently specified intermediate
observations; unexpected or omitted result tables fail. The DmmRead operation
explicitly uses DmmReadQuantityStep. Save/reload preserves every selected request
setting and one shared resource binding. Full analyzer and scope arrays retain
their own time/frequency, samples/envelope, units and nullable metadata semantics.

The denied-capability plan uses the real factory with a host that lacks exclusive
ownership/raw framing/status support. Its saved plan must fail without I/O or
publication. The Keysight extension aborts a saved plan during a real 34401A Poll:
the scripted provider keeps actual host access until a controlled drain. A sibling
on the same board must remain queued; the actual provider token must be requested,
the plan must report Aborted and no late sample can be published. Clear and
full requalification must precede a fresh reading on the same handle.

The external package bootstrap workflow runs this after generated/packed Native
AOT proof, on Windows/Linux x64 under .NET 8/10. The composed OpenTAP host is
managed, using the packaged OpenTAP dependency; the separate neutral SDK matrix
covers the supported OpenTAP versions. Each cell retains exact package/input/log
hashes, package-only restore closure, actual runtime/OpenTAP identity and loaded
assembly hashes. Bootstrap packages are private exact-candidate inputs. This
does not publish or alter the immutable public alpha.2 packages.

To replay from downloaded artifacts, install Python and the requested .NET SDK,
prepare the SDK feeds with `instrument-driver prepare-feeds`, then execute the
exported host (paths are illustrative):

```sh
python SDK/adoption-host/run.py \
  --sdk-artifact SDK --feeds FEEDS --driver-proof DRIVER-PROOF \
  --repository EXTERNAL-REPO --output FRESH-OUTPUT --framework net8.0
```

The output must be empty and outside the checkout. Driver proof must contain its
package manifest and archives; SDK must include its root-package sidecar. The
runner verifies transfer hashes, resolves InstrumentComponents packages only
from the fresh local feed, and rejects ProjectReference/empty restore closures.
No runtime implementation is loaded from a source checkout or an old user cache.

The sync provider assertion proves the host receives the saved transport timeout.
The script provider is not evidence that a physical connector enforces that
deadline. Hardware behavior, physical trigger timing, relay isolation and device
calibration remain unverified. Commissioning and fixture capabilities are explicit
host declarations, not instrument observations. Follow APPLICATION-MIGRATION.md
and record application and physical bench evidence separately.
