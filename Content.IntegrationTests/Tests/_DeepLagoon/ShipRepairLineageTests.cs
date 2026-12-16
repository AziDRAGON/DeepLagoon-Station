#nullable enable annotations

using System;
using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._DeepLagoon.Apartments;
using Content.Shared._Crescent.Hardpoints;
using Content.Shared._DeepLagoon.Apartments;
using Content.Server._Mono.ShipRepair;
using Content.Shared._Mono.ShipRepair.Components;
using Content.Shared.Charges.Components;
using Content.Shared.Charges.Systems;
using Content.Server.Examine;
using Robust.Server.Containers;
using Robust.Shared.Containers;
using System.Reflection;
using System.Collections.Generic;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Console;
using Robust.Shared.Log;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed partial class ShipRepairLineageTests : InteractionTest
{
    [TestCase("WeaponTurretLeviathan", false, false, false)]
    [TestCase("WeaponTurretThanatos", false, false, false)]
    [TestCase("WeaponTurretLeviathan", true, false, false)]
    [TestCase("WeaponTurretLeviathan", true, true, false)]
    [TestCase("WeaponTurretLeviathan", false, false, true)]
    public async Task ToolRestoresMountLinkInEitherOrder(string prototype, bool mountFirst, bool overlap, bool returnOriginals)
    {
        const string mountPrototype = "HardpointBallisticSuperheavy";
        var coords = new EntityCoordinates(MapData.Grid, new Vector2(1.5f, .5f));
        EntityUid originalMount = default, originalEquipment = default;
        await Server.WaitAssertion(() =>
        {
            MapMan.SetTile(MapData.Grid, new Vector2i(1, 0), new Tile(TileMan[Plating].TileId));
            originalMount = SEntMan.SpawnEntity(mountPrototype, coords);
            originalEquipment = SEntMan.SpawnEntity(prototype, coords);
            Assert.That(SEntMan.GetComponent<HardpointComponent>(originalMount).anchoring, Is.EqualTo(originalEquipment));
            SEntMan.System<ShipRepairSystem>().GenerateRepairData(MapData.Grid);

            // Blueprint enumeration order is independent of the order the pair was installed.
            var data = SEntMan.GetComponent<ShipRepairDataComponent>(MapData.Grid);
            var chunk = data.Chunks[Vector2i.Zero];
            var first = Specification(MapData.Grid, mountFirst ? mountPrototype : prototype);
            chunk.Entities = chunk.Entities.OrderByDescending(pair => pair.Value == first)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            if (returnOriginals)
                MoveMountedEquipmentToFragment(originalMount, originalEquipment);
            else
            {
                SEntMan.DeleteEntity(originalEquipment);
                SEntMan.DeleteEntity(originalMount);
            }
        });

        var tool = await PlaceInHands("ShipRepairDevice");
        await Server.WaitPost(() =>
        {
            SEntMan.GetComponent<ShipRepairToolComponent>(ToServer(tool)).RepairTimeMultiplier = .01f;
            SEntMan.System<SharedChargesSystem>().AddCharges(ToServer(tool), 300);
        });
        await RunTicks(20);
        await Interact((EntityUid?)null, coords, awaitDoAfters: !overlap);
        if (!overlap)
        {
            await Server.WaitAssertion(() => Assert.That(Children(MapData.Grid)
                .Count(uid => SEntMan.HasComponent<HardpointComponent>(uid)), Is.EqualTo(mountFirst ? 1 : 0)));
            await Server.WaitPost(() => SEntMan.System<SharedChargesSystem>().AddCharges(ToServer(tool), 300));
        }
        await Interact((EntityUid?)null, coords, awaitDoAfters: false);
        if (overlap)
            Assert.That(ActiveDoAfters.Count(), Is.EqualTo(2));
        await AwaitDoAfters(2);
        await Server.WaitAssertion(() =>
        {
            var mount = Children(MapData.Grid).Single(uid => SEntMan.HasComponent<HardpointComponent>(uid));
            var equipment = Children(MapData.Grid).Single(uid => SEntMan.HasComponent<HardpointAnchorableOnlyComponent>(uid));
            if (returnOriginals)
            {
                Assert.That(mount, Is.EqualTo(originalMount));
                Assert.That(equipment, Is.EqualTo(originalEquipment));
            }
            Assert.That(SEntMan.GetComponent<HardpointComponent>(mount).anchoring, Is.EqualTo(equipment));
            Assert.That(SEntMan.GetComponent<HardpointAnchorableOnlyComponent>(equipment).anchoredTo, Is.EqualTo(mount));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ShipyardLinksReturnedEquipmentWhenMountRepairCommits(bool rebuildMount)
    {
        const string mountPrototype = "HardpointBallisticSuperheavy";
        const string weaponPrototype = "WeaponTurretLeviathan";
        await Server.WaitAssertion(() =>
        {
            var repairs = SEntMan.System<ShipRepairSystem>();
            var mount = SEntMan.SpawnEntity(mountPrototype, MapData.GridCoords);
            var equipment = SEntMan.SpawnEntity(weaponPrototype, MapData.GridCoords);
            repairs.GenerateRepairData(MapData.Grid);
            MoveMountedEquipmentToFragment(mount, equipment);

            using var batch = SEntMan.System<ShipRepairLineageSystem>().BeginBatch();
            var equipmentPart = repairs.GetShipyardRepairs(MapData.Grid).Single(part => part.Prototype == weaponPrototype);
            Assert.That(repairs.ApplyShipyardRepair(MapData.Grid, equipmentPart), Is.EqualTo(equipment));
            if (rebuildMount)
                SEntMan.DeleteEntity(mount);
            var mountPart = repairs.GetShipyardRepairs(MapData.Grid).Single(part => part.Prototype == mountPrototype);
            var repairedMount = repairs.ApplyShipyardRepair(MapData.Grid, mountPart)!.Value;
            var weapon = SEntMan.GetComponent<HardpointAnchorableOnlyComponent>(equipment);
            var hardpoint = SEntMan.GetComponent<HardpointComponent>(repairedMount);
            Assert.That(weapon.anchoredTo, Is.Null, "A repair that can still roll back must defer the link.");
            batch.Commit();
            Assert.That(weapon.anchoredTo, Is.EqualTo(repairedMount));
            Assert.That(hardpoint.anchoring, Is.EqualTo(equipment));
        });
    }

    [Test]
    public async Task AdministrativeRepairCannotCreateAnUntrackedBluespaceGenerator()
    {
        await Server.WaitAssertion(() =>
        {
            const string prototype = "MachineOutpostCore";
            var original = SEntMan.SpawnEntity(prototype, MapData.GridCoords);
            var repairs = SEntMan.System<ShipRepairSystem>();
            var lineages = SEntMan.System<ShipRepairLineageSystem>();
            repairs.GenerateRepairData(MapData.Grid);
            var spec = Specification(MapData.Grid, prototype);
            var identity = spec.RepairLineage;
            var other = NewGrid(20);
            Transform.Unanchor(original);
            Transform.SetCoordinates(original, new EntityCoordinates(other, new Vector2(.5f)));

            Server.ResolveDependency<IConsoleHost>().ExecuteCommand($"repairgrid {MapData.Grid.Owner}");

            Assert.That(spec.OriginalEntity, Is.Not.Null);
            var replacement = SEntMan.GetEntity(spec.OriginalEntity!.Value);
            Assert.That(replacement, Is.Not.EqualTo(original));
            Assert.That(SEntMan.Deleted(original), Is.True);
            var origin = SEntMan.GetComponent<ShipRepairOriginComponent>(replacement);
            Assert.That(origin.Identity, Is.EqualTo(identity));
            Assert.That(origin.Generation, Is.EqualTo(1));
            Assert.That(origin.Restored, Is.True);
            Assert.That(lineages.TryReconstruct(MapData.Grid, spec, prototype, out var latest, out var error), Is.True, error);
            Assert.That(SEntMan.Deleted(replacement), Is.True);
            Assert.That(SEntMan.GetComponent<ShipRepairOriginComponent>(latest).Generation, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task ParkingRoundTripMustNotDuplicateAnOriginalMovedToAnotherShip()
    {
        using var audit = new ShipRepairAuditCapture(Server.ResolveDependency<ILogManager>());
        EntityUid original = default, restored = default;
        await Server.WaitAssertion(() =>
        {
            var maps = SEntMan.System<SharedMapSystem>();
            maps.SetTile(MapData.Grid, new Vector2i(1, 0), new Tile(TileMan[Plating].TileId));
            original = SEntMan.SpawnEntity("WallShuttle", new EntityCoordinates(MapData.Grid, new Vector2(1.5f, .5f)));
            var parking = SEntMan.System<ParkingSystem>();
            var repairs = SEntMan.System<ShipRepairSystem>();
            parking.RegisterPurchasedShip(MapData.Grid, ServerSession.UserId.UserId, 100, "", "Captain");
            repairs.GenerateRepairData(MapData.Grid);
            var other = maps.CreateGridEntity(MapId);
            Transform.SetLocalPosition(other, new Vector2(100, 0));
            maps.SetTile(other, Vector2i.Zero, new Tile(TileMan[Plating].TileId));
            Transform.Unanchor(original);
            Transform.SetCoordinates(original, new EntityCoordinates(other, new Vector2(.5f)));
            Assert.That(Transform.AnchorEntity(original), Is.True);
            var snapshot = parking.SerializeSnapshot(MapData.Grid);
            restored = parking.LoadSnapshot(snapshot);
            Transform.SetCoordinates(restored, new EntityCoordinates(MapData.MapUid, new Vector2(30, 0)));
            SEntMan.RemoveComponent<ParkingStagingSnapshotComponent>(restored);
            Transform.SetCoordinates(SPlayer, new EntityCoordinates(restored, new Vector2(.5f)));
            Assert.That(SEntMan.GetComponent<ShipRepairDataComponent>(restored).Chunks.Values
                .SelectMany(c => c.Entities.Values).Single().OriginalEntity, Is.Null,
                "The fixture must exercise the actual cross-ship reference omitted from a parking snapshot");
        });
        var tool = await PlaceInHands("ShipRepairDevice");
        await Server.WaitPost(() => SEntMan.GetComponent<ShipRepairToolComponent>(ToServer(tool)).RepairTimeMultiplier = 0);
        await RunTicks(20);
        await Interact((EntityUid?)null, new EntityCoordinates(restored, new Vector2(1.5f, .5f)));
        await RunTicks(3);
        await Server.WaitAssertion(() =>
        {
            var blueprint = SEntMan.GetComponent<ShipRepairDataComponent>(restored);
            var replacement = blueprint.Chunks.Values.SelectMany(c => c.Entities.Values).Single().OriginalEntity;
            Assert.That(replacement, Is.Not.Null, "A real handheld SRD must have finished reconstructing the object");
            Assert.That(SEntMan.GetEntity(replacement!.Value), Is.Not.EqualTo(original));
            Assert.That(SEntMan.Deleted(original), Is.True,
                "Reconstructing from a parked blueprint must delete the original on the other ship");
            var item = SEntMan.GetEntity(replacement.Value);
            Assert.That(SEntMan.GetComponent<ShipRepairOriginComponent>(item).Restored, Is.True);
            var text = SEntMan.System<ExamineSystem>().GetExamineText(item, SPlayer).ToString();
            Assert.That(text, Does.Contain("Было восстановлено при помощи СРК."));
            Assert.That(text, Does.Not.Contain("UTC").And.Not.Contain(ServerSession.Name));
            var restoredLog = audit.Messages.Single(m => m.Contains("event=entity-restored "));
            Assert.That(restoredLog, Does.Contain("source=tool").And.Contain("prototype=WallShuttle")
                .And.Contain("user=" + ServerSession.UserId.UserId).And.Contain("uid=" + SPlayer));
            Assert.That(audit.Messages.Single(m => m.Contains("event=tool-completed ")),
                Does.Contain("charges_spent=").And.Contain("reason=completed"));
        });
    }

    [Test]
    public async Task TwoGunBlueprintsReplaceOneCurrentCopyAndDeleteItsLoadedContents()
    {
        await Server.WaitAssertion(() =>
        {
            const string prototype = "WeaponTurretRAC30";
            var repairs = SEntMan.System<ShipRepairSystem>();
            var lineages = SEntMan.System<ShipRepairLineageSystem>();
            var first = MapData.Grid.Owner;
            var second = NewGrid(20);
            foreach (var grid in new[] { first, second })
                SEntMan.SpawnEntity("HardpointDebugMedium", new EntityCoordinates(grid, new Vector2(.5f)));
            var original = SEntMan.SpawnEntity(prototype, new EntityCoordinates(first, new Vector2(.5f)));
            Assert.That(Transform.AnchorEntity(original) || SEntMan.GetComponent<TransformComponent>(original).Anchored, Is.True);
            repairs.GenerateRepairData(first);
            var firstSpec = Specification(first, prototype);
            var identity = firstSpec.RepairLineage;
            Assert.That(identity, Is.Not.EqualTo(Guid.Empty));
            var contents = SEntMan.System<ContainerSystem>().EnsureContainer<ContainerSlot>(original, "lineage-test-contents");
            var loadedItem = SEntMan.SpawnEntity("Crowbar", new EntityCoordinates(first, new Vector2(.5f)));
            Assert.That(SEntMan.System<ContainerSystem>().Insert(loadedItem, contents), Is.True);
            Transform.Unanchor(original);
            Transform.SetCoordinates(original, new EntityCoordinates(second, new Vector2(.5f)));
            Assert.That(Transform.AnchorEntity(original), Is.True);
            repairs.GenerateRepairData(second);
            var secondSpec = Specification(second, prototype);
            Assert.That(secondSpec.RepairLineage, Is.EqualTo(identity));
            Assert.That(lineages.TryReconstruct(first, firstSpec, prototype, out var firstCopy, out var error), Is.True, error);
            Assert.That(SEntMan.Deleted(original), Is.True);
            Assert.That(SEntMan.Deleted(loadedItem), Is.True, "Contents are deliberately destroyed with the replaced original");
            Assert.That(lineages.TryReconstruct(second, secondSpec, prototype, out var secondCopy, out error), Is.True, error);
            Assert.That(SEntMan.Deleted(firstCopy), Is.True);
            Assert.That(SEntMan.GetComponent<ShipRepairOriginComponent>(secondCopy).Generation, Is.EqualTo(2));
            Assert.That(lineages.TryFindCurrent(firstSpec, out var current), Is.True);
            Assert.That(current, Is.EqualTo(secondCopy), "An older blueprint must resolve the latest generation on the other ship");
        });
    }

    [Test]
    public async Task OldParkingSnapshotCannotResurrectAnInvalidatedOriginalAndNewMarkerSurvivesSaving()
    {
        await Server.WaitAssertion(() =>
        {
            var parking = SEntMan.System<ParkingSystem>();
            var repairs = SEntMan.System<ShipRepairSystem>();
            var lineages = SEntMan.System<ShipRepairLineageSystem>();
            var original = SEntMan.SpawnEntity("WallShuttle", MapData.GridCoords);
            parking.RegisterPurchasedShip(MapData.Grid, ServerSession.UserId.UserId, 100, "", "Captain");
            repairs.GenerateRepairData(MapData.Grid);
            var spec = Specification(MapData.Grid, "WallShuttle");
            var oldSnapshot = parking.SerializeSnapshot(MapData.Grid);
            var second = NewGrid(20);
            Transform.Unanchor(original);
            Transform.SetCoordinates(original, new EntityCoordinates(second, new Vector2(.5f)));
            Assert.That(Transform.AnchorEntity(original), Is.True);
            Assert.That(lineages.TryReconstruct(MapData.Grid, spec, "WallShuttle", out var replacement, out var error), Is.True, error);
            var old = parking.LoadSnapshot(oldSnapshot);
            Assert.That(Children(old)
                .Any(uid => SEntMan.TryGetComponent<ShipRepairOriginComponent>(uid, out var origin) && origin.Identity == spec.RepairLineage), Is.False);
            var fresh = parking.LoadSnapshot(parking.SerializeSnapshot(MapData.Grid));
            var restored = Children(fresh)
                .Single(uid => SEntMan.TryGetComponent<ShipRepairOriginComponent>(uid, out var origin) && origin.Identity == spec.RepairLineage);
            var provenance = SEntMan.GetComponent<ShipRepairOriginComponent>(restored);
            Assert.That(provenance.Restored, Is.True);
            Assert.That(provenance.Generation, Is.EqualTo(1));
            Assert.That(SEntMan.Deleted(replacement), Is.False);
        });
    }

    [TestCase("unknown")]
    [TestCase("closed-store")]
    [TestCase("no-charges")]
    [TestCase("cancelled")]
    public async Task RejectedHandheldReconstructionKeepsOriginalAndCharges(string reason)
    {
        using var audit = new ShipRepairAuditCapture(Server.ResolveDependency<ILogManager>());
        EntityUid original = default;
        ShipRepairLineageStore? healthyStore = null;
        await Server.WaitAssertion(() =>
        {
            var maps = SEntMan.System<SharedMapSystem>();
            maps.SetTile(MapData.Grid, new Vector2i(1, 0), new Tile(TileMan[Plating].TileId));
            original = SEntMan.SpawnEntity("WallShuttle", new EntityCoordinates(MapData.Grid, new Vector2(1.5f, .5f)));
            SEntMan.System<ShipRepairSystem>().GenerateRepairData(MapData.Grid);
            var spec = Specification(MapData.Grid, "WallShuttle");
            var other = NewGrid(20);
            Transform.Unanchor(original);
            Transform.SetCoordinates(original, new EntityCoordinates(other, new Vector2(.5f)));
            Transform.AnchorEntity(original);
            if (reason == "unknown")
            {
                spec.RepairLineage = Guid.Empty; spec.ParkingOriginalIdentity = Guid.Empty; spec.OriginalEntity = null;
                SEntMan.Dirty(MapData.Grid, SEntMan.GetComponent<ShipRepairDataComponent>(MapData.Grid));
            }
            else if (reason == "closed-store")
            {
                var field = typeof(ShipRepairLineageSystem).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!;
                healthyStore = (ShipRepairLineageStore)field.GetValue(SEntMan.System<ShipRepairLineageSystem>())!;
                var failedStore = new ShipRepairLineageStore(":memory:");
                failedStore.Dispose();
                field.SetValue(SEntMan.System<ShipRepairLineageSystem>(), failedStore);
            }
        });
        try
        {
            var tool = await PlaceInHands("ShipRepairDevice");
            var charges = 0;
            await Server.WaitPost(() =>
            {
                var uid = ToServer(tool);
                SEntMan.GetComponent<ShipRepairToolComponent>(uid).RepairTimeMultiplier = reason == "cancelled" ? 100 : 0;
                if (reason == "no-charges") SEntMan.System<SharedChargesSystem>().UseCharges(uid, SEntMan.GetComponent<LimitedChargesComponent>(uid).Charges);
                charges = SEntMan.GetComponent<LimitedChargesComponent>(uid).Charges;
            });
            await RunTicks(20);
            await Interact((EntityUid?)null, new EntityCoordinates(MapData.Grid, new Vector2(1.5f, .5f)), awaitDoAfters: reason != "cancelled");
            if (reason == "cancelled")
                await Server.WaitAssertion(() =>
                {
                    Assert.That(SEntMan.GetComponent<ShipRepairToolComponent>(ToServer(tool)).DoAfters, Is.Not.Empty);
                    Transform.SetCoordinates(SPlayer, new EntityCoordinates(MapData.Grid, new Vector2(10, 10)));
                });
            await RunTicks(3);
            await Server.WaitAssertion(() =>
            {
                Assert.That(SEntMan.Deleted(original), Is.False);
                Assert.That(SEntMan.GetComponent<LimitedChargesComponent>(ToServer(tool)).Charges, Is.EqualTo(charges));
                Assert.That(SEntMan.System<SharedMapSystem>().GetAnchoredEntities(MapData.Grid, new Vector2i(1, 0)).Any(), Is.False);
                if (reason == "cancelled") Assert.That(SEntMan.GetComponent<ShipRepairToolComponent>(ToServer(tool)).DoAfters, Is.Empty);
                Assert.That(audit.Messages.Any(m => m.Contains("event=entity-restored ")), Is.False);
                var rejection = reason switch
                {
                    "cancelled" => "event=cancelled",
                    "no-charges" => "reason=insufficient-charges",
                    "unknown" => "reason=unknown-lineage",
                    _ => "reason=ship-repair-lineage-unavailable"
                };
                Assert.That(audit.Messages.Any(m => m.Contains(rejection) && m.Contains("source=tool") && m.Contains("charges_spent=0")),
                    Is.True, string.Join("\n", audit.Messages));
            });
        }
        finally
        {
            if (healthyStore != null)
                await Server.WaitPost(() => typeof(ShipRepairLineageSystem).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(SEntMan.System<ShipRepairLineageSystem>(), healthyStore));
        }
    }

    [Test]
    public async Task ApartmentRestorePurgesInvalidatedEquipmentBeforePublishingFurniture()
    {
        await Server.WaitAssertion(() =>
        {
            var original = SEntMan.SpawnEntity("WallShuttle", MapData.GridCoords);
            SEntMan.SpawnEntity("Crowbar", new EntityCoordinates(original, Vector2.Zero));
            SEntMan.SpawnEntity("Screwdriver", MapData.GridCoords);
            SEntMan.System<ParkingSystem>().RegisterPurchasedShip(MapData.Grid, ServerSession.UserId.UserId, 100, "", "Captain");
            SEntMan.System<ShipRepairSystem>().GenerateRepairData(MapData.Grid);
            var spec = Specification(MapData.Grid, "WallShuttle");
            var snapshot = new ApartmentSnapshot { Grid = SEntMan.System<ParkingSystem>().SerializeSnapshot(MapData.Grid) };
            SEntMan.DeleteEntity(original);
            Assert.That(SEntMan.System<ShipRepairLineageSystem>().TryReconstruct(MapData.Grid, spec, "WallShuttle", out var replacement, out var error), Is.True, error);
            var apartments = SEntMan.System<ApartmentSystem>();
            typeof(ApartmentSystem).GetMethod("EnsureMaps", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(apartments, null);
            var template = ProtoMan.EnumeratePrototypes<ApartmentTemplatePrototype>().First();
            var instance = (ApartmentSystem.Instance)typeof(ApartmentSystem).GetMethod("RestoreApartment", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(apartments, new object?[] { ServerSession.UserId, template, null, snapshot })!;
            var prototypes = Children(instance.Grid).Select(uid => SEntMan.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID).ToArray();
            Assert.That(prototypes, Does.Not.Contain("WallShuttle").And.Not.Contain("Crowbar"));
            Assert.That(prototypes, Does.Contain("Screwdriver"));
            Assert.That(SEntMan.Deleted(replacement), Is.False);
            SEntMan.DeleteEntity(instance.Grid);
        });
    }

    [Test]
    public async Task ShipyardReconstructionDeletesTheInstalledOriginalOnAnotherShip()
    {
        await Server.WaitAssertion(() =>
        {
            var original = SEntMan.SpawnEntity("WallShuttle", MapData.GridCoords);
            var repairs = SEntMan.System<ShipRepairSystem>();
            repairs.GenerateRepairData(MapData.Grid);
            var other = NewGrid(20);
            Transform.Unanchor(original);
            Transform.SetCoordinates(original, new EntityCoordinates(other, new Vector2(.5f)));
            Assert.That(Transform.AnchorEntity(original), Is.True);
            var part = repairs.GetShipyardRepairs(MapData.Grid).Single();
            Assert.That(part.Original, Is.Null, "An object installed on a foreign ship must be reconstructed, not silently moved");
            Assert.That(part.Charges, Is.GreaterThan(0));
            var restored = repairs.ApplyShipyardRepair(MapData.Grid, part)!.Value;
            Assert.That(SEntMan.Deleted(original), Is.True);
            Assert.That(SEntMan.GetComponent<ShipRepairOriginComponent>(restored).Restored, Is.True);
        });
    }

    [Test]
    public async Task DiscardingAnUnfinishedPaidRepairPlanKeepsAllOriginals()
    {
        using var audit = new ShipRepairAuditCapture(Server.ResolveDependency<ILogManager>());
        await Server.WaitAssertion(() =>
        {
            var original = SEntMan.SpawnEntity("WallShuttle", MapData.GridCoords);
            SEntMan.System<ShipRepairSystem>().GenerateRepairData(MapData.Grid);
            var spec = Specification(MapData.Grid, "WallShuttle");
            var other = NewGrid(20);
            Transform.Unanchor(original); Transform.SetCoordinates(original, new EntityCoordinates(other, new Vector2(.5f))); Transform.AnchorEntity(original);
            var lineages = SEntMan.System<ShipRepairLineageSystem>();
            EntityUid prepared;
            using (lineages.BeginBatch())
            {
                Assert.That(lineages.TryReconstruct(MapData.Grid, spec, "WallShuttle", out prepared, out var error), Is.True, error);
                Assert.That(SEntMan.Deleted(original), Is.False, "A plan cannot retire originals until its whole journal transaction commits");
            }
            Assert.That(SEntMan.Deleted(prepared), Is.True);
            Assert.That(SEntMan.Deleted(original), Is.False);
            Assert.That(lineages.Generation(spec.RepairLineage), Is.Zero);
            Assert.That(spec.OriginalEntity, Is.EqualTo(SEntMan.GetNetEntity(original)));
            Assert.That(audit.Messages.Any(m => m.Contains("event=entity-restored ") || m.Contains("event=obsolete-deleted ")), Is.False,
                "A rolled-back repair plan must not leave successful audit records");
        });
    }

    private EntityUid NewGrid(float x)
    {
        var maps = SEntMan.System<SharedMapSystem>();
        var grid = maps.CreateGridEntity(MapId);
        Transform.SetLocalPosition(grid, new Vector2(x, 0));
        maps.SetTile(grid, Vector2i.Zero, new Tile(TileMan[Plating].TileId));
        return grid.Owner;
    }

    private void MoveMountedEquipmentToFragment(EntityUid mount, EntityUid equipment)
    {
        var fragment = NewGrid(20);
        SEntMan.EnsureComponent<ShipRepairFragmentComponent>(fragment).SourceGrids.Add(SEntMan.GetNetEntity(MapData.Grid));
        Transform.Unanchor(equipment);
        foreach (var entity in new[] { mount, equipment })
        {
            Transform.Unanchor(entity);
            Transform.SetCoordinates(entity, new EntityCoordinates(fragment, new Vector2(.5f)));
            Assert.That(Transform.AnchorEntity(entity), Is.True);
        }
        Assert.That(SEntMan.GetComponent<HardpointComponent>(mount).anchoring, Is.EqualTo(equipment));
    }

    private IEnumerable<EntityUid> Children(EntityUid grid)
    {
        var children = SEntMan.GetComponent<TransformComponent>(grid).ChildEnumerator;
        while (children.MoveNext(out var child)) yield return child;
    }

    private ShipRepairEntitySpecifier Specification(EntityUid grid, string prototype)
    {
        var data = SEntMan.GetComponent<ShipRepairDataComponent>(grid);
        return data.Chunks.Values.SelectMany(c => c.Entities.Values).Single(s => data.EntityPalette[s.ProtoIndex].Id == prototype);
    }
}
