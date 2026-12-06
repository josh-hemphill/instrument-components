using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Helpers.Tests;

public sealed class UnitSymbolTests
{
    [Fact]
    public void Every_unit_has_the_shared_neutral_label_and_dimensions_remain_unreported()
    {
        var rows = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "unit-symbols.tsv"));
        Assert.Equal(Enum.GetValues<Unit>().Length, rows.Length);
        foreach (var row in rows)
        {
            var columns = row.Split('\t'); Assert.Equal(2, columns.Length);
            Assert.True(Enum.TryParse<Unit>(columns[0], out var unit));
            Assert.Equal(columns[1], unit.Symbol());
        }
        Assert.Equal("Unknown", Unit.Temperature.Symbol());
        Assert.Equal("Unknown", Unit.ConfiguredDmm.Symbol());
        Assert.Equal("Unknown", ((Unit)int.MaxValue).Symbol());
    }
}
