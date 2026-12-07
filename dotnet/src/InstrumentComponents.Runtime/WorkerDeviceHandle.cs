using System.Collections.Concurrent;
using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using static InstrumentComponents.Runtime.DriverRegistry;
using CatalogReply = InstrumentComponents.Drivers.Catalog.CatalogReply;
using CatalogRequest = InstrumentComponents.Drivers.Catalog.CatalogRequest;
using ICatalogBackend = InstrumentComponents.Drivers.Catalog.ICatalogBackend;
using SpectrumAnalyzerReadSweepCompleteRequest = InstrumentComponents.Drivers.Catalog.SpectrumAnalyzerReadSweepCompleteRequest;

namespace InstrumentComponents.Runtime;

public sealed partial class DriverRegistry
{
    public async Task<WorkerDeviceHandle> OpenWorkerAsync(DeviceCandidate candidate, DriverSelection? selection = null,
        IEnumerable<Operation>? required = null, ConnectionOwnership ownership = ConnectionOwnership.Owned, CancellationToken cancellationToken = default)
    {
        using var shadow = CatalogInvocationFrame.Shadow();
        ValidateOwnership(ownership);
        cancellationToken.ThrowIfCancellationRequested();
        var evidence = Select(candidate, selection); var registration = _registrations[evidence.DriverId];
        if (!registration.Modes.Contains(ExecutionMode.WorkerAsync)) throw Error(DriverErrorKind.UnsupportedExecutionMode, "Worker mode unavailable.");
        FrozenSet<Operation> requested;
        using (CatalogInvocationFrame.ShadowSynchronous())
        {
            requested = (required ?? []).ToFrozenSet();
            if (!requested.IsSubsetOf(registration.Descriptor.Operations)) throw Error(DriverErrorKind.UnsupportedOperation, "Required operation outside envelope.");
        }
        var state = new WorkerState(registration.Factory, new(candidate, ownership, requested), registration.Descriptor.Operations, requested);
        state.Start();
        try
        {
            var operations = await state.Opened.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new(state, operations, evidence);
        }
        catch { state.RequestClose(false); throw; } // owner remains the worker even during a blocked open
    }
}

