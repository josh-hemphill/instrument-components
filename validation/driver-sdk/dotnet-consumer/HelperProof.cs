using System.Collections.Frozen;
using InstrumentComponents.Analysis;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.IO;
using InstrumentComponents.Runtime;
using InstrumentComponents.Workflows;

// Package-only executable coverage of the optional neutral packages. Scripted
// providers prove software contracts; no VISA runtime or physical bench is used.
internal static class HelperProof
{
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("Packed helper assertion failed."); }
    private static readonly DeviceCandidate Candidate = new(new("opaque", "helpers-native-proof"), new("Example", "Helpers"));
    public static async Task Run()
    {
        Check(Unit.Ohm.Symbol() == "Ohm" && Unit.Percent.Symbol() == "%" && Unit.PowerLineCycle.Symbol() == "NPLC" && Unit.Division.Symbol() == "div");
        Check(Unit.ConfiguredDmm.Symbol() == "Unknown" && Unit.Temperature.Symbol() == "Unknown");
        var statistics = Calculations.Summarize([new(1, Unit.Volt), new(3, Unit.Volt)], Unit.Volt);
        Check(statistics.Mean == 2 && statistics.PopulationStandardDeviation == 1 && Math.Abs(statistics.Rms - Math.Sqrt(5)) < 1e-14);
        Check(Calculations.CounterDelta(250, 3, 8, KnownWrapCount.One) == 9);
        Check(Math.Abs(Calculations.DbmToDbv(0, 50).Value + 13.010299956639813) < 1e-12);
        var difference = Calculations.SubtractAlignedPoints(new([0,1], [3,5], WaveformRepresentation.Samples),
            new([0,1], [1,2], WaveformRepresentation.Samples), AlignmentAssumption.DeclaredCommonTimebase);
        Check(difference.Volts.SequenceEqual(new[] { 2d, 3d }));
        var bytes = new BytePort("PONG\r\n");
        using (var line = new LineSession(bytes, new(128, 512, true))) Check(line.Exchange("PING", TimeSpan.FromSeconds(1)) == "PONG");
        Check(bytes.Written == "PING\n" && bytes.Closes == 1);
        var corrupt = new BytePort("PONG\nlate");
        using (var line = new LineSession(corrupt, new(128, 512, true)))
        {
            try { line.Exchange("PING", TimeSpan.FromSeconds(1)); throw new InvalidOperationException("Surplus line accepted"); }
            catch (LineExchangeException error) { Check(error.DispatchAttempted && line.Quarantined); }
            var before = corrupt.Written;
            try { line.Exchange("PING", TimeSpan.FromSeconds(1)); throw new InvalidOperationException("Quarantine bypassed"); }
            catch (LineExchangeException) { Check(corrupt.Written == before); }
        }
        var asyncBytes = new AsyncBytePort();
        await using (var line = new AsyncLineSession(asyncBytes, new(128, 512, true)))
        {
            var exchange = line.ExchangeAsync("PING", TimeSpan.FromSeconds(10)).AsTask();
            await asyncBytes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!exchange.IsCompleted); asyncBytes.Release.SetResult();
            Check(await exchange == "PONG");
        }
        Check(asyncBytes.Written == "PING\n" && asyncBytes.Closes == 1);
        var blockedBytes = new AsyncBytePort();
        await using (var line = new AsyncLineSession(blockedBytes, new(128, 512, true)))
        {
            using var stop = new CancellationTokenSource();
            var exchange = line.ExchangeAsync("PING", TimeSpan.FromSeconds(10), stop.Token).AsTask();
            await blockedBytes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel(); Check(!exchange.IsCompleted); // admitted bounded provider has not terminated
            blockedBytes.Release.SetResult();
            try { await exchange; throw new InvalidOperationException("Late async line value accepted"); }
            catch (LineExchangeException) { Check(line.Quarantined); }
        }
        Check(blockedBytes.Closes == 1);
        foreach (var mode in Enum.GetValues<ExecutionMode>())
        {
            var factory = new Factory(); var registry = new DriverRegistry([factory]);
            SyncDeviceClient? sync = mode == ExecutionMode.Sync ? SyncDeviceClient.Open(registry, Candidate) : null;
            AsyncDeviceClient? asyncClient = mode switch
            {
                ExecutionMode.NativeAsync => await AsyncDeviceClient.OpenNativeAsync(registry, Candidate),
                ExecutionMode.WorkerAsync => await AsyncDeviceClient.OpenWorkerAsync(registry, Candidate),
                _ => null,
            };
            try
            {
                var options = new WorkflowOptions(TimeSpan.FromSeconds(10));
                var scalar = new ScalarSeriesPlan(new DmmMeasureVoltageDcRequest(null), Unit.Volt, 2, TimeSpan.Zero, options);
                var series = sync is not null ? sync.Sample(scalar) : await asyncClient!.SampleAsync(scalar);
                Check(series.RequireComplete().Observations.Count == 2 && series.Dispatches.Count == 2);
                var poll = new DcPollingPlan(3, TimeSpan.Zero, true, true, options);
                var polling = sync is not null ? sync.PollVoltageDc(poll) : await asyncClient!.PollVoltageDcAsync(poll);
                Check(polling.RequireComplete().Observations.Count == 3 && factory.Polls == 3 && factory.Ends == 1);
                var scope = new ScopeCapturePlan([1, 2], [1, 2], options);
                var group = sync is not null ? sync.CaptureChannels(scope) : await asyncClient!.CaptureChannelsAsync(scope);
                Check(group.RequireComplete().Channels.Count == 2 && group.Dispatches.Count == 4);
                Check(group.RequireComplete().BackendEpoch == AcquisitionEpochEvidence.Unknown);
                var observed = sync is not null
                    ? sync.AsOscilloscope().ConfigurePulseWidthTrigger(PulseTriggerSource.Channel2, PulsePolarity.Negative,
                        PulseWidthCondition.ShorterThan, 0.012, -0.75, 0.000001)
                    : await asyncClient!.AsOscilloscope().ConfigurePulseWidthTriggerAsync(PulseTriggerSource.Channel2,
                        PulsePolarity.Negative, PulseWidthCondition.ShorterThan, 0.012, -0.75, 0.000001);
                Check(observed == new Quantity(0.0120001, Unit.Second, MeasurementStatus.Valid));
                Console.WriteLine($"PASS pulse width {mode} verified threshold");
                var bounded = new BoundedScopeCapturePlan(
                    new([1], [1], new WorkflowOptions(TimeSpan.FromSeconds(1), clock: new ScopeClock())),
                    TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
                var pending = sync is not null ? sync.CaptureChannelsBounded(bounded) : await asyncClient!.CaptureChannelsBoundedAsync(bounded);
                Check(pending.RequireComplete() is ScopeAcquisition.PendingAborted && factory.Aborts == 1);
                var fresh = sync is not null ? sync.CaptureChannelsBounded(bounded) : await asyncClient!.CaptureChannelsBoundedAsync(bounded);
                Check(fresh.RequireComplete() is ScopeAcquisition.Captured { Group.Channels.Count: 1 } && factory.Aborts == 1);
                Console.WriteLine($"PASS bounded scope {mode} verified stop and fresh capture");
                var zero = new ZeroSpanPlan(1000, 1000000, SpectrumAmplitudeUnit.Dbv, 0, 1, TimeSpan.FromMilliseconds(1), true, options);
                var sweep = sync is not null ? sync.CaptureZeroSpan(zero) : await asyncClient!.CaptureZeroSpanAsync(zero);
                Check(sweep.RequireComplete().BackendReported.AmplitudeUnit == SpectrumAmplitudeUnit.Dbv && factory.Fetches == 1);
                using var stopped = new CancellationTokenSource(); stopped.Cancel(); var before = factory.Calls;
                try
                {
                    if (sync is not null) sync.Invoke(new DmmMeasureVoltageDcRequest(null), stopped.Token);
                    else await asyncClient!.InvokeAsync(new DmmMeasureVoltageDcRequest(null), stopped.Token);
                    throw new InvalidOperationException("Stopped call accepted");
                }
                catch (OperationCanceledException) { Check(factory.Calls == before); }
            }
            finally
            {
                sync?.JoinClose(); if (asyncClient is not null) await asyncClient.JoinCloseAsync();
                Check(factory.Closes == 1 && (sync?.CloseReceipt ?? asyncClient!.CloseReceipt).Resource.ResourceReleased);
            }
            Console.WriteLine($"PASS helper {mode}: scalar/poll/scope/zero-span/cancel/actual release; no hardware");
        }
        Console.WriteLine("PASS optional IO and Analysis, no provider dependencies or physical timing claim");
    }
    private sealed class BytePort(string response) : IBoundedBytePort
    {
        private readonly Queue<byte> _bytes = new(System.Text.Encoding.ASCII.GetBytes(response));
        private bool _started;
        internal string Written = ""; internal int Closes;
        public int? BufferedByteCount => _started ? _bytes.Count : 0;
        public int Write(ReadOnlySpan<byte> buffer, TimeSpan remaining)
        { int count = Math.Min(2, buffer.Length); Written += System.Text.Encoding.ASCII.GetString(buffer[..count]); if (Written.EndsWith('\n')) _started = true; return count; }
        public int Read(Span<byte> buffer, TimeSpan remaining)
        { int count = 0; while (count < Math.Min(2, buffer.Length) && _bytes.TryDequeue(out var b)) buffer[count++] = b; return count; }
        public void Dispose() => Closes++;
    }
    private sealed class AsyncBytePort : IAsyncBoundedBytePort
    {
        private readonly Queue<byte> _response = new("PONG\r\n"u8.ToArray());
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Written = ""; internal int Closes;
        public int? BufferedByteCount => Written.EndsWith('\n') ? _response.Count : 0;
        public async ValueTask<int> WriteAsync(ReadOnlyMemory<byte> buffer, TimeSpan remaining, PortCancellation cancellation)
        {
            Entered.TrySetResult(); await Release.Task.ConfigureAwait(false); // real pending bounded transfer, cooperative stop does not fake terminal
            int count = Math.Min(2, buffer.Length); Written += System.Text.Encoding.ASCII.GetString(buffer.Span[..count]); return count;
        }
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan remaining, PortCancellation cancellation)
        { await Task.Yield(); buffer.Span[0] = _response.Dequeue(); return 1; }
        public ValueTask DisposeAsync() { Closes++; return ValueTask.CompletedTask; }
    }
    private sealed class ScopeClock : IWorkflowClock
    {
        private long _ticks;
        public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));
        public void Delay(TimeSpan delay, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Add(ref _ticks, delay.Ticks);
        }
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken token)
        {
            Delay(delay, token);
            return ValueTask.CompletedTask;
        }
    }
    private sealed class Factory : IDriverFactory
    {
        internal int Calls, Polls, Ends, Fetches, Closes, Aborts;
        public DriverDescriptor Descriptor => new("synthetic.helpers", DriverContract.Major, [new ExactIdentityRule("opaque", "Example", "Helpers")], new[] { CatalogOperation.DmmMeasureVoltageDc, CatalogOperation.DmmBeginVoltageDcPolling, CatalogOperation.DmmPollVoltageDc, CatalogOperation.DmmEndVoltageDcPolling,
            CatalogOperation.OscilloscopeConfigurePulseWidthTrigger,
            CatalogOperation.OscilloscopePollSingle, CatalogOperation.OscilloscopeAbortAcquisition,
            CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopeWaitSingle, CatalogOperation.OscilloscopeCaptureWaveform,
            CatalogOperation.SpectrumAnalyzerSetReferenceLevel, CatalogOperation.SpectrumAnalyzerSetInputImpedance, CatalogOperation.SpectrumAnalyzerSetCenterFrequency,
            CatalogOperation.SpectrumAnalyzerSetSpan, CatalogOperation.SpectrumAnalyzerSetSweepTime, CatalogOperation.SpectrumAnalyzerSingleSweep,
            CatalogOperation.SpectrumAnalyzerReadSweepComplete, CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace }.Select(CatalogOperations.Runtime));
        public IReadOnlySet<ExecutionMode> ExecutionModes => Enum.GetValues<ExecutionMode>().ToFrozenSet();
        public IDeviceBackend Open(DriverOpenContext context) => new Backend(this);
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IAsyncDeviceBackend>(new Backend(this));
        private sealed class Backend(Factory owner) : IDeviceBackend, IAsyncDeviceBackend, ICatalogBackend, IAsyncCatalogBackend
        {
            public IReadOnlySet<Operation> Operations => owner.Descriptor.Operations;
            public ICatalogBackend Catalog => this;
            IAsyncCatalogBackend IAsyncDeviceBackend.Catalog => this;
            public CatalogReply Invoke(CatalogRequest request)
            {
                owner.Calls++;
                switch (request)
                {
                    case DmmPollVoltageDcRequest: owner.Polls++; return new CatalogReply.Numeric(new(1, Unit.Volt));
                    case DmmEndVoltageDcPollingRequest: owner.Ends++; return new CatalogReply.Empty();
                    case DmmMeasureVoltageDcRequest: return new CatalogReply.Numeric(new(2, Unit.Volt));
                    case OscilloscopeConfigurePulseWidthTriggerRequest(
                        PulseTriggerSource.Channel2, PulsePolarity.Negative, PulseWidthCondition.ShorterThan,
                        0.012, -0.75, 0.000001):
                        return new CatalogReply.Numeric(new(0.0120001, Unit.Second));
                    case OscilloscopePollSingleRequest: return new CatalogReply.State(owner.Aborts > 0);
                    case OscilloscopeAbortAcquisitionRequest: owner.Aborts++; return new CatalogReply.Empty();
                    case OscilloscopeCaptureWaveformRequest r: return new CatalogReply.Waveform(new([0, 1], [r.Channel, r.Channel + 1], WaveformRepresentation.Samples));
                    case SpectrumAnalyzerReadSweepCompleteRequest: return new CatalogReply.State(true);
                    case SpectrumAnalyzerFetchCompletedTimeTraceRequest:
                        owner.Fetches++; return new CatalogReply.TimeTrace(new([0, 1], [-20, -30], 1000, SpectrumTimeBasis.NominalSweepPositions, 10, 10, true, 0, 10,
                            SpectrumAmplitudeUnit.Dbv, BinDurationS: 1, InputImpedanceOhms: 1000000, ReportedSweepTimeSeconds: 1));
                }
                return request switch
                {
                    DmmBeginVoltageDcPollingRequest or OscilloscopeSingleRequest or OscilloscopeWaitSingleRequest
                    or SpectrumAnalyzerSetReferenceLevelRequest or SpectrumAnalyzerSetInputImpedanceRequest or SpectrumAnalyzerSetCenterFrequencyRequest
                    or SpectrumAnalyzerSetSpanRequest or SpectrumAnalyzerSetSweepTimeRequest or SpectrumAnalyzerSingleSweepRequest => new CatalogReply.Empty(),
                    _ => throw new DriverException(DriverErrorKind.UnsupportedOperation, "Synthetic proof does not implement this request.")
                };
            }
            public async ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
            { cancellationToken.ThrowIfCancellationRequested(); await Task.Yield(); cancellationToken.ThrowIfCancellationRequested(); return Invoke(request); }
            public void Dispose() => owner.Closes++;
        }
    }
}
