# Exercise a reinstalled plugin with an external driver

The local plugin must expose all 199 source steps, including the optional
Poll Single, Abort Acquisition and Configure Pulse Width Trigger steps.
Discovery grants no device capability.
The published 196-step preview and its SDK predate these operations. Use a
matched candidate SDK and helper feed for this source check. The public preview
alone cannot build the new operations. Preserve the historical migration and
NuGet compatibility fixtures at their recorded revisions. Keep all local output
isolated from release feeds.

Run from the repository root in a clean, trusted checkout on Linux x64.
Use Git, Python 3.12+, Node 26, unzip, the .NET 10 SDK and the .NET 8
runtime (tested with 8.0.29). Allow NuGet.org access for restore and
downloads. Use a fresh Release output directory with one TapPackage.
The packaged tap CLI targets .NET 9 and can roll forward to 10. The two
managed consumers require .NET 8.

```sh
export DOTNET_ROLL_FORWARD=LatestMajor
dotnet build dotnet/src/InstrumentComponents.OpenTap/InstrumentComponents.OpenTap.csproj -c Release -p:CreateOpenTapPackage=true -p:UsePackagedDriverSdk=true
node tools/verify-opentap-package.ts
python3 validation/installed-driver/test_verify.py -v
python3 validation/installed-driver/verify.py
```

The offline Python controls use synthetic archives, DLLs and logs.
The full check uses temporary storage under TMPDIR or your home directory.
It copies the built runtime, uninstalls and reinstalls the local
0.4.0-alpha.4 plugin there, and verifies seven command records and the
original saved mock plan. The archive contains five product assemblies.
The first host can leave the facade unloaded. Both hosts check the engine
against OpenTAP 9.32.2 pinned in `engine()`.

The second host loads all five installed assemblies and three external
0.4.0-alpha.4 DLLs from Scpi, TestKit and Drivers.Keithley packages pinned
in [the compatibility inventory](../nuget-compatibility/archives.sha256).
It restores a saved DMM resource, selects `keithley.2000` without I/O and
executes a synthetic voltage measurement. Expect one session, one
`:MEAS:VOLT:DC?` query, one close and a passing 3.3 V result within 3–4 V.
The managed controls print `REJECT Traffic`, `REJECT Value` and `REJECT Unit`
for mutations of the observed events and row before the final PASS.
All commands must exit zero.

This checks a trusted local build and managed composition only. It makes
no claim about the public OpenTAP feed, other hosts, Native AOT, VISA
or physical instrument behavior.
