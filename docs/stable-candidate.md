# Rehearse SDK and helper version declarations

Run both checks from the repository root with Python 3.12 or later.
Use only trusted local sources. The SDK check runs the candidate's Python
tool initializer to verify its version conversion. The helper check executes
the candidate’s initializer and feeds.py from temporary source copies in an
isolated Python process. Only use candidates you trust.

## Current preview

```sh
set -eu
python3 tools/validate-sdk-release.py --tag driver-sdk-v0.4.0-alpha.4
python3 tools/validate-helpers-release.py --tag helpers-v0.1.0-alpha.2
```

Expect `0.4.0-alpha.4` and `0.1.0-alpha.2` on separate lines. The default
mode accepts alpha, beta and rc previews. The wheel declaration for the
current SDK is `0.4.0a4`.

## Stable candidate

For a separate checkout with coordinated stable declarations, set
`CANDIDATE` to its absolute path. These example versions are independent.
Keep every SDK dependency pinned to the same SDK version. Use stable
`0.4.0` for the SDK, tool runtime and wheel and `0.1.0` for the helpers.

```sh
set -eu
python3 tools/validate-sdk-release.py --repository "${CANDIDATE:?}" --stable-candidate --tag driver-sdk-v0.4.0
python3 tools/validate-helpers-release.py --repository "$CANDIDATE" --stable-candidate --tag helpers-v0.1.0
```

Require both commands to exit zero and print exactly their respective
versions. The example intentionally fails against the current preview.
The SDK command checks four Rust and four .NET SDK projects. The helper
command checks the three optional projects per language against the SDK
manifest. Run them together even if only helper metadata changed.

Update `HELPERS_VERSION` in `tools/driver-tools/src/instrument_driver_tools/feeds.py`
along with the helper manifest and projects. The helper validator checks the
feed inventory and the versions selected by `package_version` for eight
crates and eight NuGets, including both facades. If either check fails,
correct the candidate declarations and rerun both commands. A passing
source check does not establish the identity of a built wheel or producer.

## Exercise temporary candidates

In a virtual environment with the tool's dependency `jsonschema==4.26.0`,
run the following commands in Bash. The tests create temporary copies of
the declarations. They leave release settings unchanged.

```sh
set -eu
export PYTHONPATH=tools/driver-tools/src
python3 -m unittest discover -s tools/driver-tools/tests -p test_stable_candidate.py -v
python3 -m unittest discover -s tools/driver-tools/tests -p test_tooling.py -v
```

This checks source declarations and direct internal references in the
current project layout. Conditional builds, resolved transitive dependencies,
package bytes, native consumer execution and registry delivery require
separate checks. No command creates a tag, enables stable publishing,
approves a release or provides hardware evidence.

## Build and execute a stable SDK candidate

Run from the trusted candidate checkout itself. The producer reads its own
source tree. Without `--stable-candidate` it still requires preview versions.
Both channels validate the SDK and helpers before creating build output.
Use a clean tree with coordinated declarations, including the workspace,
facades, Python wheel and feed, synthetic providers, Rust locks, consumer
projects and versioned SDK documentation URLs. The flag never rewrites them.

Use a native Linux or Windows x64 host with Python 3.12+, pip, Git, stable
Rust with Clippy, .NET 8 and 10, Native AOT build prerequisites and access
to the external dependency feeds. In Bash on Linux run

```bash
set -eu
work=$(mktemp -d)
python3 tools/validate-driver-sdk.py --stable-candidate --framework net8.0 --artifacts "$work/sdk"
python3 tools/validate-driver-sdk.py --stable-candidate --framework net10.0 --artifacts "$work/sdk10"
```

On Windows use the same arguments with Python and fresh absolute paths
outside the checkout. Retain the logs, validation.json, packages.json
and platform.json. Require exit zero, both versions and stableCandidate
true, native execution and the expected failing IL2026 and IL3050 probe.
The 20 archive records include nine crates, nine NuGets, the tool wheel
and the dependency bundle. The synthetic drivers are test fixtures.
Separate builds need not yield identical bytes. Use the same reviewed
producer archives for all canonical consumers.

On failure keep the diagnostics and retry with new output paths. These
commands do not request Linux runtime isolation. They do not authorize
publication, generate vendor approvals or replace the hosted platform
and canonical package checks.

