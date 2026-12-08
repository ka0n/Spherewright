# Large-save verification and checkpoint reload

[简体中文](large-save-verification.zh-CN.md)

The Windows worker verifies the existing Spherewright recovery fingerprint against a previously trusted value. It checks the protected embedded identity and exact saved tick using `OwnedSavePrefixReader`, streams SHA-256 over every byte, and returns both the full-file SHA-256 and the upstream recovery fingerprint on the existing `OwnedSaveRecoveryLease`. A matched fingerprint establishes byte identity and the covered prefix evidence. Native save validity and recovery authority require their own checks.

## Implemented checkpoint route

Ordinary non-Voyager v2 checkpoint reload uses the worker in both named-pipe prepare and commit. This route selects only the exact internally generated checkpoint slot associated with the protected ticket, and requires a canonical existing recovery fingerprint. One verifier serves all eligible generated slots under the same local Windows save root. File and ancestor handles remain held with read sharing only. The worker rejects reparse points, multiply linked files, and a final handle that resolves to a different path.

Each request captures the protected ticket, save slot, and observed world generation on the Unity dispatcher. Full-file hashing runs in the background. The dispatcher repeats ticket, primary-coverage, session, and existing reload-context checks before accepting the proof. A prepared plan binds the verified context. Prepare releases its lease after validation. Commit performs fresh verification and transfers that same concrete lease to the existing session tracker through native-load adoption. Peaceful and version checks, one-time plan consumption, idempotency, durable reload-pending and reconciliation retain their existing roles. The bridge request deadline also bounds the asynchronous route.

Pre-flight checkpoint creation and reuse before flight, general owned recovery, Voyager and return-only reloads, companion-file proofs, renamed LastExit, and supported legacy paths keep their synchronous readers and existing evidence requirements. Where those paths use `OwnedSaveRecoveryLease.Open`, its 64 MiB ceiling and roughly two-second synchronous budget still apply. An unsuccessful eligible verification does not reopen the file through the synchronous reader. A change to the initialized save root rejects eligible requests until outstanding work is reconciled and the coordinator is reinitialized.

## Worker lifetime and budgets

- One active verification, zero queued requests, and two outstanding requests or leases. A saturated count returns busy. A metadata open that discovers an over-budget file closes it before hashing.
- Experimental limits of 1 GiB per file, 1.5 GiB of reserved bytes across the worker, a 1 MiB hash buffer, and a maximum 30-second acceptance age. Active and held bytes count until handle cleanup.
- `Completion` ends background verification. `Take` claims the result once, runs the consumer's synchronous check, and rechecks age and cancellation before transfer. The transferred lease owns the exact file, ancestor handles, and reservation as a unit.
- `Released` signals completed cleanup and return of the request and its byte reservation. Request disposal can return while the worker or a consumer still owns cleanup. After handoff, the tracker owns the lease through its existing adoption lifetime.
- Cancellation and elapsed checks are cooperative between synchronous filesystem operations. Blocked operating-system I/O can extend the time to cleanup. A physical pipe disconnect can drop the response while the original request continues. Explicit cancellation prevents lease acceptance only if it arrives before transfer. A timeout does not prove that native dispatch was skipped. Reconcile a potentially dispatched commit with the original plan and idempotency key.

## Offline and native qualification

The offline tests use synthetic save prefixes and native/session substitutes. They exercise normal-size and 65 MiB checkpoint reload, dispatcher responsiveness, context drift, expiry, cancellation, and lease adoption or rejection. Set `SPHEREWRIGHT_QUALIFY_LARGE_SAVES=1` on Windows for the additional standalone 64 MiB through 1 GiB tests and exact aggregate boundary. Synthetic measurements are cache-eligible. File-symlink coverage requires Windows permission to create the fixture.

Use an isolated test installation and save root for native qualification. Verify native loader sharing and the held file's lifetime through actual load and adoption, then measure cold-cache I/O, Unity-frame responsiveness, and actual checkpoint reload and recovery. Rebase the Core ownership and worker changes separately from the coordinator and transport changes. Recheck ticket, dispatcher, fingerprint, and tracker contracts on the new upstream revision.

## Deferred work

First-evidence checkpoint creation must prove the exact native save boundary and destination provenance, retain the file through durable v2 fingerprint persistence, and block departure until that succeeds. General multi-file recovery and generic durable import fencing remain separate. A later mode adapter can read typed evidence from the same held stream after hashing and before publication, inside the existing deadline. Keep version-specific parsing and live gameplay checks in that adapter.
