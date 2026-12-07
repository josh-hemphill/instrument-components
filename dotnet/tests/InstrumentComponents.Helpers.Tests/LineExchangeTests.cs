using System.Text;
using InstrumentComponents.IO;

namespace InstrumentComponents.Helpers.Tests;

public sealed class LineExchangeTests
{
    private static readonly LineOptions Options = new(128, 512, true);
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private int _calls;
        public Action<int>? OnTimestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            OnTimestamp?.Invoke(Interlocked.Increment(ref _calls));
            return Interlocked.Read(ref _ticks);
        }
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }
    private sealed class Port(string response) : IBoundedBytePort, IAsyncBoundedBytePort
    {
        private readonly Queue<byte> _reply = new();
        private readonly List<byte> _written = [];
        public string Sent => Encoding.ASCII.GetString(_written.ToArray());
        public int Writes, Reads, Closes;
        public int MaximumWrite = int.MaxValue;
        public int? FailWrite;
        public Exception? WriteFailure;
        public bool FailClose;
        public bool UnknownBuffer;
        public bool BlockClosePrefix;
        public Action? OnRead, OnClose;
        public Action<PortCancellation>? OnAsyncRead;
        public Action<PortCancellation>? AfterAsyncRelease;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SuspendRead;
        public readonly ManualResetEventSlim CloseEntered = new();
        public readonly ManualResetEventSlim CloseContinue = new();
        public int? BufferedByteCount => UnknownBuffer ? null : _reply.Count;
        public void Inject(string text) { foreach (var value in Encoding.ASCII.GetBytes(text)) _reply.Enqueue(value); }
        public int Write(ReadOnlySpan<byte> buffer, TimeSpan remaining)
        {
            Assert.True(remaining > TimeSpan.Zero);
            Writes++;
            if (FailWrite == Writes) throw WriteFailure ?? new IOException("uncertain write");
            var count = Math.Min(buffer.Length, MaximumWrite);
            foreach (var value in buffer[..count]) _written.Add(value);
            if (buffer[..count].Contains((byte)10)) Inject(response);
            return count;
        }
        public int Read(Span<byte> buffer, TimeSpan remaining)
        {
            Assert.True(remaining > TimeSpan.Zero);
            Reads++;
            OnRead?.Invoke();
            if (!_reply.TryDequeue(out var next)) return 0;
            buffer[0] = next;
            return 1;
        }
        public ValueTask<int> WriteAsync(ReadOnlyMemory<byte> buffer, TimeSpan remaining, PortCancellation cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Write(buffer.Span, remaining));
        }
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan remaining, PortCancellation cancellationToken)
        {
            if (SuspendRead)
            {
                OnAsyncRead?.Invoke(cancellationToken);
                Entered.TrySetResult();
                await Release.Task.ConfigureAwait(false); // deliberately retain host access until released
                AfterAsyncRelease?.Invoke(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return Read(buffer.Span, remaining);
        }
        public void Dispose()
        {
            Closes++;
            if (BlockClosePrefix) { CloseEntered.Set(); CloseContinue.Wait(); }
            OnClose?.Invoke();
            if (FailClose) throw new IOException("release not proven");
        }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData("READY\n")]
    [InlineData("READY\r\n")]
    public void FragmentedFramingAndPartialWritesAreNotReplayed(string response)
    {
        var port = new Port(response) { MaximumWrite = 2 };
        using var session = new LineSession(port, Options);
        Assert.Equal("READY", session.Exchange("STATUS?", TimeSpan.FromSeconds(1)));
        Assert.Equal("STATUS?\n", port.Sent);
        Assert.Equal(4, port.Writes);
        Assert.False(session.Quarantined);
    }

    [Theory]
    [InlineData("OK\nSTALE\n")]
    [InlineData("BAD\rX\n")]
    [InlineData("BAD\u0001\n")]
    public void UncertainFramesQuarantineAndNeverFeedAnotherCommand(string response)
    {
        var port = new Port(response);
        using var session = new LineSession(port, Options);
        Assert.Equal(LineErrorCode.Framing, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("READ?", TimeSpan.FromSeconds(1))).Code);
        Assert.True(session.Quarantined);
        var writes = port.Writes;
        Assert.Equal(LineErrorCode.SessionQuarantined, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("READ?", TimeSpan.FromSeconds(1))).Code);
        Assert.Equal(writes, port.Writes);
    }

    [Fact]
    public void StaleBytesBeforeDispatchRefuseWithoutWriting()
    {
        var port = new Port("OK\n");
        port.Inject("OLD\n");
        using var session = new LineSession(port, Options);
        Assert.Equal(LineErrorCode.Framing, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("READ?", TimeSpan.FromSeconds(1))).Code);
        Assert.Equal(0, port.Writes);
        Assert.True(session.Quarantined);
    }

    [Fact]
    public void CancellationBeforeAdmissionLeavesSessionReusableAndPartialFailureDoesNotReplay()
    {
        var port = new Port("1\n") { MaximumWrite = 2 };
        using var session = new LineSession(port, Options);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Equal(LineErrorCode.CancelledBeforeDispatch, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("READ?", TimeSpan.FromSeconds(1), canceled.Token)).Code);
        Assert.False(session.Quarantined);
        Assert.Equal(0, port.Writes);
        port.FailWrite = 2;
        Assert.Equal(LineErrorCode.Transport, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("READ?", TimeSpan.FromSeconds(1))).Code);
        Assert.Equal("RE", port.Sent);
        Assert.True(session.Quarantined);
        Assert.Equal(2, port.Writes);
    }

    [Fact]
    public void LateSuccessfulProviderReplyCannotReturnAcceptedData()
    {
        var clock = new Clock();
        var port = new Port("1\n") { OnRead = () => clock.Advance(TimeSpan.FromSeconds(2)) };
        using var session = new LineSession(port, Options, clock: clock);
        Assert.Equal(LineErrorCode.Timeout, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("READ?", TimeSpan.FromSeconds(1))).Code);
        Assert.True(session.Quarantined);
        Assert.Equal(1, port.Reads);
    }

    [Fact]
    public async Task AsyncCloseRetainsOwnershipUntilActualProviderTerminal()
    {
        var port = new Port("1\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5)).AsTask();
        await port.Entered.Task;
        Assert.Equal(LineErrorCode.Busy, (await Assert.ThrowsAsync<LineExchangeException>(
            () => session.ExchangeAsync("SECOND?", TimeSpan.FromSeconds(1)).AsTask())).Code);
        var close = session.JoinCloseAsync();
        Assert.False(close.IsCompleted);
        Assert.False(exchange.IsCompleted);
        Assert.Equal(0, port.Closes);
        port.Release.SetResult();
        Assert.Equal(LineErrorCode.Cancelled, (await Assert.ThrowsAsync<LineExchangeException>(() => exchange)).Code);
        await close;
        Assert.Equal(1, port.Closes);
        Assert.True(session.Closed);
        Assert.True(session.Quarantined);
        await session.DisposeAsync();
        Assert.Equal(1, port.Closes);
    }

    [Fact]
    public void CloseCallbackCannotJoinItselfAndBorrowedPortIsPreserved()
    {
        var port = new Port("OK\n");
        var session = new LineSession(port, Options);
        port.OnClose = () => Assert.Equal(LineErrorCode.Busy,
            Assert.Throws<LineExchangeException>(() => session.JoinClose()).Code);
        session.Dispose();
        session.Dispose();
        Assert.Equal(1, port.Closes);
        var borrowed = new Port("OK\n");
        using (var owner = new LineSession(borrowed, Options, PortOwnership.Borrowed))
            Assert.Equal("OK", owner.Exchange("PING", TimeSpan.FromSeconds(1)));
        Assert.Equal(0, borrowed.Closes);
    }

    [Fact]
    public void FailedCloseIsReplayedAsFailureWithoutClaimingReleasedOrRetrying()

    {
        var port = new Port("OK\n") { FailClose = true };
        var session = new LineSession(port, Options);
        Assert.Throws<IOException>(() => session.Dispose());
        Assert.Throws<IOException>(() => session.Dispose());
        Assert.Equal(1, port.Closes);
        Assert.False(session.Closed);
        Assert.True(session.Quarantined);
    }

    [Fact]
    public void UnknownBufferedStateIsRefusedBeforeAnyWrite()
    {
        var port = new Port("OK\n") { UnknownBuffer = true };
        port.Inject("STALE\n");
        using var session = new LineSession(port, Options);
        Assert.Equal(LineErrorCode.UnsupportedPort, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("NEW?", TimeSpan.FromSeconds(1))).Code);
        Assert.Equal(0, port.Writes);
        Assert.Equal(0, port.Reads);
    }

    [Fact]
    public void ProviderErrorCannotClaimWholeExchangeWasUntouched()
    {
        var original = new LineExchangeException(LineErrorCode.CancelledBeforeDispatch, "provider label");
        var port = new Port("OK\n") { MaximumWrite = 2, FailWrite = 2, WriteFailure = original };
        using var session = new LineSession(port, Options);
        var error = Assert.Throws<LineExchangeException>(() => session.Exchange("READ?", TimeSpan.FromSeconds(1)));
        Assert.Equal(LineErrorCode.Transport, error.Code);
        Assert.True(error.DispatchAttempted);
        Assert.Same(original, error.InnerException);
        Assert.Equal("RE", port.Sent);
        Assert.True(session.Quarantined);
    }

    [Fact]
    public void ProviderTimeoutRemainsTypedTimeoutWithItsCause()
    {
        var original = new TimeoutException("provider bound");
        var port = new Port("OK\n") { FailWrite = 1, WriteFailure = original };
        using var session = new LineSession(port, Options);
        var error = Assert.Throws<LineExchangeException>(() => session.Exchange("READ?", TimeSpan.FromSeconds(1)));
        Assert.Equal(LineErrorCode.Timeout, error.Code);
        Assert.True(error.DispatchAttempted);
        Assert.Same(original, error.InnerException);
        Assert.True(session.Quarantined);
    }

    [Fact]
    public void CloseWinningAtClockSampleCannotDispatchFirstWrite()
    {
        var clock = new Clock();
        var port = new Port("OK\n");
        using var session = new LineSession(port, Options, clock: clock);
        clock.OnTimestamp = call => { if (call == 3) session.RequestClose(); };
        var error = Assert.Throws<LineExchangeException>(() => session.Exchange("READ?", TimeSpan.FromSeconds(1)));
        Assert.Equal(LineErrorCode.CancelledBeforeDispatch, error.Code);
        Assert.False(error.DispatchAttempted);
        Assert.Equal(0, port.Writes);
        Assert.False(session.Quarantined);
    }

    [Fact]
    public async Task ExternalUnsafeCancellationCallbackCannotJoinItsOwnOperation()
    {
        var callback = new TaskCompletionSource<LineErrorCode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        port.OnAsyncRead = token => token.Register(() =>
        {
            try { _ = session.JoinCloseAsync(); callback.TrySetResult(null); }
            catch (LineExchangeException error) { callback.TrySetResult(error.Code); }
        });
        using var cancel = new CancellationTokenSource();
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5), cancel.Token).AsTask();
        await port.Entered.Task;
        try
        {
            cancel.Cancel(); // only queues; it must not execute provider code here
            Assert.Equal(LineErrorCode.Busy, await callback.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(exchange.IsCompleted);
        }
        finally { port.Release.TrySetResult(); }
        Assert.Equal(LineErrorCode.Cancelled, (await Assert.ThrowsAsync<LineExchangeException>(() => exchange)).Code);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task CloseFenceReturnsWhileProviderCancellationCallbackIsBlocked()
    {
        using var signalEntered = new ManualResetEventSlim();
        using var signalContinue = new ManualResetEventSlim();
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        port.OnAsyncRead = token => token.Register(() =>
        {
            signalEntered.Set();
            signalContinue.Wait();
        });
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5)).AsTask();
        await port.Entered.Task;
        var request = Task.Run(session.RequestClose);
        try
        {
            Assert.True(signalEntered.Wait(TimeSpan.FromSeconds(5)));
            await request.WaitAsync(TimeSpan.FromSeconds(5));
            var join = session.JoinCloseAsync();
            Assert.False(join.IsCompleted);
            Assert.False(exchange.IsCompleted);
            Assert.Equal(0, port.Closes);
        }
        finally { signalContinue.Set(); port.Release.TrySetResult(); }
        Assert.Equal(LineErrorCode.Cancelled, (await Assert.ThrowsAsync<LineExchangeException>(() => exchange)).Code);
        await session.DisposeAsync();
        Assert.Equal(1, port.Closes);
    }

    [Fact]
    public async Task CanceledCloseWaiterCanDetachFromBlockingDisposePrefix()
    {
        var port = new Port("OK\n") { BlockClosePrefix = true };
        var session = new AsyncLineSession(port, Options);
        using var waiter = new CancellationTokenSource();
        var join = session.JoinCloseAsync(waiter.Token);
        try
        {
            Assert.True(port.CloseEntered.Wait(TimeSpan.FromSeconds(5)));
            waiter.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => join);
            Assert.False(session.Closed);
        }
        finally { port.CloseContinue.Set(); }
        await session.JoinCloseAsync();
        Assert.True(session.Closed);
        Assert.Equal(1, port.Closes);
    }

    [Fact]
    public void EmptyAndMaximumReplyBodiesAreDistinctFromOversizeFrames()
    {
        using (var empty = new LineSession(new Port("\n"), Options))
            Assert.Equal("", empty.Exchange("PING", TimeSpan.FromSeconds(1)));
        using (var maximum = new LineSession(new Port(new string('A', 512) + "\r\n"), Options))
            Assert.Equal(512, maximum.Exchange("READ?", TimeSpan.FromSeconds(1)).Length);
        using var excessive = new LineSession(new Port(new string('A', 513) + "\n"), Options);
        Assert.Equal(LineErrorCode.Framing, Assert.Throws<LineExchangeException>(() =>
            excessive.Exchange("READ?", TimeSpan.FromSeconds(1))).Code);
        Assert.True(excessive.Quarantined);
    }

    private sealed class HostileMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("Do not format provider exceptions");
    }

    [Fact]
    public void ForeignExceptionFormattingCannotStrandAdmission()
    {
        var original = new HostileMessageException();
        var port = new Port("OK\n") { FailWrite = 1, WriteFailure = original };
        using var session = new LineSession(port, Options);
        var error = Assert.Throws<LineExchangeException>(() => session.Exchange("READ?", TimeSpan.FromSeconds(1)));
        Assert.Equal(LineErrorCode.Transport, error.Code);
        Assert.Same(original, error.InnerException);
        Assert.Equal(LineErrorCode.SessionQuarantined, Assert.Throws<LineExchangeException>(() =>
            session.Exchange("NEXT?", TimeSpan.FromSeconds(1))).Code);
        session.JoinClose();
        Assert.True(session.Closed);
    }

    [Fact]
    public async Task HistoricalCancellationFailureIsDiagnosticAndDoesNotFailSuccessfulClose()
    {
        var original = new IOException("callback failure");
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        port.OnAsyncRead = token => token.Register(() => { callback.SetResult(); throw original; });
        using var cancel = new CancellationTokenSource();
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5), cancel.Token).AsTask();
        await port.Entered.Task;
        cancel.Cancel();
        await callback.Task.WaitAsync(TimeSpan.FromSeconds(5));
        port.Release.SetResult();
        await Assert.ThrowsAsync<LineExchangeException>(() => exchange);
        Assert.NotNull(session.CancellationCallbackFailure);
        await session.JoinCloseAsync();
        Assert.True(session.Closed);
        Assert.Equal(1, port.Closes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationReentryIsGuardedInFlowedChildrenAndLateDetachedRegistrations(bool late)
    {
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        var callback = new TaskCompletionSource<LineErrorCode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        PortCancellation? providerCancellation = null;
        void TryJoin()
        {
            try { _ = session.JoinCloseAsync(); callback.TrySetResult(null); }
            catch (LineExchangeException error) { callback.TrySetResult(error.Code); }
        }
        port.OnAsyncRead = token =>
        {
            providerCancellation = token;
            if (!late) token.Register(() => Task.Run(TryJoin).GetAwaiter().GetResult());
        };
        using var cancel = new CancellationTokenSource();
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5), cancel.Token).AsTask();
        await port.Entered.Task;
        try
        {
            cancel.Cancel();
            if (late) ThreadPool.UnsafeQueueUserWorkItem(_ => providerCancellation!.Register(TryJoin), null);
            Assert.Equal(LineErrorCode.Busy, await callback.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(exchange.IsCompleted);
        }
        finally { port.Release.TrySetResult(); }
        await Assert.ThrowsAsync<LineExchangeException>(() => exchange);
        await session.DisposeAsync();
    }

    [Fact]
    public void SynchronousCloseRunsOnTheJoiningThreadAfterExchangeDrain()
    {
        using var readEntered = new ManualResetEventSlim();
        using var readContinue = new ManualResetEventSlim();
        var port = new Port("OK\n") { OnRead = () => { readEntered.Set(); readContinue.Wait(); } };
        var session = new LineSession(port, Options);
        Exception? exchangeError = null, closeError = null;
        var closeThreadId = 0;
        var releaseThreadId = 0;
        port.OnClose = () => releaseThreadId = Environment.CurrentManagedThreadId;
        var exchange = new Thread(() =>
        {
            try { session.Exchange("READ?", TimeSpan.FromSeconds(5)); }
            catch (Exception error) { exchangeError = error; }
        });
        exchange.Start();
        Assert.True(readEntered.Wait(TimeSpan.FromSeconds(5)));
        session.RequestClose();
        var close = new Thread(() =>
        {
            closeThreadId = Environment.CurrentManagedThreadId;
            try { session.JoinClose(); } catch (Exception error) { closeError = error; }
        });
        close.Start();
        readContinue.Set();
        Assert.True(exchange.Join(TimeSpan.FromSeconds(5)));
        Assert.True(close.Join(TimeSpan.FromSeconds(5)));
        Assert.IsType<LineExchangeException>(exchangeError);
        Assert.Null(closeError);
        Assert.Equal(closeThreadId, releaseThreadId);
        Assert.True(session.Closed);
    }

    [Fact]
    public async Task InlineLateCallbackMustDrainBeforeResourceCloseAndRetainsFailure()
    {
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        PortCancellation? capability = null;
        port.OnAsyncRead = token => capability = token;
        using var cancel = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var original = new IOException("late callback failed");
        Exception? registrationError = null;
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5), cancel.Token).AsTask();
        await port.Entered.Task;
        cancel.Cancel();
        var callback = new Thread(() =>
        {
            try { capability!.Register(() => { entered.Set(); proceed.Wait(); throw original; }); }
            catch (Exception failure) { registrationError = failure; }
        });
        callback.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            port.Release.SetResult();
            var close = session.JoinCloseAsync();
            // Real read has been permitted to finish; the callback is the
            // independently outstanding host access that must retain ownership.
            Assert.False(exchange.IsCompleted);
            Assert.False(close.IsCompleted);
            Assert.Equal(0, port.Closes);
        }
        finally { proceed.Set(); }
        Assert.True(callback.Join(TimeSpan.FromSeconds(5)));
        var error = await Assert.ThrowsAsync<LineExchangeException>(() => exchange);
        Assert.Equal(LineErrorCode.Cancelled, error.Code);
        Assert.Same(original, registrationError);
        Assert.Same(original, session.CancellationCallbackFailure);
        await session.JoinCloseAsync();
        Assert.True(session.Closed);
        Assert.Equal(1, port.Closes);
    }

    [Fact]
    public void CallbackRegistrationDoesNotExposeTheUnderlyingToken()
    {
        Assert.DoesNotContain(typeof(PortCancellationRegistration).GetProperties(),
            property => property.PropertyType == typeof(CancellationToken));
        Assert.DoesNotContain(typeof(PortCancellationRegistration).GetMethods(),
            method => method.ReturnType == typeof(CancellationToken) || method.ReturnType == typeof(CancellationTokenRegistration));
    }

    [Fact]
    public async Task MultipleCallbackFailuresPreserveCancellationAndEachCauseOnce()
    {
        var first = new IOException("early callback");
        var second = new IOException("late callback");
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        port.OnAsyncRead = token => token.Register(() => { invoked.SetResult(); throw first; });
        port.AfterAsyncRelease = token => token.Register(() => throw second);
        using var cancel = new CancellationTokenSource();
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5), cancel.Token).AsTask();
        await port.Entered.Task;
        cancel.Cancel();
        await invoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        port.Release.SetResult();
        var error = await Assert.ThrowsAsync<LineExchangeException>(() => exchange);
        Assert.Equal(LineErrorCode.Cancelled, error.Code);
        var causes = Assert.IsType<AggregateException>(error.InnerException).InnerExceptions;
        Assert.Equal(2, causes.Count);
        Assert.Same(first, causes[0]);
        Assert.Same(second, causes[1]);
        Assert.Contains("stopped", error.Message);
        await session.DisposeAsync();
        Assert.True(session.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyOrUnwrappedAggregateCallbackFailuresRemainCancellationEvidence(bool unwrap)
    {
        var leaf = new IOException("actual callback leaf");
        var original = unwrap ? new AggregateException(leaf) : new AggregateException("empty but real failure");
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        port.AfterAsyncRelease = token =>
        {
            try { token.Register(() => throw original); }
            catch (AggregateException error) when (unwrap) { throw error.InnerExceptions[0]; }
        };
        using var caller = new CancellationTokenSource();
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5), caller.Token).AsTask();
        await port.Entered.Task;
        caller.Cancel(); port.Release.SetResult();
        var error = await Assert.ThrowsAsync<LineExchangeException>(() => exchange);
        Assert.Equal(LineErrorCode.Cancelled, error.Code);
        Assert.Same(unwrap ? leaf : original, error.InnerException);
        Assert.Same(unwrap ? leaf : original, session.CancellationCallbackFailure);
        await session.DisposeAsync();
    }
    [Fact]
    public void InWindowClockRegressionIsRefusedBeforeItCanExpandTheProviderBound()
    {
        var clock = new Clock();
        var port = new Port("OK\n");
        using var session = new LineSession(port, Options, clock: clock);
        clock.OnTimestamp = call => { if (call == 2) clock.Advance(TimeSpan.FromMilliseconds(200)); if (call == 3) clock.Advance(TimeSpan.FromMilliseconds(-100)); };
        var error = Assert.Throws<LineExchangeException>(() => session.Exchange("READ?", TimeSpan.FromSeconds(1)));
        Assert.Equal(LineErrorCode.ProviderContractViolation, error.Code);
        Assert.Equal(0, port.Writes);
        Assert.True(session.Quarantined);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RewrappedCallbackCausesAreUniqueAndIndependentProviderFailureIsPreserved(bool independent)
    {
        var callback = new IOException("callback cause");
        var provider = new IOException("independent provider error");
        AggregateException? original = null;
        var port = new Port("OK\n") { SuspendRead = true };
        var session = new AsyncLineSession(port, Options);
        port.AfterAsyncRelease = token =>
        {
            try { token.Register(() => throw callback); }
            catch (IOException error)
            {
                original = independent ? new AggregateException(error, provider) : new AggregateException(error);
                throw original;
            }
        };
        using var caller = new CancellationTokenSource();
        var exchange = session.ExchangeAsync("READ?", TimeSpan.FromSeconds(5), caller.Token).AsTask();
        await port.Entered.Task; caller.Cancel(); port.Release.SetResult();
        var error = await Assert.ThrowsAsync<LineExchangeException>(() => exchange);
        Assert.Equal(independent ? LineErrorCode.Transport : LineErrorCode.Cancelled, error.Code);
        Assert.Same(original, error.PrimaryFailure);
        if (independent)
        {
            var causes = Assert.IsType<AggregateException>(error.InnerException).InnerExceptions;
            Assert.Equal(2, causes.Count); Assert.Same(callback, causes[0]); Assert.Same(provider, causes[1]);
        }
        else Assert.Same(callback, error.InnerException);
        Assert.Same(callback, session.CancellationCallbackFailure);
        await session.DisposeAsync();
    }

}

