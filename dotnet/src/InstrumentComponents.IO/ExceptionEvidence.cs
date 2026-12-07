namespace InstrumentComponents.IO;

internal static class ExceptionEvidence
{
    // Aggregate nodes are grouping only; an empty aggregate is an opaque actual
    // failure. Ordinary exceptions retain their full original object/causal chain.
    internal static IReadOnlyList<Exception> Leaves(IEnumerable<Exception?> failures)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>(failures.Where(value => value is not null).Select(value => value!).Reverse());
        var causes = new List<Exception>();
        while (pending.TryPop(out var failure))
        {
            if (!seen.Add(failure)) continue;
            if (failure is AggregateException { InnerExceptions.Count: > 0 } aggregate)
                foreach (var cause in aggregate.InnerExceptions.Reverse()) pending.Push(cause);
            else causes.Add(failure);
        }
        return causes;
    }
    internal static Exception? Normalize(IEnumerable<Exception?> failures)
    {
        var causes = Leaves(failures);
        return causes.Count switch { 0 => null, 1 => causes[0], _ => new AggregateException(causes) };
    }
}
