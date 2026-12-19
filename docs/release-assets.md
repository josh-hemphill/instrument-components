# Rehearse GitHub release assets

Run the offline tests from the repository root with Python 3.12+ and Git.

```sh
GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 python3 tools/test-release-assets.py -v
```

The suite creates temporary Git repositories, simulates GitHub CLI responses
and checks the upload calls and receipts. It needs no GitHub credentials.

## Operator contract

The following commands are **live**. Reserve them for a separately approved
release on a trusted runner with authenticated GitHub CLI access. Use a
clean, writable checkout of the approved tag commit. Confirm that Git
`origin` and GitHub CLI target the same repository. Keep the input directory
and manifest immutable throughout the run. Run one publisher at a time.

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
