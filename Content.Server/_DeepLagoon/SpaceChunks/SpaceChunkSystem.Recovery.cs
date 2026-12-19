using System.IO;
using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.Performance;
using Content.Shared.Mind.Components;
using Content.Shared.Shuttles.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.SpaceChunks;

public sealed partial class SpaceChunkSystem
{
    /// <summary>
    /// Administrative recovery of a streaming dependency chain. Validate each
    /// durable snapshot and its retiring graph before deleting its originals.
    /// </summary>
    public string RecoverShuttles(IReadOnlyCollection<EntityUid> shuttles)
    {
        if (shuttles.Count == 0) throw new ArgumentException("Не указаны гриды.");
        var protectedShips = shuttles.ToHashSet();
        foreach (var ship in shuttles)
            if (TerminatingOrDeleted(ship) || !HasComp<MapGridComponent>(ship))
                throw new ArgumentException($"{ToPrettyString(ship)} не является существующим гридом.");

        var regions = new Dictionary<Guid, Region>();
        var messages = new List<string>();
        foreach (var input in shuttles)
        {
            var ship = input;
            IncludeHold(ship);
            if (!TryComp<FTLComponent>(ship, out var flight))
            {
                if (!_held.ContainsKey(ship))
                    messages.Add($"{ToPrettyString(ship)}: удержание SpaceChunks не найдено.");
                continue;
            }

            var visited = new HashSet<EntityUid> { ship };
            while (flight.LinkedShuttle is { } leader)
            {
                if (!visited.Add(leader) || TerminatingOrDeleted(leader) || !TryComp<FTLComponent>(leader, out flight))
                    throw new InvalidOperationException($"{ToPrettyString(input)}: некорректная связь ведущего шаттла БСС.");
                ship = leader;
                protectedShips.Add(ship);
                IncludeHold(ship);
            }
            if (!TryComp<MapGridComponent>(ship, out var grid) || TerminatingOrDeleted(flight.TargetCoordinates.EntityId) ||
                _transform.GetMap(flight.TargetCoordinates) is not { } map || HasComp<FTLMapComponent>(map))
                throw new InvalidOperationException($"{ToPrettyString(ship)}: некорректная точка назначения БСС.");

            var radius = grid.LocalAABB.Size.Length() * .5f + 256f;
            Include(map, Box2.CenteredAround(_transform.ToMapCoordinates(flight.TargetCoordinates).Position, new Vector2(radius * 2)));
            messages.Add($"{ToPrettyString(ship)}: состояние БСС {flight.State}; найдена область назначения.");
        }

        var deletion = EntityManager.System<StagedMapDeletionSystem>();
        var prioritized = new List<Guid>();
        var rejected = new List<string>();
        var deleted = 0;
        foreach (var region in regions.Values)
        {
            var problem = RecoverRegion(region, protectedShips, deletion, ref deleted);
            if (problem != null)
            {
                rejected.Add($"Область {region.Id} пропущена: {problem}.");
                continue;
            }

            RequestRegion(region.Id, urgent: true);
            prioritized.Add(region.Id);
        }

        for (var i = prioritized.Count - 1; i >= 0; i--)
        {
            var node = _requested[prioritized[i]];
            if (node.List != _urgentRequestQueue) continue;
            _urgentRequestQueue.Remove(node);
            _urgentRequestQueue.AddFirst(node);
        }
        if (prioritized.Count > 0 && _work is { Committed: false } work) work.Changed = true;

        if (prioritized.Count == 0 && rejected.Count > 0 && deleted == 0)
            throw new InvalidOperationException(string.Join('\n', rejected));
        messages.AddRange(rejected);
        messages.Add($"Завершено удаление старых корней: {deleted}; областей первыми на загрузку: {prioritized.Count}. " +
            "Удержание снимется штатно после загрузки; состояние БСС и пауза карты не изменены.");
        return string.Join('\n', messages);

        void IncludeHold(EntityUid ship)
        {
            if (!_held.TryGetValue(ship, out var blocked)) return;
            Include(blocked.Map, blocked.Bounds);
            messages.Add($"{ToPrettyString(ship)}: удерживается SpaceChunks в обычном космосе.");
        }

        void Include(EntityUid map, Box2 area)
        {
            foreach (var (id, region) in _cold)
                if (region.Map == map && region.Bounds.Intersects(area)) regions[id] = region;
        }
    }

    private string? RecoverRegion(Region region, HashSet<EntityUid> protectedShips, StagedMapDeletionSystem deletion,
        ref int deleted)
    {
        // Explicit fast retirement is stricter than ordinary loading. Keep
        // live originals if the primary file fails independent verification.
        try
        {
            using var snapshot = RuntimeSnapshotFiles.OpenVerified(region.File, region.Hash);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return error.Message;
        }

        var roots = new HashSet<EntityUid>();
        foreach (var root in region.RetiringRoots)
        {
            if (TerminatingOrDeleted(root) || EntityManager.IsQueuedForDeletion(root)) continue;
            if (RecoveryRootProblem(root, region, protectedShips, deletion) is { } reason)
                return $"{ToPrettyString(root)}: {reason}";
            roots.Add(root);
        }

        foreach (var root in roots)
        {
            if (TerminatingOrDeleted(root) || EntityManager.IsQueuedForDeletion(root)) continue;
            // A deletion callback can move or protect the next original.
            if (RecoveryRootProblem(root, region, protectedShips, deletion) is { } reason)
                return $"{ToPrettyString(root)}: {reason}";
            if (deletion.AnyRetirementProtected(roots))
                return "старая копия защищена игроком, кораблём или входящим рейсом";
            deletion.DeleteBranch(root);
            if (TerminatingOrDeleted(root)) deleted++;
        }
        return null;
    }

    private string? RecoveryRootProblem(EntityUid root, Region region, HashSet<EntityUid> protectedShips,
        StagedMapDeletionSystem deletion)
    {
        if (protectedShips.Contains(root)) return "это один из восстанавливаемых шаттлов";
        if (!_retiring.Contains(root)) return "сущность не учтена как старая копия SpaceChunks";
        if (!deletion.IsPending(root)) return "старая копия отсутствует в очереди удаления";
        if (!MetaData(root).EntityPaused) return "старая копия больше не на паузе";
        if (ProtectedOriginal(root)) return "сущность защищена либо участвует в БСС";
        if (OriginalRetirementProblem(root, region) is { } reason)
            return $"{reason}, текущий родитель {Transform(root).ParentUid}";

        var todo = new Stack<EntityUid>();
        var visited = new HashSet<EntityUid>();
        todo.Push(root);
        while (todo.TryPop(out var uid))
        {
            if (!visited.Add(uid))
                return "некорректная иерархия старой копии";
            if (protectedShips.Contains(uid) || HasComp<ActorComponent>(uid) ||
                TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind)
                return $"содержит персонажа или выбранный грид {ToPrettyString(uid)}";
            var children = Transform(uid).ChildEnumerator;
            while (children.MoveNext(out var child)) todo.Push(child);
        }
        return CanRetireBranch(root, root, wholeTree: true) ? null :
            "в старой копии изменились состав или связи сохранённой ветки";
    }
}
