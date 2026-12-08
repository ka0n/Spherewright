namespace Spherewright.Bridge.Core.Safety;

// Issued by the trusted import boundary only after the durable intent and a
// positive exclusive writer return. From construction until TakeFile, this
// receipt owns the original flushed handle. It performs no pathname open.
internal sealed class CompletedManagedCopySave : IDisposable
{
    private FileStream? _file;

    internal CompletedManagedCopySave(string actionId, string destination, string identity, string version,
        long tick, bool sandbox, FileStream file, PassiveLiveEvidence? passiveWitness = null)
    {
        ActionId = actionId;
        Destination = destination;
        Identity = identity;
        Version = version;
        Tick = tick;
        Sandbox = sandbox;
        PassiveWitness = passiveWitness;
        _file = file ?? throw new ArgumentNullException(nameof(file));
    }

    internal string ActionId { get; }
    internal string Destination { get; }
    internal string Identity { get; }
    internal string Version { get; }
    internal long Tick { get; }
    internal bool Sandbox { get; }
    internal PassiveLiveEvidence? PassiveWitness { get; }

    internal FileStream TakeFile() => Interlocked.Exchange(ref _file, null)
        ?? throw new InvalidOperationException("The original managed-copy handle was already consumed.");

    public void Dispose() => Interlocked.Exchange(ref _file, null)?.Dispose();
}
