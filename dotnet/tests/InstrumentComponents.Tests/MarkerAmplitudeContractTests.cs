using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Tests;

public class MarkerAmplitudeContractTests
{
    private static CatalogReply Reply(Unit unit) => new CatalogReply.Numeric(new Quantity(-42.75, unit));

    [Theory]
    [InlineData(Unit.Dbm)]
    [InlineData(Unit.Dbv)]
    public void MarkerAcceptsAbsoluteLogarithmicUnits(Unit unit) =>
        Reply(unit).Validate(new SpectrumAnalyzerMarkerYRequest());

    [Theory]
    [InlineData(Unit.Volt)]
    [InlineData(Unit.Watt)]
    [InlineData(Unit.Unknown)]
    [InlineData(Unit.SpectrumLogAmplitude)]
    public void MarkerRejectsOtherUnits(Unit unit) =>
        Assert.Equal(DriverErrorKind.DriverContractViolation,
            Assert.Throws<DriverException>(() => Reply(unit).Validate(new SpectrumAnalyzerMarkerYRequest())).Kind);

    [Fact]
    public void FixedDbmOperationRejectsDbv() =>
        Assert.Equal(DriverErrorKind.DriverContractViolation,
            Assert.Throws<DriverException>(() => Reply(Unit.Dbv).Validate(new RfReceiverMeasurePowerRequest())).Kind);
}
