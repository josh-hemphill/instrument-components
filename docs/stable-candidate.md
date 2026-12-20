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
