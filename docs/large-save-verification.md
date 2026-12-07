# Standalone large-save verification

[简体中文](large-save-verification.zh-CN.md)

The offline Windows worker verifies the existing Spherewright recovery fingerprint against a previously trusted value. It checks the protected embedded identity and exact saved tick using `OwnedSavePrefixReader`, streams SHA-256 over every byte, and returns both the full-file SHA-256 and the upstream recovery fingerprint. Version and header-mode flags are observations for the caller's existing policy. A matched fingerprint establishes byte identity and the covered prefix evidence. Native save validity and recovery authority require their own checks.

Production callers still use `OwnedSaveRecoveryLease.Open` and its 64 MiB ceiling and approximately two-second synchronous budget. The standalone worker has no Plugin caller.

## Worker contract

A trusted caller configures a protected local Windows root and an allowlist of fixed slot names. One worker owns the entire budget across those slots. The worker holds each ancestor and the exact hashed file with read sharing only. It rejects reparse points, multiply linked files, unconfigured paths, and an opened file that resolves outside its configured path.

- One active verification, zero queued requests, and two outstanding requests or leases. A saturated count returns busy. A file admitted for metadata inspection that exceeds a byte budget is closed before hashing.
- Experimental limits of 1 GiB per file, 1.5 GiB of reserved bytes across the worker, a 1 MiB hash buffer, and a maximum 30-second acceptance age. Active and held bytes count until handle cleanup.
- `Completion` ends background verification. `Take` claims the result once, runs the consumer's synchronous check, and rechecks age and cancellation before transfer. Disposing or cancelling a request discards an unclaimed result. After transfer, the recipient owns the lease through disposal.
- `Released` signals completed handle cleanup and return of the request and its byte reservation. Request disposal can return while the worker or a consumer still owns cleanup. Admission also depends on the active worker and any other held candidate.
- Cancellation and elapsed checks are cooperative between synchronous filesystem operations. Blocked operating-system I/O can extend the time to cleanup. The expiry deadline applies to acceptance. Native adoption has its existing separate lifecycle bounds.

## Future production integration

1. **Owned recovery.** Split file I/O out of `OwnedWorldResumeCoordinator.TryResolvePayload` in prepare and commit and only adapt the `FlightCheckpointStore` proof helpers it calls when their inputs carry trusted fingerprints. Capture the selected slot, protected identity, expected tick and fingerprint, and current plan/session generation on the Unity thread. Offload hashing, then recheck the same context, including version, Peaceful, world pairing, confirmation, ticket and Journal state, before adoption. Retain the source lease and required companion evidence through the existing tracker handoff and completion path. Preserve the existing renamed-LastExit reader and content-hash policy until that path has explicit compatible support. Three-file recovery proofs exceed this worker's current two-lease budget and need separate integration design and evidence.
2. **Checkpoint creation.** `NormalGameActionCoordinator.FlightStart` calls `PersistCompletedCheckpoint` after the native pre-flight save. Keep save dispatch and exact tick capture on the Unity thread. Bound and offload proof work before persisting a usable v2 ticket or permitting departure. This is first evidence for a new file. It requires a separately reviewed save-completion and destination-provenance contract, with the held file carried through the durable ticket write.
3. **Checkpoint reload.** Adapt the checkpoint file proof shared by `FlightCheckpointStore.TryValidateCheckpointFile` and `OpenVerifiedCheckpointLease`. Today, reload prepare and commit each hash through context validation, and commit opens another lease for handoff. Reuse of an existing checkpoint before flight also calls the same validation helper. Use the existing v2 fingerprint, bind each off-thread result to its exact ticket and plan, and transfer the final held candidate through the session tracker to native load and adoption. Keep the primary-coverage, idempotency, durable reload-pending and native completion gates. Extract analogous call sites only where they use the same verified evidence and lifetime.
4. **Mode evidence.** A later adapter can add a single internal typed reader such as `TObservation Read(Stream heldFile, OwnedSavePrefixEvidence prefix, Action checkBudget)`. Invoke it on the already-held read-only stream after full hashing and before publication, carry its immutable observation with the same candidate, and use the same deadline. The version-specific parser and policy stay with that adapter, including any Unity-thread live observation.

The first integration should preserve existing Peaceful behavior with focused regressions and keep the existing fallback paths for proofs outside its scope. Generic durable import fencing is separate. A rebase onto a later Spherewright release should primarily verify compatibility of the prefix reader, recovery fingerprint constructor, and calling conventions, then rerun locked builds and Windows tests. A changed native format or loader requires fresh evidence.

## Offline qualification

Run the Core tests on Windows with `SPHEREWRIGHT_QUALIFY_LARGE_SAVES=1` for the opt-in 64 MiB, 256 MiB, 512 MiB and 1 GiB fixtures and exact aggregate-boundary test. The tests write synthetic files, independently compute the expected hashes, and sample a synthetic heartbeat during worker execution. These are cache-eligible measurements. Ordinary Windows reader sharing and junction rejection are exercised. File-symlink coverage requires Windows permission to create the fixture.

Native qualification needs an isolated test installation and save root to verify DSP loader sharing and the held file's lifetime through actual load and adoption. It also needs measured native checkpoint creation, v2 fingerprint persistence, reload and recovery, cold-cache I/O, and Unity-frame responsiveness under representative load.
