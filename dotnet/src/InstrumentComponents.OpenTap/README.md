# Instrument Components OpenTAP

This package targets the **0.4.0-alpha.2 preview cohort**. Before installing, check the versioned release and match the exact SDK/device package versions; preparation alone does not establish publication.

The plugin provides 13 protocol-neutral instrument resources and 174 steps covering all 164 current SDK operation IDs. It retains the original 85 step types/settings/defaults and Phase I Sample/Scalar/Identity tables. New controls include explicit source units and output actions, logical routing lists/ranges, conditioned counters, DMM integration/bandwidth/arm/recovery, and scope/spectrum setup and calibrated data. New versioned tables preserve actual units/status, sample or envelope representation, spectrum metadata and requested context. Probe/acquisition fields absent from the SDK are explicitly unreported.

The host supplies explicitly composed external driver factories and owned/borrowed handles. Device implementations and commercial transport providers are not bundled. Optional coordinated GPIB support requires host-owned sessions, frozen physical bindings and one shared board coordinator; cross-process worker/UI ownership remains an application responsibility. Native attachment forwards true cancellation; blocking synchronous calls cannot be forcibly preempted, and close waits for actual completion.

Read the [candidate integration and result-schema guide](https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/docs-site/docs/csharp/opentap-guidance-support.md) and [operation/guidance coverage](https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/spec/opentap-guidance-coverage.json). These links identify the exact release source; publication status and artifact identities are recorded on the versioned prerelease. Saved-plan, typed-result, missing-capability, cancellation/ownership and package-consumer checks establish software behavior. Physical devices, installed commercial providers and EMI are unvalidated. OpenTAP remains a managed JIT host; SDK Native AOT evidence is separate.

For interval stop holdoff and unit-aware spectra, see [the migration guide](https://github.com/josh-hemphill/instrument-components/blob/v0.4.0-alpha.2/docs-site/docs/csharp/counter-spectrum-migration.md). These APIs require the matching0.4.0-alpha.2 SDK/device cohort.


The experimental owning-helper integration adds `CatalogResultPublisher.Execute`
for fresh `SyncDeviceClient` or an explicitly held legacy `DeviceHandle`, and
`ExecuteAsync` for owning async clients and actual Native/Worker handles. Each
returns the validated reply with immutable request, selected-driver, mode and
available client-generation context from that dispatch. The publisher never
opens another device or retries an operation. Generated typed steps use the same
finite `CatalogResultPublisher.Publish`; hosts can also call
`TypedResults.Publish(request, reply, context, results, policy)`.

Choose publication policy on each step independently of resource ownership.
`LegacyCompatibleV1` uses the explicit stable IDs in
`spec/legacy-publication-operations.json` for old scalar projection. `TypedV1`
selects existing versioned quantity/boolean/count/acquisition tables. Both policies
return a `CatalogPublicationResult` with `LegacyProjectionRequired` for identity and generic sample replies, so the
host preserves its existing Identity/Sample rows using the result’s owned `Reply` (not the original caller collection); there is no invented generic
identity or series schema. Empty replies produce no table. Unsupported or
mismatched reply contracts fail before publication. `DispatchId` is host
correlation, never a hardware acquisition ID; commissioning remains host declared.
Time-trace output adds optional `Representation=PeakBins` to SpectrumTime.v1.
Readers must continue accepting older valid v1 tables without that additive field.

This integration is still under Council and distribution review. Synthetic
provider tests do not establish electrical timing, calibration or bench readiness.
