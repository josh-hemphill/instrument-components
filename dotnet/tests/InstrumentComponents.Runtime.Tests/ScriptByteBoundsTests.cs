using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using InstrumentComponents.TestKit;

namespace InstrumentComponents.Runtime.Tests;

public sealed class ScriptByteBoundsTests
{
    private static readonly DriverOpenContext Context =
        new(new(new("scpi", "fixture"), new()), ConnectionOwnership.Owned);

    private static async Task<string> Query(Script script, bool native, int bound)
    {
        if (native)
        {
            using var io = await script.OpenAsync(Context);
            return await io.QueryBoundedAsync("Q?", bound);
        }
        using var sync = script.Open(Context);
        return sync.QueryBounded("Q?", bound);
    }

    private static void Complete(Script script, params string[] events)
    {
        script.AssertComplete();
        Assert.Equal(1, script.Opens);
        Assert.Equal(1, script.Closes);
        Assert.Equal(events, script.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactAndLargerBoundsPreserveText(bool native)
    {
        foreach (var (body, bytes) in new[] { ("", 0), ("AB", 2), ("Ω", 2), ("😀", 4), ("e\u0301", 3) })
        {
            foreach (var bound in new[] { Math.Max(1, bytes), bytes + 1 })
            {
                var script = new Script([ScriptStep.Query("Q?", body), ScriptStep.Close()]);
                Assert.Equal(body, await Query(script, native, bound));
                Complete(script, "query:Q?", "close:");
            }
        }
    }

    [Theory]
    [InlineData(false, "Ω", 1)]
    [InlineData(true, "Ω", 1)]
    [InlineData(false, "😀", 3)]
    [InlineData(true, "😀", 3)]
    [InlineData(false, "e\u0301", 2)]
    [InlineData(true, "e\u0301", 2)]
    [InlineData(false, "AB", 1)]
    [InlineData(true, "AB", 1)]
    public async Task OneByteShortConsumesAndRejects(bool native, string body, int bound)
    {
        var script = new Script([ScriptStep.Query("Q?", body), ScriptStep.Close()]);
        var error = await Assert.ThrowsAsync<DriverException>(() => Query(script, native, bound));
        Assert.Equal(DriverErrorKind.Parse, error.Kind);
        Complete(script, "query:Q?", "close:");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpairedSurrogatesAreNotReplaced(bool native)
    {
        foreach (var body in new[] { "\ud800", "\udfff", "\udfff\ud800" })
        {
            var script = new Script([ScriptStep.Query("Q?", body), ScriptStep.Close()]);
            var error = await Assert.ThrowsAsync<DriverException>(() => Query(script, native, 8));
            Assert.Equal(DriverErrorKind.Parse, error.Kind);
            Complete(script, "query:Q?", "close:");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidBoundsDoNotConsumeOrHideInjection(bool native)
    {
        var script = new Script([
            ScriptStep.Query("Q?", "A"),
            ScriptStep.Query("Q?", "Ω") with { Failure = DriverErrorKind.Timeout },
            ScriptStep.Query("Q?", "Ω"), ScriptStep.Close()
        ], new MessageCapabilities(MaxBodyBytes: 1));
        using (var io = native ? await script.OpenAsync(Context) : null)
        using (var sync = native ? null : script.Open(Context))
        {
            async Task<string> Read(int bound) => native
                ? await io!.QueryBoundedAsync("Q?", bound)
                : sync!.QueryBounded("Q?", bound);
            foreach (var invalid in new[] { -1, 0, 2 })
            {
                var error = await Assert.ThrowsAsync<DriverException>(() => Read(invalid));
                Assert.Equal(DriverErrorKind.InvalidArgument, error.Kind);
                Assert.Empty(script.Events);
            }
            Assert.Equal("A", await Read(1));
            var failure = await Assert.ThrowsAsync<DriverException>(() => Read(1));
            Assert.Equal(DriverErrorKind.Timeout, failure.Kind);
            Assert.Equal("Ω", native ? await io!.QueryAsync("Q?") : sync!.Query("Q?"));
        }
        Complete(script, "query:Q?", "query:Q?", "query:Q?", "close:");
    }

    [Fact]
    public async Task CancellationAtCheckpointConsumesTheAttempt()
    {
        var checkpoint = new ScriptCheckpoint();
        var script = new Script([
            ScriptStep.Query("Q?", "Ω") with { Checkpoint = checkpoint }, ScriptStep.Close()
        ]);
        using var stop = new CancellationTokenSource();
        using (var io = await script.OpenAsync(Context))
        {
            var pending = io.QueryBoundedAsync("Q?", 1, stop.Token).AsTask();
            try
            {
                await checkpoint.Entered.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(pending.IsCompleted);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            finally { checkpoint.Release(); }
        }
        Complete(script, "query:Q?", "close:");
    }

    [Fact]
    public async Task CancelledBeforeDispatchLeavesReplyAvailable()
    {
        var script = new Script([ScriptStep.Query("Q?", "Ω"), ScriptStep.Close()]);
        using (var io = await script.OpenAsync(Context))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await io.QueryBoundedAsync("Q?", 1, new CancellationToken(true)));
            Assert.Empty(script.Events);
            Assert.Equal("Ω", await io.QueryBoundedAsync("Q?", 2));
        }
        Complete(script, "query:Q?", "close:");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawAndStatusEventsStayUnchanged(bool native)
    {
        byte[] raw = [0, 255];
        var script = new Script([ScriptStep.Raw("BIN?", 2, raw), ScriptStep.Status(7), ScriptStep.Close()]);
        var remaining = TimeSpan.FromSeconds(1);
        if (native)
        {
            using var io = await script.OpenAsync(Context);
            Assert.Equal(raw, await io.QueryBytesAsync("BIN?", 2));
            Assert.Equal(7, await io.ReadStatusByteAsync(remaining));
        }
        else
        {
            using var io = script.Open(Context);
            Assert.Equal(raw, io.QueryBytes("BIN?", 2));
            Assert.Equal(7, io.ReadStatusByte(remaining));
        }
        Complete(script, "raw:BIN?:2", "status:", "close:");
    }
}
