using System.Linq;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared._DeepLagoon.Mapping;
using Content.Shared.Doors.Components;
using Content.Shared.Physics;
using Content.Shared.Item;
using Content.Shared.Wall;
using Content.Shared.Tag;
using Robust.Shared.EntitySerialization.Components;
using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.Apartments;

public sealed partial class ApartmentSystem
{
    [Dependency] private TagSystem _tags = default!;

    private IEnumerable<ApartmentMapFurniture> EditableMapFurniture(Instance instance) => instance.MapFurniture.Values.Where(item =>
        instance.Furniture.TryGetValue(item.Baseline.Id, out var entity) && Exists(entity) && Transform(entity).ParentUid == instance.Grid);

    private IEnumerable<ApartmentPlacement> MapBaseline(Instance instance) => instance.MapFurniture.Values.Select(item => item.Baseline);

    private ApartmentFurniturePrototype? Catalog(Instance instance, string id) =>
        instance.MapFurniture.TryGetValue(id, out var mapped) ? mapped.Definition() : Catalog(id);

    private bool IsWallFixture(EntityUid uid) => HasComp<WallMountComponent>(uid) || HasComp<Content.Shared.Light.Components.PoweredLightComponent>(uid)
        || TryComp<PlacementReplacementComponent>(uid, out var replacement) && replacement.Key == "lights";

    private void RestoreFurnitureIdentities(Instance instance)
    {
        foreach (var entity in ApartmentEntities(instance.Grid))
        {
            if (!TryComp<ApartmentFurnitureIdentityComponent>(entity, out var identity))
                continue;

            var id = identity.Id;
            if (instance.Furniture.TryAdd(id, entity))
                continue;

            // Legacy snapshots can contain an extra entity with the same editor ID.
            // Keep the entity that best matches the saved placement and leave the other in the room.
            var restored = instance.Furniture[id];
            var baseline = instance.MapFurniture.GetValueOrDefault(id)?.Baseline
                ?? instance.Template.Furniture.FirstOrDefault(item => item.Id == id);
            var placement = instance.Delta.Changed.FirstOrDefault(item => item.Id == id)
                ?? instance.Delta.Added.FirstOrDefault(item => item.Id == id)
                ?? baseline;
            var model = placement == null ? null : Catalog(instance, placement.Furniture);
            var stored = instance.Delta.Removed.Contains(id);
            var orphan = entity;
            if (Rank(entity).CompareTo(Rank(restored)) > 0)
            {
                instance.Furniture[id] = entity;
                orphan = restored;
            }

            RemComp<ApartmentFurnitureIdentityComponent>(orphan);
            Log.Warning("Removed duplicate apartment furniture identity {Id} from {Entity} while restoring {Owner}/{Template}",
                id, orphan, instance.Owner, instance.Template.ID);

            (bool Prototype, bool Model, bool Storage, bool Cell, int Order) Rank(EntityUid candidate)
            {
                var component = Comp<ApartmentFurnitureIdentityComponent>(candidate);
                var transform = Transform(candidate);
                var cell = transform.LocalPosition;
                var matchesCell = placement != null && transform.ParentUid == instance.Grid && !component.Stored &&
                    MathF.Floor(cell.X) == placement.X && MathF.Floor(cell.Y) == placement.Y;
                var yamlOrder = TryComp<YamlUidComponent>(candidate, out var yaml) ? yaml.Uid : int.MaxValue;
                return (model != null && MetaData(candidate).EntityPrototype?.ID == model.Entity.Id,
                    placement != null && component.Furniture == placement.Furniture,
                    component.Stored == stored,
                    matchesCell,
                    -yamlOrder);
            }
        }
    }

