using System.Collections.Concurrent;
using System.Text;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
using InstrumentComponents.Visa;
using Ivi.Visa;
using OpenTap;
using CatalogUnit = InstrumentComponents.Drivers.Catalog.Unit;

namespace InstrumentComponents.OpenTap.Visa.Tests
{
public sealed class OpenTapGpibProviderTests
{
    private static readonly byte[] RawReply = [0x44, 0x0A, 0xFF, 0x0D];
    private static readonly BusKey Bus = new("test", 2);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static OpenTapGpibEndpoint Endpoint(string name = "alpha", uint board = 2, byte primary = 7,
        string terminator = "\n", OpenTapDevicePresentation? presentation = null) =>
        new(new(new("gpib", name), new("test", board), new(primary, 4)), new("Example", "Device"), 256, terminator,
            TextTermination.EndOfMessage, presentation);
    private static BusCoordinator Coordinator(IInterfaceClear? clear = null)
    { var result = new BusCoordinator(); result.RegisterBus(Bus, clear); result.RegisterBus(new("test", 3)); return result; }
    private static OpenTapGpibDeviceProvider Provider(BusCoordinator coordinator, Func<string, IGpibSession> open,
        IEnumerable<OpenTapGpibEndpoint>? endpoints = null, Func<BusKey, OpenTapBusAction, bool>? authorize = null) =>
        new(c => [new Factory(c)], open, coordinator, endpoints ?? [Endpoint()], authorize);
    private static FakeGpib Port(short board = 2, short primary = 7)
    { var port = new FakeGpib { Board = board, Primary = primary }; port.Frames.Enqueue((RawReply, ReadStatus.EndReceived)); return port; }

