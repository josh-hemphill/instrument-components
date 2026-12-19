# Model qualification inventory

**Rust sync drivers · 0.4.0-alpha.4**
The 92 rows below describe exact identity rules from 45 generated and 16
commissioned factory registrations. Aliases can give one model several rows.
Each row lists a possible match, without proving that an operation runs.

Both columns start at **unknown**. This inventory reads declarations without
opening a session. It credits no mock runs or physical tests. Unknown means
that this page has no reviewed evidence for that scope. It does not mean
a test failed. Never transfer results between aliases, registrations, options,
channels, firmware, transports, language bindings or builds.

## Find a registration

Match the manufacturer, model and scheme. Then look up the ID under
[commissioned operations](#operations-declared-by-commissioned-factories) or
[generated operations](#operations-declared-by-generated-factories).
A commissioned factory needs explicit configuration. The lists below describe
factory declarations. Actual operations depend on the binding and session.
The `legacy::` prefix distinguishes older API operations from catalog names.

- **34980A** uses a synthetic switch, input and output ports, a clock and
  a counter. Both chassis-wide permissions are set for declaration inspection
  only. No chassis action ran. Real bindings may expose a subset.
- **Generated power supplies** use default profiles without inventory overrides.
  Binding outputs can add `DcPowerSupplyChannelCount` at configuration time.
- **33210A and 33220A** share IDs across registration types. The generated
  alternatives declare identity queries only.
- **E36312A** appears under Keithley and Keysight. Treat the Keithley hint
  as disputed and confirm identity independently before selecting a driver.
- **AFG31000** is a separate generated entry. It cannot establish support
  for either exact AFG3022B or AFG31022 factory.

| Manufacturer | Model | Scheme | Registration | Driver ID | Mock | Hardware |
| --- | --- | --- | --- | --- | --- | --- |
