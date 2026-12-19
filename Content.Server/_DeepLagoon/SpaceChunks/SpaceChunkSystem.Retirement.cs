using Content.Server.StationEvents.Components;
using Robust.Shared.Audio.Components;
using Robust.Shared.Map.Components;

namespace Content.Server._DeepLagoon.SpaceChunks;

public sealed partial class SpaceChunkSystem
{
    private readonly Stack<EntityUid> _retirementCheck = new();

    private string? OriginalRetirementProblem(EntityUid root, Region region)
    {
        if (!_retiringBatches.TryGetValue(root, out var batch))
            return Transform(root).ParentUid == region.Map ? null : "родитель отличается от исходной карты";
        if (!batch.Ready || batch.Region != region)
            return "не подтверждена принадлежность к готовой выгрузке";
        var map = batch.Staging.IsValid() ? batch.Staging : region.Map;
        if (batch.Staging.IsValid() && !_staging.Contains(map))
            return "служебная карта не зарегистрирована";
        return Transform(root).ParentUid == map ? null : "родитель отличается от ожидаемой карты выгрузки";
    }

    // Both incremental retirement and the administrative fast path pass here.
    // Only check the subtree about to be deleted, never rescan an entire hull
    // for every floor tile. This also covers pre-init transfers without events.
    internal bool CanRetireBranch(EntityUid root, EntityUid branch, bool wholeTree = false)
    {
        if (!_retiringBatches.TryGetValue(root, out var batch))
            return !_retiring.Contains(root) || !ProtectedOriginal(root);
        if (OriginalRetirementProblem(root, batch.Region) != null || !MetaData(root).EntityPaused ||
            ProtectedOriginal(root))
            return false;

        _retirementCheck.Clear();
        _retirementCheck.Push(branch);
        while (_retirementCheck.TryPop(out var uid))
        {
            if (!TryComp<TransformComponent>(uid, out var transform) ||
                HasComp<LinkedLifecycleGridParentComponent>(uid) ||
                !batch.Graph.Contains(uid) && !(transform.ChildCount == 0 && HasComp<AudioComponent>(uid)))
                return false;
            if (!wholeTree && HasComp<MapGridComponent>(uid) && transform.ChildCount != 0)
                return false;
            var children = transform.ChildEnumerator;
            while (children.MoveNext(out var child))
                _retirementCheck.Push(child);
        }
        return true;
    }
}
