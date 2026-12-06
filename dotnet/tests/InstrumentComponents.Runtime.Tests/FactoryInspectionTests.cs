using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
using InstrumentComponents.TestKit;
using GeneratedDrivers;

namespace InstrumentComponents.Runtime.Tests;

public sealed class FactoryInspectionTests
{
    [Fact]
    public void Procedural_inspection_reuses_actual_reset_alias_filter_without_prepare_or_IO()
    {
        var engine = new MetadataEngine();
        var none = MessageOperationInspection.Inspect(engine, new());
        Assert.Empty(none);
        var declared = new MessageCapabilities(AddressedClear: true, ExclusiveSession: true);
        var inspected = MessageOperationInspection.Inspect(engine, declared);
        Assert.Contains(Operation.Reset, inspected); Assert.Contains(Operation.CatalogReset, inspected);
        using var actual = new MessageDevice(engine, new MetadataPort(declared), ConnectionOwnership.Owned);
        Assert.True(inspected.SetEquals(actual.Operations));
        var failure = Assert.Throws<DriverException>(() => MessageOperationInspection.Inspect(engine, new(), new[]{Operation.Reset}.ToFrozenSet()));
        Assert.Equal(DriverErrorKind.UnsupportedOperation, failure.Kind);
    }
    [Fact]
    public void Generic_inspection_retains_selected_membership_and_opens_no_script()
    {
        var profile = GeneratedProfiles.Create().Single(); var connector = new Script([]);
        IScpiFactoryInspection[] factories = [new ScpiFactory(profile, "scpi", connector), new AsyncScpiFactory(profile, "scpi", connector)];
        var context = new DriverOpenContext(new(new("scpi", "metadata-only"), new()), ConnectionOwnership.Owned);
        foreach (var factory in factories)
        {
            Assert.True(profile.Operations.SetEquals(factory.InspectOperations(context, new())));
            var failure = Assert.Throws<DriverException>(() => factory.InspectOperations(context, new(MaxBodyBytes: 1000001)));
            Assert.Equal(DriverErrorKind.UnsupportedOperation, failure.Kind);
        }
        Assert.Equal(0, connector.Opens); Assert.Equal(0, connector.Closes); connector.AssertComplete();
    }
    [Fact]
    public void Unknown_engine_operation_is_a_contract_failure_and_invalid_endpoint_is_local()
    {
        var bad = Assert.Throws<DriverException>(() => MessageOperationInspection.Inspect(new UndefinedEngine(), new()));
        Assert.Equal(DriverErrorKind.DriverContractViolation, bad.Kind);
        var connector = new Script([]); var profile = GeneratedProfiles.Create().Single();
        IScpiFactoryInspection[] factories = [new ScpiFactory(profile, "scpi", connector), new AsyncScpiFactory(profile, "scpi", connector)];
        foreach (var factory in factories)
        foreach (var endpoint in new[]{new Endpoint("", "address"), new Endpoint(" ", "address"), new Endpoint("scpi", " "), new Endpoint("µ", "address")})
        {
            var failure = Assert.Throws<DriverException>(() => factory.InspectOperations(new(new(endpoint, new()), ConnectionOwnership.Owned), new()));
            Assert.Equal(DriverErrorKind.InvalidArgument, failure.Kind);
        }
        Assert.Equal(0, connector.Opens);
    }
    private sealed class UndefinedEngine : IMessageEngine
    {
        public IReadOnlySet<Operation> Operations => new[]{(Operation)int.MaxValue}.ToFrozenSet();
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request) => throw new InvalidOperationException("Inspection cannot prepare.");
    }
    private sealed class MetadataEngine : IMessageEngine
    {
        public IReadOnlySet<Operation> Operations => new[]{Operation.Reset, Operation.CatalogReset}.ToFrozenSet();
        public MessageCapabilities Requirements(CatalogOperation operation) => new(AddressedClear: true, ExclusiveSession: true);
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request) => throw new InvalidOperationException("Inspection must not prepare commands.");
    }
    private sealed class MetadataPort(MessageCapabilities capabilities) : IMessageIo
    {
        public MessageCapabilities Capabilities => capabilities;
        public void Write(string message) => throw new InvalidOperationException("No I/O allowed.");
        public string Query(string message) => throw new InvalidOperationException("No I/O allowed.");
        public void Dispose() { }
    }
}
