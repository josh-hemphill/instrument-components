using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Workflows;

public sealed partial class SyncDeviceClient
{
    public WorkflowReport<ObservationSeries> Sample(ScalarSeriesPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(InvocationCancellation.Token, cancellationToken);
        cancellationToken = linked.Token;
        using var reservation = Reserve([plan.Request.Operation], plan.Options, cancellationToken);
        return RecipeEngine.Blocking(RecipeEngine.Series(new SyncRecipeSession(reservation), plan.Request, plan.Unit, plan.Count, plan.DelayAfterCompletion, false, cancellationToken));
    }
    /// <summary>Requires qualified fixed DC configuration and explicit exclusive/zero-delay authority; does not restore prior settings.</summary>
    public WorkflowReport<ObservationSeries> PollVoltageDc(DcPollingPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(InvocationCancellation.Token, cancellationToken);
        cancellationToken = linked.Token;
        using var reservation = Reserve(RecipeEngine.PollRequirements, plan.Options, cancellationToken);
        return RecipeEngine.Blocking(RecipeEngine.Series(new SyncRecipeSession(reservation), new DmmPollVoltageDcRequest(), Unit.Volt, plan.Count, plan.DelayAfterCompletion, true, cancellationToken));
    }
    /// <summary>One retained single acquisition recipe, with independent channel axes and no simultaneity or physical epoch claim.</summary>
    public WorkflowReport<ScopeCaptureGroup> CaptureChannels(ScopeCapturePlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(InvocationCancellation.Token, cancellationToken);
        cancellationToken = linked.Token;
        using var reservation = Reserve(RecipeEngine.ScopeRequirements, plan.Options, cancellationToken);
        return RecipeEngine.Blocking(RecipeEngine.Capture(new SyncRecipeSession(reservation), plan, cancellationToken));
    }
    /// <summary>Require both polling and verified abort before arming. No automatic retries.</summary>
    public WorkflowReport<ScopeAcquisition> CaptureChannelsBounded(BoundedScopeCapturePlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(InvocationCancellation.Token, cancellationToken);
        using var reservation = Reserve(BoundedScopeCapturePlan.RequiredOperations, plan.Capture.Options, linked.Token);
        return RecipeEngine.Blocking(RecipeEngine.CaptureBounded(new SyncRecipeSession(reservation), plan, linked.Token));
    }
    public WorkflowReport<ZeroSpanCapture> CaptureZeroSpan(ZeroSpanPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(InvocationCancellation.Token, cancellationToken);
        cancellationToken = linked.Token;
        using var reservation = Reserve(RecipeEngine.SweepRequirements, plan.Options, cancellationToken);
        return RecipeEngine.Blocking(RecipeEngine.ZeroSpan(new SyncRecipeSession(reservation), plan, cancellationToken));
    }
}
public sealed partial class AsyncDeviceClient
{
    public async Task<WorkflowReport<ObservationSeries>> SampleAsync(ScalarSeriesPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var reservation = Reserve([plan.Request.Operation], plan.Options, cancellationToken);
        return await RecipeEngine.Series(new AsyncRecipeSession(reservation), plan.Request, plan.Unit, plan.Count, plan.DelayAfterCompletion, false, cancellationToken).ConfigureAwait(false);
    }
    public async Task<WorkflowReport<ObservationSeries>> PollVoltageDcAsync(DcPollingPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var reservation = Reserve(RecipeEngine.PollRequirements, plan.Options, cancellationToken);
        return await RecipeEngine.Series(new AsyncRecipeSession(reservation), new DmmPollVoltageDcRequest(), Unit.Volt, plan.Count, plan.DelayAfterCompletion, true, cancellationToken).ConfigureAwait(false);
    }
    public async Task<WorkflowReport<ScopeCaptureGroup>> CaptureChannelsAsync(ScopeCapturePlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var reservation = Reserve(RecipeEngine.ScopeRequirements, plan.Options, cancellationToken);
        return await RecipeEngine.Capture(new AsyncRecipeSession(reservation), plan, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Require both polling and verified abort before arming. No automatic retries.</summary>
    public async Task<WorkflowReport<ScopeAcquisition>> CaptureChannelsBoundedAsync(BoundedScopeCapturePlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var reservation = Reserve(BoundedScopeCapturePlan.RequiredOperations, plan.Capture.Options, cancellationToken);
        return await RecipeEngine.CaptureBounded(new AsyncRecipeSession(reservation), plan, cancellationToken).ConfigureAwait(false);
    }
    public async Task<WorkflowReport<ZeroSpanCapture>> CaptureZeroSpanAsync(ZeroSpanPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var reservation = Reserve(RecipeEngine.SweepRequirements, plan.Options, cancellationToken);
        return await RecipeEngine.ZeroSpan(new AsyncRecipeSession(reservation), plan, cancellationToken).ConfigureAwait(false);
    }
}