    [Fact]
    public void ProviderIsPassiveThenPreservesRawEndStatusAndRealAddressedClear()
    {
        var port = Port(); port.Status = 17; var coordinator = Coordinator(); var opens = 0;
        var presentation = new OpenTapDevicePresentation([new(911, "host route s911")]);
        var provider = Provider(coordinator, _ => { opens++; return port; }, [Endpoint(terminator: "\r\n", presentation: presentation)]);
        Assert.Equal(0, opens); Assert.Empty(port.Writes.Items); Assert.Same(presentation, provider.Describe("alpha", new()));
        using var handle = provider.Open("alpha", Limit, new());
        Assert.Equal(1, opens); Assert.Empty(port.Writes.Items); Assert.False(port.Termination); Assert.True(port.SendEnd);
        Assert.Equal(1.25, new Dmm(handle).MeasureVoltageDc(null).Value);
        Assert.Equal(new[] { "CONFIG\r\n", "READ?\r\n", "COMPLETE\r\n" }, port.Writes.Items.Select(Encoding.ASCII.GetString));
        Assert.Equal(1, port.Frames.Reads); Assert.Equal(0, port.Clears);
        handle.Invoke(new DeviceClearRequest()).IntoUnit(); Assert.Equal(1, port.Clears);
        handle.Close(); Assert.Equal(1, port.Closes); Assert.Equal(0, port.Ifcs);
    }
    [Fact]
    public void DisconnectedEditorWithUnknownAddressHasUnreportedRoutesWithoutOpening()
    {
        var prior=OpenTapDevices.Provider;var opens=0;var provider=Provider(Coordinator(),_=>{opens++;return Port();});OpenTapDevices.Provider=provider;
        try {
            var step=new SwitchCloseChannelsStep{Instrument=new SwitchInstrument{VisaAddress="partially-edited"},Channels="911,2001"};
            var member=TypeData.GetTypeData(step).GetMember("RoutePreview");var annotations=AnnotationCollection.Annotate(step).AnnotateMember(member,step);annotations.Read();
            Assert.Contains("911: physical route unreported",annotations.Get<IStringReadOnlyValueAnnotation>().Value);
            Assert.Throws<DriverException>(()=>provider.Open("partially-edited",Limit,new()));Assert.Equal(0,opens);
        }finally{OpenTapDevices.Provider=prior;}
    }
    [Fact]
    public void EachOpenConnectorRefusesOtherEndpointAndPreservesItsOwnFraming()
    {
        var ports = new Dictionary<string,FakeGpib>{{"alpha",Port()},{"beta",Port(primary:8)}};var opens=0;
        var provider=new OpenTapGpibDeviceProvider(c=>[new Factory(c)],address=>{opens++;return ports[address];},Coordinator(),[Endpoint(terminator:"\r\n"),Endpoint("beta",primary:8,terminator:"\n")]);
        using(var a=provider.Open("alpha",Limit,new()))new Dmm(a).MeasureVoltageDc(null);
        using(var b=provider.Open("beta",Limit,new()))new Dmm(b).MeasureVoltageDc(null);
        Assert.Equal(2,opens);Assert.All(ports["alpha"].Writes.Items,b=>Assert.EndsWith("\r\n",Encoding.ASCII.GetString(b)));
        Assert.All(ports["beta"].Writes.Items,b=>{var text=Encoding.ASCII.GetString(b);Assert.EndsWith("\n",text);Assert.DoesNotContain("\r",text);});
        var wrong=new OpenTapGpibDeviceProvider(c=>[new RedirectingFactory(c)],_=>{opens++;return Port();},Coordinator(),[Endpoint(),Endpoint("beta",primary:8)]);
        Assert.Throws<DriverException>(()=>wrong.Open("alpha",Limit,new()));Assert.Equal(2,opens);
    }
    private sealed class RedirectingFactory(IScpiConnector connector):IDriverFactory
    {
        public DriverDescriptor Descriptor=>new("synthetic.redirect",1,[new ExactIdentityRule("gpib","Example","Device")],new Engine().Operations);
        public IDeviceBackend Open(DriverOpenContext context)=>new MessageDevice(new Engine(),connector.Open(context with {Candidate=context.Candidate with { Endpoint=new("gpib","beta") }}),context.Ownership);
    }
    [Fact]
    public void TimedOpenerReceivesTheActualResourceAcquisitionPolicy()
    {
        var port = Port(); TimeSpan? requested = null;
        var provider = new OpenTapGpibDeviceProvider(c => [new Factory(c)], (address, timeout) => { Assert.Equal("alpha", address); requested = timeout; return port; }, Coordinator(), [Endpoint()]);
        Assert.Null(requested); using var handle = provider.Open("alpha", TimeSpan.FromMilliseconds(1234), new());
        Assert.Equal(TimeSpan.FromMilliseconds(1234), requested); Assert.Empty(port.Writes.Items);
    }
    [Theory] [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void WrongResolvedPhysicalIdentityClosesBeforeAnyPayloadAndReleasesReservation(int mismatch)
    {
        var port = Port(); if (mismatch == 0) port.Board = 3; if (mismatch == 1) port.Primary = 8;
        if (mismatch == 2) port.Secondary = -1; if (mismatch == 3) port.Class = "INTFC";
        var provider = Provider(Coordinator(), _ => port);
        Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => provider.Open("alpha", Limit, new())).Kind);
        Assert.Equal(1, port.Closes); Assert.Empty(port.Writes.Items);
        port.Board = 2; port.Primary = 7; port.Secondary = 4; port.Class = "INSTR";
        using var valid = provider.Open("alpha", Limit, new()); Assert.Empty(port.Writes.Items);
    }
    [Fact]
    public void UnboundEndpointSelectionAndInvalidPolicyNeverAcquireNativeSession()
    {
        var opens = 0; IGpibSession Open(string _) { opens++; return Port(); }
        var coordinator = Coordinator(); var provider = Provider(coordinator, Open);
        Assert.Equal(DriverErrorKind.InvalidArgument, Assert.Throws<DriverException>(() => provider.Open("unknown", Limit, new())).Kind);
        Assert.Throws<DriverException>(() => provider.Open("alpha", Limit, new(DriverId: "missing")));
        Assert.Throws<DriverException>(() => provider.Open("alpha", TimeSpan.Zero, new()));
        Assert.Throws<DriverException>(() => Provider(coordinator, Open, [Endpoint() with { MaxBodyBytes = 0 }]));
        Assert.Throws<DriverException>(() => Provider(coordinator, Open, [Endpoint() with { Terminator = "BAD" }]));
        Assert.Equal(0, opens);
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public void AmbiguousEndOrInvalidStatusQuarantinesUntilAddressedClear(bool status)
    {
        var port = Port();
        if (status) port.Status = 256;
        else { port.Frames.Items.Clear(); port.Frames.Enqueue((RawReply, ReadStatus.Unknown)); }
        var provider = Provider(Coordinator(), _ => port); using var handle = provider.Open("alpha", Limit, new());
        Assert.Equal(DriverErrorKind.Parse, Assert.Throws<DriverException>(() => new Dmm(handle).MeasureVoltageDc(null)).Kind);
        Assert.Equal(DriverErrorKind.SessionNeedsRecovery, Assert.Throws<DriverException>(() => new Dmm(handle).MeasureVoltageDc(null)).Kind);
        handle.Invoke(new DeviceClearRequest()).IntoUnit(); Assert.Equal(1, port.Clears);
        port.Status = 0; port.Frames.Enqueue((RawReply, ReadStatus.EndReceived));
        Assert.Equal(1.25, new Dmm(handle).MeasureVoltageDc(null).Value);
    }
    [Fact]
    public async Task SeparateProviderRegistriesShareWholeTransactionsWhileAnotherBoardProgresses()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var alpha = Port(); var beta = Port(primary: 8); var other = Port(board: 3);
        var events = new ConcurrentQueue<string>();
        alpha.Writes.OnWrite = _ => events.Enqueue("alpha"); beta.Writes.OnWrite = _ => events.Enqueue("beta"); other.Writes.OnWrite = _ => events.Enqueue("other");
        alpha.Frames.BeforeRead = () => { entered.Set(); Assert.True(release.Wait(Limit)); };
        var coordinator = Coordinator(); var a = Provider(coordinator, _ => alpha);
        var b = Provider(coordinator, _ => beta, [Endpoint("beta", primary: 8)]);
        var c = Provider(coordinator, _ => other, [Endpoint("other", board: 3)]);
        using var first = a.Open("alpha", Limit, new()); using var second = b.Open("beta", Limit, new()); using var independent = c.Open("other", Limit, new());
        var firstCall = Task.Run(() => new Dmm(first).MeasureVoltageDc(null)); Assert.True(entered.Wait(Limit));
        var secondCall = Task.Run(() => new Dmm(second).MeasureVoltageDc(null));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => coordinator.Snapshot(Bus).Pending == 1, Limit));
            Assert.Equal(1.25, new Dmm(independent).MeasureVoltageDc(null).Value); Assert.Empty(beta.Writes.Items);
            release.Set(); await firstCall.WaitAsync(Limit); await secondCall.WaitAsync(Limit);
            var sameBoard = events.Where(s => s != "other").ToArray();
            Assert.Equal(new[] { "alpha", "alpha", "alpha", "beta", "beta", "beta" }, sameBoard);
        }
        finally { release.Set(); await Task.WhenAll(firstCall, secondCall); }
    }
    [Fact]
    public void MultipleProvidersCannotOpenTwoAliasesForOnePhysicalDevice()
    {
        var coordinator = Coordinator(); var firstPort = Port(); var opens = 0;
        var first = Provider(coordinator, _ => firstPort); var alias = Provider(coordinator, _ => { opens++; return Port(); }, [Endpoint("alias")]);
        using var handle = first.Open("alpha", Limit, new());
        Assert.Throws<DriverException>(() => alias.Open("alias", Limit, new())); Assert.Equal(0, opens);
    }
    [Fact]
    public async Task BoardActionsRequireHostAuthorizationAndAbortAtomicallyFencesDrainsThenIfcs()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var controller = Port(); controller.Class = "INTFC";
        var coordinator = Coordinator(new GpibVisaInterfaceClear(controller, Bus));
        var port = Port(); port.Frames.BeforeRead = () => { entered.Set(); Assert.True(release.Wait(Limit)); };
        var denied = Provider(coordinator, _ => port);
        Assert.Equal(DriverErrorKind.UnsupportedOperation, Assert.Throws<DriverException>(() => denied.CancelBus(Bus)).Kind);
        Assert.Equal(DriverErrorKind.UnsupportedOperation, (await Assert.ThrowsAsync<DriverException>(() => denied.AbortBusAsync(Bus, Limit))).Kind);
        Assert.Equal(0ul, coordinator.Snapshot(Bus).Generation); Assert.Equal(0, controller.Ifcs);
        var provider = Provider(coordinator, _ => port, authorize: (bus, action) => bus == Bus && action == OpenTapBusAction.AbortWithInterfaceClear);
        Assert.Equal(new[] { "alpha" }, provider.KnownEndpoints(Bus));
        using var handle = provider.Open("alpha", Limit, new());
        var active = Task.Run(() => new Dmm(handle).MeasureVoltageDc(null)); Assert.True(entered.Wait(Limit));
        var abort = provider.AbortBusAsync(Bus, Limit);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => provider.Snapshot(Bus).Fenced, Limit)); Assert.Equal(0, controller.Ifcs); Assert.False(abort.IsCompleted);
            var close = Task.Run(() => handle.Close()); Assert.True(SpinWait.SpinUntil(() => handle.ClosingRequested, Limit)); Assert.False(close.IsCompleted); Assert.Equal(0, port.Closes);
            release.Set(); Assert.Equal(DriverErrorKind.Cancelled, (await Assert.ThrowsAsync<DriverException>(() => active)).Kind);
            await abort.WaitAsync(Limit); await close.WaitAsync(Limit); Assert.Equal(1, controller.Ifcs); Assert.Equal(1, port.Closes);
            Assert.Equal(0, controller.Closes); Assert.False(provider.Snapshot(Bus).Fenced);
        }
        finally { release.Set(); try { await active; } catch (DriverException) { } await abort; }
    }
    [Fact]
    public async Task MissingIfcRefusesWithoutGenerationChangeAndCancellationDoesNotInferIfc()
    {
        var coordinator = Coordinator(); var provider = Provider(coordinator, _ => Port(), authorize: (_, _) => true);
        Assert.Equal(DriverErrorKind.UnsupportedOperation, (await Assert.ThrowsAsync<DriverException>(() => provider.AbortBusAsync(Bus, Limit))).Kind);
        Assert.Equal(0ul, coordinator.Snapshot(Bus).Generation);
        provider.CancelBus(Bus); Assert.Equal(1ul, coordinator.Snapshot(Bus).Generation); Assert.False(coordinator.Snapshot(Bus).Fenced);
        Assert.Throws<DriverException>(() => provider.CancelBus(new("other", 2)));
    }
    private sealed class Factory(IScpiConnector connector) : IDriverFactory
    {
        public DriverDescriptor Descriptor => new("synthetic.gpib", 1, [new ExactIdentityRule("gpib", "Example", "Device")], new Engine().Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes => new HashSet<ExecutionMode> { ExecutionMode.Sync };
        public IDeviceBackend Open(DriverOpenContext context) => new MessageDevice(new Engine(), connector.Open(context), context.Ownership);
    }
    private sealed class Engine : IMessageEngine
    {
        public IReadOnlySet<Operation> Operations => new HashSet<Operation> { CatalogOperation.DmmMeasureVoltageDc.Runtime(), CatalogOperation.DeviceClear.Runtime() };
        public MessageCapabilities Requirements(CatalogOperation operation) => operation == CatalogOperation.DeviceClear
            ? new(0, AddressedClear: true) : new(64, EndOfMessage: true, RawMessages: true, StatusByte: true, ExclusiveSession: true);
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request) => request is DeviceClearRequest
            ? [new("", Action: MessageAction.DeviceClear)]
            : [new("CONFIG"), new("", DecodeBytes: bytes => { if (bytes.Length != 1) throw new InvalidOperationException(); return null; }, Action: MessageAction.ReadStatus, Duration: Limit),
               new("READ?", DecodeBytes: bytes => bytes.SequenceEqual(RawReply) ? new CatalogReply.Numeric(new(1.25, CatalogUnit.Volt)) : throw new DriverException(DriverErrorKind.Parse, "Raw bytes changed")), new("COMPLETE")];
    }
}
}

