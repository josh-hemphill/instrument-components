# Isolated cross-platform package rehearsal

This read-only GitHub Actions workflow builds synthetic 0.4.0 packages
(0.1.0 for IO, Analysis and Workflows) from the checked main repository
commit and the five exact public revisions in [produce.py](produce.py).
Run it manually or via a pull request changing the workflow or this directory.
It never publishes packages, tags sources, connects to devices or updates
the approved vendor locks.

One Linux job builds 15 crates and 16 NuGets. The producer substitutes versions
only in temporary archives of tracked inputs. It uses cargo package --no-verify
and may report omitted integration tests. The tarball includes the local
registry, external Rust dependencies, NuGet feed, manifest and sample.
The job passes its SHA-256 independently to four consumers. Review the
workflow run and commit along with that digest. The digest checks transfer
integrity within a trusted run and provides no independent signature.

Each Linux and Windows x64 job checks the same bundle before extraction,
checks 31 archive hashes and compares extracted first-party Cargo sources
to their archives. It runs the existing Keysight 34401A mock example with
fresh caches, using only local first-party inputs. Third-party packages may
require internet access. The disposable local Git commit identifies the
sample. The manifest records the actual main and vendor sources.

Require all four cells to pass with byte-identical bundle.sha256 (64 ASCII
hex digits followed by one LF) and manifest.json files,
six Cargo and six NuGet bindings per proof.json, Rust sync and async markers,
Clippy, and two successful Native AOT runs per framework. Check execution.json
and the logs for failures. Release provenance, linked VISA and physical
qualification have separate gates. Never promote this synthetic artifact.

## Local Linux check

Use a clean checkout, Python 3.12+, Git, stable Rust with Clippy, .NET 8
and 10, and Native AOT build prerequisites. Run from the repository root.
Each destination must be new and outside the checkout. The optional
--siblings flag accepts the parent of five existing vendor repositories
containing the pinned commits. Omit it to fetch from GitHub.

```bash
set -eu
work=$(mktemp -d)
python3 validation/rehearsal/test_rehearsal.py -v
python3 validation/rehearsal/produce.py "$work/build" --siblings ..
bundle="$work/build/candidate.tar.gz"
digest=$(sha256sum "$bundle" | cut -d' ' -f1)
for framework in net8.0 net10.0; do
  python3 validation/rehearsal/consume.py "$bundle" "$digest" "$work/$framework" "$framework"
done
```

On failure retain the logs, then repeat in a fresh directory. No registry
rollback is necessary. When changing vendor pins, review the source commits
and regenerate the entire matrix together.

## Five-vendor composition

The same commands also build the all-five static application. The Linux
producer adapts the pinned Keysight composition fixtures in stage_app.py
and stages test sources from all five archives. Keep this adapter in sync
with Keysight validation/composition/validate.py when pins change. Consumer
jobs copy the fixture, select the target framework and supply local feeds.
The SDK and drivers enter the application as packages only.

Check the separate composition artifact for each cell (locally, the
framework directory's all/ subdirectory). Require proof.json to match
the shared bundle digest, SDK revision, RID, framework, 13 Cargo checksums,
13 NuGet hashes and native executable. Check both lock files, restore assets,
and eight successful execution.json entries with matching logs. Rust uses
an offline generated lock for default and async runs with release Clippy.
Native AOT runs twice, each with four frontends. Each execution must report
3,236 synthetic cases across Keysight (1,900), Keithley (297), Rigol (203),
Siglent (134) and Tektronix (702), plus the combined registration checks.
Repeated runs and frontends exercise the same cases. A passing example
alone is insufficient. A failed composition can leave partial logs.

## Composition with the stable SDK and root packages

The Stable SDK rehearsal workflow waits for all four SDK consumers. Its
Linux producer uses the same run's SDK feed and Linux net8.0 root artifact.
It copies 16 SDK and five root archives after checking their recorded
hashes, candidate commit, framework and integrity receipt. Only the ten
vendor packages are built here. The SDK inventory digest comes from the
SDK producer. The bundle producer computes the root receipt digest after
download. This assumes trusted jobs and artifact storage.

For a local Linux run, start at the repository root with the prerequisites
in [the stable candidate guide](../../docs/stable-candidate.md), Git,
Rust stable with Clippy, Python 3.12+, .NET 8 and 10 and Native AOT build
tools. Use a fresh external directory and five sibling repositories
containing the pinned commits. Omit `--siblings ..` to fetch those pins.

```bash
set -eu
work=$(mktemp -d)
python3 validation/rehearsal/test_rehearsal.py -v
python3 validation/stable-sdk/rehearse.py produce "$work/sdk"
feed="$work/sdk/feed"
sdk=$(cat "$work/sdk/digest")
python3 validation/stable-sdk/rehearse.py consume "$work/net8.0" --framework net8.0 --feed "$feed" --digest "$sdk"
root="$work/net8.0/root"
python3 validation/rehearsal/produce.py "$work/build" --siblings .. --stable "$feed" "$root" "$sdk"
bundle="$work/build/candidate.tar.gz"
digest=$(sha256sum "$bundle" | cut -d' ' -f1)
receipt=$(sha256sum "$root/integrity.json" | cut -d' ' -f1)
for framework in net8.0 net10.0; do
  python3 validation/rehearsal/consume.py "$bundle" "$digest" "$work/cell-$framework" "$framework" --stable "$sdk" "$receipt"
done
```

Check the same four hosted cells and outputs described above. Require
identical `proof/shared.json` values linking the 21 archive hashes and
both input digests to the reviewed commit. The composition exercises 13
packages per ecosystem. Core, VISA and OpenTAP archives travel in the
bundle but their execution checks remain in the upstream root jobs.
On any mismatch keep the logs and repeat from fresh inputs. This synthetic
run supplies no independent vendor approval or hardware qualification.

### Managed bench self-test

Each stable composition job also runs the pinned Keysight bench on the
same bundle. From the repository root, after the stable commands above,
retain the same variables and the pinned Keysight sibling Git objects.

```bash
set -eu
python3 validation/rehearsal/test_bench.py -v
for framework in net8.0 net10.0; do
  python3 validation/rehearsal/bench.py "$bundle" "$digest" "$sdk" "$receipt" \
    "$(git rev-parse HEAD)" ../instrument-components-keysight "$framework" "$work/bench-$framework"
done
```

For a retained bundle use its independently recorded producer commit and
digests. The revision argument identifies the bundle, not the helper.
The workflow uses its own run commit. Keep the checkout pin aligned with
`produce.VENDORS`. Review [the expected factory IDs](bench-factories.txt)
against the pinned factories before changing that list.

Require a fresh restore, locked restore, Release build, 45 distinct expected
factory IDs, passive validation of the unapproved example, and the scripted
34410A self-test reporting no VISA session opened. Require all six phases
to exit zero. Retain the logs, receipts, sources, configuration, lock,
assets and DLLs with the bundle. The ten first-party output libraries must
match their packages byte for byte. External dependencies may use NuGet.org.
On failure inspect the phase logs, correct the mismatch and rerun in a fresh
directory. This managed test uses simulated traffic. It does not establish
physical qualification, linked Rust VISA support or Native AOT compatibility.
