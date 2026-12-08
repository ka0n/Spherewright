using System.Security.Cryptography;
using System.Threading;
using Spherewright.Bridge.Core.Safety;

namespace Spherewright.Plugin.Game;

internal sealed partial class GameSessionTracker
{
    // The bridge host constructs its tracker on Unity's thread. No caller-supplied thread ID.
    private readonly int _passiveUnityThreadId = Thread.CurrentThread.ManagedThreadId;

    internal PassiveLiveSample? CapturePassiveOnMainThread(
        PassiveAssemblyEvidence assembly, string expectedSessionId, long expectedRevision) =>
        PassiveLiveSample.Capture(this, assembly, expectedSessionId, expectedRevision, previous: null);

    internal sealed class PassiveLiveSample
    {
        private readonly GameSessionTracker _tracker;
        private readonly GameData _data;
        private readonly object _worldMarker;
        private readonly string _gameName;
        private readonly string _session;
        private readonly long _revision;

        private PassiveLiveSample(GameSessionTracker tracker, GameData data, object worldMarker,
            string gameName, string session, long revision, PassiveLiveEvidence observation)
        {
            _tracker = tracker;
            _data = data;
            _worldMarker = worldMarker;
            _gameName = gameName;
            _session = session;
            _revision = revision;
            Observation = observation;
        }

        // Only this scalar observation may be passed to the filesystem worker.
        internal PassiveLiveEvidence Observation { get; }

        internal PassiveLiveEvidence? ObserveCurrentOnMainThread(PassiveAssemblyEvidence assembly) =>
            Capture(_tracker, assembly, _session, _revision, this)?.Observation;

        // Both initial capture and refresh must pass the tracker and live readiness gates.
        internal static PassiveLiveSample? Capture(GameSessionTracker tracker,
            PassiveAssemblyEvidence assembly, string expectedSessionId, long expectedRevision,
            PassiveLiveSample? previous)
        {
            if (Thread.CurrentThread.ManagedThreadId != tracker._passiveUnityThreadId
                || assembly is null || !tracker.GameLoaded || tracker._observedData is not { } expectedData
                || !PassiveModeWitness.MatchesLiveBinding(tracker._sessionId, tracker._revision,
                    expectedSessionId, expectedRevision))
                return null;

            var current = GameMain.data;
            if (current is null || !ReferenceEquals(current, expectedData)
                || previous is not null && (!ReferenceEquals(previous._tracker, tracker)
                    || !ReferenceEquals(previous._data, current)
                    || !PassiveModeWitness.MatchesLiveBinding(previous._session, previous._revision,
                        expectedSessionId, expectedRevision)))
                return null;

            var gameName = current.gameName;
            if (string.IsNullOrWhiteSpace(gameName)
                || previous is not null && !string.Equals(previous._gameName, gameName, StringComparison.Ordinal))
                return null;

            var descriptor = current.gameDesc;
            var history = current.history;
            var initialized = descriptor is not null && current.galaxy is not null && current.mainPlayer is not null
                && history is not null && ReferenceEquals(history.gameData, current);
            if (!PassiveModeWitness.IsReadyLiveSample(GameConfig.gameVersion.ToFullString(), unityThread: true,
                    GameMain.isRunning && !GameMain.isEnded && !GameMain.errored && !GameMain.loadErrored,
                    GameMain.isLoading || UnityEngine.Object.FindObjectOfType<GameLoader>() is not null,
                    DSPGame.IsMenuDemo, initialized, exactData: true)
                || descriptor is null || history is null)
                return null;

            var version = descriptor.creationVersion;
            var fingerprint = PassiveModeWitness.DescriptorFingerprint(descriptor.creationTime.Ticks,
                version.Major, version.Minor, version.Release, version.Build, descriptor.galaxyAlgo,
                descriptor.galaxySeed, descriptor.starCount, descriptor.starNameLCID, descriptor.playerProto,
                descriptor.resourceMultiplier);
            var configured = descriptor.combatSettings;
            var effective = history.combatSettings;
            var worldMarker = previous?._worldMarker ?? new object();
            var evidence = PassiveLiveEvidence.Observe(worldMarker, expectedSessionId, expectedRevision,
                GameMain.gameTick, descriptor.isSandboxMode, fingerprint, descriptor.isPeaceMode,
                configured.aggressiveness, effective.aggressiveness, configured.maxDensity, effective.maxDensity);
            if (evidence is null || previous is not null && !previous.Observation.MatchesFresh(evidence))
                return null;

            return new PassiveLiveSample(tracker, current, worldMarker, gameName,
                expectedSessionId, expectedRevision, evidence);
        }
    }
}

// No host registration or production consumer. Metadata and backing-file checks are partial
// version evidence. They cannot attest runtime code, Harmony patches or mutable in-game state.
internal sealed class PassiveAssemblyEvidence
{
    private PassiveAssemblyEvidence() { }

    internal static PassiveAssemblyEvidence? VerifyBackingAssembly()
    {
        var assembly = typeof(GameMain).Assembly;
        if (assembly.ManifestModule.ModuleVersionId != PassiveModeWitness.AssemblyModuleId
            || string.IsNullOrEmpty(assembly.Location))
            return null;

        try
        {
            using var stream = new FileStream(assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != 8_034_304) return null;
            using var hash = SHA256.Create();
            var fingerprint = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", string.Empty);
            return PassiveModeWitness.MatchesExecutingAssembly(assembly.ManifestModule.ModuleVersionId, fingerprint)
                ? new PassiveAssemblyEvidence()
                : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
