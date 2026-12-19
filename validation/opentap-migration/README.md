# OpenTAP saved-plan migration check

Run from the repository root on Linux x64 with Git history through
37c104f, Python 3.12+, NuGet.org access, .NET SDK 10, .NET 8 runtime
(tested on 8.0.29) and the documentation dependencies in
[requirements.txt](../../docs-site/requirements.txt). Use a writable
home or TMPDIR without ambient MSBuild configuration.

```bash
python3 validation/opentap-migration/verify.py
mkdocs build --strict -f docs-site/mkdocs.yml -d "$(mktemp -d)"
```

Both commands should exit zero. The first creates disposable consumers
using the [locked published package inputs](../nuget-compatibility/README.md).
It verifies the 20 archive digests, builds both net8.0 applications, checks
the output DLLs and compares loaded plugin bytes to the extracted package.
Only the [opaque test backend](../neutral/OpaqueDevice.cs) comes from
checkout code in the preview host. The legacy host uses scripted SCPI.
Each host uses OpenTAP 9.32.2 and its own working directory.

The legacy app creates plans and eight mock resources. Each host loads the
same files, saves a second copy and reloads it. The all-step plan must keep
74 IDs, types, order, resource references and identical XML. Four explicitly
set analyzer frequencies must remain 4321 Hz. The separate omitted-setting
fixture exposes version-dependent defaults. See the
[migration notes](../../docs-site/docs/csharp/opentap.md) before using
old plans.

Expect six legacy and twelve preview execution checks. For each copy,
a 1.25 V scalar passes limits 1–2 and fails limits 1–1.1. Temperature
passes numeric limits 1–2 but changes unit from C to Unknown. The verifier
rejects the old Celsius requirement on each preview run. It also deliberately
rejects an incorrect binding, column list, unit and verdict in each host.
Those REJECT messages are required for success. Each run checks disposal
of a borrowed session or handle by the caller, or an owned handle by the
resource. No provider or physical connection is configured.

This procedure executes only its own synthetic DMM fixtures. It does not
execute the all-step plan, convert user files, validate every enum and
resource setting, install a TapPackage or establish hardware or AOT support.
