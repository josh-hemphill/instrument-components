# Replay DC voltage measurements for six exact identities

This private Rust sync pilot checks the generated SCPI factories for Keithley
Instruments 2000, 2602B and DMM6500 and Keysight Technologies 34410A, 34461A
and 34465A. Each driver must match passively by manufacturer and model among all 31
generated factories from the two packages.
Each run uses a fresh owned TestKit session, default inventory and no range.
The B cases supply the unparameterized query and outcome. No model-specific
channel or output binding is exercised.

Use a trusted checkout with Git, Python 3.12+, stable Rust via rustup and
the locked crates cached (once online, run `cargo +stable fetch --locked`).
Keep sibling Git repositories `instrument-components-keithley` and
`instrument-components-keysight` containing the exact commits in
`replay.py` (aa7e475 and 7478da0). Their working trees can be on other
branches. Only the two pinned cases.json blobs are read.

Run from this directory in Bash. The times and URL are examples. For real
evidence supply the run's UTC timestamp, review expiry and durable HTTPS
run URL. Keep the command log and record the checkout revision alongside
the evidence. The tool trusts this metadata and the local build environment.

```sh
set -eu
work=$(mktemp -d)
export CARGO_TARGET_DIR="$work/target"
cargo +stable fmt --check
cargo +stable clippy --locked --offline --all-targets -- -D warnings
cargo +stable test --locked --offline
python3 test_replay.py -v
python3 replay.py "$work/evidence" --at 2026-12-19T20:00:00Z --expires 2027-01-01T00:00:00Z --url https://example.org/run/1
echo '{}' > "$work/reviews.json"
python3 ../../tools/model_qualification.py "$work/evidence" --reviews "$work/reviews.json" --as-of 2026-12-19T20:00:00Z
```

Expect one Rust test, six Python tests and twelve observations. The columns
are driver ID, manufacturer, model, path, open count, query event, result,
close event and close count. An injected transport error takes precedence
over the fixture's 3.3 V response. This rejection tests error propagation.
It says nothing about measurement accuracy or hardware behavior.

Use a new destination under a private existing directory. The six runs
start **unreviewed** with hardware **unknown**. Each binds expected and
observed transcripts to the vendor case revision and driver checksum.
Reviewers must independently inspect the artifacts before recording any
run digest in an external review file. Check the returned statuses even
when the evaluator exits successfully. Credit expires at the given UTC
boundary. No other operations, identities, options, transports, languages
or releases inherit a result. This tool never updates public badges.
