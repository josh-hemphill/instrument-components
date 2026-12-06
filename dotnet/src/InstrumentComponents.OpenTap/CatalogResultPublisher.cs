using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Workflows;
using OpenTap;

namespace InstrumentComponents.OpenTap;

/// <summary>Per-step output policy. It is independent of the instrument's execution/ownership policy.</summary>
public enum CatalogPublicationPolicy { LegacyCompatibleV1, TypedV1 }
public enum CatalogPublicationDisposition { NoOutput, PublishedTyped, LegacyProjectionRequired }
/// <summary>Owned validated reply for any legacy projection; never reuse an unsnapshotted caller collection.</summary>
public sealed record CatalogPublicationResult(CatalogPublicationDisposition Disposition, OpenTapExecutionResult Execution)
{ public CatalogReply Reply => Execution.Reply; public OpenTapResultContext Context => Execution.Context; }

/// <summary>
/// Finite typed projection shared by generated steps and consuming applications.
/// Identity and generic sample replies retain the host's legacy projection.
/// This class never opens a device, selects a fallback, or issues another request.
/// </summary>
public static class CatalogResultPublisher
{
    public static CatalogPublicationResult Publish(ResultSource results, OpenTapExecutionResult execution,
        CatalogPublicationPolicy policy = CatalogPublicationPolicy.TypedV1)
    {
        ArgumentNullException.ThrowIfNull(results); ArgumentNullException.ThrowIfNull(execution);
        if (!Enum.IsDefined(policy) || execution.Context is null || execution.Context.Request is not { } request)
            throw new DriverException(DriverErrorKind.DriverContractViolation, "Publication needs immutable context captured by the actual dispatch.");
        request.Validate();
        if (execution.Reply is null) throw new DriverException(DriverErrorKind.DriverContractViolation, "Missing reply for publication.");
        try { execution = execution with { Reply = execution.Reply.OwnedCopy() }; execution.Reply.Validate(request); }
        catch (Exception failure) { throw new DriverException(DriverErrorKind.DriverContractViolation, "Publication reply snapshot or validation failed.", failure); }
        if (execution.Reply is CatalogReply.Empty) return new(CatalogPublicationDisposition.NoOutput, execution);
        if (execution.Reply is CatalogReply.Identity or CatalogReply.Trace
            || policy == CatalogPublicationPolicy.LegacyCompatibleV1 && LegacyPublicationOperations.Contains(request.Operation))
            return new(CatalogPublicationDisposition.LegacyProjectionRequired, execution);
        var context = execution.Context;
        switch (execution.Reply)
        {
            case CatalogReply.Numeric value:
                TypedResults.PublishQuantity(results, request.Operation.ToString(), value.Value, request: request, context: context); break;
            case CatalogReply.State value:
                TypedResults.PublishBoolean(results, request.Operation.ToString(), value.Value, request: request, context: context); break;
            case CatalogReply.Count value:
                TypedResults.PublishCount(results, request.Operation.ToString(), value.Value, request: request, context: context); break;
            case CatalogReply.Amplitude value:
                var programming = request as FunctionGeneratorProgramAmplitudeRequest;
                TypedResults.PublishAmplitude(results, request.Operation.ToString(), value.Value,
                    requestedValue: programming?.Value, maximumError: programming?.MaximumError, request: request, context: context); break;
            case CatalogReply.Waveform value when request is OscilloscopeCaptureWaveformRequest capture:
                TypedResults.PublishWaveform(results, value.Value, capture.Channel, request: request, context: context); break;
            case CatalogReply.Spectrum value:
                TypedResults.PublishSpectrum(results, value.Value, request: request, context: context); break;
            case CatalogReply.Capture value:
                TypedResults.PublishSpectrumCapture(results, value.Value, request: request, context: context); break;
            case CatalogReply.TimeTrace value:
                TypedResults.PublishSpectrumTimeTrace(results, value.Value, request: request, context: context); break;
            default: throw new DriverException(DriverErrorKind.DriverContractViolation, "No finite typed projection for this reply contract.");
        }
        return new(CatalogPublicationDisposition.PublishedTyped, execution);
    }

