namespace Spherewright.Bridge.Core.Safety;

/// <summary>Passive mode observations for the exact researched native version.</summary>
public static class PassiveModeWitness
{
    public const string Layout = "dsp-29151-save7-data13-patch23-desc10-passive";
    public const string GameVersion = "0.10.35.29151";
    public const string AssemblySha256 = "EF314425DADE51F529F184F07BE136CD3C2660A6A81515603C7226FBE7AB1D8C";
    public static readonly Guid AssemblyModuleId = new Guid("4da04a9a-1afb-4478-934f-c1a2256c5347");

    public static bool MatchesExecutingAssembly(Guid moduleId, string sha256) =>
        moduleId == AssemblyModuleId && string.Equals(sha256, AssemblySha256, StringComparison.OrdinalIgnoreCase);

    // In this layout the descriptor's Peaceful flag is the inverse of Dark Fog enabled.
    // Initialized configured and effective records must also report native numeric zero.
    public static bool IsPassivePair(bool peaceful, float configured, float effective,
        float configuredDensity, float effectiveDensity) =>
        !peaceful && configured == 0f && effective == 0f
        && HasInitializedDensity(configuredDensity) && HasInitializedDensity(effectiveDensity);

    public static bool IsReadyLiveSample(string version, bool unityThread, bool running, bool loading,
        bool menuDemo, bool initialized, bool exactData) =>
        unityThread && running && !loading && !menuDemo && initialized && exactData
        && string.Equals(GameVersion, version, StringComparison.Ordinal);

    public static bool MatchesLiveBinding(string? observedSessionId, long observedRevision,
        string expectedSessionId, long expectedRevision) =>
        !string.IsNullOrEmpty(observedSessionId) && observedRevision >= 0 && observedRevision == expectedRevision
        && string.Equals(observedSessionId, expectedSessionId, StringComparison.Ordinal);

    // Versioned fingerprint of stable creation fields shared by GameDesc v10 and live GameData.
    // This identifies matching descriptor evidence. Protected lineage is supplied separately.
    public static string? DescriptorFingerprint(long creationTicks, int major, int minor, int release,
        int build, int galaxyAlgo, int galaxySeed, int starCount, int starNameLcid, int playerProto,
        float resourceMultiplier)
    {
        if (creationTicks <= 0 || creationTicks > DateTime.MaxValue.Ticks || starCount <= 0
            || major < 0 || minor < 0 || release < 0 || build < 0
            || !(resourceMultiplier > 0f) || float.IsInfinity(resourceMultiplier))
            return null;

        // Hash the serialized Single's exact IEEE 754 bits.
        return CanonicalStateHash.Combine("passive-descriptor-v1", creationTicks, major, minor,
            release, build, galaxyAlgo, galaxySeed, starCount, starNameLcid, playerProto,
            BitConverter.ToInt32(BitConverter.GetBytes(resourceMultiplier), 0));
    }

    // Both native SetDefault and the creation UI set a strictly positive density.
    // A default-initialized CombatSettings struct also has zero aggressiveness.
    private static bool HasInitializedDensity(float density) => density > 0f && !float.IsInfinity(density);
}

/// <summary>
/// Scalar live observation supplied by a trusted sampler. The opaque marker is issued for the
/// exact active world and reused only after a same-object check. It never contains a Unity object.
/// </summary>
public sealed class PassiveLiveEvidence
{
    private readonly object _worldMarker;
    private readonly string _session;
    private readonly long _revision;

    private PassiveLiveEvidence(object worldMarker, string session, long revision, long tick,
        bool sandbox, string descriptorFingerprint)
    {
        _worldMarker = worldMarker;
        _session = session;
        _revision = revision;
        Tick = tick;
        Sandbox = sandbox;
        DescriptorFingerprint = descriptorFingerprint;
    }

    public long Tick { get; }
    public bool Sandbox { get; }
    public string DescriptorFingerprint { get; }

    public static PassiveLiveEvidence? Observe(object worldMarker, string session, long revision,
        long tick, bool sandbox, string? descriptorFingerprint, bool peaceful,
        float configured, float effective, float configuredDensity, float effectiveDensity) =>
        worldMarker is not null && !string.IsNullOrWhiteSpace(session) && revision >= 0 && tick >= 0
        && descriptorFingerprint is { Length: > 0 }
        && PassiveModeWitness.IsPassivePair(peaceful, configured, effective, configuredDensity, effectiveDensity)
            ? new PassiveLiveEvidence(worldMarker, session, revision, tick, sandbox, descriptorFingerprint)
            : null;

    // A caller must supply a new synchronous observation. The advancing live tick
    // is independent of the exact historical tick in persisted evidence.
    public bool MatchesFresh(PassiveLiveEvidence? fresh) =>
        fresh is not null && !ReferenceEquals(this, fresh) && ReferenceEquals(_worldMarker, fresh._worldMarker)
        && PassiveModeWitness.MatchesLiveBinding(fresh._session, fresh._revision, _session, _revision)
        && Tick <= fresh.Tick && Sandbox == fresh.Sandbox && DescriptorFingerprint == fresh.DescriptorFingerprint;
}
