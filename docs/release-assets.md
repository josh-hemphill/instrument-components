# Rehearse GitHub release assets

Run the offline tests from the repository root with Python 3.12+ and Git.

```sh
GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 python3 tools/test-release-assets.py -v
GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 python3 tools/test-recover-sdk-assets.py -v
GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 python3 tools/test-recover-root-release.py -v
```

On Windows PowerShell, isolate Git configuration in the shell and run each
suite explicitly:

```powershell
$env:GIT_CONFIG_GLOBAL='NUL'; $env:GIT_CONFIG_NOSYSTEM='1'
python tools/test-release-assets.py -v
python tools/test-recover-sdk-assets.py -v
python tools/test-recover-root-release.py -v
```

The suites create temporary Git repositories, simulate GitHub CLI responses
and check upload, producer trust-boundary and interrupted-recovery receipts.
They need no GitHub credentials.

## Operator contract

The following commands are **live**. Reserve them for a separately approved
release on a trusted runner with authenticated GitHub CLI access. For direct
`tools/release-assets.py` publication, use a clean, writable checkout of the
approved tag commit. For interrupted-producer recovery below, use a clean,
writable checkout of the current approved default branch containing the
up-to-date recovery helpers (do not check out an older tag commit whose
historical helpers predate current producer workflow job sets); the recovery
helpers check out `--source` in their own temporary detached Git worktree.
Confirm that Git `origin` and GitHub CLI target the same repository. Keep the
input directory and manifest immutable throughout the run. Run one publisher
at a time.

Existing workflows use preview mode. For example, the SDK preview uses

```sh
python3 tools/release-assets.py --tag driver-sdk-v0.4.0-alpha.4 --assets assets
```

Root preview tags use `v` plus a SemVer prerelease. SDK previews use
`driver-sdk-v` plus a version ending in `-alpha.N`, `-beta.N` or `-rc.N`.
Stable versions require the full `--stable-manifest` option. No workflow
supplies it. For an approved root release the command would be

```sh
python3 tools/release-assets.py --tag v0.4.0 --assets release-artifacts --stable-manifest approved.json
```

Obtain the manifest from the independent qualification record. Never derive
approval from files awaiting upload. Replace the illustrative values below
with the exact source commit and lowercase SHA-256 of the reviewed bytes.

```json
{
  "tag": "v0.4.0",
  "sourceCommit": "<40 lowercase hex characters>",
  "assets": {
    "InstrumentComponents.OpenTap.0.4.0.TapPackage": "<64 lowercase hex characters>"
  }
}
```

For `driver-sdk-v0.4.0`, use `--assets assets` and list exactly
`instrument_driver_tools-0.4.0-py3-none-any.whl` and `SHA256SUMS` with
their individual digests. The checksum file contains the wheel digest,
two spaces, the wheel filename and one LF. Keep the manifest outside the
flat asset directory. Use a regular manifest file and avoid symlinks.
Exclude `#` from the full asset directory path because GitHub CLI uses
it to separate an asset label. Use regular nonempty files with ASCII alphanumeric
initials and only letters, digits, dots, underscores or hyphens thereafter.

## Retry after interruption

Reserve `release-assets-proof.json` in the working directory for the tool.
Keep the assets in a separate directory. The receipt filename is also
reserved inside that directory. Archive each receipt before retrying. The tool removes the previous receipt
and writes a sorted list of asset names, source commit, tag and SHA-256
only after all operations succeed. An interrupted upload can leave a
partially populated release. Retry with the same approved inputs. The tool
checks existing assets before uploading missing files. A mismatching file,
draft or wrong release channel requires investigation. Never overwrite an
existing asset. If bytes must change, qualify a new version.

This receipt records successful commands. Verify newly uploaded bytes
independently before downstream delivery. This check does not inspect package
internals, verify manifest authorship or establish hardware qualification.

## Recover after an interrupted producer run

The recovery helpers reuse the original producer-run GitHub Actions artifacts
(`sdk-tool-assets`, `opentap-package`, `opentap-release-proof`, and
`driver-sdk-<os>-<framework>`) without republishing packages to crates.io,
NuGet or PyPI (`--mode qualify` invokes `tools/validate-root-packages.py`,
which still builds local reference packages via `cargo package` and
`dotnet pack` to qualify the public registry install). Run both recovery
helpers from a clean checkout of the current approved default branch (not an
older historical tag commit); each helper automatically fetches `origin` for
`--source` and the current remote default branch (`refs/heads/<default>`) to
verify ancestry, then creates and cleans up a temporary detached Git worktree
at `--source`. Existing `release.yml` dispatch inputs remain preview-only and
never pass stable flags, and stable recovery assumes a separately approved,
compatible stable producer run already exists (current preview producer
workflows invoke preview validators without stable flags).

The examples below use POSIX shell syntax; on Windows set `GITHUB_REPOSITORY`
in the environment and pass a fresh output path outside the repository. Exclude
`#` from `--output` and use a regular absent or empty directory (no symlinks).
`recover-sdk-assets.py` and `recover-root-release.py --mode assets` write to
GitHub Releases; `recover-root-release.py --mode qualify` performs local
qualification only and writes no GitHub Release assets.

For an interrupted stable SDK asset upload, set `GITHUB_REPOSITORY` and supply
the exact producer run ID, full source commit, a fresh output path outside the
repository and the independently approved manifest:

```sh
GITHUB_REPOSITORY=josh-hemphill/instrument-components \
python3 tools/recover-sdk-assets.py --tag driver-sdk-v0.4.0 \
  --producer-run-id <run-id> --source <40-lowercase-hex-commit> \
  --output "$(mktemp -d)/recover-sdk" \
  --stable-manifest /path/to/approved-sdk.json
```

For an interrupted stable root release, requalify all four public-registry
cells (`net8.0` and `net10.0` on both Linux and Windows x64) with
`--stable-candidate` first (in an isolated Python virtual environment, since
qualification installs `tools/driver-tools`), then publish the original
TapPackage with `--stable-manifest`. Completing all four qualification cells
first is an operator prerequisite; `--mode assets` validates the original
producer run, TapPackage integrity and approved manifest rather than reading
local qualification directories:

```sh
GITHUB_REPOSITORY=josh-hemphill/instrument-components \
python3 tools/recover-root-release.py --mode qualify --tag v0.4.0 \
  --producer-run-id <run-id> --source <40-lowercase-hex-commit> \
  --framework net8.0 --output "$(mktemp -d)/recover-root-net8" \
  --stable-candidate

GITHUB_REPOSITORY=josh-hemphill/instrument-components \
python3 tools/recover-root-release.py --mode assets --tag v0.4.0 \
  --producer-run-id <run-id> --source <40-lowercase-hex-commit> \
  --output "$(mktemp -d)/recover-root-assets" \
  --stable-manifest /path/to/approved-root.json
```

Keep the manifest outside the recovery output directory. Both tools require all
upstream qualification, registry and archive jobs from the original tag push
run to have succeeded, check paginated GitHub API counts and remove the
temporary detached worktree when done. Neither recovery helper establishes
hardware qualification (`hardwareValidated` remains `false`). Omit
`--stable-manifest` and `--stable-candidate` for preview recovery.
