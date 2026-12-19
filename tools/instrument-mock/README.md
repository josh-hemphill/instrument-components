# instrument-mock

Try a SCPI message flow offline. The executable opens one in-memory Rust
TestKit session. It never discovers devices, opens sockets or loads VISA.
It cannot qualify hardware or emulate transport framing.

## Run the demo

Download the matching Linux or Windows artifact from a trusted **Offline
instrument mock** workflow run. Extract it and run these commands from that
directory in Bash (Git Bash on Windows). The checksum detects damaged bytes.
Verify the workflow revision separately.

```bash
sha256sum -c SHA256SUMS
chmod +x instrument-mock*
printf 'READ?\n' | ./instrument-mock mock fixtures/demo.json
./instrument-mock replay fixtures/demo.json fixtures/demo.txt
```

Each command that runs the mock prints `1.25` followed by LF and exits 0.
In interactive mode type each request on its own line. Replies flush
immediately. Send EOF to close the session. Replay reads the same request
format from a separate file. Use local regular files for the fixture and
replay input. No transcript import or implicit write/read pairing is provided.

## Fixture version 1

```json
{"version":1,"steps":[{"query":"READ?","reply":"1.25"},{"close":true}]}
```

| Step | Independent request line | Output |
| --- | --- | --- |
| `{"query":"READ?","reply":"1.25"}` | `READ?` or `@query READ?` | 1.25 |
| `{"query":"TEXT?","max":2,"reply":"Ω"}` | `@bounded 2 TEXT?` | Ω |
| `{"raw":"DATA?","max":4,"hex":"00ff0A0D"}` | `@raw 4 DATA?` | 00FF0A0D |
| `{"write":"*CLS"}` | `@write *CLS` | none |
| `{"status":64}` | `@status` | decimal byte |
| `{"clear":true}` | `@clear` | none |
| `{"recover":true}` | `@recover` | none |
| `{"write":"INIT","error":"transport"}` | `@write INIT` | injected failure |
| `{"close":true}` | EOF | none |

Use UTF-8 without BOM for JSON. Only the shapes shown are accepted.
The file limit is 1 MiB and 1–4096 steps including one final close.
Messages must be nonempty. Messages and replies exclude control characters
and are limited to 4096 UTF-8 bytes. Empty replies are allowed. Hex uses
pairs of digits per byte. Bounds are 1–4096 bytes and the decoded response
must fit. Status is 0–255.

Requests match case, spaces, operation and bound exactly. Use canonical
decimal bounds and explicit `@query` for queries starting with `@`.
Lines accept LF, CRLF or an unterminated last line and up to 4110 bytes
before the terminator. The first mismatch, stream error or injected failure
exits 1 with a one-based step on stderr. Earlier replies may already have
been written. Usage, file open and fixture errors exit 2 before session open.
Set `INSTRUMENT_MOCK_TIMEOUT` to 1–60 seconds for the whole process
(default 60). A hard timeout exits 1 and may interrupt cleanup.

## Build and verify from this directory

Use current stable Rust, Python 3.12 and .NET SDK 10. The executable
only needs Rust to build. Append `.exe` to the binary path on Windows.

```bash
cargo +stable test --locked
cargo +stable build --locked --release
python3 verify.py target/release/instrument-mock
dotnet run --project parity -c Release
```

The tests use a published Keithley driver with an explicit driver ID and
synthetic endpoint. They check a scripted 3.3 V result without establishing
identity detection. The .NET adapter only exercises trusted test fixtures
against checkout TestKit. Published .NET 0.4.0-alpha.4 counted UTF-16 code
units for bounded text and can accept oversized Unicode replies. The
checkout counts UTF-8 bytes. Only the status event spelling is normalized.
