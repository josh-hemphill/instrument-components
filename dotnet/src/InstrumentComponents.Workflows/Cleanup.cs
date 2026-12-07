using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Workflows;

/// <summary>Finite addressed actions only. No reset, IFC, global/analog-bus clear, arbitrary commands, or user callbacks.</summary>
public abstract record CleanupAction
{
    private CleanupAction() { }
    public sealed record DisableDcOutput(uint Channel) : CleanupAction;
    public sealed record VerifyDcOutputOff(uint Channel) : CleanupAction;
    public sealed record DisableRfOutput : CleanupAction;
    public sealed record VerifyRfOutputOff : CleanupAction;
    public sealed record DisableFunctionOutput : CleanupAction;
    public sealed record OpenChannels(ChannelSelection Channels) : CleanupAction;
    public sealed record VerifyChannelOpen(uint Channel) : CleanupAction;
    internal CatalogRequest Request => this switch
    {
        DisableDcOutput value => new DcPowerSupplyOutputEnableRequest(value.Channel, false),
        VerifyDcOutputOff value => new DcPowerSupplyOutputStateQueryRequest(value.Channel),
        DisableRfOutput => new RfSignalGeneratorOutputEnableRequest(false),
        VerifyRfOutputOff => new RfSignalGeneratorOutputStateQueryRequest(),
        DisableFunctionOutput => new FunctionGeneratorOutputEnableRequest(false),
        OpenChannels value => new SwitchOpenChannelsRequest(value.Channels),
        VerifyChannelOpen value => new SwitchChannelIsClosedRequest(value.Channel),
        _ => throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Unknown finite cleanup action."),
    };
    internal bool RequiresFalse => this is VerifyDcOutputOff or VerifyRfOutputOff or VerifyChannelOpen;
}
public sealed class CleanupStep
{
    public string Id { get; }
    public Guid ClientId { get; }
    public CleanupAction Action { get; }
    public bool HostAuthorized { get; }
    public IReadOnlyList<string> RequiresSucceeded { get; }
    public CleanupStep(string id, Guid clientId, CleanupAction action, bool hostAuthorized, IEnumerable<string>? requiresSucceeded = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        var dependencies = (requiresSucceeded ?? []).Take(65).ToArray();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || clientId == Guid.Empty || dependencies.Length > 64
            || dependencies.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 128)
            || dependencies.Distinct(StringComparer.Ordinal).Count() != dependencies.Length)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Cleanup IDs and dependency lists must be bounded, nonempty and unique.");
        action.Request.Validate();
        Id = id; ClientId = clientId; Action = action; HostAuthorized = hostAuthorized; RequiresSucceeded = Array.AsReadOnly(dependencies);
    }
}
/// <summary>Host chooses topology eligibility and ordering. Readback is command-state evidence, never electrical isolation.</summary>
public sealed class CleanupPlan
{
    public IReadOnlyList<CleanupStep> Steps { get; }
    public CleanupPlan(IEnumerable<CleanupStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var copy = steps.Take(65).ToArray();
        if (copy.Length > 64) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Cleanup plans are limited to64 steps.");
        var preceding = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in copy)
        {
            if (step is null || step.RequiresSucceeded.Any(id => !preceding.Contains(id)) || !preceding.Add(step.Id))
                throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Cleanup dependencies must refer to distinct preceding steps.");
        }
        Steps = Array.AsReadOnly(copy);
    }
}
/// <summary>Binds only an existing logical reservation; never adopts a raw SDK/provider handle.</summary>
public sealed class CleanupParticipant
{
    private readonly DeviceReservation? _sync;
    private readonly AsyncDeviceReservation? _async;
    private CleanupParticipant(DeviceReservation reservation) { _sync = reservation; }
    private CleanupParticipant(AsyncDeviceReservation reservation) { _async = reservation; }
    public static CleanupParticipant From(DeviceReservation reservation) { ArgumentNullException.ThrowIfNull(reservation); return new(reservation); }
    public static CleanupParticipant From(AsyncDeviceReservation reservation) { ArgumentNullException.ThrowIfNull(reservation); return new(reservation); }
    public BindingContext Binding => Snapshot.Binding;
    internal ClientSnapshot Snapshot => _sync?.Snapshot ?? _async!.Snapshot;
    internal bool Synchronous => _sync is not null;
    internal IReadOnlySet<CatalogOperation> Declared => _sync?.DeclaredOperations ?? _async!.DeclaredOperations;
    internal Lease Claim() => new(this);
    internal sealed class Lease : IDisposable
    {
        private readonly CleanupParticipant _target;
        private readonly object _marker = new();
        internal readonly ClientState.CleanupAuthority Authority;
        internal Lease(CleanupParticipant target)
        { _target = target; Authority = target._sync?.ClaimCleanup(_marker) ?? target._async!.ClaimCleanup(_marker); }
        internal BindingContext Binding => _target.Binding;
        internal ClientSnapshot Snapshot => _target.Snapshot;
        internal ValueTask<InvocationResult> Invoke(CatalogRequest request, CancellationToken token, IReadOnlyList<ClientState.CleanupAuthority> dependencies, Budget budget)
            => _target._sync is not null ? new(_target._sync.Cleanup(request, token, _marker, dependencies, budget)) : new(_target._async!.CleanupAsync(request, token, _marker, dependencies, budget));
        internal void Accept(CatalogOperation operation)
        { if (_target._sync is not null) _target._sync.AcceptCleanup(operation, _marker); else _target._async!.AcceptCleanup(operation, _marker); }
        internal void Quarantine() { if (_target._sync is not null) _target._sync.Quarantine(); else _target._async!.Quarantine(); }
        public void Dispose() => Authority.Dispose();
    }

}
public static class CleanupRunner
{
    public static IReadOnlyList<CleanupOutcome> Run(CleanupPlan plan, IEnumerable<CleanupParticipant> participants,
        WorkflowOptions options, CancellationToken cancellationToken = default)
        => RecipeEngine.Blocking(Execute(plan, Prepare(plan, participants, true), options, cancellationToken));
    public static Task<IReadOnlyList<CleanupOutcome>> RunAsync(CleanupPlan plan, IEnumerable<CleanupParticipant> participants,
        WorkflowOptions options, CancellationToken cancellationToken = default)
        => Execute(plan, Prepare(plan, participants, false), options, cancellationToken);
    private static Dictionary<Guid, CleanupParticipant> Prepare(CleanupPlan plan, IEnumerable<CleanupParticipant> participants, bool synchronous)
    {
        ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(participants);
        var copy = participants.Take(65).ToArray();
        if (copy.Length > 64 || copy.Any(value => value is null || value.Synchronous != synchronous)
            || copy.Select(value => value.Binding.ClientId).Distinct().Count() != copy.Length)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Cleanup needs at most64 distinct participants in the selected execution mode.");
        var indexed = copy.ToDictionary(value => value.Binding.ClientId);
        // Validate every target/operation before the first cleanup dispatch.
        foreach (var step in plan.Steps)
            if (!indexed.TryGetValue(step.ClientId, out var target) || !target.Declared.Contains(step.Action.Request.Operation))
                throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Cleanup target or operation was not declared in its reservation.");
        return indexed;
    }
    private static async Task<IReadOnlyList<CleanupOutcome>> Execute(CleanupPlan plan, Dictionary<Guid, CleanupParticipant> participants,
        WorkflowOptions options, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var claims = new Claims(plan, participants); // all eligible current owners before callbacks or I/O
        var budget = new Budget(options, cleanup: true);
        using var timeout = new CancellationTokenSource(options.CleanupTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        var outcomes = new List<CleanupOutcome>(); var completed = new Dictionary<string, bool>(StringComparer.Ordinal);
        var stepsById = plan.Steps.ToDictionary(step => step.Id, StringComparer.Ordinal);
        foreach (var step in plan.Steps)
        {
            var target = claims.Participants[step.ClientId];
            var required = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(step.RequiresSucceeded);
            while (pending.TryPop(out var id))
                if (required.Add(id)) foreach (var previous in stepsById[id].RequiresSucceeded) pending.Push(previous);
            var dependencies = required.Select(id => claims.Participants[stepsById[id].ClientId].Authority).Distinct().ToArray();
            var snapshot = target.Snapshot;
            string? skip = target.Authority.BlockedReason is { } blocked ? blocked : !step.HostAuthorized ? "SkippedUnsafe: host has not authorized this addressed action."
                : required.Any(id => !completed[id]) ? "SkippedUnsafe: a required prior step did not succeed."
                : dependencies.Any(authority => !authority.IsEligible) ? "Unknown: prerequisite participant was revoked; prior confirmation is no longer eligible."
                : snapshot.CallActive || snapshot.Health is ClientHealth.Quarantined or ClientHealth.Closing or ClientHealth.Closed
                    || snapshot.Backend is not (BackendOwnership.None or BackendOwnership.SweepConsumed) ? "Unknown: target ownership/drain is unresolved; no action attempted." : null;
            if (skip is not null)
            {
                outcomes.Add(new(step.Id, false, false, skip, null,
                    skip.StartsWith("Unknown:", StringComparison.Ordinal) ? CleanupDisposition.Unknown : CleanupDisposition.SkippedUnsafe, null, target.Binding));
                completed.Add(step.Id, false); continue;
            }
            bool attempted = false; Exception? failure = null; DispatchReceipt? dispatch = null; CleanupDisposition disposition = CleanupDisposition.Succeeded;
            try
            {
                budget.Check(linked.Token);
                attempted = true; // host API attempt, not proof of wire traffic
                using var result = await target.Invoke(step.Action.Request, linked.Token, dependencies, budget).ConfigureAwait(false);
                dispatch = result.Receipt;
                var reply = result.RequireValue();
                if (step.Action.RequiresFalse && reply.IntoBoolean())
                    throw new WorkflowException(WorkflowErrorCode.MetadataMismatch, "Readback did not acknowledge the required off/open state; no electrical isolation claim is made.");
                budget.Check(linked.Token);
                ClientState.CleanupAuthority.CheckLive(dependencies, result.Frontend as ClientState.Permit);
                target.Accept(step.Action.Request.Operation);
            }
            catch (Exception error)
            {
                failure = error;
                disposition = error is WorkflowException { Code: WorkflowErrorCode.PrerequisiteRevoked }
                    ? dispatch?.Disposition == DispatchDisposition.Completed ? CleanupDisposition.Unknown : CleanupDisposition.SkippedUnsafe
                    : target.Snapshot.Health == ClientHealth.Quarantined ? CleanupDisposition.Unknown : CleanupDisposition.Failed;
                if (error is OperationCanceledException or WorkflowException { Code: WorkflowErrorCode.Deadline })
                {
                    if (attempted) { target.Quarantine(); disposition = CleanupDisposition.Unknown; }
                }
            }
            if (failure is WorkflowException { Code: WorkflowErrorCode.MetadataMismatch } && step.Action.RequiresFalse)
            {
                // A contradictory readback invalidates every earlier proof for this
                // participant. Later dependents cannot select an older favorable ID.
                foreach (var prior in plan.Steps.TakeWhile(previous => previous.Id != step.Id).Where(previous => previous.ClientId == step.ClientId))
                    if (completed.ContainsKey(prior.Id)) completed[prior.Id] = false;
            }
            completed.Add(step.Id, failure is null);
            outcomes.Add(new(step.Id, attempted, failure is null, null, failure, disposition, dispatch, target.Binding));
        }
        return Array.AsReadOnly(outcomes.ToArray());
    }
    private sealed class Claims : IDisposable
    {
        internal readonly Dictionary<Guid, CleanupParticipant.Lease> Participants = [];
        internal Claims(CleanupPlan plan, Dictionary<Guid, CleanupParticipant> participants)
        {
            try
            {
                foreach (var id in plan.Steps.Select(step => step.ClientId).Distinct().Order())
                    Participants.Add(id, participants[id].Claim());
            }
            catch { Dispose(); throw; }
        }
        public void Dispose() { foreach (var lease in Participants.Values.Reverse()) lease.Dispose(); }
    }

}
