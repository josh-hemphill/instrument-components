using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
namespace InstrumentComponents.Workflows;

public enum EnvelopeEligibility { Eligible, Ineligible, NotApplicable }
public enum RequirementAvailability { Unknown, Unavailable, HostDeclared, EffectiveOpened }
public enum RequirementEvidenceSource { DescriptorEnvelope, HostDeclaration, EffectiveOpened, OwnedLifecyclePolicy }
public enum HostAuthority { ExclusiveEndpoint, AnalogBackplane, UngatedNormalMode, DbmCalibration }
public enum MessageFeature { RawBinary, StatusByte, AddressedDeviceClear, WholeOperationScope }
public sealed record RequirementFinding(string Requirement, EnvelopeEligibility Envelope,
    RequirementAvailability Availability, RequirementEvidenceSource Source, string Explanation);
/// <summary>Host declarations, not physical qualification. Null collections mean unknown; empty collections mean known absent. Missing keys in a nonempty sparse map stay unknown.</summary>
public sealed class EndpointFacts
{
    internal FrozenDictionary<CatalogOperation, bool>? Operations { get; }
    internal FrozenSet<uint>? Channels { get; }
    internal FrozenSet<string>? Modules { get; }
    internal FrozenDictionary<HostAuthority, bool>? Authorities { get; }
    internal FrozenDictionary<MessageFeature, bool>? MessageFeatures { get; }
    internal int? MaxBodyBytes { get; }
    public EndpointFacts(IEnumerable<KeyValuePair<CatalogOperation, bool>>? operations = null,
        IEnumerable<uint>? availableChannels = null, IEnumerable<string>? presentModules = null,
        IEnumerable<KeyValuePair<HostAuthority, bool>>? authorities = null,
        IEnumerable<KeyValuePair<MessageFeature, bool>>? messageFeatures = null, int? maxBodyBytes = null)
    {
        Operations = Capture.Map(operations, CatalogLifecycles.KnownOperations.Count);
        Channels = Capture.Channels(availableChannels);
        Modules = Capture.Modules(presentModules);
        Authorities = Capture.Map(authorities, Enum.GetValues<HostAuthority>().Length);
        MessageFeatures = Capture.Map(messageFeatures, Enum.GetValues<MessageFeature>().Length);
        if (maxBodyBytes is <= 0 or > 16777216) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Declared message body bound must be in 1..16777216 bytes.");
        MaxBodyBytes = maxBodyBytes;
    }
}
public sealed class WorkflowRequirements
{
    public ExecutionMode Mode { get; }
    public IReadOnlySet<CatalogOperation> Operations { get; }
    public IReadOnlySet<uint> Channels { get; }
    public IReadOnlySet<string> Modules { get; }
    public IReadOnlySet<HostAuthority> Authorities { get; }
    public IReadOnlySet<MessageFeature> MessageFeatures { get; }
    public int? MinimumBodyBytes { get; }
    public WorkflowRequirements(ExecutionMode mode, IEnumerable<CatalogOperation> operations,
        IEnumerable<uint>? channels = null, IEnumerable<string>? modules = null,
        IEnumerable<HostAuthority>? authorities = null, IEnumerable<MessageFeature>? messageFeatures = null, int? minimumBodyBytes = null)
    {
        if (!Enum.IsDefined(mode)) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Unknown execution mode.");
        ArgumentNullException.ThrowIfNull(operations);
        Mode = mode; Operations = PlanValidation.Requirements(operations).ToFrozenSet();
        foreach (var operation in Operations) _ = CatalogLifecycles.Role(operation);
        Channels = Capture.Channels(channels) ?? Array.Empty<uint>().ToFrozenSet();
        Modules = Capture.Modules(modules) ?? Array.Empty<string>().ToFrozenSet(StringComparer.Ordinal);
        Authorities = Capture.Enums(authorities ?? [], Enum.GetValues<HostAuthority>().Length);
        MessageFeatures = Capture.Enums(messageFeatures ?? [], Enum.GetValues<MessageFeature>().Length);
        if (minimumBodyBytes is <= 0 or > 16777216) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Required message body bound must be in 1..16777216 bytes.");
        MinimumBodyBytes = minimumBodyBytes;
    }
    /// <summary>Pure metadata inspection; never opens a provider or connector.</summary>
    public PreflightReport Inspect(DriverRegistry registry, DeviceCandidate candidate, DriverSelection? selection = null, EndpointFacts? facts = null)
        => Evaluate(registry.Inspect(candidate, selection), facts) with { Endpoint = new(candidate.Endpoint.Scheme, candidate.Endpoint.Address) };
    public PreflightReport Evaluate(DriverRegistrationSnapshot registration, EndpointFacts? facts = null)
        => EvaluateCore(registration, facts, null, null, null);
    /// <summary>Effective evidence is tied to this actual private opened client, never a caller-supplied capability set.</summary>
    public PreflightReport EvaluateOpened(SyncDeviceClient client, EndpointFacts? facts = null)
    { ArgumentNullException.ThrowIfNull(client); return EvaluateCore(client.Registration, facts, client.Operations, client.Binding.Mode, client.Snapshot.Health) with { Endpoint = client.Binding.Endpoint, Binding = client.Binding }; }
    public PreflightReport EvaluateOpened(AsyncDeviceClient client, EndpointFacts? facts = null)
    { ArgumentNullException.ThrowIfNull(client); return EvaluateCore(client.Registration, facts, client.Operations, client.Binding.Mode, client.Snapshot.Health) with { Endpoint = client.Binding.Endpoint, Binding = client.Binding }; }
    private PreflightReport EvaluateCore(DriverRegistrationSnapshot registration, EndpointFacts? facts, IReadOnlySet<Operation>? effectiveOpened, ExecutionMode? actualMode, ClientHealth? health)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var effective = effectiveOpened?.ToFrozenSet();
        var findings = new List<RequirementFinding>();
        bool mode = registration.ExecutionModes.Contains(Mode);
        findings.Add(new($"Mode:{Mode}", mode ? EnvelopeEligibility.Eligible : EnvelopeEligibility.Ineligible,
            !mode ? RequirementAvailability.Unavailable : actualMode is null ? RequirementAvailability.Unknown
                : actualMode == Mode ? RequirementAvailability.EffectiveOpened : RequirementAvailability.Unavailable,
            actualMode is null ? RequirementEvidenceSource.DescriptorEnvelope : RequirementEvidenceSource.EffectiveOpened,
            "Registration eligibility is not proof that this endpoint can open in the selected mode."));
        if (health is { } knownHealth)
            findings.Add(new("ClientAdmission", EnvelopeEligibility.NotApplicable,
                knownHealth == ClientHealth.Idle ? RequirementAvailability.EffectiveOpened : RequirementAvailability.Unavailable,
                RequirementEvidenceSource.EffectiveOpened, $"Actual owning client is {knownHealth}; this is host admission evidence, not physical qualification."));
        foreach (var operation in Operations.Order())
        {
            var runtime = CatalogOperations.Runtime(operation);
            bool eligible = registration.Operations.Contains(runtime);
            bool allowed = CatalogLifecycles.Role(operation) != CatalogLifecycleRole.UnsupportedCrossCall;
            var declared = Declared(facts?.Operations, operation);
            var availability = !eligible || !allowed ? RequirementAvailability.Unavailable : effective is not null
                ? effective.Contains(runtime) ? RequirementAvailability.EffectiveOpened : RequirementAvailability.Unavailable
                : declared.HasValue
                    ? declared.Value ? RequirementAvailability.HostDeclared : RequirementAvailability.Unavailable : RequirementAvailability.Unknown;
            var source = !allowed ? RequirementEvidenceSource.OwnedLifecyclePolicy
                : !eligible ? RequirementEvidenceSource.DescriptorEnvelope : effective is not null ? RequirementEvidenceSource.EffectiveOpened
                : declared.HasValue ? RequirementEvidenceSource.HostDeclaration : RequirementEvidenceSource.DescriptorEnvelope;
            findings.Add(new($"Operation:{operation}", eligible ? EnvelopeEligibility.Eligible : EnvelopeEligibility.Ineligible, availability, source,
                allowed ? "Effective opened operations override declarations; descriptor eligibility alone leaves endpoint support unknown." : "This operation requires a lifecycle contract outside owned v1; legacy SDK support is unchanged."));
        }
        foreach (var channel in Channels.Order()) AddFact(findings, $"Channel:{channel}", facts?.Channels is { } channels ? channels.Contains(channel) : null);
        foreach (var module in Modules.Order(StringComparer.Ordinal)) AddFact(findings, $"Module:{module}", facts?.Modules is { } modules ? modules.Contains(module) : null);
        foreach (var authority in Authorities.Order()) AddFact(findings, $"Authority:{authority}", Declared(facts?.Authorities, authority));
        foreach (var feature in MessageFeatures.Order()) AddFact(findings, $"MessageFeature:{feature}", Declared(facts?.MessageFeatures, feature));
        if (MinimumBodyBytes is { } bound) AddFact(findings, $"BodyBytes>={bound}", facts?.MaxBodyBytes is { } actual ? actual >= bound : null);
        return new(registration.Evidence, Array.AsReadOnly(findings.ToArray()));
    }
    private static bool? Declared<T>(IReadOnlyDictionary<T, bool>? values, T key) where T : notnull
        => values is null ? null : values.Count == 0 ? false : values.TryGetValue(key, out var value) ? value : null;
    private static void AddFact(List<RequirementFinding> findings, string requirement, bool? known)
        => findings.Add(new(requirement, EnvelopeEligibility.NotApplicable,
            known is true ? RequirementAvailability.HostDeclared : known is false ? RequirementAvailability.Unavailable : RequirementAvailability.Unknown,
            RequirementEvidenceSource.HostDeclaration, "Host declaration only; no hidden probe or physical qualification."));
}
public sealed record PreflightReport(MatchEvidence Selection, IReadOnlyList<RequirementFinding> Findings, Endpoint? Endpoint = null, BindingContext? Binding = null)
{
    public bool HasKnownFailure => Findings.Any(f => f.Envelope == EnvelopeEligibility.Ineligible || f.Availability == RequirementAvailability.Unavailable);
    public bool HasUnknown => Findings.Any(f => f.Availability == RequirementAvailability.Unknown);
}
internal static class Capture
{
    internal static FrozenDictionary<T, bool>? Map<T>(IEnumerable<KeyValuePair<T, bool>>? source, int max) where T : struct, Enum
    {
        if (source is null) return null;
        var values = source.Take(max + 1).ToArray();
        if (values.Length > max || values.Any(p => !Enum.IsDefined(p.Key)) || values.Select(p => p.Key).Distinct().Count() != values.Length)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Unknown, duplicate, or oversized fact map.");
        return values.ToFrozenDictionary();
    }
    internal static FrozenSet<T> Enums<T>(IEnumerable<T> source, int max) where T : struct, Enum
    {
        var values = source.Take(max + 1).ToArray();
        if (values.Length > max || values.Any(value => !Enum.IsDefined(value))) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Unknown or oversized requirement set.");
        return values.ToFrozenSet();
    }
    internal static FrozenSet<uint>? Channels(IEnumerable<uint>? source)
    {
        if (source is null) return null;
        var values = source.Take(1025).ToArray();
        if (values.Length > 1024 || values.Any(value => value == 0)) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Channel facts require at most1024 positive channels.");
        return values.ToFrozenSet();
    }
    internal static FrozenSet<string>? Modules(IEnumerable<string>? source)
    {
        if (source is null) return null;
        var values = source.Take(17).ToArray();
        if (values.Length > 16 || values.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 128)) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Module facts require at most16 bounded names.");
        return values.ToFrozenSet(StringComparer.Ordinal);
    }
}
