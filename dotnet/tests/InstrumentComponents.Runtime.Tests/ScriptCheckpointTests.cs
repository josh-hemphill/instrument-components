using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using InstrumentComponents.TestKit;

namespace InstrumentComponents.Runtime.Tests;

public sealed class ScriptCheckpointTests
{
    private static DriverOpenContext Context => new(new(new("scpi", "synthetic"), new()), ConnectionOwnership.Owned);
    [Fact]
    public async Task Sync_checkpoint_is_passive_and_does_not_hold_metadata_lock_or_complete_early()
    {
        var checkpoint = new ScriptCheckpoint(); var script = new Script([ScriptStep.Query("Q?", "1") with { Checkpoint = checkpoint }]);
        var io = script.Open(Context); var call = Task.Run(() => io.Query("Q?"));
        await checkpoint.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(call.IsCompleted); Assert.Equal("query:Q?", Assert.Single(script.Events));
            Assert.Throws<InvalidOperationException>(script.AssertComplete);
            using var observerStop = new CancellationTokenSource(); observerStop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(Timeout.InfiniteTimeSpan).WaitAsync(observerStop.Token));
            Assert.False(call.IsCompleted);
        }
        finally { checkpoint.Release(); }
        Assert.Equal("1", await call.WaitAsync(TimeSpan.FromSeconds(5))); script.AssertComplete();
    }
    [Fact]
    public async Task Native_checkpoint_yields_and_cancellation_finishes_the_actual_provider_attempt()
    {
        var checkpoint = new ScriptCheckpoint(); var script = new Script([ScriptStep.Query("Q?", "1") with { Checkpoint = checkpoint }]);
        var io = await script.OpenAsync(Context); using var stop = new CancellationTokenSource();
        var call = io.QueryAsync("Q?", stop.Token).AsTask();
        await checkpoint.Entered.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(call.IsCompleted);
        Assert.Throws<InvalidOperationException>(script.AssertComplete); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call); script.AssertComplete();
    }
    [Fact]
    public async Task Checkpoint_expiry_is_a_fixture_contract_failure_and_is_not_silently_complete()
    {
        var checkpoint = new ScriptCheckpoint(TimeSpan.FromMilliseconds(10));
        var script = new Script([ScriptStep.Query("Q?", "1") with { Checkpoint = checkpoint }]);
        var io = await script.OpenAsync(Context);
        var error = await Assert.ThrowsAsync<DriverException>(() => io.QueryAsync("Q?").AsTask());
        Assert.Equal(DriverErrorKind.DriverContractViolation, error.Kind); Assert.IsType<TimeoutException>(error.InnerException);
        Assert.Throws<InvalidOperationException>(script.AssertComplete);
    }
    [Fact]
    public async Task Worker_receipt_and_close_cannot_finish_before_a_noncooperative_actual_provider_drains()
    {
        var checkpoint = new ScriptCheckpoint { ObserveCancellation = false };
        var script = new Script([ScriptStep.Query(":READ?", "1.25") with { Checkpoint = checkpoint }, ScriptStep.Close()]);
        var profile = new ScpiProfile("synthetic.checkpoint", null, [], [new Plan(InstrumentComponents.Drivers.Catalog.CatalogOperation.DmmMeasureVoltageDc,
            [new Step(":READ?", ResponseRole.Value)])]);
        var registry = new DriverRegistry([new ScpiFactory(profile, "scpi", script)]);
        var worker = await registry.OpenWorkerAsync(new(new("scpi", "fixture"), new()), new DriverSelection(AllowStandardScpi: true));
        using var stop = new CancellationTokenSource();
        var receipt = worker.InvokeAndDrainAsync(new InstrumentComponents.Drivers.Catalog.DmmMeasureVoltageDcRequest(null), stop.Token);
        await checkpoint.Entered.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
        var close = worker.CloseAsync();
        try { Assert.False(receipt.IsCompleted); Assert.False(close.IsCompleted); Assert.Equal(0, script.Closes); }
        finally { checkpoint.Release(); }
        var actual = await receipt.WaitAsync(TimeSpan.FromSeconds(5)); Assert.True(actual.ProviderTerminal && actual.BackendStarted && actual.CallerCancellation);
        await close.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, script.Closes); script.AssertComplete(); script.AssertThreadAffinity();
    }
    [Theory]
    [InlineData("query")]
    [InlineData("write")]
    [InlineData("recover")]
    public async Task Native_public_attempt_remains_active_through_its_scheduled_continuation(string kind)
    {
        var checkpoint = new ScriptCheckpoint(); checkpoint.Release();
        var step = kind switch { "query" => ScriptStep.Query("Q?", "1"), "write" => ScriptStep.Write("W"), _ => ScriptStep.Recover() };
        var script = new Script([step with { Checkpoint = checkpoint }]); var io = await script.OpenAsync(Context);
        var queued = new QueuedContext(); var previous = SynchronizationContext.Current; Task call;
        try
        {
            SynchronizationContext.SetSynchronizationContext(queued);
            call = kind switch { "query" => io.QueryAsync("Q?").AsTask(), "write" => io.WriteAsync("W").AsTask(), _ => io.RecoverAsync().AsTask() };
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Assert.False(call.IsCompleted); Assert.Throws<InvalidOperationException>(script.AssertComplete);
        queued.RunOne(); Assert.True(call.IsCompleted); await call; script.AssertComplete();
    }
    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = [];
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Enqueue((callback, state));
        internal void RunOne() { var item = _queue.Dequeue(); item.Callback(item.State); }
    }
    [Fact]
    public void Captured_raw_fixture_owns_both_input_and_returned_bytes()
    {
        byte[] original = [1, 2]; var script = new Script([ScriptStep.Raw("R?", 2, original)], new(RawMessages: true)); original[0] = 99;
        var io = script.Open(Context); Assert.Equal(new byte[]{1, 2}, io.QueryBytes("R?", 2)); script.AssertComplete();
    }
}