    private void RegisterMapFurniture(Instance instance)
    {
        instance.Shell = ApartmentShell(instance);
        var elevatorWalls = ElevatorWallCells(instance);
        // Older snapshots may have registered these structural walls as furniture.
        // Keep their entities in the fixed scene, outside the selectable layout.
        foreach (var (id, mapped) in instance.MapFurniture.ToArray())
        {
            if (!elevatorWalls.Contains(new Vector2i(mapped.Baseline.X, mapped.Baseline.Y)) ||
                !instance.Furniture.TryGetValue(id, out var entity) || !Exists(entity) || !_tags.HasTag(entity, "Wall")) continue;
            var transform = Transform(entity);
            if (transform.ParentUid != instance.Grid || !transform.Anchored ||
                transform.LocalPosition != new Vector2(mapped.Baseline.X + .5f, mapped.Baseline.Y + .5f) ||
                MathF.Abs((float) transform.LocalRotation.Degrees - mapped.Baseline.Rotation * 90) > .01f)
                MoveMapFurniture(instance, mapped.Baseline);
            instance.MapFurniture.Remove(id);
            instance.Furniture.Remove(id);
            RemComp<ApartmentFurnitureIdentityComponent>(entity);
            ForgetFixedFurnitureChanges(instance, id);
        }
        var children = Transform(instance.Grid).ChildEnumerator;
        while (children.MoveNext(out var uid))
        {
            var transform = Transform(uid);
            var cell = new Vector2i((int) MathF.Floor(transform.LocalPosition.X), (int) MathF.Floor(transform.LocalPosition.Y));
            if (elevatorWalls.Contains(cell) && _tags.HasTag(uid, "Wall"))
            {
                // Layout-only saves still refer to authored map IDs. A fixed wall
                // no longer has an editable baseline for Resolve to apply them to.
                if (TryComp<YamlUidComponent>(uid, out var wallYaml))
                {
                    var wallId = "map_" + wallYaml.Uid;
                    if (!instance.Furniture.ContainsKey(wallId) && !instance.MapFurniture.ContainsKey(wallId))
                        ForgetFixedFurnitureChanges(instance, wallId);
                }
                continue;
            }
            // The visit owns temporary equipment; it must never become persistent furniture.
            if (HasComp<ApartmentChameleonGearComponent>(uid) || HasComp<ApartmentFurnitureIdentityComponent>(uid) ||
                HasComp<ApartmentElevatorComponent>(uid) || HasComp<ActorComponent>(uid) ||
                HasComp<Content.Shared.Mobs.Components.MobStateComponent>(uid) || IsApartmentShell(instance, uid, cell) ||
                instance.Exterior.Contains(cell) || instance.Template.ReservedCells.Contains(cell) || cell == instance.Template.Arrival) continue;
            var metadata = MetaData(uid);
            if (metadata.EntityPrototype is not { } prototype || prototype.ID == BitrunBarrier.Id ||
                prototype.Components.ContainsKey("TimedDespawn")) continue;
            var id = "map_" + (TryComp<YamlUidComponent>(uid, out var yaml) ? yaml.Uid.ToString() : GetNetEntity(uid).ToString());
            if (instance.MapFurniture.ContainsKey(id) || instance.Furniture.ContainsKey(id))
                id = "map_" + Guid.NewGuid().ToString("N");
            instance.MapFurniture.Add(id, new ApartmentMapFurniture
            {
                Baseline = new ApartmentPlacement { Id = id, Furniture = id, X = cell.X, Y = cell.Y,
                    Rotation = ((int) MathF.Round((float) transform.LocalRotation.Degrees / 90) % 4 + 4) % 4 },
                Prototype = prototype.ID, Name = metadata.EntityName,
                BlocksMovement = TryComp<PhysicsComponent>(uid, out var physics) && physics.CanCollide && physics.Hard && (physics.CollisionLayer & (int) CollisionGroup.Impassable) != 0 && !HasComp<ItemComponent>(uid),
                AllowsOverlap = HasComp<ItemComponent>(uid) || IsWallFixture(uid) || prototype.Components.ContainsKey("Microwave"),
                CanRotate = !transform.NoLocalRotation
            });
            instance.Furniture.Add(id, uid);
            var identity = EnsureComp<ApartmentFurnitureIdentityComponent>(uid);
            identity.Id = identity.Furniture = id;
        }
    }

    private static void ForgetFixedFurnitureChanges(Instance instance, string id)
    {
        instance.Delta.Changed.RemoveAll(placement => placement.Id == id);
        instance.Delta.Removed.Remove(id);
        instance.Delta.PurchasedPlacements.Remove(id);
    }

    private HashSet<Vector2i> ElevatorWallCells(Instance instance)
    {
        var cells = new HashSet<Vector2i>();
        var children = Transform(instance.Grid).ChildEnumerator;
        while (children.MoveNext(out var uid))
        {
            if (!TryComp<ApartmentElevatorComponent>(uid, out var cabin)) continue;
            var panel = Transform(uid);
            // Cabin bounds describe passenger tile centers; the surrounding row
            // includes the side walls and the two wall sections beside the door.
            for (var x = (int) MathF.Floor(cabin.CabinMin.X) - 1; x <= MathF.Ceiling(cabin.CabinMax.X) + 1; x++)
            for (var y = (int) MathF.Floor(cabin.CabinMin.Y) - 1; y <= MathF.Ceiling(cabin.CabinMax.Y) + 1; y++)
            {
                var position = panel.LocalPosition + panel.LocalRotation.RotateVec(new Vector2(x, y));
                cells.Add(new Vector2i((int) MathF.Floor(position.X), (int) MathF.Floor(position.Y)));
            }
        }
        return cells;
    }

