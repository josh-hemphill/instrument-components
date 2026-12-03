using System.Diagnostics.CodeAnalysis;
using OpenTap;

namespace InstrumentComponents.OpenTap;

/// <summary>Binds a typed OpenTAP instrument resource with shared validation and naming.</summary>
public abstract class InstrumentBoundStep<TInstrument> : TestStep, IFormatName
    where TInstrument : DeviceInstrument
{
    [Display("Instrument", Order: 1, Description: "Instrument resource that executes this step.")]
    public TInstrument Instrument { get; set; } = null!;

    protected virtual IReadOnlyList<InstrumentComponents.Drivers.Catalog.CatalogOperation> RequiredOperations => GeneratedOperationCatalog.RequiredFor(GetType());

    protected InstrumentBoundStep()
    {
        Rules.Add(() => Instrument is not null, "Instrument must be assigned.", nameof(Instrument));
        Rules.Add(() => Instrument is null || !Instrument.CapabilitiesKnown || RequiredOperations.All(Instrument.SupportsOperation), "Selected device lacks one or more operations required by this step. Choose a supporting commissioned factory.", nameof(Instrument));
    }

    public virtual string GetFormattedName()
    {
        if (Instrument is not null && !string.IsNullOrWhiteSpace(Instrument.Name))
            return $"{Name} @ {Instrument.Name}";
        return Name;
    }

    protected bool TryGetInstrument([NotNullWhen(true)] out TInstrument instrument)
    {
        if (!string.IsNullOrEmpty(Error))
        {
            Log.Error(Error);
            UpgradeVerdict(Verdict.Error);
            instrument = null!;
            return false;
        }
        if (Instrument is not null)
        {
            TapThread.ThrowIfAborted();
            Instrument.RequireOperations(RequiredOperations);
            instrument = Instrument;
            return true;
        }

        Log.Error("No instrument assigned.");
        UpgradeVerdict(Verdict.Error);
        instrument = null!;
        return false;
    }
}
