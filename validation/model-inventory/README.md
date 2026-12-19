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

## Evaluate scoped evidence offline

Use Python 3.11 or newer from the repository root after checking the locked
inventory above. This local report does not edit the public page. Start with
an empty ledger and a separate trusted review index.

```sh
work="$(mktemp -d)"
mkdir "$work/evidence"
printf '%s\n' '{"runs":[]}' > "$work/evidence/ledger.json"
printf '%s\n' '{}' > "$work/reviews.json"
python3 tools/model_qualification.py "$work/evidence" \
  --reviews "$work/reviews.json" --as-of 2026-01-02T00:00:00Z
python3 tools/test_model_qualification.py -v
```

Expect an empty `rows` array, the supplied evaluation time and SHA-256 hashes
of the two historical evidence indexes. Historical records and aggregate
package test counts grant no credit here. The tests build synthetic examples
of both evidence types in temporary directories.

### Evidence format

Each entry in `runs` is the lowercase SHA-256 of a UTF-8 JSON run file.
Store each artifact as `<digest>.json` in the ledger directory. Hash the
exact bytes, including any final newline. Create expected and actual artifacts
first, then the run, then append its digest to the ledger.

A run contains exactly the following fields.

| Field | Meaning |
| --- | --- |
| `scope` | Exact object described below |
| `kind` | `mock` or `hardware` |
| `at`, `expires` | UTC seconds in the format shown above. Reviewers approve the validity interval with the run. |
| `url` | ASCII HTTPS link with a nonempty path, DNS hostname or canonical IPv4 address, no credentials and optional port 1–65535 (up to five digits). The evaluator never follows it. |
| `expected`, `actual` | SHA-256 digests of the two artifacts |
| `passed` | Boolean outcome reported by the runner |

Scope fields are nonempty exact strings. Copy `registration`, `driver`,
`scheme`, `manufacturer` and `model` from one TSV row. Use one declared
`operation` label, `language` set to `rust`, `mode` set to `sync`,
`packageSha256` from that driver's locked registry checksum and `revision`
as a full 40-character lowercase Git commit. Record `options`, `channel`,
`firmware`, `transport`, `provider` and `deviceId` (a pseudonym of the form
`redacted-` followed by 16 lowercase hex digits). Use explicit values such as
`not-applicable` where appropriate. Never include real serials or credentials.
A changed field defines a different row. Mock scope metadata describes the
simulated configuration.

Each artifact has exactly three fields. Its `identity` is a copy of the run's
first five fields (`scope`, `kind`, `at`, `expires`, `url`). Its `role` is
`expected` or `actual`. Its `data` depends on the kind.

- Mock data contains `positive` and `rejection`, each a nonempty ordered
  array of event strings. The two expected transcripts must differ. Both
  observed sequences must match exactly.
- Hardware data contains `unit` and `value`. Expected data also contains
  `tolerance`, an absolute nonnegative amount in that unit. Actual data also
  contains the boolean `safeCleanup`. Use decimal strings with up to 32
  digits on either side of the point and no exponent. Matching units,
  absolute error at or below tolerance and confirmed cleanup are required.

### Review and decision policy

The separate review file maps approved run digests to nonempty reviewer
names. Keep it under independent access control. Review the original logs,
package provenance, configuration, transcript semantics, physical measurements,
cleanup and expiry before adding an approval. Keep all attempts, including
failures and unreviewed runs. The tool checks internal consistency. It cannot
authenticate reviewers, detect omitted attempts, verify physical provenance,
or establish safe operating limits.

The newest attempt per exact scope and kind controls the column. A failure
or mismatched observation gives `failed`. A passing attempt at or beyond
expiry gives `stale`. A current pass without approval gives `unreviewed`.
Only a current reviewed pass gives `mock-verified` or `hardware-verified`
in its own column. A missing counterpart remains `unknown`. Ties within
a column, future attempts, corrupt artifacts and malformed records reject
the entire ledger with exit 2 and no partial report. Exit 0 means the report
was evaluated, even if some attempts failed.
