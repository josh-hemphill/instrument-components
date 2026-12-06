using System.Runtime.CompilerServices;
using InstrumentComponents.Drivers;

namespace InstrumentComponents.Runtime;

// SDK ancestry contains identity nodes, never strong references to handles.
// Active wait links also cover joining work whose cleanup started independently.
internal static class ProviderInvocationContext
{
    private sealed class Node { internal readonly List<WaitLink> Callers = []; }
    private sealed class Frame(Node owner, Frame? previous)
    {
        internal readonly Node Owner = owner;
        internal readonly Frame? Previous = previous;
        internal bool Active = true;
    }
    private sealed class WaitLink(Node target, Frame? callers) : IDisposable
    {
        internal readonly Frame? Callers = callers;
        public void Dispose() { lock (Gate) target.Callers.Remove(this); }
    }
    private sealed class Empty : IDisposable { public void Dispose() { } }
    private static readonly Empty NoWait = new();
    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<object, Node> Owners = new();
    private static readonly AsyncLocal<Frame?> Current = new();
    internal readonly record struct Snapshot(object? Frames);
    internal static Snapshot Capture() => new(Current.Value);
    internal static IDisposable Restore(Snapshot snapshot)
    {
        var previous = Current.Value;
        Current.Value = snapshot.Frames as Frame;
        return new RestorePrevious(previous);
    }
    private sealed class RestorePrevious(Frame? previous) : IDisposable
    { public void Dispose() => Current.Value = previous; }
    internal static IDisposable Enter(object owner)
    {
        var frame = new Frame(Owners.GetValue(owner, static _ => new()), Current.Value);
        Current.Value = frame;
        return new Exit(frame);
    }
    // Called only under Gate. No provider/user code executes during traversal.
    private static bool Reaches(Frame? first, Node target)
    {
        var seen = new HashSet<Node>();
        var pending = new Stack<Frame>();
        if (first is not null) pending.Push(first);
        while (pending.TryPop(out var head))
            for (var frame = head; frame is not null; frame = frame.Previous)
            {
                if (!Volatile.Read(ref frame.Active) || !seen.Add(frame.Owner)) continue;
                if (ReferenceEquals(frame.Owner, target)) return true;
                foreach (var link in frame.Owner.Callers)
                    if (link.Callers is not null) pending.Push(link.Callers);
            }
        return false;
    }
    private static DriverException Reentry()
        => new(DriverErrorKind.DriverContractViolation, "Provider must not join or invoke work that depends on its own handle.");
    internal static void Reject(object owner)
    {
        var target = Owners.GetValue(owner, static _ => new());
        lock (Gate) if (Reaches(Current.Value, target)) throw Reentry();
    }
    internal static IDisposable BeginWait(object owner)
    {
        var target = Owners.GetValue(owner, static _ => new());
        lock (Gate)
        {
            if (Reaches(Current.Value, target)) throw Reentry();
            if (Current.Value is null) return NoWait;
            var link = new WaitLink(target, Current.Value);
            target.Callers.Add(link);
            return link;
        }
    }
    internal static async Task<T> Await<T>(IDisposable wait, Task<T> task)
    { using (wait) return await task.ConfigureAwait(false); }
    internal static async Task Await(IDisposable wait, Task task)
    { using (wait) await task.ConfigureAwait(false); }
    private sealed class Exit(Frame frame) : IDisposable
    {
        public void Dispose()
        {
            Volatile.Write(ref frame.Active, false);
            Current.Value = frame.Previous;
        }
    }
}