    private void MoveMapFurniture(Instance instance, ApartmentPlacement placement)
    {
        var entity = instance.Furniture[placement.Id];
        if (TryComp<ApartmentFurnitureIdentityComponent>(entity, out var identity) && identity.Stored)
        {
            _containers.Remove(entity, FurnitureStorage(instance), force: true);
            identity.Stored = false;
        }
        _transform.Unanchor(entity);
        _transform.SetCoordinates(entity, new EntityCoordinates(instance.Grid, new Vector2(placement.X + .5f, placement.Y + .5f)));
        _transform.SetLocalRotation(entity, Angle.FromDegrees(placement.Rotation * 90));
        if (!HasComp<ItemComponent>(entity)) _transform.AnchorEntity(entity);
    }

    private List<ApartmentPlacement> CurrentLayout(Instance instance)
    {
        var layout = new List<ApartmentPlacement>();
        var definitions = instance.Template.Furniture.Concat(instance.MapFurniture.Values.Select(item => item.Baseline))
            .Concat(instance.Delta.Added).Concat(instance.Delta.Changed).GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.Last());
        foreach (var (id, entity) in instance.Furniture)
        {
            if (!Exists(entity) || TryComp<ApartmentFurnitureIdentityComponent>(entity, out var storedIdentity) && storedIdentity.Stored) continue;
            var transform = Transform(entity);
            if (transform.ParentUid != instance.Grid) continue;
            var furniture = TryComp<ApartmentFurnitureIdentityComponent>(entity, out var identity) && identity.Furniture.Length > 0
                ? identity.Furniture : definitions.GetValueOrDefault(id)?.Furniture;
            if (furniture == null) continue;
            var current = new ApartmentPlacement { Id = id, Furniture = furniture };
            current.X = (int) MathF.Floor(transform.LocalPosition.X);
            current.Y = (int) MathF.Floor(transform.LocalPosition.Y);
            current.Rotation = ((int) MathF.Round((float) transform.LocalRotation.Degrees / 90) % 4 + 4) % 4;
            layout.Add(current);
        }
        return layout;
    }

    private ApartmentRoomScene CaptureRoom(Instance instance)
    {
        var grid = Comp<MapGridComponent>(instance.Grid);
        var bounds = grid.LocalAABB;
        var scene = new ApartmentRoomScene
        {
            X = (int) MathF.Floor(bounds.Left), Y = (int) MathF.Floor(bounds.Bottom),
            Width = Math.Max(1, (int) MathF.Ceiling(bounds.Right) - (int) MathF.Floor(bounds.Left)),
            Height = Math.Max(1, (int) MathF.Ceiling(bounds.Top) - (int) MathF.Floor(bounds.Bottom))
        };
        scene.Restricted.UnionWith(instance.Exterior);
        foreach (var tile in _map.GetAllTiles(instance.Grid, grid))
            scene.Tiles.Add(new GridEditorItem { Id = $"t:{tile.GridIndices.X}:{tile.GridIndices.Y}", Kind = "tile",
                X = tile.GridIndices.X, Y = tile.GridIndices.Y, Prototype = _tiles[tile.Tile.TypeId].ID,
                Variant = tile.Tile.Variant, Flags = tile.Tile.Flags, Mirror = tile.Tile.RotationMirroring });
        var editable = instance.Furniture.Values.ToHashSet();
        var children = Transform(instance.Grid).ChildEnumerator;
        while (children.MoveNext(out var uid))
        {
            if (editable.Contains(uid) || HasComp<ActorComponent>(uid) || !TryComp(uid, out MetaDataComponent? metadata) ||
                metadata.EntityPrototype == null) continue;
            var transform = Transform(uid);
            if (!transform.Anchored) continue;
            scene.Objects.Add(new GridEditorItem { Id = "e:" + GetNetEntity(uid), Kind = "entity", Prototype = metadata.EntityPrototype.ID,
                X = transform.LocalPosition.X, Y = transform.LocalPosition.Y, Rotation = (float) transform.LocalRotation.Degrees, Anchored = true });
            var cell = new Vector2i((int) MathF.Floor(transform.LocalPosition.X), (int) MathF.Floor(transform.LocalPosition.Y));
            if (_tags.HasTag(uid, "Wall")) scene.Walls.Add(cell);
            if (HasComp<DoorComponent>(uid) || !IsWallFixture(uid)) scene.Occupied.Add(cell);
            if (!HasComp<DoorComponent>(uid) && TryComp<PhysicsComponent>(uid, out var physics) && physics.CanCollide && physics.Hard &&
                (physics.CollisionLayer & (int) CollisionGroup.Impassable) != 0) scene.Blocked.Add(cell);
        }
        return scene;
    }
}
