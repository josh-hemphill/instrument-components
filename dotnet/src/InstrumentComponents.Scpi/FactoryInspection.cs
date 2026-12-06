using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi.Procedural;

namespace InstrumentComponents.Scpi;

/// <summary>Optional, passive configured-operation inspection. No factory or connector is opened.
/// Results describe fresh configuration under host-declared message capabilities, not an opened
/// session, execution mode, future state, or physically verified support.</summary>
public interface IScpiFactoryInspection
{
    IReadOnlySet<Operation> InspectOperations(DriverOpenContext context, MessageCapabilities declared);
    /// <summary>Null is Unknown; empty is known empty. This describes configured numeric keys,
    /// not prefixed relay identifiers, output topology, or physical installation.</summary>
    NumericChannelInventory? InspectNumericChannels(DriverOpenContext context, MessageCapabilities declared)
    {
        _ = InspectOperations(context, declared);
        return null;
    }
}

/// <summary>Owned bounded configured numeric keys, independent of transport byte bounds.</summary>
public sealed class NumericChannelInventory
{
    public const int MaximumCount = 4096;
    public IReadOnlySet<uint> Channels { get; }
    public NumericChannelInventory(IEnumerable<uint> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var values = channels.Take(MaximumCount + 1).ToArray();
        if (values.Length > MaximumCount || values.Any(value => value == 0) || values.Distinct().Count() != values.Length)
            throw new DriverException(DriverErrorKind.InvalidArgument, "Numeric inventory requires at most 4096 unique positive UInt32 keys.");
        Channels = values.ToFrozenSet();
    }
}

/// <summary>Shares the actual procedural backend's initial-state availability policy.</summary>
public static class MessageOperationInspection
{
    public static IReadOnlySet<Operation> Inspect(IMessageEngine engine, MessageCapabilities declared, IReadOnlySet<Operation>? required = null)
    {
        ArgumentNullException.ThrowIfNull(engine); ArgumentNullException.ThrowIfNull(declared);
        if (declared.MaxBodyBytes < 0) throw new DriverException(DriverErrorKind.InvalidArgument, "Negative declared message bound.");
        var domain = Enum.GetValues<Operation>();
        var operations = engine.Operations.Take(domain.Length + 1).ToArray();
        if (operations.Length > domain.Length || operations.Any(operation => !Enum.IsDefined(operation)) || operations.Distinct().Count() != operations.Length)
            throw new DriverException(DriverErrorKind.DriverContractViolation, "Inspection requires bounded, known, unique operations.");
        // Freeze foreign metadata once; the shared filter must see this exact set.
        return Require(Policy.Available(new InspectionEngine(engine, operations.ToFrozenSet()), declared), required);
    }
    private sealed class InspectionEngine(IMessageEngine source, IReadOnlySet<Operation> operations) : IMessageEngine
    {
        public IReadOnlySet<Operation> Operations => operations;
        public MessageCapabilities Requirements(InstrumentComponents.Drivers.Catalog.CatalogOperation operation) => source.Requirements(operation);
        public IReadOnlyList<MessageStep> Prepare(InstrumentComponents.Drivers.Catalog.CatalogRequest request) => throw new InvalidOperationException("Passive inspection cannot prepare commands.");
    }
    internal static IReadOnlySet<Operation> Require(IEnumerable<Operation> operations, IReadOnlySet<Operation>? required)
    {
        var owned = operations.ToFrozenSet();
        if (required is not null && !required.IsSubsetOf(owned))
            throw new DriverException(DriverErrorKind.UnsupportedOperation, "Required operation is unavailable under declared message capabilities.");
        return owned;
    }
}