internal sealed class WorkerUntouchedException(DriverException original) : Exception("Provider reported untouched admission.", original)
{
    internal DriverException Original { get; } = original;
}
internal sealed class WorkerJob
{
    private enum Stage { Queued, Running, CanceledQueued, CanceledRunning, Done }
    private readonly object _gate = new();
    private Stage _stage;
    private readonly TaskCompletionSource<object?>? _completion;
    private readonly ManualResetEventSlim? _ready;
    private readonly WorkerState _owner;
    private readonly CancellationToken _token;
    private CancellationTokenRegistration _registration;
    private bool _dispatched, _admissionAttempted, _driverUntouched, _deadlineExpired;
    private Drivers.Catalog.CatalogRequest? _actualRequest;
    internal readonly Drivers.Catalog.CatalogRequest? Request;
    internal readonly InvocationDeadline? Deadline;
    internal readonly ICatalogInvocationAttachment? Attachment;
    internal Exception? AttachmentEntryFailure, AttachmentRetirementFailure;
    private static long _nextJobId;
    internal readonly long JobId = Interlocked.Increment(ref _nextJobId);
    private readonly TaskCompletionSource<WorkerInvocationReceipt<object?>>? _terminal;
    internal Task<WorkerInvocationReceipt<object?>> Terminal => _terminal!.Task;
    private object? _value;
    private Exception? _failure;
    internal readonly ProviderInvocationContext.Snapshot Ancestry = ProviderInvocationContext.Capture();
    internal CancellationToken Token => _token;
    internal readonly Operation? Operation;
    internal readonly Func<IDeviceBackend, object?> Action;
    internal WorkerJob(WorkerState owner, Operation? operation, Func<IDeviceBackend, object?> action, bool asynchronous, CancellationToken token, bool terminalOnly = false, Drivers.Catalog.CatalogRequest? request = null, InvocationDeadline? deadline = null, ICatalogInvocationAttachment? attachment = null)
    {
        _owner = owner; Operation = operation; Action = action; _token = token; Request = request; Deadline = deadline;
        Attachment = attachment;
        if (terminalOnly) _terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        else if (asynchronous) _completion = new(TaskCreationOptions.RunContinuationsAsynchronously); else _ready = new();
        if (token.CanBeCanceled) _registration = token.Register(Cancel);
    }
    private void Cancel()
    {
        lock (_gate)
        {
            if (_stage == Stage.Done) return;
            if (_stage == Stage.Queued) _stage = Stage.CanceledQueued;
            else if (_stage == Stage.Running) { _stage = Stage.CanceledRunning; if (_dispatched) Volatile.Write(ref _owner.State.Draining, 1); }
            _completion?.TrySetCanceled(_token);
        }
    }
    internal bool TryStart()
    {
        lock (_gate)
        {
            if (_stage == Stage.CanceledQueued || _token.IsCancellationRequested) return false;
            if (_stage == Stage.Done) return false;
            _stage = Stage.Running; return true;
        }
    }
    internal bool Dispatch(CatalogRequest? request = null, CatalogInvocationFrame? frame = null, CatalogInvocationFence? fence = null)
    {
        lock (_gate)
        {
            if (_stage == Stage.CanceledRunning || _token.IsCancellationRequested)
            { _stage = Stage.CanceledRunning; return false; }
            if (fence is { IsRevoked: true })
                throw Error(DriverErrorKind.InvalidArgument, "The invocation attachment was revoked before backend dispatch.");
            if (frame is not null) frame.Commit(request!);
            _dispatched = true; _actualRequest = request; return true;
        }
    }
    internal void MarkDeadlineExpired() { lock (_gate) _deadlineExpired = true; }
    internal void MarkDriverUntouched() { lock (_gate) _driverUntouched = true; }
    internal void MarkAdmissionAttempted() { lock (_gate) _admissionAttempted = true; }
    internal void Complete(object? value, Exception? failure)
    {
        WorkerInvocationReceipt<object?>? receipt = null;
        lock (_gate)
        {
            if (_stage == Stage.Done) return;
            var running = _stage is Stage.Running or Stage.CanceledRunning;
            var canceled = _stage is Stage.CanceledQueued or Stage.CanceledRunning || _token.IsCancellationRequested;
            var beforeDispatch = _terminal is not null ? _driverUntouched
                : failure is DriverException { Kind: DriverErrorKind.CancelledBeforeDispatch };
            var retainedSuccess = _terminal is not null && _dispatched && failure is null;
            if (_dispatched && failure is null && (!canceled || retainedSuccess) && Operation is {} operation && DeviceHandle.ExplicitRecovery(operation)) Volatile.Write(ref _owner.State.Recovery,0);
            if (_dispatched && !beforeDispatch && ((canceled && !retainedSuccess) || (failure is not null && AsyncControl.Uncertain(failure)))) Volatile.Write(ref _owner.State.Recovery, 1);
            _stage = Stage.Done; _value = value; _failure = failure;
            if (running) { Volatile.Write(ref _owner.State.Active, 0); Volatile.Write(ref _owner.State.Draining, 0); }
            if (canceled) _completion?.TrySetCanceled(_token);
            else if (failure is null) _completion?.TrySetResult(value); else _completion?.TrySetException(failure);
            _ready?.Set();
            if (_terminal is not null)
                receipt = new(_owner.Generation, JobId, _admissionAttempted, _dispatched, value, failure,
                    _dispatched && failure is null, true, canceled, _dispatched && _driverUntouched,
                    Volatile.Read(ref _owner.State.Recovery) != 0, _deadlineExpired, _actualRequest)
                {
                    AttachmentEntryFailure = AttachmentEntryFailure,
                    AttachmentRetirementFailure = AttachmentRetirementFailure,
                };
        }
        // Dispose can join a cancellation callback, so it must run outside _gate.
        _registration.Dispose();
        if (receipt is not null) _terminal!.TrySetResult(receipt);
    }
    internal void DisposeUnqueued() { _registration.Dispose(); _ready?.Dispose(); }
    internal object? Wait()
    {
        try { _ready!.Wait(); if (_failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_failure).Throw(); return _value; }
        finally { _ready!.Dispose(); }
    }
    internal async Task<object?> WaitAsync()
    { try { return await _completion!.Task.ConfigureAwait(false); } finally { _registration.Dispose(); } }
}

