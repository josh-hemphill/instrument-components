using System.Text.Json.Nodes;

namespace InstrumentComponents.OpenTap.Tests;

public class PublicContractTests
{
    [Fact]
    public void InstrumentTypesMatchGoldenCatalog() =>
        PublicContractCatalog.AssertMatchesGolden(PublicContractCatalog.Instruments(), "instrument-types.json");

    [Fact]
    public void StepTypesMatchGoldenCatalog() =>
        PublicContractCatalog.AssertMatchesGolden(PublicContractCatalog.Steps(), "step-types.json");

    [Fact]
    public void PhaseIResultTablesMatchGoldenCatalog() =>
        PublicContractCatalog.AssertMatchesGolden(PublicContractCatalog.ResultTables(), "phase-i-results.json");

    [Fact]
    public void PackShipsTwelveInstrumentsAndCatalogedSteps()
    {
        Assert.Equal(13, OpenTapCatalog.InstrumentTypes().Count);
        Assert.Equal(
            PublicContractCatalog.Steps().Count,
            OpenTapCatalog.StepTypes().Count);
        Assert.All(OpenTapCatalog.InstrumentTypes(), type =>
            Assert.StartsWith("InstrumentComponents.OpenTap.", type.FullName));
        Assert.All(OpenTapCatalog.StepTypes(), type =>
            Assert.StartsWith("InstrumentComponents.OpenTap.", type.FullName));
    }
    [Fact]
    public void AllLegacyPublicTypesSettingsDefaultsAndPhaseIContractsAreUnchanged()
    {
        foreach(var (file,current) in new[] {("step-types.json",PublicContractCatalog.Steps()),("instrument-types.json",PublicContractCatalog.Instruments()),("phase-i-results.json",PublicContractCatalog.ResultTables())})
        {
            var previous=JsonNode.Parse(File.ReadAllText(RepoPaths.Golden("legacy-"+file)))!.AsObject();
            foreach(var entry in previous)Assert.True(JsonNode.DeepEquals(entry.Value,current[entry.Key]),"Legacy public contract changed: "+entry.Key);
        }
    }
}