## Rehearse one stable feed across platforms

The **Stable SDK rehearsal** workflow runs manually or on selected PR paths.
It stages the committed HEAD in a disposable Git worktree. The explicit list
in `validation/stable-sdk/paths.txt` targets SDK 0.4.0-alpha.4, Python
0.4.0a4 and helpers 0.1.0-alpha.2. Review that list and the substitutions
in `rehearse.py` whenever advancing previews. Local uncommitted product
changes are excluded. Use trusted, clean checkouts only.

On Linux x64 with the prerequisites above and unprivileged bubblewrap, run
from the repository root with a fresh external directory.

```bash
set -eu
work=$(mktemp -d)
python3 validation/stable-sdk/test_rehearse.py -v
python3 validation/stable-sdk/rehearse.py produce "$work/sdk"
for framework in net8.0 net10.0; do
  python3 validation/stable-sdk/rehearse.py consume "$work/$framework" \
    --feed "$work/sdk/feed" --digest "$(cat "$work/sdk/digest")" --framework "$framework"
done
```

One Linux .NET 8 producer exports the inventory, its 20 archives and
`candidate.json`. Each Linux and Windows x64 consumer checks the inventory
against the separate producer digest and compares the base commit and
staged file hashes before running the canonical consumer. The proof's
source commit identifies the base. Retain the substitution receipt with it.
Require all four cells green, nine NuGet and five Rust package bindings,
native execution, Rust default and async execution, and Linux network
isolation of the extra native run. Hosted Linux uses sudo for bubblewrap.
Windows uses native PE checks and execution.

Keep the feed and proof artifacts together. On failure inspect the phase logs,
fix the source or staging list and rerun the entire workflow with fresh paths.
The digest detects transfer errors within a trusted run. This synthetic
rehearsal grants no publication approval, hardware status or vendor coverage.

### Verify core, VISA and OpenTAP package integrity

The same `consume` commands also run the root checks. Run
`python3 validation/stable-sdk/test_root_packages.py -v` for offline
negative controls. Use an x64 native C toolchain and the prerequisites
above. The three additional staged files are the VISA Rust fixture manifest
and lock and the OpenTAP package XML. The worktree is intentionally modified,
so the root proof uses development mode. Its commit is the original HEAD.

Each cell packs its own two crates and three NuGets against the shared SDK.
Require `root/integrity.json` and retain it with the matching root proof,
archives, Cargo locks, logs and SDK feed. Check the core default and async
runs, VISA default and Tokio compilation, packed Rust ABI shim and static
IVI Native AOT execution, and the managed package-only saved plan.
The Rust locks and eight consumed NuGets must match that cell's archives
or the SDK feed. The four cells can produce different package bytes.

The Linux .NET 8 cell also creates a single TapPackage from five verified
NuGet libraries. It uses the OpenTap plugin from that cell and the facade,
Abstractions, Runtime and Workflows from the SDK. Require the exact six
archive members and all five installed hashes. The mock must load matching
assemblies for the four implementations and also the facade if used.
The copied OpenTAP installer is 9.32.2. The managed consumer must pass
with 9.32.2 on .NET 8 and 10 and 9.35.0 on .NET 10. This is a Linux
installation check. The managed plugin has no Native AOT claim.

On failure inspect the cell's root execution and provider logs and the
relevant installed host logs. Keep each cell separate and rerun from fresh
paths. Never replace a differing DLL with an independent rebuild or reuse
a prior receipt. These synthetic checks use no real VISA provider or device.

### Test the staged Rust workspace

Use Linux x64, Git, Python 3.12 or newer and rustup. From the repository
root, keep the SDK producer's `work` directory and the same checkout commit.
Cargo may download locked third-party dependencies.

```bash
set -eu
rustup toolchain install 1.85.0 --profile minimal
rustup toolchain install 1.93.0 --profile minimal
python3 -B validation/stable-sdk/test_rust_workspace.py -v
python3 -B validation/stable-sdk/rust_workspace.py "$work/sdk/feed/candidate.json" "$work/workspace"
```