    /// <summary>Projects an accepted channel from a complete SDK-owned recipe. No new acquisition or epoch claim.</summary>
    public static OpenTapExecutionResult FromWorkflow(WorkflowReport<ScopeCaptureGroup> report, uint channel,
        OpenTapDevicePresentation? presentation = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var group = report.RequireComplete();
        var value = group.Channels.SingleOrDefault(c => c.Channel == channel)
            ?? throw new ArgumentOutOfRangeException(nameof(channel), "The completed recipe did not capture this channel.");
        var request = new OscilloscopeCaptureWaveformRequest(channel);
        RequireAcceptedDispatch(report.Dispatches, request);
        return WorkflowExecution(report, request, new CatalogReply.Waveform(value.Waveform), presentation);
    }
    /// <summary>Projects only the completed retained sweep; rejected/partial evidence cannot be published as success.</summary>
    public static OpenTapExecutionResult FromWorkflow(WorkflowReport<ZeroSpanCapture> report,
        OpenTapDevicePresentation? presentation = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var value = report.RequireComplete();
        var request = new SpectrumAnalyzerFetchCompletedTimeTraceRequest();
        RequireAcceptedDispatch(report.Dispatches, request);
        return WorkflowExecution(report, request, new CatalogReply.TimeTrace(value.BackendReported), presentation);
    }
    private static void RequireAcceptedDispatch(IReadOnlyList<DispatchReceipt> dispatches, CatalogRequest request)
    {
        if (!dispatches.Any(d => d.ActualRequest == request && d.ValueValidated && d.ProviderTerminal))
            throw new DriverException(DriverErrorKind.DriverContractViolation, "Completed workflow lacks its accepted capture dispatch.");
    }
    private static OpenTapExecutionResult WorkflowExecution<T>(WorkflowReport<T> report, CatalogRequest request, CatalogReply reply, OpenTapDevicePresentation? presentation)
    {
        var binding = report.FinalState.Binding;
        var owned = reply.OwnedCopy(); owned.Validate(request);
        return new(owned, new(binding.DriverId, presentation, request, binding.Mode.ToString(), binding, report.RecipeId));
    }

    public static OpenTapExecutionResult Execute(DeviceHandle handle, CatalogRequest request,
        OpenTapDevicePresentation? presentation = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle); ArgumentNullException.ThrowIfNull(request);
        var context = new OpenTapResultContext(handle.Evidence.DriverId, presentation, request, "Sync");
        return new(handle.Invoke(request, cancellationToken), context);
    }
    public static OpenTapExecutionResult Execute(SyncDeviceClient client, CatalogRequest request,
        OpenTapDevicePresentation? presentation = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client); ArgumentNullException.ThrowIfNull(request);
        var context = new OpenTapResultContext(client.Binding.DriverId, presentation, request, client.Binding.Mode.ToString(), client.Binding);
        return new(client.Invoke(request, cancellationToken), context);
    }
    public static async Task<OpenTapExecutionResult> ExecuteAsync(AsyncDeviceClient client, CatalogRequest request,
        OpenTapDevicePresentation? presentation = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client); ArgumentNullException.ThrowIfNull(request);
        var context = new OpenTapResultContext(client.Binding.DriverId, presentation, request, client.Binding.Mode.ToString(), client.Binding);
        return new(await client.InvokeAsync(request, cancellationToken).ConfigureAwait(false), context);
    }
    public static async Task<OpenTapExecutionResult> ExecuteAsync(NativeDeviceHandle handle, CatalogRequest request,
        OpenTapDevicePresentation? presentation = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle); ArgumentNullException.ThrowIfNull(request);
        var context = new OpenTapResultContext(handle.Evidence.DriverId, presentation, request, "NativeAsync");
        return new(await handle.InvokeAsync(request, cancellationToken).ConfigureAwait(false), context);
    }
    public static async Task<OpenTapExecutionResult> ExecuteAsync(WorkerDeviceHandle handle, CatalogRequest request,
        OpenTapDevicePresentation? presentation = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle); ArgumentNullException.ThrowIfNull(request);
        var context = new OpenTapResultContext(handle.Evidence.DriverId, presentation, request, "WorkerAsync");
        var terminal = await handle.InvokeAndDrainAsync(request, cancellationToken).ConfigureAwait(false);
        if (terminal.Error is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        cancellationToken.ThrowIfCancellationRequested();
        return new(terminal.Value!, context);
    }
}
