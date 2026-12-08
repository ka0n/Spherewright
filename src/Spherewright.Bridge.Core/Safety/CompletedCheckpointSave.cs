namespace Spherewright.Bridge.Core.Safety;

// Only the controlled native checkpoint creation path supplies this receipt.
// The caller runs the save and samples its tick on the Unity dispatcher.
internal sealed class CompletedCheckpointSave : IDisposable
{
    private WindowsSaveSlot? _protection;

    private CompletedCheckpointSave(string path, string identity, string version, long tick, WindowsSaveSlot protection)
    {
        Destination = path;
        Identity = identity;
        Version = version;
        Tick = tick;
        _protection = protection;
    }

    internal string Destination { get; }
    internal string Identity { get; }
    internal string Version { get; }
    internal long Tick { get; }

    internal static CompletedCheckpointSave? Run(string destination, string identity, string version, long tick,
        Func<string, bool> nativeSave, Func<long> readSavedTick)
    {
        var path = WindowsSaveSlot.RequireFixedPath(Path.GetDirectoryName(destination)!,
            Path.GetFileName(destination));
        if (path != destination || tick < 0 || string.IsNullOrWhiteSpace(version))
            throw new ArgumentException("An exact destination, supported version and save-boundary tick are required.");

        WindowsSaveSlot? slot = new WindowsSaveSlot();
        try
        {
            slot.HoldAncestors(path, () => { });
            RequireMissingDestination(path);
            if (!nativeSave(Path.GetFileNameWithoutExtension(path))) return null;
            if (readSavedTick() != tick)
                throw new InvalidDataException("The successful native save did not retain the exact save-boundary tick.");
            var completed = new CompletedCheckpointSave(path, identity, version, tick, slot);
            slot = null;
            return completed;
        }
        finally { slot?.Dispose(); }
    }

    private static void RequireMissingDestination(string path)
    {
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        throw new IOException("The generated checkpoint destination already exists.");
    }

    internal WindowsSaveSlot TakeProtection() =>
        Interlocked.Exchange(ref _protection, null)
        ?? throw new InvalidOperationException("The completed checkpoint save was already consumed.");

    public void Dispose() => Interlocked.Exchange(ref _protection, null)?.Dispose();
}
