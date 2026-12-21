using System.Linq;
using Content.Server.Database;
using Content.Shared._DeepLagoon.Apartments;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.Apartments;

public sealed partial class ApartmentSystem
{
    private ApartmentInventory InventoryOf(Instance room)
    {
        var result = new ApartmentInventory();
        foreach (var entity in room.Furniture.Values)
        {
            if (!Exists(entity) || !TryComp<ApartmentFurnitureIdentityComponent>(entity, out var identity)) continue;
            result.HasStored |= identity.Stored;
            if (room.MapFurniture.ContainsKey(identity.Furniture) ||
                Catalog(identity.Furniture) is not { ExistingOnly: false } model) continue;
            var key = model.StockKey;
            result.Physical[key] = result.Physical.GetValueOrDefault(key) + 1;
            if (!identity.PlacedWithPurchase) result.Legacy[key] = result.Legacy.GetValueOrDefault(key) + 1;
        }
        return result;
    }

    private void EnsureSurplus(Instance room, LagoonEconomySnapshot account, ApartmentInventory local)
    {
        if (room.Surplus != null) return;
        var all = new ApartmentInventory();
        all.Add(room.OtherRooms);
        all.Add(local);
        var extra = new Dictionary<string, int>();
        foreach (var (key, physical) in all.Physical)
        {
            var paid = FurnitureCapacity(key, account, all.Legacy.GetValueOrDefault(key));
            if (physical > paid) extra[key] = physical - paid;
        }
        room.Surplus = Store.FurnitureSurplus(room.Owner.UserId, extra);
    }

    // The existing editor protocol expects the available capacity INCLUDING the local plan and storage.
    private int RoomCapacity(Instance room, LagoonEconomySnapshot account, ApartmentInventory local,
        string key, IEnumerable<ApartmentFurniturePrototype>? variants = null)
    {
        if (Catalog(key) is not { } model || model.StockKey != key) return 0;
        var elsewhere = room.OtherRooms;
        var purchased = ApartmentFurnitureStock.Capacity(model, variants ?? ProductVariants(key),
            account.State.FurnitureStock, account.State.Furniture,
            local.Legacy.GetValueOrDefault(key) + elsewhere.Legacy.GetValueOrDefault(key));
        var available = (long)purchased + room.Surplus!.GetValueOrDefault(key) - elsewhere.Physical.GetValueOrDefault(key);
        return (int)Math.Clamp(available, local.Physical.GetValueOrDefault(key), int.MaxValue);
    }

    private bool PrepareSharedStorage(ICommonSession session, Instance room)
    {
        try
        {
            CollectStorage(room);
            return true;
        }
        catch (Exception e)
        {
            Log.Warning($"Cannot prepare shared apartment storage for {room.Owner}: {e}");
            Result(session, false, "Не удалось открыть общее хранилище. Повторите открытие редактора.", room.Delta.Revision);
            return false;
        }
    }

    // Only one template can be edited per account. Keep its storage physically on that grid,
    // so the normal serializer preserves nested entities, custom components and round-end cleanup.
    // On a switch, hand off the roots and commit every affected grid in a single transaction.
    private void CollectStorage(Instance target)
    {
        var owner = target.Owner;
        if (_applyTasks.TryGetValue(owner, out var apply) && !apply.IsCompleted)
            throw new InvalidOperationException("The previous layout has not finished saving.");
        // Applying a draft reopens the editor. Only a different editing room invalidates the index.
        if (target.StorageReady) return;
        var loaded = _instances.Values.Concat(_retiring)
            .Where(r => r.Owner == owner && r != target && Exists(r.Grid)).ToDictionary(r => r.Template.ID);
        var sources = Store.OtherApartments(owner.UserId, target.Template.ID).ToDictionary(s => s.Template);
        foreach (var id in loaded.Keys) sources.TryAdd(id, new(id, null, null));
        var other = new ApartmentInventory();
        var temporary = new List<Instance>();
        var writes = new List<ApartmentStorageWrite>();
        var rollback = new Stack<Action>();
        try
        {
            foreach (var source in sources.Values)
            {
                if (!loaded.TryGetValue(source.Template, out var room))
                {
                    if (source.Inventory is { HasStored: false } index)
                    {
                        other.Add(index);
                        continue;
                    }
                    if (source.LayoutOnly is { } layout)
                    {
                        if (layout.Added.Count == 0 && layout.Removed.Count == 0 && layout.Changed.Count == 0) continue;
                        room = CreateWithLayout(owner, source.Template, false, layout);
                    }
                    else
                    {
                        var saved = Store.LoadSnapshot(owner.UserId, source.Template)
                            ?? throw new InvalidOperationException("Apartment snapshot disappeared.");
                        room = RestoreGrid(owner, Template(source.Template), null, saved, false);
                    }
                    temporary.Add(room);
                    _retiring.Add(room); // reserve its grid position until the transaction completes
                }

                var stored = StoredFurniture(room);
                if (stored.Count != 0)
                {
                    CheckHandoffReady(room);
                    CheckHandoffReady(target);
                    foreach (var item in stored)
                        TransferStored(room, target, room.Furniture[item.Id], rollback);
                    writes.Add(CaptureStorage(room));
                }
                other.Add(InventoryOf(room));
            }
            if (writes.Count != 0)
            {
                writes.Add(CaptureStorage(target));
                Store.CommitStorage(owner.UserId, writes);
            }
            foreach (var room in loaded.Values) room.StorageReady = false;
            target.OtherRooms = other;
            target.StorageReady = true;
        }
        catch
        {
            while (rollback.TryPop(out var undo)) undo();
            throw;
        }
        finally
        {
            foreach (var room in temporary)
            {
                _retiring.Remove(room);
                Del(room.Grid);
            }
        }
    }

