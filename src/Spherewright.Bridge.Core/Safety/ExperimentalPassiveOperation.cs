namespace Spherewright.Bridge.Core.Safety;

/// <summary>
/// Non-authorizing, in-memory evidence for one exact protected candidate verification. The caller
/// owns the protected identity and expected fingerprint, and invalidates the operation on
/// cancellation, supersession, completion or a session change. It supplies a fresh observation
/// at consumption in the same dispatch as the decision. There is no fast path for cached mode.
/// </summary>
public sealed class ExperimentalPassiveOperation
{
    private readonly ExperimentalPassiveLiveContext _captured;

    public ExperimentalPassiveOperation(string protectedIdentity, string expectedFingerprint,
        ExperimentalPassiveLiveContext captured)
    {
        if (string.IsNullOrWhiteSpace(protectedIdentity))
            throw new ArgumentException("A protected candidate identity is required.", nameof(protectedIdentity));
        if (expectedFingerprint is null || expectedFingerprint.Length != 71
            || !expectedFingerprint.StartsWith("sha256:", StringComparison.Ordinal)
            || expectedFingerprint.Skip(7).Any(c => (c < '0' || c > '9') && (c < 'a' || c > 'f')))
            throw new ArgumentException("An exact SHA-256 fingerprint is required.", nameof(expectedFingerprint));
        _captured = captured ?? throw new ArgumentNullException(nameof(captured));
        ProtectedIdentity = protectedIdentity;
        ExpectedFingerprint = expectedFingerprint;
    }

    public string ProtectedIdentity { get; }
    public string ExpectedFingerprint { get; }

    public bool MatchesCurrent(ExperimentalPassiveOperation current, ExperimentalPassiveLiveContext? fresh,
        OwnedSaveRecoveryLease.ExperimentalPassiveSaveLease candidate) =>
        ReferenceEquals(this, current) && fresh is not null && _captured.MatchesFresh(fresh)
        && MatchesCandidate(candidate);

    internal bool MatchesCandidate(OwnedSaveRecoveryLease.ExperimentalPassiveSaveLease candidate) =>
        candidate.IsHeldFor(ProtectedIdentity) && candidate.Layout == ExperimentalPassiveWitness.Layout
        && candidate.Prefix.GameTick == _captured.Tick && candidate.Prefix.Sandbox == _captured.Sandbox
        && candidate.DescriptorFingerprint == _captured.DescriptorFingerprint
        && candidate.ContentFingerprint == ExpectedFingerprint;
}

/// <summary>
/// Scalar live observation supplied by a trusted sampler. The opaque marker is issued for the
/// exact active world and reused only after a same-object check. It never contains a Unity object.
/// </summary>
public sealed class ExperimentalPassiveLiveContext
{
    private readonly object _worldMarker;
    private readonly string _session;
    private readonly long _revision;

    private ExperimentalPassiveLiveContext(object worldMarker, string session, long revision, long tick,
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

    public static ExperimentalPassiveLiveContext? Observe(object worldMarker, string session, long revision,
        long tick, bool sandbox, string? descriptorFingerprint, bool peaceful,
        float configured, float effective, float configuredDensity, float effectiveDensity) =>
        worldMarker is not null && !string.IsNullOrWhiteSpace(session) && revision >= 0 && tick >= 0
        && descriptorFingerprint is { Length: > 0 }
        && ExperimentalPassiveWitness.IsPassivePair(peaceful, configured, effective, configuredDensity, effectiveDensity)
            ? new ExperimentalPassiveLiveContext(worldMarker, session, revision, tick, sandbox, descriptorFingerprint)
            : null;

    internal bool MatchesFresh(ExperimentalPassiveLiveContext fresh) =>
        !ReferenceEquals(this, fresh) && ReferenceEquals(_worldMarker, fresh._worldMarker)
        && ExperimentalPassiveWitness.MatchesLiveBinding(fresh._session, fresh._revision, _session, _revision)
        && Tick == fresh.Tick && Sandbox == fresh.Sandbox && DescriptorFingerprint == fresh.DescriptorFingerprint;
}
