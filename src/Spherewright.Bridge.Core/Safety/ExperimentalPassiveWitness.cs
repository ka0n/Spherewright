namespace Spherewright.Bridge.Core.Safety;

/// <summary>Phase 0B.1 observations. No capability or ownership decision consumes them.</summary>
public static class ExperimentalPassiveWitness
{
    public const string Layout = "dsp-29151-save7-data13-patch23-desc10-passive";
    public const string GameVersion = "0.10.35.29151";
    public const string AssemblySha256 = "EF314425DADE51F529F184F07BE136CD3C2660A6A81515603C7226FBE7AB1D8C";
    public static readonly Guid AssemblyModuleId = new Guid("4da04a9a-1afb-4478-934f-c1a2256c5347");

    public static bool MatchesExecutingAssembly(Guid moduleId, string sha256) =>
        moduleId == AssemblyModuleId && string.Equals(sha256, AssemblySha256, StringComparison.OrdinalIgnoreCase);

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
        return CanonicalStateHash.Combine("experimental-passive-descriptor-v1", creationTicks, major, minor,
            release, build, galaxyAlgo, galaxySeed, starCount, starNameLcid, playerProto,
            BitConverter.ToInt32(BitConverter.GetBytes(resourceMultiplier), 0));
    }

    // Both native SetDefault and the creation UI set a strictly positive density.
    // A default-initialized CombatSettings struct also has zero aggressiveness.
    private static bool HasInitializedDensity(float density) => density > 0f && !float.IsInfinity(density);
}
