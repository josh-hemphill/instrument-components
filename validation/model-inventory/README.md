# Rebuild the passive Rust model inventory

This standalone consumer reads public descriptors from the five locked crates.io
drivers. The empty TestKit script records any attempted session. Synthetic
endpoint configurations exist only to construct descriptors. Never copy them
into a bench application. No candidate selection or device operation runs.

From this directory, with stable Rust and access to the locked packages, run

```sh
cargo +stable fmt --check
cargo +stable clippy --locked --all-targets -- -D warnings
cargo +stable test --locked
page="$(mktemp)"
cargo +stable run --quiet --locked > "$page" && diff -u ../../docs-site/docs/model-inventory.md "$page"
```

Expect seven passing tests and an empty diff. To update the baseline, first
review the new package checksums and descriptor sources. Edit the introduction
in `intro.md` and update `rules.tsv` independently from those sources. Its
headerless columns are registration kind, ID, scheme, manufacturer and model.
Keep one exact case-sensitive spelling per line. Adjust the frozen counts and
tests after reviewing additions and removals. Generate into a temporary file,
review the diff, then replace the checked page and repeat the checks above.
The Docs workflow runs the locked tests and page comparison before building.

## Source reconciliation for 0.4.0-alpha.4

The 52 generated rules come from the five vendor `profiles.json` manifests
and can be checked against each packaged `generated/profiles.rs` sync factory
list. For the other 40 rules inspect `DriverFactory::descriptor` and the
associated model and alias helpers in the following packaged source modules.

| Driver | Module under src | Models | Rules |
| --- | --- | --- | --- |
| Keysight | hp3497.rs and message_backend.rs | 3497A | 2 |
| Keysight | hp34980.rs | 34980A | 2 |
| Keysight | hp3585.rs | 3585B | 3 |
| Keysight | hp5334.rs | 5334A, 5334B | 4 |
| Keysight | hp_radio.rs and message_backend.rs | 8920A, 8920B, 8921A | 6 |
| Keysight | qualified_scpi.rs | 33120A, 34401A, 53132A | 11 |
| Keysight | source332x.rs | 33210A, 33220A | 8 |
| Tektronix | afg.rs | AFG3022B, AFG31022 | 2 |
| Tektronix | tds1002.rs | TDS1002 and its spaced alias | 2 |

The 34980A descriptor depends on its routes. The synthetic 34922A switch
and digital module expose all 25 declarations, including the two chassis
permissions. No connection is opened. Generated factories use the default
profiles without inventory overrides, so the lists exclude operations added
only by a custom binding, such as `DcPowerSupplyChannelCount`.

Registration kind is essential for the two overlapping 332x IDs. Operation
names reflect the locked Rust debug representations and are display labels,
not a stable wire format. This inventory awards no verification credit.
It does not evaluate package test transcripts, .NET, async, hardware, or
connection-specific operation availability.
