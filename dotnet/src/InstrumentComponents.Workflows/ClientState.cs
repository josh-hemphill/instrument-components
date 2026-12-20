using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Workflows;

// Only metadata under this gate. Runtime calls, clocks, cancellation callbacks,
// provider disposal, and argument enumeration always execute outside it.
internal sealed class ClientState(BindingContext binding, IReadOnlySet<Operation> operations)
{
    internal sealed class Owner
    {
        internal bool Disposed;
        internal bool Captured;
        internal object? SubOwner;
        internal readonly FrozenSet<CatalogOperation> Required;
        internal readonly List<DispatchReceipt> Dispatches = [];
        internal long PayloadCost;
        internal Owner(FrozenSet<CatalogOperation> required) { Required = required; }
    }
    internal sealed class Permit(ClientState state, Owner? owner, CatalogLifecycleRole role, BackendOwnership before, CatalogOperation operation, bool retirement, object? subOwner) : IDisposable
    {
        internal ClientState State { get; } = state;
        internal Owner? Owner { get; } = owner;
        internal CatalogLifecycleRole Role { get; } = role;
        internal BackendOwnership Before { get; } = before;
        internal CatalogOperation Operation { get; } = operation;
        internal bool Retirement { get; } = retirement;
        internal object? SubOwner { get; } = subOwner;
        internal BackendOwnership? ScopeTransition;
        public void Dispose() => State.Release(this);
    }
    private readonly object _gate = new();
    private Owner? _owner;
    private bool _active;
    private bool _providerPossible;
    private Permit? _permit;
    private DelayClaim? _delay;
    private bool _closing;
    private bool? _shutdownPolicy;
    private int _closeVersion;
    private bool _closed;
    private bool _quarantined;
    private BackendOwnership _backend;
    private DispatchReceipt? _last;
    internal BindingContext Binding { get; } = binding;
    internal IReadOnlySet<Operation> Operations { get; } = operations;
    private ClientSnapshot ReadSnapshot() => new(Binding, _closed ? ClientHealth.Closed : _closing ? ClientHealth.Closing : _quarantined ? ClientHealth.Quarantined : _active ? ClientHealth.Active : _owner is not null ? ClientHealth.Reserved : ClientHealth.Idle, _backend, _active, _last);
    internal ClientSnapshot Snapshot { get { lock (_gate) return ReadSnapshot(); } }
    internal void Require(IEnumerable<CatalogOperation> required)
    {
        foreach (var operation in required)
        {
            _ = CatalogLifecycles.Role(operation);
            if (!Operations.Contains(CatalogOperations.Runtime(operation)))
                throw new DriverException(DriverErrorKind.UnsupportedOperation, $"Effective opened capabilities lack {operation}.");
        }
    }
    private void Available()
    {
        if (_closing) throw new WorkflowException(WorkflowErrorCode.Closing, "Client close requested.");
        if (_active) throw new WorkflowException(WorkflowErrorCode.Busy, "Client call has not finished result acceptance; admission never queues.");
        if (_quarantined) throw new WorkflowException(WorkflowErrorCode.Quarantined, "Owned state is fenced; use explicit authorized retirement or close.");
    }
    internal Owner Reserve(FrozenSet<CatalogOperation> required)
    {
        Require(required);
        if (required.Any(o => CatalogLifecycles.Role(o) == CatalogLifecycleRole.UnsupportedCrossCall))
            throw new WorkflowException(WorkflowErrorCode.UnsupportedLifecycle, "A requested operation has no owned v1 lifecycle contract.");
        lock (_gate)
        {
            Available();
            if (_owner is not null) throw new WorkflowException(WorkflowErrorCode.Reserved, "Another reservation owns this client.");
            return _owner = new(required);
        }
    }
    internal Permit Admit(CatalogRequest request, Owner? owner, bool retirement = false, object? subOwner = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate(); // finite sealed generated requests; outside gate
        var operation = request.Operation;
        var role = CatalogLifecycles.Role(operation);
        var payloadCost = Math.Max(16L, request.Arguments.Values.Sum(argument => 16L + (argument.SelectionValue?.Channels.Count ?? 0) * 4L + (argument.Token?.Length ?? 0) * 2L));
        Require([operation]);
        lock (_gate)
        {
            if (_owner?.SubOwner is { } held && !ReferenceEquals(held, subOwner))
                throw new WorkflowException(WorkflowErrorCode.Busy, "A finite cleanup run owns this reservation.");
            if (retirement)
            {
                if (_closing) throw new WorkflowException(WorkflowErrorCode.Closing, "Client close requested.");
                if (_active) throw new WorkflowException(WorkflowErrorCode.Busy, "Cannot retire active provider work.");
                if (_owner is not null && !ReferenceEquals(owner, _owner) && !_owner.Disposed)
                    throw new WorkflowException(WorkflowErrorCode.Reserved, "Only the current owner can retire retained state.");
            }
            else Available();
            if (owner is not null && (!ReferenceEquals(_owner, owner) || owner.Disposed))
                throw new WorkflowException(WorkflowErrorCode.InvalidOwner, "Reservation is disposed, revoked, or belongs to another generation.");
            if (!retirement && !ReferenceEquals(_owner, owner))
                throw new WorkflowException(WorkflowErrorCode.Reserved, "Another reservation owns this client.");
            if (!retirement && owner is not null && !owner.Required.Contains(operation))
                throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Operation is outside this reservation's declared requirements.");
            if (owner is not null && owner.Dispatches.Count >= (retirement ? 1000097 : subOwner is null ? 1000032 : 1000096))
                throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Reservation dispatch journal bound exhausted; resource close remains available.");
            if (owner is not null && !retirement && owner.PayloadCost + payloadCost > (subOwner is null ? 32000000 : 32270000))
                throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Bounded dispatch journal payload exhausted; authorized retirement and close remain available.");
            if (!retirement) ValidateRole(role, owner);
            if (owner is not null) owner.PayloadCost += payloadCost;
            var permit = new Permit(this, owner, role, _backend, operation, retirement, subOwner);
            _permit = permit; _active = true; _providerPossible = false;
            return permit;
        }
    }
    private void ValidateRole(CatalogLifecycleRole role, Owner? owner)
    {
        bool allowed = role switch
        {
            CatalogLifecycleRole.UnsupportedCrossCall => false,
            CatalogLifecycleRole.Atomic or CatalogLifecycleRole.Configuration or CatalogLifecycleRole.ExplicitRetirement => _backend is BackendOwnership.None or BackendOwnership.SweepConsumed,
            CatalogLifecycleRole.PollBegin or CatalogLifecycleRole.ScopeSingle or CatalogLifecycleRole.SweepSingle or CatalogLifecycleRole.FreshTimeCapture => owner is not null && _backend is BackendOwnership.None or BackendOwnership.SweepConsumed,
            CatalogLifecycleRole.PollRead or CatalogLifecycleRole.PollEnd => owner is not null && _backend == BackendOwnership.PollingActive,
            CatalogLifecycleRole.ScopeWait or CatalogLifecycleRole.ScopePoll or CatalogLifecycleRole.ScopeAbort => owner is not null && _backend == BackendOwnership.ScopePending,
            CatalogLifecycleRole.ScopeFetch => owner is not null && _backend == BackendOwnership.ScopeComplete,
            CatalogLifecycleRole.SweepReady => owner is not null && _backend is BackendOwnership.SweepPending or BackendOwnership.SweepComplete,
            CatalogLifecycleRole.SweepFetch => owner is not null && _backend == BackendOwnership.SweepComplete,
            _ => false,
        };
        if (!allowed) throw new WorkflowException(WorkflowErrorCode.UnsupportedLifecycle, $"Role {role} cannot run in {_backend}; use a qualified finite recipe/reservation.");
    }
    internal void Finish(Permit permit, InvocationResult result, bool retirement = false)
    {
        lock (_gate)
        {
            _providerPossible = false;
            _last = result.Receipt;
            permit.Owner?.Dispatches.Add(result.Receipt);
            if (_closed) return; // a later facade continuation cannot undo proven close
            if (result.Failure is null && result.Receipt.ValueValidated)
            {
                if (permit.Role == CatalogLifecycleRole.ScopeSingle && permit.Owner is { } owner)
                    owner.Captured = false;
                // The validated runtime reply still needs the caller's budget and owner checks.
                // Keep ownership pending until Accept. Release fences any unaccepted reply.
                if (permit.Role is CatalogLifecycleRole.ScopePoll or CatalogLifecycleRole.ScopeAbort)
                    permit.ScopeTransition = (permit.Role, result.Value) switch
                    {
                        (CatalogLifecycleRole.ScopePoll, CatalogReply.State { Value: true }) => BackendOwnership.ScopeComplete,
                        (CatalogLifecycleRole.ScopePoll, CatalogReply.State { Value: false }) => BackendOwnership.ScopePending,
                        (CatalogLifecycleRole.ScopeAbort, CatalogReply.Empty) => BackendOwnership.None,
                        _ => BackendOwnership.Unknown,
                    };
                _backend = retirement ? BackendOwnership.None : permit.Role switch
                {
                    CatalogLifecycleRole.PollBegin => BackendOwnership.PollingActive,
                    CatalogLifecycleRole.PollEnd or CatalogLifecycleRole.ExplicitRetirement => BackendOwnership.None,
                    CatalogLifecycleRole.ScopeSingle => BackendOwnership.ScopePending,
                    CatalogLifecycleRole.ScopeWait => BackendOwnership.ScopeComplete,
                    CatalogLifecycleRole.SweepSingle => BackendOwnership.SweepPending,
                    CatalogLifecycleRole.SweepReady => result.Value is CatalogReply.State { Value: false } ? BackendOwnership.SweepPending : BackendOwnership.SweepComplete,
                    CatalogLifecycleRole.SweepFetch or CatalogLifecycleRole.FreshTimeCapture => BackendOwnership.SweepConsumed,
                    _ => permit.Before,
                };
                if (retirement && !result.Receipt.RuntimeRecoveryRequired)
                {
                    _quarantined = false;
                    if (_owner is not null) _owner.Disposed = true;
                    _owner = null;
                }
            }
            else if (result.Receipt.Disposition != DispatchDisposition.NeverDispatched)
            {
                _backend = BackendOwnership.Unknown;
                _quarantined = true;
            }
            if (result.Receipt.RuntimeRecoveryRequired) _quarantined = true;
        }
    }
    internal void ProviderStarting(Permit permit, IReadOnlyList<CleanupAuthority>? dependencies = null, bool actorPending = false)
    {
        var states = (dependencies ?? []).Select(authority => authority.State).Append(this)
            .Distinct().OrderBy(state => state.Binding.ClientId).ToArray();
        int entered = 0;
        try
        {
            foreach (var state in states) { Monitor.Enter(state._gate); entered++; }
            if (!ReferenceEquals(_permit, permit)) throw new WorkflowException(WorkflowErrorCode.InvalidOwner, "Invocation permit is no longer current.");
            if (_closing) throw new WorkflowException(WorkflowErrorCode.Closing, "Close won before runtime dispatch.");
            if (_quarantined && !permit.Retirement) throw new WorkflowException(WorkflowErrorCode.Quarantined, "Invocation owner is fenced.");
            if (permit.Owner is { } owner && (!ReferenceEquals(_owner, owner) || owner.Disposed))
                throw new WorkflowException(WorkflowErrorCode.InvalidOwner, "Invocation owner was revoked before dispatch.");
            foreach (var dependency in dependencies ?? [])
                if (!dependency.EligibleUnderGate(permit, actorPending))
                    throw new WorkflowException(WorkflowErrorCode.PrerequisiteRevoked, "A prerequisite participant was revoked before this action's admission.");
            _providerPossible = true;
        }
        finally { for (int index = entered - 1; index >= 0; index--) Monitor.Exit(states[index]._gate); }
    }
    private void Release(Permit permit)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_permit, permit)) return;
            if (!_closed && permit.ScopeTransition is not null)
            {
                _backend = BackendOwnership.Unknown;
                _quarantined = true;
            }
            _permit = null; _active = false; _providerPossible = false;
            ReleaseCleanDisposedOwner(permit.Owner);
        }
    }
    private void ReleaseCleanDisposedOwner(Owner? owner)
    {
        if (owner is not null && ReferenceEquals(_owner, owner) && owner.Disposed && !_active && !_quarantined && !_closing
            && owner.SubOwner is null && _backend is BackendOwnership.None or BackendOwnership.SweepConsumed)
            _owner = null;
    }
    internal IDisposable EnterDelay(Owner owner)
    {
        lock (_gate)
        {
            Available();
            if (!ReferenceEquals(_owner, owner) || owner.Disposed) throw new WorkflowException(WorkflowErrorCode.InvalidOwner, "Delay reservation is stale.");
            if (owner.SubOwner is not null) throw new WorkflowException(WorkflowErrorCode.Busy, "Cleanup owns this reservation.");
            var claim = new DelayClaim(this, owner);
            _active = true; _providerPossible = false; _delay = claim; // no runtime/provider/board lease
            return claim;
        }
    }
    private sealed class DelayClaim(ClientState state, Owner owner) : IDisposable
    {
        public void Dispose() { lock (state._gate) {
            if (!ReferenceEquals(state._delay, this)) return;
            state._delay = null; state._active = false; state.ReleaseCleanDisposedOwner(owner);
        } }
    }
    internal int ReadDispatchCount(Owner owner) { lock (_gate) return owner.Dispatches.Count; }
    internal DispatchReceipt? ReadDispatchSince(Owner owner, int count)
    { lock (_gate) return owner.Dispatches.Count > count ? owner.Dispatches[^1] : null; }
    internal IReadOnlyList<DispatchReceipt> ReadDispatches(Owner owner)
    { lock (_gate) return Array.AsReadOnly(owner.Dispatches.ToArray()); }
    internal void ValidateOwner(Owner owner)
    {
        lock (_gate)
        {
            if (_closing || _quarantined || !ReferenceEquals(_owner, owner) || owner.Disposed)
                throw new WorkflowException(_closing ? WorkflowErrorCode.Closing : WorkflowErrorCode.InvalidOwner, "Reservation is revoked.");
            if (owner.SubOwner is not null) throw new WorkflowException(WorkflowErrorCode.Busy, "Cleanup owns this reservation.");
        }
    }
    internal void Accept(Owner owner, CatalogOperation operation, object? subOwner = null)
    {
        lock (_gate)
        {
            if (owner.SubOwner is { } held && !ReferenceEquals(held, subOwner))
                throw new WorkflowException(WorkflowErrorCode.Busy, "Cleanup owns this reservation.");
            if (_closing || _quarantined || !ReferenceEquals(_owner, owner) || owner.Disposed)
                throw new WorkflowException(_closing ? WorkflowErrorCode.Closing : WorkflowErrorCode.InvalidOwner, "Reservation can no longer accept this result.");
            if (_permit is { ScopeTransition: { } next } permit)
            {
                if (permit.Operation != operation || !ReferenceEquals(permit.Owner, owner) || next == BackendOwnership.Unknown)
                    throw new WorkflowException(WorkflowErrorCode.Quarantined, "Unverified scope transition.");
                _backend = next;
                permit.ScopeTransition = null;
            }
            if (CatalogLifecycles.Role(operation) == CatalogLifecycleRole.ScopeFetch) owner.Captured = true;
        }
    }
    internal ClientSnapshot Complete(Owner owner)
    {
        lock (_gate)
        {
            Available();
            if (!ReferenceEquals(_owner, owner) || owner.Disposed) throw new WorkflowException(WorkflowErrorCode.InvalidOwner, "Reservation is no longer active.");
            if (owner.SubOwner is not null) throw new WorkflowException(WorkflowErrorCode.Busy, "Cleanup owns this reservation.");
            if (_backend is not (BackendOwnership.None or BackendOwnership.SweepConsumed) && !(_backend == BackendOwnership.ScopeComplete && owner.Captured))
                throw new WorkflowException(WorkflowErrorCode.Incomplete, "Logical completion cannot retire acquired backend state.");
            if (_backend == BackendOwnership.ScopeComplete) _backend = BackendOwnership.None;
            owner.Disposed = true; _owner = null;
            return ReadSnapshot(); // capture actual terminal metadata before another admission
        }
    }
    internal ClientSnapshot Dispose(Owner owner)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_owner, owner) && !owner.Disposed)
            {
                owner.Disposed = true;
                if (_providerPossible || owner.SubOwner is not null || _backend is not (BackendOwnership.None or BackendOwnership.SweepConsumed)) _quarantined = true;
                else if (!_active) _owner = null;
            }
            return ReadSnapshot();
        }
    }
    internal void Quarantine(Owner owner) { lock (_gate) if (ReferenceEquals(_owner, owner)) _quarantined = true; }
    internal CleanupAuthority ClaimCleanup(Owner owner, object subOwner)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_owner, owner)) throw new WorkflowException(WorkflowErrorCode.InvalidOwner, "Cleanup reservation is structurally stale or belongs to another owner.");
            if (_closing || _quarantined || _active || owner.Disposed || owner.SubOwner is not null
                || _backend is not (BackendOwnership.None or BackendOwnership.SweepConsumed))
                return new(this, owner, subOwner, null, "Unknown: current participant is unresolved, busy, retained, or closing; no action is authorized in this run.");
            owner.SubOwner = subOwner;
            return new(this, owner, subOwner, new CleanupClaim(this, owner, subOwner), null);
        }
    }
    internal sealed class CleanupAuthority(ClientState state, Owner owner, object marker, IDisposable? claim, string? blockedReason) : IDisposable
    {
        internal ClientState State { get; } = state;
        internal string? BlockedReason { get; } = blockedReason;
        internal bool EligibleUnderGate(Permit? current, bool actorPending = false)
            => BlockedReason is null && ReferenceEquals(State._owner, owner) && !owner.Disposed
                && ReferenceEquals(owner.SubOwner, marker) && !State._closing && !State._quarantined
                && (!State._active || current is not null && ReferenceEquals(State._permit, current) && (!State._providerPossible || actorPending))
                && State._backend is BackendOwnership.None or BackendOwnership.SweepConsumed;
        internal bool IsEligible { get { lock (State._gate) return EligibleUnderGate(null); } }
        internal static void CheckLive(IReadOnlyList<CleanupAuthority> dependencies, Permit? current)
        {
            var states = dependencies.Select(authority => authority.State).Concat(current is null ? [] : new[] { current.State })
                .Distinct().OrderBy(state => state.Binding.ClientId).ToArray();
            int entered = 0;
            try
            {
                foreach (var state in states) { Monitor.Enter(state._gate); entered++; }
                foreach (var dependency in dependencies)
                    if (!dependency.EligibleUnderGate(current)) throw new WorkflowException(WorkflowErrorCode.PrerequisiteRevoked, "Prerequisite was revoked before action acceptance.");
            }
            finally { for (int index = entered - 1; index >= 0; index--) Monitor.Exit(states[index]._gate); }
        }
        public void Dispose() => claim?.Dispose();
    }
    private sealed class CleanupClaim(ClientState state, Owner owner, object subOwner) : IDisposable
    {
        public void Dispose() { lock (state._gate) if (ReferenceEquals(owner.SubOwner, subOwner)) owner.SubOwner = null; }
    }
    internal bool RequestClose(bool shutdown) { lock (_gate) { if (_shutdownPolicy is null) { _shutdownPolicy = shutdown; _closeVersion++; } _closing = true; if (_owner is not null) _owner.Disposed = true; return _shutdownPolicy.Value; } }
    internal (bool Requested, bool Completed, bool? Policy, int Version) CloseState
    { get { lock (_gate) return (_closing, _closed, _shutdownPolicy, _closeVersion); } }
    internal void Closed(bool released) { lock (_gate) { if (!_closed) _closeVersion++; _closed = true; _backend = released ? BackendOwnership.Closed : BackendOwnership.Unknown; } }
}
