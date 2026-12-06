using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Runtime;

/// <summary>Pure, nonnegative monotonic host time. A worker may sample this on its actor thread; implementations must be thread safe and perform no I/O.</summary>
public interface IInvocationClock { TimeSpan Now { get; } }
/// <summary>Pure metadata admission check at the actor boundary after its final clock sample. Must perform no I/O, wait, or provider call. An exception refuses provider admission.</summary>
public interface IInvocationAdmission { void Validate(); }
/// <summary>
/// One backend-admission ticket for a bounded catalog call. Queue time counts.
/// It never interrupts an admitted provider call or proves a physical deadline.
/// Timeout-bearing readiness requests are reduced to whole remaining milliseconds.
/// </summary>
public sealed class InvocationDeadline
{
    private readonly IInvocationClock _clock;
    private readonly TimeSpan _origin, _duration, _lastObserved;
    private int _used;
    private readonly IInvocationAdmission? _admission;
    public InvocationDeadline(IInvocationClock clock, TimeSpan origin, TimeSpan duration, TimeSpan lastObserved, IInvocationAdmission? admission = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (origin < TimeSpan.Zero || duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(1) || lastObserved < origin)
            throw new DriverException(DriverErrorKind.InvalidArgument, "Invalid monotonic invocation deadline.");
        _clock = clock; _origin = origin; _duration = duration; _lastObserved = lastObserved; _admission = admission;
    }
    internal readonly record struct Decision(CatalogRequest? Request, Exception? Failure, bool Expired);
    internal Decision Prepare(CatalogRequest request)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0)
            return new(null, new DriverException(DriverErrorKind.InvalidArgument, "An invocation deadline ticket can be consumed only once."), false);
        TimeSpan now;
        try { now = _clock.Now; }
        catch (Exception failure) { return new(null, new DriverException(DriverErrorKind.DriverContractViolation, "Admission clock failed.", failure), false); }
        if (now < _lastObserved)
            return new(null, new DriverException(DriverErrorKind.DriverContractViolation, "Admission clock regressed."), false);
        var elapsed = now - _origin;
        if (elapsed >= _duration) return Expired("Invocation deadline expired before backend admission.");
        var remaining = _duration - elapsed;
        double? requestedSeconds = request switch { SpectrumAnalyzerReadSweepCompleteRequest ready => ready.TimeoutSeconds ?? 600, SpectrumAnalyzerWaitOpcWithTimeoutRequest wait => wait.Seconds, _ => null };
        if (requestedSeconds is { } seconds)
        {
            var milliseconds = Math.Min(WholeReadinessMilliseconds(seconds), Math.Min(600000, remaining.Ticks / TimeSpan.TicksPerMillisecond));
            if (milliseconds < 1) return Expired("Less than one millisecond remains; no readiness query admitted.");
            request = request is SpectrumAnalyzerReadSweepCompleteRequest ? new SpectrumAnalyzerReadSweepCompleteRequest(milliseconds / 1000d) : new SpectrumAnalyzerWaitOpcWithTimeoutRequest(milliseconds / 1000d);
        }
        try { _admission?.Validate(); }
        catch (Exception failure) { return new(null, failure, false); }
        return new(request, null, false);
    }
    public static long WholeReadinessMilliseconds(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) throw new DriverException(DriverErrorKind.InvalidArgument, "Readiness timeout must be finite and positive.");
        var milliseconds = (long)Math.Floor(Math.BitIncrement(Math.Min(seconds, 600) * 1000));
        if (milliseconds / 1000d > seconds) milliseconds--;
        return milliseconds;
    }
    private static Decision Expired(string message) => new(null, new DriverException(DriverErrorKind.Timeout, message), true);
}