internal readonly record struct WorkerCommand(WorkerJob? Job, bool Shutdown = false, ProviderInvocationContext.Snapshot Ancestry = default);
internal sealed class WorkerState(IDriverFactory factory, DriverOpenContext context, IReadOnlySet<Operation> envelope, FrozenSet<Operation> required)
{
    internal readonly AsyncControl State = new();
    internal readonly ResourceReleaseEvidence Release = new();
    internal Guid Generation { get; } = Guid.NewGuid();
    private readonly BlockingCollection<WorkerCommand> _queue = new();
    private ProviderInvocationContext.Snapshot _closeAncestry;
    private readonly TaskCompletionSource<FrozenSet<Operation>> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Managed thread IDs may be reused after a worker exits (including Native
    // AOT on Windows). Reentry is an executing scope, not a historical ID match.
    [ThreadStatic] private static WorkerState? _executing;
    internal Task<FrozenSet<Operation>> Opened => _opened.Task;
    internal void CheckReentry()
    { ProviderInvocationContext.Reject(this); if (ReferenceEquals(_executing, this)) throw Error(DriverErrorKind.DriverContractViolation, "Worker backend reentry."); }
    internal void Start() => new Thread(Run) { IsBackground = true, Name = "Instrument driver" }.Start();
    internal void Enqueue(WorkerJob job)
    {
        CheckReentry(); job.MarkAdmissionAttempted(); State.Check();
        Interlocked.Increment(ref State.Waiting);
        try { _queue.Add(new(job)); }
        catch { Interlocked.Decrement(ref State.Waiting); job.Complete(null, Error(DriverErrorKind.SessionClosed, "Worker disconnected.")); }
    }
    internal void RequestClose(bool shutdown)
    {
        if (!State.BeginClose(shutdown)) return;
        _closeAncestry = default;
        Interlocked.Increment(ref State.Waiting);
        try { _queue.Add(new(null, shutdown, default)); }
        catch { Interlocked.Decrement(ref State.Waiting); State.FinishClose(Error(DriverErrorKind.SessionClosed, "Worker disconnected.")); }
    }

    private CatalogReply RunTerminalCatalog(IDeviceBackend backend, WorkerJob job, CatalogRequest request,
        InvocationDeadline.Decision? prepared)
    {
        var attachment = job.Attachment;
        var frame = attachment is null ? null : new CatalogInvocationFrame(Generation, job.Request!);
        var registrar = attachment is null ? null : new CatalogInvocationRegistrar();
        try
        {
            CheckCatalogInspection(job);
            if (attachment is not null)
            {
                try { attachment.Enter(frame!, registrar!); }
                catch (Exception failure)
                {
                    job.AttachmentEntryFailure = failure;
                    throw new DriverException(DriverErrorKind.DriverContractViolation, "Invocation attachment entry failed.", failure);
                }
                finally { registrar!.Seal(); }
                CheckCatalogInspection(job);
            }

            ICatalogBackend catalog;
            try { catalog = CatalogInvocation.Resolve(backend); }
            catch
            {
                // Accessor failure is a provider contract failure even when the
                // requested catalog operation did not start.
                Volatile.Write(ref State.Recovery, 1);
                throw;
            }
            State.Check();
            if (prepared is { } ticket)
            {
                var decision = job.Deadline!.Recheck(ticket, checkMetadataBeforeClock: attachment is not null);
                if (decision.Expired) job.MarkDeadlineExpired();
                if (decision.Failure is { } refusal) throw refusal;
                request = decision.Request!;
            }
            if (!State.CommitCatalog(job, request, frame, registrar?.Fence))
                throw Error(DriverErrorKind.CancelledBeforeDispatch, "Canceled before backend dispatch.");
            return WorkerDeviceHandle.InvokeCatalog(catalog, request, frame);
        }
        finally
        {
            frame?.Revoke();
            if (registrar is not null) job.AttachmentRetirementFailure = registrar.Retire();
        }
    }

    private void CheckCatalogInspection(WorkerJob job)
    {
        State.Check();
        if (job.Token.IsCancellationRequested)
            throw Error(DriverErrorKind.CancelledBeforeDispatch, "Canceled before catalog inspection.");
    }

    private void Run()
    {
        using var shadow = CatalogInvocationFrame.Shadow();
        using var actorCancellation = InvocationCancellation.Enter(CancellationToken.None);
        _executing = this;
        IDeviceBackend? backend = null; Exception? failure = null;
        try
        {
            if (Volatile.Read(ref State.Lifecycle) != 0) { _opened.TrySetCanceled(); return; }
            backend = factory.OpenWorker(context);
            var operations = backend.Operations.ToFrozenSet();
            var invalid = !operations.IsSubsetOf(envelope)
                || (operations.Any(o => o > Operation.Shutdown) && backend.Catalog is null)
                || (operations.Contains(Operation.MeasureVoltageDc) && backend.Dmm is null)
                || (operations.Overlaps([Operation.SetVoltage, Operation.ReadVoltage, Operation.OutputEnable]) && backend.Psu is null)
                || (operations.Contains(Operation.RemoteSense) && backend.RemoteSense is null)
                || (operations.Contains(Operation.Reset) && backend.Reset is null)
                || (operations.Contains(Operation.Shutdown) && backend.Shutdown is null);
            if (invalid) throw Error(DriverErrorKind.DriverContractViolation, "Invalid worker capabilities.");
            if (!required.IsSubsetOf(operations)) throw Error(DriverErrorKind.UnsupportedOperation, "Missing required capabilities.");
            if (Volatile.Read(ref State.Lifecycle) != 0) { _opened.TrySetCanceled(); return; }
            _opened.TrySetResult(operations);
            foreach (var command in _queue.GetConsumingEnumerable())
            {
                Interlocked.Decrement(ref State.Waiting);
                if (command.Job is not { } job)
                {
                    using var ancestry = ProviderInvocationContext.Restore(command.Ancestry);
                    using var providerContext = ProviderInvocationContext.Enter(this);
                    var errors = new List<Exception>();
                    if (command.Shutdown && !(operations.Contains(Operation.Shutdown) || operations.Contains(Operation.CatalogShutdown))) errors.Add(Error(DriverErrorKind.UnsupportedOperation, "Shutdown disabled."));
                    else if (command.Shutdown)
                    {
                        var recovered = true;
                        if (Volatile.Read(ref State.Recovery) != 0) try { backend.Recover(); } catch (Exception e) { errors.Add(e); recovered = false; }
                        if (recovered) try { if (operations.Contains(Operation.Shutdown)) DeviceHandle.Capability(backend.Shutdown).Shutdown(); else DeviceHandle.Capability(backend.Catalog).Invoke(new Drivers.Catalog.ShutdownRequest()).IntoUnit(); } catch (Exception e) { errors.Add(e); }
                    }
                    if (errors.Count > 0) failure = new DriverException(DriverErrorKind.Shutdown, "Worker shutdown failed.", new AggregateException(errors));
                    break;
                }
                if (!job.TryStart())
                {
                    job.Complete(null, Error(DriverErrorKind.CancelledBeforeDispatch, "Canceled while queued; provider not entered."));
                    continue;
                }
                Volatile.Write(ref State.Active, 1);
                object? result = null; Exception? error = null;
                try
                {
                    using var ancestry = ProviderInvocationContext.Restore(job.Ancestry);
                    using var providerContext = ProviderInvocationContext.Enter(this);
                    using var invocationCancellation = InvocationCancellation.Enter(job.Token);
                    State.Check();
                    if (job.Operation is null)
                    { if (Volatile.Read(ref State.Recovery) != 0 && job.Dispatch()) { backend.Recover(); Volatile.Write(ref State.Recovery, 0); } }
                    else
                    {
                        if (Volatile.Read(ref State.Recovery) != 0 && !DeviceHandle.ExplicitRecovery(job.Operation.Value)) throw Error(DriverErrorKind.SessionNeedsRecovery, "Recovery required.");
                        if (!operations.Contains(job.Operation.Value)) throw Error(DriverErrorKind.UnsupportedOperation, "Operation unavailable.");
                        var request = job.Request;
                        InvocationDeadline.Decision? prepared = null;
                        if (job.Deadline is { } deadline && request is not null)
                        {
                            var decision = deadline.Prepare(request); // no job/state mutex; before any provider accessor
                            if (decision.Expired) job.MarkDeadlineExpired();
                            if (decision.Failure is { } refusal) throw refusal;
                            request = decision.Request!;
                            prepared = decision;
                        }
                        State.Check(); // a clock callback may have requested close
                        if (request is not null)
                            result = RunTerminalCatalog(backend, job, request, prepared);
                        else
                        {
                            if (!job.Dispatch()) throw Error(DriverErrorKind.CancelledBeforeDispatch, "Canceled before backend dispatch.");
                            result = job.Action(backend);
                        }
                    }
                }
                catch (WorkerUntouchedException untouched) { job.MarkDriverUntouched(); error = untouched.Original; }
                catch (Exception e) { error = e; }
                job.Complete(result, error);
            }
        }
        catch (Exception e) { failure = e; }
        finally
        {
            Exception? releaseFailure = null;
            if (backend is not null) Release.Begin();
            try { using var ancestry = ProviderInvocationContext.Restore(_closeAncestry); using var providerContext = ProviderInvocationContext.Enter(this); backend?.Dispose(); }
            catch (Exception cleanup) { releaseFailure = cleanup; failure = new DriverException(!_opened.Task.IsCompleted && failure is DriverException original ? original.Kind : DriverErrorKind.Shutdown, "Worker cleanup failed.", failure is null ? cleanup : new AggregateException(failure, cleanup)); }
            finally { if (backend is not null) Release.Finish(releaseFailure); }
            if (!_opened.Task.IsCompleted) _opened.TrySetException(failure ?? Error(DriverErrorKind.SessionClosed, "Open abandoned."));
            _queue.CompleteAdding();
            while (_queue.TryTake(out var pending)) { Interlocked.Decrement(ref State.Waiting); pending.Job?.Complete(null, Error(DriverErrorKind.SessionClosed, "Worker terminated.")); }
            Volatile.Write(ref State.Active, 0); Volatile.Write(ref State.Draining, 0);
            _executing = null;
            State.FinishClose(failure);
        }
    }
}

/// <summary>Owned requests run on one dedicated thread. Cancellation abandons waiting, not SDK work.</summary>
public sealed class WorkerDeviceHandle : IAsyncDisposable, IDisposable, Drivers.Catalog.ICatalogExecutor, Drivers.Catalog.IAsyncCatalogExecutor
{
    private readonly WorkerState _owner;
    public IReadOnlySet<Operation> Operations { get; }
    public MatchEvidence Evidence { get; }
    /// <summary>Validate a join context without requesting close, invoking I/O, or waiting.</summary>
    public void ValidateCloseJoin() => _owner.CheckReentry();
    /// <summary>Track this caller's pending join independently of a shared cleanup task. No I/O or close is requested.</summary>
    public IDisposable BeginCloseJoin()
    {
        _owner.CheckReentry();
        return ProviderInvocationContext.BeginWait(_owner);
    }
    public ResourceReleaseSnapshot ResourceReleaseSnapshot => _owner.Release.Snapshot;
    public bool RecoveryRequired => Volatile.Read(ref _owner.State.Recovery) != 0;
    public bool Draining => Volatile.Read(ref _owner.State.Draining) != 0;
    public bool ClosingRequested => Volatile.Read(ref _owner.State.Lifecycle) != 0;
    public int PendingOperations => Volatile.Read(ref _owner.State.Waiting);
    internal WorkerDeviceHandle(WorkerState owner, FrozenSet<Operation> operations, MatchEvidence evidence) { _owner = owner; Operations = operations; Evidence = evidence; }
    ~WorkerDeviceHandle() { try { _owner.RequestClose(false); } catch { /* actor owns cleanup, never dispose SDK here */ } }
    private object? Sync(Operation? operation, Func<IDeviceBackend, object?> action)
    {
        _owner.CheckReentry(); _owner.State.Check();
        using var wait = ProviderInvocationContext.BeginWait(_owner);
        var job = new WorkerJob(_owner, operation, action, false, CancellationToken.None); try { _owner.Enqueue(job); } catch { job.DisposeUnqueued(); throw; } return job.Wait();
    }
    private Task<object?> Async(Operation? operation, Func<IDeviceBackend, object?> action, CancellationToken ct)
    {
        _owner.CheckReentry(); _owner.State.Check(); ct.ThrowIfCancellationRequested();
        var wait = ProviderInvocationContext.BeginWait(_owner);
        WorkerJob? job = null;
        try
        {
            job = new WorkerJob(_owner, operation, action, true, ct);
            _owner.Enqueue(job);
            return ProviderInvocationContext.Await(wait, job.WaitAsync());
        }
        catch { wait.Dispose(); job?.DisposeUnqueued(); throw; }
    }
    internal static Drivers.Catalog.CatalogReply InvokeCatalog(IDeviceBackend backend, Drivers.Catalog.CatalogRequest request)
        => InvokeCatalog(CatalogInvocation.Resolve(backend), request);

