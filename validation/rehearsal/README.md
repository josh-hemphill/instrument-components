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
and the logs for failures. Only the example dependency graph is exercised.
Full five-vendor composition, release provenance, linked VISA and physical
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
