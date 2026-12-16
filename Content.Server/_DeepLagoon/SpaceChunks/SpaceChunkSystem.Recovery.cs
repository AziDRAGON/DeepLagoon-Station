using System.Numerics;
using System.Linq;
using Content.Server._DeepLagoon.Performance;
using Content.Shared.Mind.Components;
using Content.Shared.Shuttles.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.SpaceChunks;

public sealed partial class SpaceChunkSystem
{
    /// <summary>
    /// Administrative recovery of a streaming dependency chain. Check every
    /// durable snapshot and retiring graph before deleting any old original.
    /// Never remove FTL state or allow travel through an unloaded hull.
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
            if (!TryComp<FTLComponent>(ship, out var flight))
            {
                if (_held.TryGetValue(ship, out var blocked))
                {
                    Include(blocked.Map, blocked.Bounds);
                    messages.Add($"{ToPrettyString(ship)}: удерживается SpaceChunks в обычном космосе.");
                }
                else messages.Add($"{ToPrettyString(ship)}: удержание SpaceChunks не найдено.");
                continue;
            }

            var visited = new HashSet<EntityUid> { ship };
            while (flight.LinkedShuttle is { } leader)
            {
                if (!visited.Add(leader) || TerminatingOrDeleted(leader) || !TryComp<FTLComponent>(leader, out flight))
                    throw new InvalidOperationException($"{ToPrettyString(input)}: некорректная связь ведущего шаттла БСС.");
                ship = leader;
                protectedShips.Add(ship);
            }
            if (!TryComp<MapGridComponent>(ship, out var grid) || TerminatingOrDeleted(flight.TargetCoordinates.EntityId) ||
                _transform.GetMap(flight.TargetCoordinates) is not { } map || HasComp<FTLMapComponent>(map))
                throw new InvalidOperationException($"{ToPrettyString(ship)}: некорректная точка назначения БСС.");

            var radius = grid.LocalAABB.Size.Length() * .5f + 256f;
            Include(map, Box2.CenteredAround(_transform.ToMapCoordinates(flight.TargetCoordinates).Position, new Vector2(radius * 2)));
            messages.Add($"{ToPrettyString(ship)}: состояние БСС {flight.State}; обработана область назначения.");
        }

        var deletion = EntityManager.System<StagedMapDeletionSystem>();
        var roots = new HashSet<EntityUid>();
        foreach (var region in regions.Values)
        {
            // Explicit fast retirement is stricter than ordinary loading. Do
            // not consume the last live copy if the primary file is damaged.
            using (RuntimeSnapshotFiles.OpenVerified(region.File, region.Hash)) { }
            foreach (var root in region.RetiringRoots)
            {
                if (TerminatingOrDeleted(root) || EntityManager.IsQueuedForDeletion(root)) continue;
                if (protectedShips.Contains(root) || !_retiring.Contains(root) || !deletion.IsPending(root) ||
                    !MetaData(root).EntityPaused || ProtectedOriginal(root) ||
                    !OriginalOnExpectedMap(root, region))
                    throw new InvalidOperationException($"Удаление отменено: не подтверждена старая копия {ToPrettyString(root)}.");

                var todo = new Stack<EntityUid>();
                var visited = new HashSet<EntityUid>();
                todo.Push(root);
                while (todo.TryPop(out var uid))
                {
                    if (!visited.Add(uid)) throw new InvalidOperationException("Некорректная иерархия старой копии.");
                    if (protectedShips.Contains(uid) || HasComp<ActorComponent>(uid) ||
                        TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind)
                        throw new InvalidOperationException($"Удаление отменено: в старой копии найден персонаж или выбранный грид {ToPrettyString(uid)}.");
                    var children = Transform(uid).ChildEnumerator;
                    while (children.MoveNext(out var child)) todo.Push(child);
                }
                roots.Add(root);
            }
        }

        // All input, checksums and live graphs have passed validation.
        foreach (var root in roots)
        {
            if (deletion.AnyRetirementProtected(roots) || !CanRetireBranch(root, root, wholeTree: true))
                throw new InvalidOperationException("Восстановление остановлено. Старая копия защищена игроком, кораблём или входящим рейсом.");
            deletion.DeleteBranch(root);
        }
        foreach (var id in regions.Keys) RequestRegion(id, urgent: true);
        foreach (var id in regions.Keys.Reverse())
        {
            var node = _requested[id];
            if (node.List != _urgentRequestQueue) continue;
            _urgentRequestQueue.Remove(node);
            _urgentRequestQueue.AddFirst(node);
        }
        if (regions.Count > 0 && _work is { Committed: false } work) work.Changed = true;

        messages.Add($"Завершено удаление старых корней: {roots.Count}; областей первыми на загрузку: {regions.Count}. " +
            "Удержание снимется штатно после загрузки; состояние БСС и пауза карты не изменены.");
        return string.Join('\n', messages);

        void Include(EntityUid map, Box2 area)
        {
            foreach (var (id, region) in _cold)
                if (region.Map == map && region.Bounds.Intersects(area)) regions[id] = region;
        }
    }

}
