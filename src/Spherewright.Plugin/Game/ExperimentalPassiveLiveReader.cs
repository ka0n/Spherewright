using System.Security.Cryptography;
using System.Threading;
using Spherewright.Bridge.Core.Safety;

namespace Spherewright.Plugin.Game;

internal sealed partial class GameSessionTracker
{
    internal ExperimentalPassiveLiveReader.LiveSample? CaptureExperimentalPassiveOnMainThread(
        ExperimentalPassiveLiveReader reader, string expectedSessionId, long expectedRevision)
    {
        if (!reader.IsUnityThread || !GameLoaded || _observedData is not { } expectedData
            || !ExperimentalPassiveWitness.MatchesLiveBinding(_sessionId, _revision, expectedSessionId, expectedRevision))
            return null;

        return reader.CaptureOnMainThread(expectedData, expectedSessionId, expectedRevision);
    }
}

// No host registration or production consumer. A future host supplies its trusted Unity thread ID.
internal sealed class ExperimentalPassiveLiveReader
{
    private readonly int _unityThreadId;

    private ExperimentalPassiveLiveReader(int unityThreadId) => _unityThreadId = unityThreadId;

    internal bool IsUnityThread => Thread.CurrentThread.ManagedThreadId == _unityThreadId;

    // Managed metadata and file I/O only. Run separately from the Unity sampling callback.
    internal static ExperimentalPassiveLiveReader? VerifyExecutingAssembly(int unityThreadId)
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
                ? new ExperimentalPassiveLiveReader(unityThreadId)
                : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal LiveSample? CaptureOnMainThread(GameData expectedData, string sessionId, long revision)
    {
        if (!IsUnityThread)
            return null;
        var current = GameMain.data;
        var descriptor = current?.gameDesc;
        var history = current?.history;
        var initialized = descriptor is not null && descriptor.creationTime.Ticks > 0 && descriptor.starCount > 0
            && current?.galaxy is not null && current.mainPlayer is not null
            && history is not null && ReferenceEquals(history.gameData, current);
        var hasLoader = UnityEngine.Object.FindObjectOfType<GameLoader>() is not null;
        if (!ExperimentalPassiveWitness.IsReadyLiveSample(GameConfig.gameVersion.ToFullString(), unityThread: true,
                GameMain.isRunning && !GameMain.isEnded && !GameMain.errored && !GameMain.loadErrored,
                GameMain.isLoading || hasLoader, DSPGame.IsMenuDemo, initialized,
                current is not null && ReferenceEquals(current, expectedData))
            || string.IsNullOrEmpty(sessionId) || revision < 0 || descriptor is null || history is null
            || current is null || string.IsNullOrWhiteSpace(current.gameName))
            return null;

        var configured = descriptor.combatSettings;
        var effective = history.combatSettings;
        var tick = GameMain.gameTick;
        if (tick < 0 || !ExperimentalPassiveWitness.IsPassivePair(descriptor.isPeaceMode,
                configured.aggressiveness, effective.aggressiveness, configured.maxDensity, effective.maxDensity))
            return null;

        return new LiveSample(sessionId, revision, tick, descriptor.isSandboxMode,
            CanonicalStateHash.Combine("native-save-embedded-identity-v1", current.gameName));
    }

    internal sealed class LiveSample
    {
        internal LiveSample(string sessionId, long revision, long tick, bool sandbox, string identityFingerprint)
        {
            SessionId = sessionId;
            Revision = revision;
            Tick = tick;
            Sandbox = sandbox;
            IdentityFingerprint = identityFingerprint;
        }

        internal string SessionId { get; }
        internal long Revision { get; }
        internal long Tick { get; }
        internal bool Sandbox { get; }
        internal string IdentityFingerprint { get; }
        internal string AssemblySha256 => ExperimentalPassiveWitness.AssemblySha256;
    }
}