The Linux job reconstructs the candidate from Git and checks the producer
commit and substitution hashes. Rust 1.85.0 runs locked workspace tests
excluding instrument-visa, first without default features and then with
all features. Each run must report passing tests with no failures, ignored,
measured or filtered tests. Rust 1.93.0 checks all targets of all ten
workspace packages with all features on the host platform. This checks
staged source only. Linking against a real VISA runtime and testing a
physical instrument remain separate.

Require the stable-rust-workspace artifact before five-vendor packaging.
Keep the candidate, lock, compiler logs, command records, test logs and
success proof together. For a failure, inspect the first failing phase,
fix the staged inputs or environment, and repeat with a new output path.
A changed commit needs a matching new SDK producer run.

### Test the staged .NET workspace

Run from the repository root with Git, Python 3.12+, .NET SDK 10, both
.NET 8 and 10 runtimes and NuGet access. Keep the same commit and SDK
producer directory used above. Use a short external path on Windows.

```bash
set -eu
python3 -B validation/stable-sdk/test_managed_workspace.py -v
python3 -B validation/stable-sdk/managed_workspace.py "$work/sdk/feed/candidate.json" "$work/managed"
```

Linux and Windows jobs compare a fresh Git archive after version
substitution with the SDK candidate receipt, then build the Release
solution. The five solution test projects run on .NET 8. Helpers is
outside the solution and runs separately on both .NET 8 and 10. Every
test command excludes the Hardware category, and the runner removes
`INSTRUMENT_RESOURCE`. The runner clears local OpenTAP repository, golden update,
runtime receipt and runtime expectation overrides. The plan uses the
neutral mock device.

Require seven nonempty passing TRX reports with no skipped results,
the mock plan success marker and a final proof before five-vendor
packaging. Retain the stable-managed artifacts for both operating systems.
Check each report against its framework, assembly, result identities and
counters. Inspect the first failed command or mismatched report and
repeat in a fresh directory after correction. Regenerate the producer
receipt for any changed commit. These are managed source tests. They
do not qualify installed packages, Native AOT or physical devices.

### Check each Rust driver independently

On Linux, use Python 3.12+, rustup with Rust 1.85.0 and a C linker.
Run from the repository root immediately after the stable five-vendor
producer. Keep its trusted build directory, including the staged vendor
sources and unpacked payload. Set `build` to that directory and `out` to
a fresh external path. Use the same checkout and commit as the producer.

```bash
set -eu
python3 -B validation/rehearsal/test_vendor_rust.py -v
python3 -B validation/rehearsal/vendor_rust.py "$build" "$(git rev-parse HEAD)" "$out"
```

Each standalone consumer resolves its own driver, API, Runtime, Scpi
and TestKit from the local registry. The gate compares the five stable
pins and Cargo checksums with the verified inventory, then runs the
default and async release builds with frozen locks. Require 15 successful
phases and the exact case totals in each mode. Keithley contributes 297,
Keysight 1,900, Rigol 203, Siglent 134 and Tektronix 702, totaling 3,236.

Keep the `stable-vendor-rust` logs, manifests, locks, `home/config.toml`,
execution record and final proof with the same run's bundle. The upload
retains available diagnostics on failure. Failures before staging may
leave only the job log. On failure, inspect the
first failing phase or binding, correct the producer or consumer and
repeat in a fresh directory. These synthetic Linux checks exercise
standalone package dependencies. Production SDK approval, vendor
publication, cross-platform composition and physical qualification
remain separate.

### Verify standalone Native AOT drivers

Each Linux and Windows x64 job runs all five consumers on one framework
(.NET 8 or 10). Use Git, Python 3.12+, .NET SDK 10 and both runtimes,
Native AOT build tools, NuGet access and the stable five-vendor bundle.
Use the same gate checkout as the producer. Set `bundle` to the archive,
`digest`, `sdk` and `root` to the producer outputs for the bundle,
SDK inventory and root integrity respectively, and `out` to a short,
fresh external path. Use Bash from the repository root.

```bash
set -eu
python3 -B validation/rehearsal/test_bench.py -v
python3 -B validation/rehearsal/test_vendor_aot.py -v
python3 -B validation/rehearsal/vendor_aot.py "$bundle" "$digest" "$sdk" "$root" \
  "$(git rev-parse HEAD)" net8.0 "$out"
```