// The static IVI contract implementation is shared with the SDK proof. These
// independent queues/hooks give this test real blocking barriers and traffic checks.
internal sealed unsafe partial class FakeGpib
{
    internal short Board = 2, Primary = 7, Secondary = 4;
    internal string Class = "INSTR"; internal HardwareInterfaceType Interface = HardwareInterfaceType.Gpib;
    internal bool SystemController = true, Termination = true, SendEnd, FailClose; internal bool FailIfc = false;
    internal int Closes, Clears, Ifcs, Timeout, Status;
    internal readonly BlockingFrames Frames = new(); internal readonly ObservedWrites Writes = new();
}
internal sealed class BlockingFrames
{
    internal readonly ConcurrentQueue<(byte[] Bytes, ReadStatus Status)> Items = new();
    internal Action? BeforeRead; internal int Reads;
    internal void Enqueue((byte[] Bytes, ReadStatus Status) frame) => Items.Enqueue(frame);
    internal (byte[] Bytes, ReadStatus Status) Dequeue()
    { Interlocked.Increment(ref Reads); BeforeRead?.Invoke(); return Items.TryDequeue(out var frame) ? frame : throw new InvalidOperationException("No expected frame"); }
}
internal sealed class ObservedWrites
{
    internal readonly ConcurrentQueue<byte[]> Items = new(); internal Action<byte[]>? OnWrite;
    internal void Add(byte[] value) { Items.Enqueue(value.ToArray()); OnWrite?.Invoke(value); }
}
