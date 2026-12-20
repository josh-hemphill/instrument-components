# OpenTAP integration

The 0.4.0-alpha.4 preview supplies 13 resource types and 196 typed steps covering 186 SDK operation IDs. The unreleased source adds `OscilloscopePollSingleStep`, `OscilloscopeAbortAcquisitionStep` and `OscilloscopeConfigurePulseWidthTriggerStep` for a total of 199 steps and 189 operation IDs. These steps require an explicitly capable driver and a matching SDK. A pending poll leaves the single acquisition active. Read the [scope guidance](opentap-guidance-support.md) before using these steps.

Resources derive from `DeviceInstrument` and use protocol-neutral handles. The host either calls `AttachDevice(handle, ownsHandle: false)` before Open or sets the session-local `OpenTapDevices.Provider` to an explicitly composed provider. The provider owns handles it opens. Resource Close disposes only owned handles.

All class views use one attached handle. Resource Open validates class capabilities without sending an IDN query. Identity, Reset and Shutdown are explicit steps. SafeShutdown requests Shutdown before a separate Reset; a Shutdown failure aborts the Reset. Unknown complete output inventory must fail explicitly. There is no editable mutable output-channel count on the resource.

Use `VisaScpiConnector` from the optional `InstrumentComponents.OpenTap.Visa` companion when the host chooses VISA and SCPI. Supply the static driver factories and passive evidence through its provider callback. Device packages are application dependencies; the OpenTAP pack does not bundle them or activate external assemblies by reflection.

Quantity-bearing results publish their actual units, including Unknown. Sample rows also carry a Unit column; fixed nondefault argument/value/unit oracles cover every step directly and after a saved TapPlan is reloaded and executed. Typed overload results produce Verdict.Fail. Ordinary measurements use the configured limits. Operation parameters follow the SDK domains. Round-trip TapPlan and all-step opaque-backend tests run without hardware.

The OpenTAP host is validated separately from the Native AOT SDK consumer and is not claimed to be AOT compatible. Build the pack with the repository's OpenTAP packaging command after the .NET tests pass; deploy the selected external driver assemblies as part of the host application.

For the new stateful operations, follow [the extended SDK integration plan](extended-capability-migration.md). The optional OpenTapGpibDeviceProvider now supplies coordinated GPIB adaptation over truthful host-owned sessions; the existing text-oriented provider remains separate. The [extended plugin support guide](opentap-guidance-support.md) documents new controls, schemas, lifecycle behavior and remaining application work. Future SDK operations still require a deliberate manifest mapping, implementation and execution proof.

For interval stop holdoff and unit-aware spectra, see [the migration guide](https://github.com/josh-hemphill/instrument-components/blob/latest/docs-site/docs/csharp/counter-spectrum-migration.md). These new APIs require a matching future package cohort.

## Moving saved plans from 0.1.1 to 0.4.0-alpha.4

Keep a copy of the original plan, resource settings and package lock. The
managed migration check reloaded all 74 legacy step types with eight named
resources. It executed three synthetic DMM cases. Test your own settings,
bindings and result consumers before using a migrated plan on a bench.

- Set analyzer center, span, RBW and VBW explicitly. When the Hertz element
  was absent, the old pack loaded zero for each. The preview loaded 1 GHz,
  1 MHz, 1 kHz and 1 kHz respectively. Explicit settings survived both loads.
- Review temperature results even when the verdict is Pass. The same
  synthetic value of 1.25 was labeled `C` by the old pack and `Unknown`
  by the preview. If a limit requires Celsius, reject unknown units and
  verify the instrument configuration and driver metadata before evaluating
  that limit. Never infer a unit from the old plan.
- Replace borrowed session attachment with a borrowed device handle and
  dispose it after resource Close. Verify that identity and safe shutdown
  still reference the intended resource. Check fetch and read units against
  actual returned quantities.

See the [saved-plan validation procedure](https://github.com/josh-hemphill/instrument-components/tree/latest/validation/opentap-migration)
for the exact scope and local checks.