Repeat for net10.0 in another directory. By default Git fetches pinned
vendor commits from GitHub. Append `--siblings ..` to use adjacent
repositories containing those objects. The runner uses committed inputs
and updates only the staged project framework and three package pins.

Require five successful phases per driver. Restore, restore in locked
mode, publish without restoring, then execute the native binary twice.
Each project must enable PublishAot and its publish log must show
`Generating native code`. Both runs must report the standalone Rust case totals above across four
frontends. Check the five first-party packages per vendor against the
locks, restored files and build DLLs. These checks cover the inputs to
native compilation. They do not establish hardware qualification or
approval to publish.

Keep the four `stable-vendor-aot` artifacts with the producer bundle.
Review the logs, source archives, project files, restore configuration,
locks, assets, DLLs, native binaries, execution records and final proofs.
On failure inspect the job log and available diagnostics, correct the
first mismatch and rerun in a fresh directory. A changed producer needs
a fresh bundle and matching digests.

### Offline mock CLI against stable candidates

The Stable SDK rehearsal runs `mock-candidate` on Linux and Windows x64.
It uses the same five-vendor bundle as composition and the same Git revision
as the producer. Use Python 3.12, Rust 1.85.0, the .NET 10 SDK and a fresh
external path. Use the trusted producer's bundle, bundle SHA-256, SDK inventory
SHA-256, root integrity SHA-256 and full source commit, in that order.

```bash
python3 -B validation/rehearsal/test_mock_candidate.py -v
python3 -B validation/rehearsal/mock_candidate.py "$bundle" "$digest" "$sdk" "$root" "$revision" "$work"
```

The runner checks all 31 packages before extracting the mock source from Git.
It changes five Cargo pins in the copy, keeps the preview lock separately,
and uses an exact TestKit package reference for the .NET parity project.
It generates a fresh offline Cargo lock and checks five first-party crates,
including two test dependencies. Six Rust tests run frozen. The copied
executable runs eight process tests on Linux. Windows skips only the POSIX
pipe saturation case. The parity build checks three first-party NuGet
archives and DLLs after locked restore. The four fixtures and a byte boundary
case must pass. Cargo uses the bundled directory source. NuGet can contact
external sources for third-party dependencies.

Inspect `mock-evidence-<os>` for the phase logs, execution record, source
archive, configurations, locks, restore assets, DLLs and final proof. On
failure inspect the last available log, correct the input or environment and
rerun in a fresh directory. Discard incomplete outputs. The separate
`synthetic-mock-<os>` artifact is for rehearsal only. Extract it, verify
`SHA256SUMS` for the executable and follow its README for the demo.
These checks cover offline message replay. They do not certify hardware,
VISA, publication or the ordinary preview build.

### Verify the SDK source with pinned drivers

The independent `pinned-source` job runs the five driver consumers against
the checked-out SDK on Linux and Windows x64 with .NET 8 and 10. It uses
the same five revisions as the package rehearsal, with their original
preview declarations. This catches source integration failures that a
package-only run can miss. The existing manual CI job still accepts
explicit sibling revisions.

Use a clean checkout, Git, Python 3.12+, stable Rust, .NET SDKs 8 and 10,
native AOT build tools and network access for Git and restore. On Linux
install clang and zlib development headers. From the repository root in Bash
use a fresh external directory per run.

```bash
python3 -B validation/rehearsal/test_pinned_source.py -v
export RUNNER_TEMP="$(mktemp -d)" GITHUB_SHA="$(git rev-parse HEAD)" FRAMEWORK=net8.0
python3 -B validation/rehearsal/pinned_source.py
```

Repeat with a new directory and `FRAMEWORK=net10.0`. Expect three unit
tests and 20 successful commands recorded in `src-proof/execution.json`.
Each Rust mode (default and async) covers 3,236 cases. Native AOT covers
the same cases across four frontends. Unused Cargo patches for unrelated
drivers are expected. Check the metadata for local Rust paths and the
native identities for project references. Require matching `pins.json`
and `src-proof/passed.json` for each cell. Review logs and native outputs
in the corresponding `pinned-source-<os>-<framework>` artifact. On failure
inspect the last available log, correct the inputs and rerun from scratch.
This gate exercises synthetic traffic. It does not verify published archives,
linked VISA, physical hardware or release provenance.
