using System.Numerics;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Analysis;

public enum AnalysisErrorCode { InvalidInput, NoValidSamples, UnknownContinuity, Unrepresentable }
public sealed class AnalysisException(AnalysisErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public AnalysisErrorCode Code { get; } = code;
}
public enum MissingPolicy { Reject, Skip }
/// <summary>Externally established exact wrap count; it is never inferred from two observations.</summary>
public enum KnownWrapCount { Zero, One }
public enum AlignmentAssumption { DeclaredCommonTimebase }
public sealed record StatisticsSummary(Unit Unit, int ValidCount, int SkippedCount,
    double Mean, double Rms, double PopulationStandardDeviation);
public readonly record struct LogAmplitude(double Value, SpectrumAmplitudeUnit Unit);

/// <summary>Pure equal-weight calculations. These establish no calibration or hardware timing.</summary>
public static class Calculations
{
    public const int MaximumSamples = 1_000_000;
    private static AnalysisException Invalid(string message) => new(AnalysisErrorCode.InvalidInput, message);

    /// <summary>Summarize bounded quantities of one explicit physical unit. All-invalid input is an error.</summary>
    public static StatisticsSummary Summarize(IEnumerable<Quantity> observations, Unit expectedUnit,
        MissingPolicy missingPolicy = MissingPolicy.Reject)
    {
        ArgumentNullException.ThrowIfNull(observations);
        if (!Enum.IsDefined(expectedUnit) || expectedUnit is Unit.Unknown or Unit.ConfiguredDmm
            or Unit.ConfiguredPower or Unit.SpectrumLogAmplitude or Unit.Temperature || !Enum.IsDefined(missingPolicy))
            throw Invalid("An explicit physical unit and defined missing-data policy are required.");
        var accepted = new List<double>();
        var total = 0;
        var skipped = 0;
        foreach (var observation in observations)
        {
            if (++total > MaximumSamples) throw Invalid("Observation limit exceeded.");
            if (observation.Unit != expectedUnit || !Enum.IsDefined(observation.Status))
                throw Invalid("Observation unit or status differs from the declared contract.");
            if (observation.Status != MeasurementStatus.Valid || !double.IsFinite(observation.Value))
            {
                if (missingPolicy == MissingPolicy.Reject) throw Invalid("Invalid or overload observation.");
                skipped++;
                continue;
            }
            accepted.Add(observation.Value);
        }
        if (accepted.Count == 0)
            throw new AnalysisException(AnalysisErrorCode.NoValidSamples, "No valid observations.");
        var (sum, squares) = ExactMoments(accepted);
        var count = new BigInteger(accepted.Count);
        var mean = ExactMean(sum, count);
        var rms = RootSquaredUnits(squares, count);
        var deviation = RootSquaredUnits(count * squares - sum * sum, count * count);
        return new(expectedUnit, accepted.Count, skipped, mean, rms, deviation);
    }

    /// <summary>Envelopes cannot provide ordinary point-sample RMS or variance.</summary>
    public static StatisticsSummary SummarizePointWaveform(CalibratedWaveform waveform)
    {
        var copy = PointCopy(waveform);
        return Summarize(copy.Volts.Select(value => new Quantity(value, Unit.Volt)), Unit.Volt);
    }

    /// <summary>
    /// Exact known zero/one wrap and no reset are caller assertions.
    /// A decrease with zero wraps is not silently interpreted as rollover.
    /// </summary>
    public static ulong CounterDelta(ulong previous, ulong current, int bitWidth,
        KnownWrapCount wraps = KnownWrapCount.Zero)
    {
        if (bitWidth is < 1 or > 64 || !Enum.IsDefined(wraps))
            throw Invalid("Counter width must be 1..64 and wrap count must be defined.");
        var modulus = BigInteger.One << bitWidth;
        if (previous >= modulus || current >= modulus) throw Invalid("Counter value exceeds its width.");
        var delta = (BigInteger)current - previous + (wraps == KnownWrapCount.One ? modulus : 0);
        if (delta.Sign < 0)
            throw new AnalysisException(AnalysisErrorCode.UnknownContinuity, "Reset or wrap count is unknown.");
        if (delta > ulong.MaxValue)
            throw new AnalysisException(AnalysisErrorCode.Unrepresentable, "Delta exceeds UInt64.");
        return (ulong)delta;
    }

    public static LogAmplitude DbmToDbv(double dbm, double impedanceOhms)
    {
        LogInput(dbm, impedanceOhms);
        return new(Finite(impedanceOhms == 1000 ? dbm : dbm + ImpedanceOffset(impedanceOhms)), SpectrumAmplitudeUnit.Dbv);
    }
    public static LogAmplitude DbvToDbm(double dbv, double impedanceOhms)
    {
        LogInput(dbv, impedanceOhms);
        return new(Finite(impedanceOhms == 1000 ? dbv : dbv - ImpedanceOffset(impedanceOhms)), SpectrumAmplitudeUnit.Dbm);
    }

    /// <summary>
    /// The caller declares a common physical timebase. Equal numeric coordinates
    /// alone do not establish synchronization. Output retains the copied left axis.
    /// </summary>
    public static CalibratedWaveform SubtractAlignedPoints(CalibratedWaveform left,
        CalibratedWaveform right, AlignmentAssumption assumption)
    {
        if (!Enum.IsDefined(assumption)) throw Invalid("An explicit alignment assumption is required.");
        var first = PointCopy(left);
        var second = PointCopy(right);
        if (!first.TimeS.SequenceEqual(second.TimeS)) throw Invalid("Point axes must match exactly.");
        var differences = new double[first.Volts.Count];
        for (var index = 0; index < differences.Length; index++)
            differences[index] = Finite(first.Volts[index] - second.Volts[index]);
        return new(first.TimeS, Array.AsReadOnly(differences), WaveformRepresentation.Samples);
    }

