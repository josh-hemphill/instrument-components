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
}

/// <summary>Shares the actual procedural backend's initial-state availability policy.</summary>
public static class MessageOperationInspection
{
    public static IReadOnlySet<Operation> Inspect(IMessageEngine engine, MessageCapabilities declared, IReadOnlySet<Operation>? required = null)
    {
        ArgumentNullException.ThrowIfNull(engine); ArgumentNullException.ThrowIfNull(declared);
        if (declared.MaxBodyBytes < 0) throw new DriverException(DriverErrorKind.InvalidArgument, "Negative declared message bound.");
        return Require(Policy.Available(engine, declared), required);
    }
    internal static IReadOnlySet<Operation> Require(IEnumerable<Operation> operations, IReadOnlySet<Operation>? required)
    {
        var owned = operations.ToFrozenSet();
        if (required is not null && !required.IsSubsetOf(owned))
            throw new DriverException(DriverErrorKind.UnsupportedOperation, "Required operation is unavailable under declared message capabilities.");
        return owned;
    }
}
