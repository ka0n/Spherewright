using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;

namespace Spherewright.Plugin.Game;

internal sealed partial class NormalGameActionCoordinator
{
    private GameCallResult<NormalActionCommitResult>? ReadNormalCommitReplay(string sessionId, string key, string fingerprint)
    {
        if (_idempotency.TryGet(
            sessionId,
            key,
            fingerprint,
            out var replay,
            out var conflict))
        {
            var current = replay!;
            if (_actions.TryGetValue(current.ActionId, out var record))
            {
                current = CreateCommitResult(record, true);
            }
            else
            {
                current = CloneCommitResult(current, true);
            }

            return GameCallResult<NormalActionCommitResult>.Succeeded(current);
        }

        if (conflict)
        {
            return GameCallResult<NormalActionCommitResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.IdempotencyConflict,
                "The idempotency key is already bound to a different normal-game commit.",
                false,
                "Reuse it only for the original commit or generate a new UUID for a newly prepared action."));
        }
        return null;
    }

    private void AppendActionSnapshotInventory(ActionRecord action, ActionResultSnapshot result)
    {
        var after = ReadActionSnapshotInventory(action);
        if (after is null) return;
        foreach (var itemId in action.BeforeInventory.Keys.Concat(after.Keys).Distinct().OrderBy(id => id))
        {
            var beforeCount = GetCount(action.BeforeInventory, itemId);
            var afterCount = GetCount(after, itemId);
            if (beforeCount == afterCount)
            {
                continue;
            }

            result.ItemDeltas.Add(new ActionItemDelta
            {
                ItemId = itemId,
                Name = LDB.items.Select(itemId)?.name ?? string.Empty,
                BeforeCount = beforeCount,
                AfterCount = afterCount,
                Delta = afterCount - beforeCount,
            });
        }
    }

    private static NormalActionCommitResult CreateCommitResult(ActionRecord action, bool replay)
    {
        return new NormalActionCommitResult
        {
            ActionId = action.ActionId,
            ActionKind = action.ActionKind,
            IdempotencyKey = action.IdempotencyKey,
            State = action.State,
            Accepted = true,
            IdempotentReplay = replay,
        };
    }

    private static NormalActionCommitResult CloneCommitResult(NormalActionCommitResult result, bool replay)
    {
        return new NormalActionCommitResult
        {
            ActionId = result.ActionId,
            ActionKind = result.ActionKind,
            IdempotencyKey = result.IdempotencyKey,
            State = result.State,
            Accepted = result.Accepted,
            IdempotentReplay = replay,
        };
    }
}