    private static CalibratedWaveform PointCopy(CalibratedWaveform waveform)
    {
        ArgumentNullException.ThrowIfNull(waveform);
        if (waveform.Representation != WaveformRepresentation.Samples)
            throw Invalid("Point samples are required; envelopes and nominal bins are inapplicable.");
        try { return waveform.OwnedCopy(); }
        catch (Exception error) when (error is not OutOfMemoryException
            and not StackOverflowException and not OperationCanceledException)
        {
            throw new AnalysisException(AnalysisErrorCode.InvalidInput, "Invalid bounded waveform.", error);
        }
    }
    // At 1000 ohms the conversion is exactly identity. Near that reference,
    // subtracting 30 from 10*log10(R) loses its small nonzero offset. The
    // compensated log1p expression is available on every supported .NET target.
    private static double ImpedanceOffset(double impedance)
    {
        if (impedance == 1000) return 0;
        if (impedance is >= 500 and <= 2000)
        {
            var relative = (impedance - 1000) / 1000;
            var rounded = 1 + relative;
            var logOnePlus = rounded == 1 ? relative : Math.Log(rounded) * (relative / (rounded - 1));
            return (10 / Math.Log(10)) * logOnePlus;
        }
        return impedance >= 1e-300 ? 10 * Math.Log10(impedance / 1000) : 10 * Math.Log10(impedance) - 30;
    }
    private static void LogInput(double value, double impedance)
    {
        if (!double.IsFinite(value) || !double.IsFinite(impedance) || impedance <= 0)
            throw Invalid("Finite logarithmic amplitude and positive finite explicit impedance are required.");
    }
    private static double Finite(double value)
    {
        if (!double.IsFinite(value))
            throw new AnalysisException(AnalysisErrorCode.Unrepresentable, "Calculation is not representable as a finite double.");
        return value;
    }

    // Each finite binary64 is an exact signed integer times 2^-1074.
    // The accumulator is bounded to 2098 + ceil(log2(MaximumSamples)) bits.
    private static (BigInteger Sum, BigInteger Squares) ExactMoments(IReadOnlyList<double> values)
    {
        var sum = BigInteger.Zero;
        var squares = BigInteger.Zero;
        foreach (var value in values)
        {
            var bits = BitConverter.DoubleToUInt64Bits(value);
            var exponent = (int)((bits >> 52) & 0x7ff);
            var mantissa = bits & 0x000f_ffff_ffff_ffffUL;
            if (exponent != 0) mantissa |= 1UL << 52;
            var term = (BigInteger)mantissa << Math.Max(0, exponent - 1);
            sum += (bits >> 63) == 0 ? term : -term;
            squares += term * term;
        }
        return (sum, squares);
    }
    private static double ExactMean(BigInteger sum, BigInteger divisor)
    {
        if (sum.IsZero) return 0;
        var sign = sum.Sign < 0 ? 1UL << 63 : 0;
        var numerator = BigInteger.Abs(sum);
        if (numerator < (divisor << 52))
        {
            var rounded = RoundEven(numerator, divisor);
            return rounded.IsZero ? 0 : BitConverter.UInt64BitsToDouble(sign | (ulong)rounded);
        }
        var power = (int)(numerator.GetBitLength() - divisor.GetBitLength());
        if (numerator < (divisor << power)) power--;
        var shift = power - 52;
        var significand = RoundEven(numerator, divisor << shift);
        if (significand == (BigInteger.One << 53))
        {
            significand >>= 1;
            shift++;
        }
        var result = sign | ((ulong)(shift + 1) << 52)
            | (ulong)(significand - (BigInteger.One << 52));
        return Finite(BitConverter.UInt64BitsToDouble(result));
    }
    private static BigInteger RoundEven(BigInteger numerator, BigInteger denominator)
    {
        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        var compared = (remainder << 1).CompareTo(denominator);
        return compared > 0 || compared == 0 && !quotient.IsEven ? quotient + 1 : quotient;
    }
    // Input is a nonnegative exact rational in squared units of 2^-1074.
    // Normalize before sqrt, then ScaleB performs final subnormal rounding.
    private static double RootSquaredUnits(BigInteger numerator, BigInteger denominator)
    {
        if (numerator.IsZero) return 0;
        var power = (int)(numerator.GetBitLength() - denominator.GetBitLength());
        if (power >= 0 ? numerator < (denominator << power) : (numerator << -power) < denominator)
            power--;
        var evenPower = power - (power & 1);
        var shift = 62 - evenPower;
        var mantissa = shift >= 0
            ? RoundEven(numerator << shift, denominator)
            : RoundEven(numerator, denominator << -shift);
        var normalized = (double)mantissa / 4611686018427387904.0; // 2^62
        var result = Math.ScaleB(Math.Sqrt(normalized), evenPower / 2 - 1074);
        // For finite inputs both population deviation and RMS are <=max(abs(x)).
        // A boundary rounding overshoot must not manufacture infinity.
        if (double.IsPositiveInfinity(result))
        {
            return double.MaxValue;
        }
        return Finite(result);
    }
}

