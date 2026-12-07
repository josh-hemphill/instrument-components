using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Runtime;

/// <summary>
/// Actual worker terminal evidence, completed after actor state updates and
/// cancellation-registration drain. BackendStarted is actor/provider admission,
/// never proof of wire traffic. Value is retained even when publication stopped.
/// Error is the actual validated driver outcome; CallerCancellation is separate.
/// </summary>
public sealed record WorkerInvocationReceipt<T>(Guid Generation, long JobId,
    bool RuntimeAdmissionAttempted, bool BackendStarted, T? Value, Exception? Error,
    bool ValueValidated, bool ProviderTerminal, bool CallerCancellation,
    bool DriverReportedCancelledBeforeDispatch, bool RecoveryRequired, bool DeadlineBeforeDispatch = false, CatalogRequest? ActualRequest = null)
{
    /// <summary>The original host entry failure, if entry was attempted and threw.</summary>
    public Exception? AttachmentEntryFailure { get; init; }
    /// <summary>Host retirement failures. A valid provider result can coexist with these failures.</summary>
    public Exception? AttachmentRetirementFailure { get; init; }
}

/// <summary>
/// Retain this receipt before awaiting. Canceling the caller stops admission or
/// asks the bounded SDK call to stop; Terminal remains owned and never abandons
/// active provider work. Awaiting Terminal has no cancellation shortcut.
/// Obtain Terminal in the context that actually joins; a previously extracted
/// ordinary Task cannot recheck SDK ancestry when another context later awaits it.
/// Provider callbacks must never join their own invocation, including through
/// separately retained tasks. Owning workflow clients keep this seam private.
/// </summary>
public sealed class WorkerCatalogInvocation
{
    public Guid Generation { get; }
    public long JobId { get; }
    private readonly WorkerState _owner;
    private readonly Task<WorkerInvocationReceipt<CatalogReply>> _terminal;
    public bool IsTerminal => _terminal.IsCompleted;
    public Task<WorkerInvocationReceipt<CatalogReply>> Terminal
    {
        get
        {
            if (_terminal.IsCompleted) return _terminal;
            _owner.CheckReentry();
            return ProviderInvocationContext.Await(ProviderInvocationContext.BeginWait(_owner), _terminal);
        }
    }
    internal Task<WorkerInvocationReceipt<CatalogReply>> RetainedTerminal => _terminal;
    internal WorkerCatalogInvocation(WorkerState owner, Guid generation, long jobId, Task<WorkerInvocationReceipt<object?>> terminal)
    {
        _owner = owner;
        Generation = generation;
        JobId = jobId;
        _terminal = Copy(terminal);
    }
    private static async Task<WorkerInvocationReceipt<CatalogReply>> Copy(Task<WorkerInvocationReceipt<object?>> terminal)
    {
        var receipt = await terminal.ConfigureAwait(false);
        return new(receipt.Generation, receipt.JobId, receipt.RuntimeAdmissionAttempted,
            receipt.BackendStarted, (CatalogReply?)receipt.Value, receipt.Error,
            receipt.ValueValidated, receipt.ProviderTerminal, receipt.CallerCancellation,
            receipt.DriverReportedCancelledBeforeDispatch, receipt.RecoveryRequired, receipt.DeadlineBeforeDispatch, receipt.ActualRequest)
        {
            AttachmentEntryFailure = receipt.AttachmentEntryFailure,
            AttachmentRetirementFailure = receipt.AttachmentRetirementFailure,
        };
    }
}
