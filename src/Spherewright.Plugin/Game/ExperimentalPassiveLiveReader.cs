using System.Security.Cryptography;
using System.Threading;
using Spherewright.Bridge.Core.Safety;

namespace Spherewright.Plugin.Game;

internal sealed partial class GameSessionTracker
{
    // The bridge host constructs its tracker on Unity's thread. No caller-supplied thread ID.
    private readonly int _experimentalPassiveUnityThread = Thread.CurrentThread.ManagedThreadId;

    internal ExperimentalPassiveLiveSample? CaptureExperimentalPassiveOnMainThread(
        ExperimentalPassiveAssemblyEvidence assembly, string expectedSessionId, long expectedRevision) =>
        ExperimentalPassiveLiveSample.Capture(this, assembly, expectedSessionId, expectedRevision, previous: null);

    internal sealed class ExperimentalPassiveLiveSample
    {
        private readonly GameSessionTracker _tracker;
        private readonly GameData _data;
        private readonly object _worldMarker;
        private readonly string _session;
        private readonly long _revision;

        private ExperimentalPassiveLiveSample(GameSessionTracker tracker, GameData data, object worldMarker,
            string session, long revision, ExperimentalPassiveLiveContext observation)
        {
            _tracker = tracker;
            _data = data;
            _worldMarker = worldMarker;
            _session = session;
            _revision = revision;
            Observation = observation;
        }

        // Only this scalar observation may be passed to the filesystem worker.
        internal ExperimentalPassiveLiveContext Observation { get; }

        internal ExperimentalPassiveLiveContext? ObserveCurrentOnMainThread(ExperimentalPassiveAssemblyEvidence assembly) =>
            Capture(_tracker, assembly, _session, _revision, this)?.Observation;

        // Both initial capture and refresh must pass the tracker and live readiness gates.
        internal static ExperimentalPassiveLiveSample? Capture(GameSessionTracker tracker,
            ExperimentalPassiveAssemblyEvidence assembly, string expectedSessionId, long expectedRevision,
            ExperimentalPassiveLiveSample? previous)
        {
            if (Thread.CurrentThread.ManagedThreadId != tracker._experimentalPassiveUnityThread
                || assembly is null || !tracker.GameLoaded || tracker._observedData is not { } expectedData
                || !ExperimentalPassiveWitness.MatchesLiveBinding(tracker._sessionId, tracker._revision,
                    expectedSessionId, expectedRevision))
                return null;

            var current = GameMain.data;
            if (current is null || !ReferenceEquals(current, expectedData)
                || previous is not null && (!ReferenceEquals(previous._tracker, tracker)
                    || !ReferenceEquals(previous._data, current)
                    || !ExperimentalPassiveWitness.MatchesLiveBinding(previous._session, previous._revision,
                        expectedSessionId, expectedRevision)))
                return null;

            var descriptor = current.gameDesc;
            var history = current.history;
            var initialized = descriptor is not null && current.galaxy is not null && current.mainPlayer is not null
                && history is not null && ReferenceEquals(history.gameData, current);
            if (!ExperimentalPassiveWitness.IsReadyLiveSample(GameConfig.gameVersion.ToFullString(), unityThread: true,
                    GameMain.isRunning && !GameMain.isEnded && !GameMain.errored && !GameMain.loadErrored,
                    GameMain.isLoading || UnityEngine.Object.FindObjectOfType<GameLoader>() is not null,
                    DSPGame.IsMenuDemo, initialized, exactData: true)
                || descriptor is null || history is null || string.IsNullOrWhiteSpace(current.gameName))
                return null;

            var version = descriptor.creationVersion;
            var fingerprint = ExperimentalPassiveWitness.DescriptorFingerprint(descriptor.creationTime.Ticks,
                version.Major, version.Minor, version.Release, version.Build, descriptor.galaxyAlgo,
                descriptor.galaxySeed, descriptor.starCount, descriptor.starNameLCID, descriptor.playerProto,
                descriptor.resourceMultiplier);
            var configured = descriptor.combatSettings;
            var effective = history.combatSettings;
            var worldMarker = previous?._worldMarker ?? new object();
            var evidence = ExperimentalPassiveLiveContext.Observe(worldMarker, expectedSessionId, expectedRevision,
                GameMain.gameTick, descriptor.isSandboxMode, fingerprint, descriptor.isPeaceMode,
                configured.aggressiveness, effective.aggressiveness, configured.maxDensity, effective.maxDensity);
            return evidence is null ? null : new ExperimentalPassiveLiveSample(tracker, current, worldMarker,
                expectedSessionId, expectedRevision, evidence);
        }
    }
}

// No host registration or production consumer. Metadata and backing-file checks are partial
// version evidence. They cannot attest runtime code, Harmony patches or mutable in-game state.
internal sealed class ExperimentalPassiveAssemblyEvidence
{
    private ExperimentalPassiveAssemblyEvidence() { }

    internal static ExperimentalPassiveAssemblyEvidence? VerifyBackingAssembly()
    {
        var assembly = typeof(GameMain).Assembly;
        if (assembly.ManifestModule.ModuleVersionId != ExperimentalPassiveWitness.AssemblyModuleId
            || string.IsNullOrEmpty(assembly.Location))
            return null;

        try
        {
            using var stream = new FileStream(assembly.Location, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != 8_034_304) return null;
            using var hash = SHA256.Create();
            var fingerprint = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", string.Empty);
            return ExperimentalPassiveWitness.MatchesExecutingAssembly(assembly.ManifestModule.ModuleVersionId, fingerprint)
                ? new ExperimentalPassiveAssemblyEvidence()
                : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