    internal static CatalogReply InvokeCatalog(ICatalogBackend catalog, CatalogRequest request, CatalogInvocationFrame? frame = null)
    {
        try { return CatalogInvocation.Invoke(catalog, request, frame); }
        catch (DriverException failure) when (failure.Kind == DriverErrorKind.CancelledBeforeDispatch)
        { throw new WorkerUntouchedException(failure); }
    }
    /// <summary>Opt-in catalog dispatch whose terminal receipt outlives caller cancellation.</summary>
    public WorkerCatalogInvocation StartInvoke(CatalogRequest request, CancellationToken cancellationToken = default, InvocationDeadline? deadline = null)
        => StartCatalog(request, cancellationToken, deadline, null);

    /// <summary>
    /// Invoke with a host attachment owned by the worker through terminal retirement.
    /// A deadline and a sweep-complete request together require an explicit request timeout.
    /// Inspect attachment failures separately from the provider result in the terminal receipt.
    /// </summary>
    public WorkerCatalogInvocation StartInvoke(CatalogRequest request, CancellationToken cancellationToken,
        InvocationDeadline? deadline, ICatalogInvocationAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        return StartCatalog(request, cancellationToken, deadline, attachment);
    }

    private WorkerCatalogInvocation StartCatalog(CatalogRequest request, CancellationToken cancellationToken,
        InvocationDeadline? deadline, ICatalogInvocationAttachment? attachment)
    {
        using var shadow = CatalogInvocationFrame.ShadowSynchronous();
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        if (attachment is not null && deadline is not null && request is SpectrumAnalyzerReadSweepCompleteRequest { TimeoutSeconds: null })
            throw Error(DriverErrorKind.InvalidArgument, "An attached sweep-complete deadline requires an explicit timeout.");
        _owner.CheckReentry();
        var job = new WorkerJob(_owner, Drivers.Catalog.CatalogOperations.Runtime(request.Operation), backend =>
        {
            using var scope = InvocationCancellation.Enter(cancellationToken);
            return InvokeCatalog(backend, request);
        }, true, cancellationToken, terminalOnly: true, request: request, deadline: deadline, attachment: attachment);
        var invocation = new WorkerCatalogInvocation(_owner, _owner.Generation, job.JobId, job.Terminal);
        if (cancellationToken.IsCancellationRequested)
            job.Complete(null, Error(DriverErrorKind.CancelledBeforeDispatch, "Canceled before runtime admission."));
        else
        {
            try { _owner.Enqueue(job); }
            catch (Exception failure) { job.Complete(null, failure); }
        }
        return invocation;
    }
    public Task<WorkerInvocationReceipt<Drivers.Catalog.CatalogReply>> InvokeAndDrainAsync(
        Drivers.Catalog.CatalogRequest request, CancellationToken cancellationToken = default, InvocationDeadline? deadline = null)
    {
        _owner.CheckReentry();
        var wait = ProviderInvocationContext.BeginWait(_owner); // join dependency precedes admission
        try { return ProviderInvocationContext.Await(wait, StartInvoke(request, cancellationToken, deadline).RetainedTerminal); }
        catch { wait.Dispose(); throw; }
    }
    public Drivers.Catalog.CatalogReply Invoke(Drivers.Catalog.CatalogRequest request) {
        request.Validate(); return (Drivers.Catalog.CatalogReply)Sync(Drivers.Catalog.CatalogOperations.Runtime(request.Operation), b => {
            return InvokeCatalog(b, request);
        })!;
    }
    public async Task<Drivers.Catalog.CatalogReply> InvokeAsync(Drivers.Catalog.CatalogRequest request, CancellationToken cancellationToken = default) {
        request.Validate(); return (Drivers.Catalog.CatalogReply)(await Async(Drivers.Catalog.CatalogOperations.Runtime(request.Operation), b => {
            using var scope=InvocationCancellation.Enter(cancellationToken); return InvokeCatalog(b, request);
        }, cancellationToken).ConfigureAwait(false))!;
    }
    public Measurement MeasureVoltageDc(double? range = null)
    { AsyncControl.ValidateRange(range); return (Measurement)Sync(Operation.MeasureVoltageDc, b => DeviceHandle.Validate(DeviceHandle.Capability(b.Dmm).MeasureVoltageDc(range)))!; }
    public async Task<Measurement> MeasureVoltageDcAsync(double? range = null, CancellationToken cancellationToken = default)
    { AsyncControl.ValidateRange(range); return (Measurement)(await Async(Operation.MeasureVoltageDc, b => DeviceHandle.Validate(DeviceHandle.Capability(b.Dmm).MeasureVoltageDc(range)), cancellationToken).ConfigureAwait(false))!; }
    public void SetVoltage(uint channel, double volts)
    { AsyncControl.ValidateVoltage(channel, volts); Sync(Operation.SetVoltage, b => { DeviceHandle.Capability(b.Psu).SetVoltage(channel, volts); return null; }); }
    public async Task SetVoltageAsync(uint channel, double volts, CancellationToken cancellationToken = default)
    { AsyncControl.ValidateVoltage(channel, volts); await Async(Operation.SetVoltage, b => { DeviceHandle.Capability(b.Psu).SetVoltage(channel, volts); return null; }, cancellationToken).ConfigureAwait(false); }
    public Measurement ReadVoltage(uint channel)
    { DeviceHandle.Channel(channel); return (Measurement)Sync(Operation.ReadVoltage, b => DeviceHandle.Validate(DeviceHandle.Capability(b.Psu).ReadVoltage(channel)))!; }
    public async Task<Measurement> ReadVoltageAsync(uint channel, CancellationToken cancellationToken = default)
    { DeviceHandle.Channel(channel); return (Measurement)(await Async(Operation.ReadVoltage, b => DeviceHandle.Validate(DeviceHandle.Capability(b.Psu).ReadVoltage(channel)), cancellationToken).ConfigureAwait(false))!; }
    public void OutputEnable(uint channel, bool enabled)
    { DeviceHandle.Channel(channel); Sync(Operation.OutputEnable, b => { DeviceHandle.Capability(b.Psu).OutputEnable(channel, enabled); return null; }); }
    public async Task OutputEnableAsync(uint channel, bool enabled, CancellationToken cancellationToken = default)
    { DeviceHandle.Channel(channel); await Async(Operation.OutputEnable, b => { DeviceHandle.Capability(b.Psu).OutputEnable(channel, enabled); return null; }, cancellationToken).ConfigureAwait(false); }
    public void Reset() => Sync(Operation.Reset, b => { DeviceHandle.Capability(b.Reset).Reset(); return null; });
    public async Task ResetAsync(CancellationToken cancellationToken = default)
    { await Async(Operation.Reset, b => { DeviceHandle.Capability(b.Reset).Reset(); return null; }, cancellationToken).ConfigureAwait(false); }
    public async Task SetSenseModeAsync(uint channel, SenseMode mode, CancellationToken cancellationToken = default)
    { DeviceHandle.Channel(channel); if (!Enum.IsDefined(mode)) throw Error(DriverErrorKind.InvalidArgument, "Invalid sense mode."); await Async(Operation.RemoteSense, b => { DeviceHandle.Capability(b.RemoteSense).SetMode(channel, mode); return null; }, cancellationToken).ConfigureAwait(false); }
    public void Recover() => Sync(null, _ => null);
    public void SetSenseMode(uint channel, SenseMode mode)
    { DeviceHandle.Channel(channel); if (!Enum.IsDefined(mode)) throw Error(DriverErrorKind.InvalidArgument, "Invalid sense mode."); Sync(Operation.RemoteSense, b => { DeviceHandle.Capability(b.RemoteSense).SetMode(channel, mode); return null; }); }
    /// <summary>Nonwaiting fence. Provider callbacks may request close but cannot join it.</summary>
    public void RequestClose(bool requireShutdown = false) => _owner.RequestClose(requireShutdown);
    public void Close(bool requireShutdown = false) { _owner.CheckReentry(); using var wait = ProviderInvocationContext.BeginWait(_owner); _owner.RequestClose(requireShutdown); _owner.State.WaitCloseSync(requireShutdown); }
    public async Task RecoverAsync(CancellationToken cancellationToken = default) { await Async(null, _ => null, cancellationToken).ConfigureAwait(false); }
    public Task CloseAsync(bool requireShutdown = false, CancellationToken cancellationToken = default)
    {
        _owner.CheckReentry(); cancellationToken.ThrowIfCancellationRequested();
        var wait = ProviderInvocationContext.BeginWait(_owner);
        try { _owner.RequestClose(requireShutdown); return ProviderInvocationContext.Await(wait, _owner.State.WaitClose(requireShutdown, cancellationToken)); }
        catch { wait.Dispose(); throw; }
    }
    public void Dispose() { Close(); GC.SuppressFinalize(this); }
    public ValueTask DisposeAsync() => new(CloseAsync());
}
