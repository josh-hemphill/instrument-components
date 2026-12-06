using System.Globalization;
using System.Text.Json;
using InstrumentComponents.Analysis;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Helpers.Tests;

public sealed class CalculationTests
{
    private static ulong Bits(string text) => ulong.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private static double Value(string text) => BitConverter.UInt64BitsToDouble(Bits(text));
    private static JsonDocument Vectors() => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "helper-numeric-cases.json")));

    [Fact]
    public void StatisticsMatchIndependentRationalOracleAtExtremeScales()
    {
        using var document = Vectors();
        foreach (var row in document.RootElement.GetProperty("statistics").EnumerateArray())
        {
            var id = row.GetProperty("id").GetString();
            var values = row.GetProperty("inputs").EnumerateArray()
                .Select(value => new Quantity(Value(value.GetString()!), Unit.Volt));
            var result = Calculations.Summarize(values, Unit.Volt);
            Assert.True(BitConverter.DoubleToUInt64Bits(result.Mean) == Bits(row.GetProperty("mean").GetString()!),
                id + " exact mean mismatch: " + result.Mean.ToString("R", CultureInfo.InvariantCulture));
            WithinUlps(result.Rms, Bits(row.GetProperty("rms").GetString()!), id + " RMS");
            WithinUlps(result.PopulationStandardDeviation, Bits(row.GetProperty("deviation").GetString()!), id + " population deviation");
        }
    }

    private static void WithinUlps(double actual, ulong expected, string message)
    {
        Assert.True(double.IsFinite(actual) && actual >= 0, message + " nonfinite/negative");
        var bits = BitConverter.DoubleToUInt64Bits(actual);
        var distance = bits >= expected ? bits - expected : expected - bits;
        Assert.True(distance <= 8, message + " ULP distance " + distance);
    }

    [Fact]
    public void ExactWrapCountsMatchIndependentIntegerOracle()
    {
        using var document = Vectors();
        foreach (var row in document.RootElement.GetProperty("counter").EnumerateArray())
        {
            var previous = ulong.Parse(row.GetProperty("previous").GetString()!, CultureInfo.InvariantCulture);
            var current = ulong.Parse(row.GetProperty("current").GetString()!, CultureInfo.InvariantCulture);
            var width = row.GetProperty("width").GetInt32();
            var wraps = row.GetProperty("wraps").GetInt32() == 0 ? KnownWrapCount.Zero : KnownWrapCount.One;
            if (row.TryGetProperty("error", out var error))
                Assert.Equal(Enum.Parse<AnalysisErrorCode>(error.GetString()!),
                    Assert.Throws<AnalysisException>(() => Calculations.CounterDelta(previous, current, width, wraps)).Code);
            else
                Assert.Equal(ulong.Parse(row.GetProperty("expected").GetString()!, CultureInfo.InvariantCulture),
                    Calculations.CounterDelta(previous, current, width, wraps));
        }
    }

    [Fact]
    public void MissingAndUnitPolicyNeverProducesAValidZeroForAbsentEvidence()
    {
        Assert.Equal(AnalysisErrorCode.NoValidSamples, Assert.Throws<AnalysisException>(() =>
            Calculations.Summarize([], Unit.Volt)).Code);
        Assert.Equal(AnalysisErrorCode.NoValidSamples, Assert.Throws<AnalysisException>(() =>
            Calculations.Summarize([new(0, Unit.Volt, MeasurementStatus.Overload)], Unit.Volt, MissingPolicy.Skip)).Code);
        Assert.Throws<AnalysisException>(() => Calculations.Summarize([new(3, Unit.Ampere)], Unit.Volt));
        Assert.Throws<AnalysisException>(() => Calculations.Summarize([new(double.NaN, Unit.Volt)], Unit.Volt));
        var summary = Calculations.Summarize([new(2, Unit.Volt), new(0, Unit.Volt, MeasurementStatus.Overload),
            new(double.PositiveInfinity, Unit.Volt)], Unit.Volt, MissingPolicy.Skip);
        Assert.Equal(1, summary.ValidCount);
        Assert.Equal(2, summary.SkippedCount);
        Assert.Equal(2, summary.Mean);
        Assert.Equal(0, summary.PopulationStandardDeviation);
    }

    [Fact]
    public void PointOperationsRefuseEnvelopesMismatchedAxesAndOverflow()
    {
        var envelope = new CalibratedWaveform([0.0], [-1.0, 1.0], WaveformRepresentation.MinMaxEnvelope, 0.1);
        Assert.Throws<AnalysisException>(() => Calculations.SummarizePointWaveform(envelope));
        var left = new CalibratedWaveform([0.0, 1.0], [2.0, 4.0], WaveformRepresentation.Samples);
        var right = new CalibratedWaveform([0.0, 2.0], [1.0, 2.0], WaveformRepresentation.Samples);
        Assert.Throws<AnalysisException>(() => Calculations.SubtractAlignedPoints(left, right, AlignmentAssumption.DeclaredCommonTimebase));
        right = right with { TimeS = new[] { 0.0, 1.0 } };
        var difference = Calculations.SubtractAlignedPoints(left, right, AlignmentAssumption.DeclaredCommonTimebase);
        Assert.Equal(new[] { 1.0, 2.0 }, difference.Volts);
        var maximum = new CalibratedWaveform([0.0], [double.MaxValue], WaveformRepresentation.Samples);
        var minimum = maximum with { Volts = new[] { -double.MaxValue } };
        Assert.Equal(AnalysisErrorCode.Unrepresentable, Assert.Throws<AnalysisException>(() =>
            Calculations.SubtractAlignedPoints(maximum, minimum, AlignmentAssumption.DeclaredCommonTimebase)).Code);
    }

    [Fact]
    public void ImpedanceConversionsUseLogDomainAtBothPositiveExtremes()
    {
        foreach (var impedance in new[] { double.Epsilon, 50.0, 75.0, 1_000_000.0, double.MaxValue })
        {
            var voltage = Calculations.DbmToDbv(-17.25, impedance);
            Assert.Equal(SpectrumAmplitudeUnit.Dbv, voltage.Unit);
            Assert.True(double.IsFinite(voltage.Value));
            var power = Calculations.DbvToDbm(voltage.Value, impedance);
            Assert.Equal(SpectrumAmplitudeUnit.Dbm, power.Unit);
            Assert.InRange(Math.Abs(power.Value + 17.25), 0, 1e-11);
        }
        Assert.Throws<AnalysisException>(() => Calculations.DbmToDbv(0, 0));
        Assert.Throws<AnalysisException>(() => Calculations.DbvToDbm(0, double.PositiveInfinity));
    }

    [Fact]
    public void LogarithmsMatchIndependentOneWayReferencesIncludingIdentityPivot()
    {
        using var document = Vectors();
        foreach (var row in document.RootElement.GetProperty("logarithms").EnumerateArray())
        {
            var level = Value(row.GetProperty("level").GetString()!);
            var impedance = Value(row.GetProperty("impedance").GetString()!);
            var actual = row.GetProperty("direction").GetString() == "DbmToDbv"
                ? Calculations.DbmToDbv(level, impedance).Value
                : Calculations.DbvToDbm(level, impedance).Value;
            var expected = Value(row.GetProperty("expected").GetString()!);
            var tolerance = Value(row.GetProperty("absoluteTolerance").GetString()!);
            Assert.True(double.IsFinite(actual));
            Assert.InRange(Math.Abs(actual - expected), 0, tolerance);
            if (impedance == 1000)
                Assert.Equal(BitConverter.DoubleToUInt64Bits(level), BitConverter.DoubleToUInt64Bits(actual));
        }
    }

    private sealed class BrokenCount(Exception cause) : IReadOnlyList<double>
    {
        public int Count => throw cause;
        public double this[int index] => throw cause;
        public IEnumerator<double> GetEnumerator() => Enumerable.Repeat(0.0, 1).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MalformedWaveformSnapshotsKeepTypedFailureAndOriginalCause(bool brokenTime)
    {
        var cause = new ObjectDisposedException("input collection");
        var broken = new BrokenCount(cause);
        var waveform = new CalibratedWaveform(brokenTime ? broken : new[] { 0.0 },
            brokenTime ? new[] { 1.0 } : broken, WaveformRepresentation.Samples);
        var error = Assert.Throws<AnalysisException>(() => Calculations.SummarizePointWaveform(waveform));
        Assert.Equal(AnalysisErrorCode.InvalidInput, error.Code);
        Assert.Same(cause, error.GetBaseException());
        var other = new CalibratedWaveform([0.0], [0.0], WaveformRepresentation.Samples);
        Assert.Equal(AnalysisErrorCode.InvalidInput, Assert.Throws<AnalysisException>(() =>
            Calculations.SubtractAlignedPoints(waveform, other, AlignmentAssumption.DeclaredCommonTimebase)).Code);
    }

    [Fact]
    public void SampleLimitCountsSkippedInputsAndTrueZeroSpreadIsExact()
    {
        var overload = new Quantity(0, Unit.Volt, MeasurementStatus.Overload);
        Assert.Equal(AnalysisErrorCode.NoValidSamples, Assert.Throws<AnalysisException>(() =>
            Calculations.Summarize(Enumerable.Repeat(overload, Calculations.MaximumSamples), Unit.Volt, MissingPolicy.Skip)).Code);
        Assert.Equal(AnalysisErrorCode.InvalidInput, Assert.Throws<AnalysisException>(() =>
            Calculations.Summarize(Enumerable.Repeat(overload, Calculations.MaximumSamples + 1), Unit.Volt, MissingPolicy.Skip)).Code);
        var maximum = Calculations.Summarize(Enumerable.Repeat(new Quantity(0, Unit.Volt), Calculations.MaximumSamples), Unit.Volt);
        Assert.Equal(Calculations.MaximumSamples, maximum.ValidCount);
        Assert.Equal(0UL, BitConverter.DoubleToUInt64Bits(maximum.PopulationStandardDeviation));
        foreach (var constant in new[] { 17.0, -17.0, double.Epsilon, double.MaxValue })
        {
            var summary = Calculations.Summarize(Enumerable.Repeat(new Quantity(constant, Unit.Volt), 3), Unit.Volt);
            Assert.Equal(0UL, BitConverter.DoubleToUInt64Bits(summary.PopulationStandardDeviation));
        }
    }

    [Fact]
    public void AlignedOutputDoesNotRetainCallerMutableCollections()
    {
        double[] time = [0, 1], left = [2, 4], right = [1, 2];
        var first = new CalibratedWaveform(time, left, WaveformRepresentation.Samples);
        var second = new CalibratedWaveform(time, right, WaveformRepresentation.Samples);
        var result = Calculations.SubtractAlignedPoints(first, second, AlignmentAssumption.DeclaredCommonTimebase);
        time[0] = 999; left[0] = 999; right[0] = 999;
        Assert.Equal(new[] { 0.0, 1.0 }, result.TimeS);
        Assert.Equal(new[] { 1.0, 2.0 }, result.Volts);
    }

}

