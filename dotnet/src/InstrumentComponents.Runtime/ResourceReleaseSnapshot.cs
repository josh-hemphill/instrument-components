namespace InstrumentComponents.Runtime;
/// <summary>Actual host release attempt, separate from protocol shutdown. A failed attempt leaves release unknown.</summary>
public sealed record ResourceReleaseSnapshot(bool AttemptStarted, bool ResourceTerminal, Exception? ReleaseFailure)
{
    public bool ResourceReleased => ResourceTerminal && ReleaseFailure is null;
}
internal sealed class ResourceReleaseEvidence
{
    private int _started;
    private ResourceReleaseSnapshot? _terminal;
    internal void Begin() => Volatile.Write(ref _started, 1);
    internal void Finish(Exception? failure) => Volatile.Write(ref _terminal, new(true, true, failure));
    internal ResourceReleaseSnapshot Snapshot => Volatile.Read(ref _terminal) ?? new(Volatile.Read(ref _started) != 0, false, null);
}
