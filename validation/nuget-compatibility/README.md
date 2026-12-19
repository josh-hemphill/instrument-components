# Migrating a published .NET 8 consumer

The four 0.1.1 packages have newer **prerelease** builds. A restore that
excludes previews can still select the old architecture. Rebuild consumers
against a coordinated set of versions and review the API changes before
switching a test host.

## Reproduce the comparison

Run in this directory on Linux x64 with Git history including 37c104f,
0f5cbd5, bab6358 and c96befc, Python 3.12 or later, NuGet.org access,
and .NET SDK 10 with its .NET 10 runtime. Use an SDK installation without
a system-wide .NET 8 targeting pack so restore downloads the pack into
the isolated cache. Use a writable scratch directory (TMPDIR or your home directory) without commas or
ambient MSBuild configuration. No physical instrument or native VISA
installation is needed.

```sh
python3 test_verify.py -v
python3 verify.py
```

The first command runs offline negative controls. The second downloads
20 archives and checks [their SHA-256 digests](archives.sha256) before
reading package metadata. It compares the net8.0 dependency ranges with
the committed locks, restores temporary copies in locked mode from the
verified staging directory and NuGet.org, and compares extracted DLLs
with restored DLLs. A private NuGet.Config maps InstrumentComponents* to the
staging directory and clears inherited sources and fallback folders. It installs ApiCompat 10.0.405 in scratch space.
Both commands must exit 0. A successful run reproduces **113 expected
compatibility diagnostics**, including parameter-name checks, with no
unresolved references. An unexpected improvement also fails this historical
baseline. Investigate the inputs before revising expectations.

## Package selection

All suffixes below belong to InstrumentComponents. Compare the exact
[legacy pins](legacy/Consumer.csproj) and [preview pins](preview/Consumer.csproj)
and their [legacy](legacy/packages.lock.json) and [preview](preview/packages.lock.json)
dependency graphs.

- Upgrade the base package, .Visa, .OpenTap and .OpenTap.Visa together
  from 0.1.1 to 0.4.0-alpha.4. The legacy packages express minimum versions.
  The preview pins internal dependencies exactly. The base now pulls in
  .Runtime and the VISA companions use .Scpi.
- .Abstractions, .Runtime, .Scpi, .TestKit and .Drivers.Keithley,
  .Drivers.Keysight, .Drivers.Rigol, .Drivers.Siglent and .Drivers.Tektronix
  use 0.4.0-alpha.4. The comparison includes all drivers to verify the
  cohort. Applications can select their own drivers. Keep TestKit in tests.
- .IO, .Analysis and .Workflows use 0.1.0-alpha.2. .OpenTap requires
  that exact .Workflows version. The locks resolve OpenTAP 9.32.2 and
  IviFoundation.Visa 8.0.2 on both sides.

## Port the binding

Compare [the old attachment](legacy/Attach.cs) with [the replacement](preview/Attach.cs).
Both compile with warnings treated as errors. Copying the original source
unchanged into the preview build must fail with CS1061 for AttachSession
and CS7036 for the missing provider argument to OpenTapVisa.Register.
These are compile examples only. They do not open sessions.

| Assembly and exact ApiCompat output | Diagnostics | Migration work |
| --- | ---: | --- |
| [Base](diagnostics/InstrumentComponents.txt) | 59 | Replace built-in class, dialect and catalog assumptions with registered driver factories, passive candidates and serialized runtime handles. Review sync and async callers separately. |
| [Visa](diagnostics/InstrumentComponents.Visa.txt) | 1 | Use VisaDiscovery.Enumerator() to enumerate addresses. Supply identity evidence and driver selection in the host. |
| [OpenTap](diagnostics/InstrumentComponents.OpenTap.txt) | 50 | Port generic step constraints and resource casts from ScpiInstrument to DeviceInstrument. Review removed identity interfaces and instrument properties. Attach a borrowed DeviceHandle before Open and keep disposal with its owner. |
| [OpenTap.Visa](diagnostics/InstrumentComponents.OpenTap.Visa.txt) | 3 | Supply a composed IOpenTapDeviceProvider to Register or RegisterOverride. Keep transport allocation separate from driver matching. |

For a borrowed handle use `ownsHandle: false`. The host must keep the handle
alive through resource Close and then dispose it. With ownership transferred
to the resource, let Close dispose it. Check safe shutdown before resetting
equipment. Preserve the old package lock and saved plans until host tests pass.

## Saved-plan risks

The .OpenTap package metadata points to 0f5cbd5 and bab6358. Their operation
specifications match 37c104f and c96befc respectively. All 74 legacy step
type names occur among the 196 preview steps. The union of required operation
IDs matches all 186 driver operations in the preview source.

Name retention alone cannot establish plan compatibility. Check identity
query and safe shutdown bindings to DeviceInstrument. Verify settings that
were omitted in saved spectrum analyzer plans. The preview specifies center
1 GHz, span 1 MHz and RBW/VBW 1 kHz defaults. DMM fetch and read lose
the MeasurementUnit source in publication metadata, and temperature changes
from C to Unknown. Check result columns, units, limits and verdicts before
accepting migrated plans. Treat unknown units as unknown.

This comparison covers source specifications and managed assembly APIs.
Saved-plan execution and round trips, installed .TapPackage discovery,
Native AOT, commercial VISA and physical behavior need separate evidence.