    private void CheckHandoffReady(Instance room)
    {
        if (_snapshotRequests.GetValueOrDefault(room) != 0 || _externalEdits.ContainsKey(room) || HasPendingCargoReturn(room))
            throw new InvalidOperationException("Apartment has pending writes.");
    }

    private ApartmentStorageWrite CaptureStorage(Instance room)
    {
        var stage = "shared_storage";
        var layout = ApartmentLayout.Diff(room.Template, CurrentLayout(room), room.Delta.Revision, MapBaseline(room));
        layout.OxygenPercent = room.Delta.OxygenPercent;
        var (capture, _, _) = CaptureApartment(room, ref stage, out _);
        return new(capture, new ApartmentSnapshot
        {
            SavedRound = _persistenceRound, Layout = layout,
            MapFurniture = room.MapFurniture.Values.ToList(), Inventory = InventoryOf(room),
        });
    }

    private void TransferStored(Instance source, Instance target, EntityUid root, Stack<Action> rollback)
    {
        var from = FurnitureStorage(source);
        if (!from.Contains(root) || !_containers.Insert(root, FurnitureStorage(target), force: true))
            throw new InvalidOperationException("Cannot move stored furniture.");
        rollback.Push(() =>
        {
            if (!_containers.Insert(root, from, force: true))
                throw new InvalidOperationException("Cannot roll back furniture transfer.");
        });

        foreach (var entity in ApartmentEntities(root).Prepend(root))
        {
            if (!TryComp<ApartmentFurnitureIdentityComponent>(entity, out var identity) ||
                !source.Furniture.TryGetValue(identity.Id, out var registered) || registered != entity) continue;
            var oldId = identity.Id;
            var oldModel = identity.Furniture;
            var mapped = source.MapFurniture.GetValueOrDefault(oldId);
            if (mapped == null && Catalog(oldModel) == null)
                throw new InvalidOperationException("Missing furniture definition during transfer.");
            // Map YAML IDs and authored placement IDs are local to a template. Never merge by ID or model.
            var id = (mapped == null ? "stored_" : "map_") + Guid.NewGuid().ToString("N");
            source.Furniture.Remove(oldId);
            target.Furniture.Add(id, entity);
            identity.Id = id;
            if (mapped != null)
            {
                source.MapFurniture.Remove(oldId);
                identity.Furniture = id;
                target.MapFurniture.Add(id, new ApartmentMapFurniture
                {
                    // This object has no authored cell in the destination (in particular, no elevator wall).
                    Baseline = new() { Id = id, Furniture = id, Rotation = mapped.Baseline.Rotation, X = -1, Y = -1 },
                    Prototype = mapped.Prototype, Name = mapped.Name, BlocksMovement = mapped.BlocksMovement,
                    AllowsOverlap = mapped.AllowsOverlap, CanRotate = mapped.CanRotate,
                });
            }
            rollback.Push(() =>
            {
                target.Furniture.Remove(id);
                target.MapFurniture.Remove(id);
                source.Furniture.Add(oldId, entity);
                if (mapped != null) source.MapFurniture.Add(oldId, mapped);
                identity.Id = oldId;
                identity.Furniture = oldModel;
            });
        }
    }
}
