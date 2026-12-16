using System.Linq;
using System.Numerics;
using Content.Server.Construction;
using Content.Server.Construction.Components;
using Content.Server.Lathe;
using Content.Server.Mech.Components;
using Content.Server.Mech.Systems;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Research.Systems;
using Content.Shared.Construction.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Emp;
using Content.Shared.Materials;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Power.Components;
using Content.Shared.Research.Components;
using Content.Shared.Research.Prototypes;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class MechChargingStationTests
{
    [Test]
    public async Task IdleOnlyStationYieldsToPoweredNeighborWithoutDoubleCharging()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var receivers = Enumerable.Range(0, 2)
                .Select(_ => em.SpawnEntity("MechChargingStation", map.GridCoords))
                .Select(uid => em.GetComponent<ApcPowerReceiverComponent>(uid)).ToArray();
            var at = map.GridCoords.Offset(Vector2.UnitX);
            var mech = em.SpawnEntity("AFMace", at);
            var cell = em.SpawnEntity("PowerCellHigh", at);
            em.System<BatterySystem>().SetCharge(cell, 100);
            em.System<MechSystem>().InsertBattery(mech, cell);
            var battery = em.GetComponent<BatteryComponent>(cell);
            var system = em.System<MechChargerSystem>();
            foreach (var receiver in receivers)
                receiver.NetworkLoad.ReceivingPower = 200;

            system.Update(0.5f);
            var weak = receivers.Single(r => r.Load == 10000);
            var neighbor = receivers.Single(r => r.Load == 200);
            // The first network delivers idle power only. The other supplies its previous request.
            for (var i = 0; i < 4; i++)
            {
                weak.NetworkLoad.ReceivingPower = 200;
                neighbor.NetworkLoad.ReceivingPower = neighbor.Load;
                system.Update(0.5f);
                Assert.That(weak.Load, Is.EqualTo(200));
                Assert.That(neighbor.Load, Is.EqualTo(10000));
                Assert.That(battery.CurrentCharge, Is.EqualTo(100 + i * 25));
            }

            weak.NetworkLoad.ReceivingPower = 10000;
            system.Update(0.5f);
            Assert.That(battery.CurrentCharge, Is.EqualTo(200));
            Assert.That(weak.Load + neighbor.Load, Is.EqualTo(10200));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task StationSpendsPowerOnlyOnNearbyUnobstructedMechsAndSharesItsCapacity()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var mapSystem = entities.System<SharedMapSystem>();
            for (var x = -2; x <= 4; x++)
            for (var y = -2; y <= 2; y++)
                mapSystem.SetTile(map.Grid, new Vector2i(x, y), map.Tile.Tile);

            var center = map.GridCoords.Offset(new Vector2(0.5f, 0.5f));
            var station = entities.SpawnEntity("MechChargingStation", center);
            var duplicate = entities.SpawnEntity("MechChargingStation", center.Offset(new Vector2(0f, 2f)));
            var receiver = entities.GetComponent<ApcPowerReceiverComponent>(station);
            var otherReceiver = entities.GetComponent<ApcPowerReceiverComponent>(duplicate);
            var chargers = entities.System<MechChargerSystem>();
            var batteries = entities.System<BatterySystem>();
            var mechs = entities.System<MechSystem>();
            var close = center.Offset(new Vector2(1f, 0f));
            var first = entities.SpawnEntity("MechRipley", close);
            var second = entities.SpawnEntity("AFInterceptor", center.Offset(new Vector2(-1f, 0f)));
            var firstCell = entities.SpawnEntity("PowerCellHigh", close);
            var secondCell = entities.SpawnEntity("PowerCageMech", close);
            batteries.SetCharge(firstCell, 1000);
            batteries.SetCharge(secondCell, 1000);
            mechs.InsertBattery(first, firstCell);
            mechs.InsertBattery(second, secondCell);
            var firstMech = entities.GetComponent<MechComponent>(first);
            var secondMech = entities.GetComponent<MechComponent>(second);
            var pilot = entities.SpawnEntity("MobHuman", close);
            Assert.That(mechs.TryInsert(first, pilot), Is.True);

            var looseCell = entities.SpawnEntity("PowerCellHigh", close);
            var gun = entities.SpawnEntity("WeaponLaserCarbine", close);
            var borg = entities.SpawnEntity("BorgChassisGeneric", close);
            var ipc = entities.SpawnEntity("MobIPC", close);
            var unrelatedDevices = new[] { looseCell, gun, borg, ipc };
            foreach (var unrelated in unrelatedDevices)
            {
                entities.EnsureComponent<BatteryComponent>(unrelated);
                batteries.SetMaxCharge(unrelated, 1000);
                batteries.SetCharge(unrelated, 10);
            }

            chargers.Update(0.5f);
            Assert.That(firstMech.Energy.Float(), Is.EqualTo(1000));
            Assert.That(receiver.Load, Is.EqualTo(200));
            Assert.That(entities.GetComponent<MechChargerComponent>(station).State, Is.EqualTo(MechChargerState.Unpowered));

            receiver.NetworkLoad.ReceivingPower = 10000;
            chargers.Update(0.5f);
            Assert.That(firstMech.Energy.Float(), Is.EqualTo(1012.5f));
            Assert.That(secondMech.Energy.Float(), Is.EqualTo(1012.5f));
            Assert.That(firstMech.PilotSlot.ContainedEntity, Is.EqualTo(pilot));
            Assert.That(entities.GetComponent<MechChargerComponent>(station).ChargingCount, Is.EqualTo(2));
            Assert.That(receiver.Load, Is.EqualTo(10000));

            otherReceiver.NetworkLoad.ReceivingPower = 10000;
            chargers.Update(0.5f);
            Assert.That(firstMech.Energy.Float(), Is.EqualTo(1025));
            Assert.That(secondMech.Energy.Float(), Is.EqualTo(1025));
            foreach (var unrelated in unrelatedDevices)
                Assert.That(entities.GetComponent<BatteryComponent>(unrelated).CurrentCharge, Is.EqualTo(10));

            var transform = entities.System<SharedTransformSystem>();
            otherReceiver.NetworkLoad.ReceivingPower = 0;
            transform.SetCoordinates(first, center.Offset(new Vector2(2f, 0f)));
            transform.SetCoordinates(second, center.Offset(new Vector2(-3f, 0f)));
            entities.SpawnEntity("WallSolid", close);
            chargers.Update(0.5f);
            Assert.That(firstMech.Energy.Float(), Is.EqualTo(1025), "A wall blocks contactless charging.");
            Assert.That(secondMech.Energy.Float(), Is.EqualTo(1025), "Outside 2.5 tiles, charging stops.");
            Assert.That(receiver.Load, Is.EqualTo(200));

            transform.SetCoordinates(first, center.Offset(new Vector2(0f, -1f)));
            batteries.SetCharge(firstCell, firstMech.MaxEnergy.Float());
            chargers.Update(0.5f);
            Assert.That(receiver.Load, Is.EqualTo(200), "A full cell draws no charging power.");

            batteries.SetCharge(firstCell, 1000);
            receiver.NetworkLoad.ReceivingPower = 5100;
            chargers.Update(0.5f);
            Assert.That(firstMech.Energy.Float(), Is.EqualTo(1012.5f), "A brownout halves the charge rate.");

            entities.System<PowerReceiverSystem>().TogglePower(station, playSwitchSound: false);
            chargers.Update(0.5f);
            Assert.That(firstMech.Energy.Float(), Is.EqualTo(1012.5f));
            Assert.That(receiver.Load, Is.Zero);

            entities.System<PowerReceiverSystem>().TogglePower(station, playSwitchSound: false);
            transform.Unanchor(station, entities.GetComponent<TransformComponent>(station));
            chargers.Update(0.5f);
            Assert.That(firstMech.Energy.Float(), Is.EqualTo(1012.5f));
            Assert.That(receiver.Load, Is.Zero);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ChangingInstalledCapacitorsUpdatesRateAndPowerWithoutAccumulatingUpgrades()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var station = entities.SpawnEntity("MechChargingStation", map.GridCoords.Offset(new Vector2(0.5f, 0.5f)));
            var near = new EntityCoordinates(map.MapUid, 1.5f, 0.5f);
            var mech = entities.SpawnEntity("AFMace", near);
            var cell = entities.SpawnEntity("PowerCellHigh", near);
            entities.System<MechSystem>().InsertBattery(mech, cell);
            var battery = entities.System<BatterySystem>();
            var construction = entities.System<ConstructionSystem>();
            var containers = entities.System<SharedContainerSystem>();
            var machine = entities.GetComponent<MachineComponent>(station);
            var receiver = entities.GetComponent<ApcPowerReceiverComponent>(station);
            var charger = entities.GetComponent<MechChargerComponent>(station);

            foreach (var (left, right, level) in new[]
                     {
                         ("CapacitorStockPart", "CapacitorStockPart", 1f),
                         ("AdvancedCapacitorStockPart", "AdvancedCapacitorStockPart", 2f),
                         ("SuperCapacitorStockPart", "SuperCapacitorStockPart", 3f),
                         ("QuadraticCapacitorStockPart", "QuadraticCapacitorStockPart", 4f),
                         ("CapacitorStockPart", "QuadraticCapacitorStockPart", 2.5f),
                         ("CapacitorStockPart", "CapacitorStockPart", 1f),
                     })
            {
                foreach (var old in machine.PartContainer.ContainedEntities.ToArray())
                {
                    if (entities.TryGetComponent<MachinePartComponent>(old, out var part) && part.PartType.Id == "Capacitor")
                        entities.DeleteEntity(old);
                }
                Assert.That(containers.Insert(entities.SpawnEntity(left, near), machine.PartContainer), Is.True);
                Assert.That(containers.Insert(entities.SpawnEntity(right, near), machine.PartContainer), Is.True);
                construction.RefreshParts(station, machine);
                construction.RefreshParts(station, machine);

                var rate = 50 + (level - 1) * 10;
                var power = rate * 200;
                battery.SetCharge(cell, 1000);
                receiver.NetworkLoad.ReceivingPower = power;
                entities.System<MechChargerSystem>().Update(0.5f);
                Assert.That(charger.CapacitorTier, Is.EqualTo(level));
                Assert.That(entities.GetComponent<MechComponent>(mech).Energy.Float(), Is.EqualTo(1000 + rate * 0.5f));
                Assert.That(receiver.Load, Is.EqualTo(power).Within(0.01));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task StationResumesChargingAfterFuelCellsEmpLockExpires()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        var timing = pair.Server.ResolveDependency<IGameTiming>();
        EntityUid station = default, mech = default, cell = default;
        await pair.Server.WaitAssertion(() =>
        {
            station = entities.SpawnEntity("MechChargingStation", map.GridCoords.Offset(new Vector2(0.5f, 0.5f)));
            var near = new EntityCoordinates(map.MapUid, 1.5f, 0.5f);
            mech = entities.SpawnEntity("AFFlail", near);
            cell = entities.SpawnEntity("PowerCageMech", near);
            entities.System<MechSystem>().InsertBattery(mech, cell);
            for (var hit = 0; hit < 4; hit++)
                entities.System<SharedEmpSystem>().TryEmpEffects(mech, 10000, TimeSpan.FromSeconds(1));
            entities.System<PowerReceiverSystem>().SetNeedsPower(station, false);
        });
        await pair.Server.WaitRunTicks(timing.TickRate);
        await pair.Server.WaitAssertion(() =>
        {
            var fuel = entities.GetComponent<MechFuelCellComponent>(cell);
            var charger = entities.GetComponent<MechChargerComponent>(station);
            Assert.That(entities.GetComponent<MechComponent>(mech).Energy.Int(), Is.Zero);
            Assert.That(charger.ChargingCount, Is.Zero);
            Assert.That(entities.GetComponent<ApcPowerReceiverComponent>(station).Load, Is.EqualTo(200));
            Assert.That(fuel.EmpHits, Is.EqualTo(4));
            Assert.That(fuel.RechargeBlockedUntil, Is.GreaterThan(timing.CurTime + TimeSpan.FromSeconds(58)));
        });
        await pair.Server.WaitRunTicks(timing.TickRate * 61);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<MechChargerComponent>(station).ChargingCount, Is.EqualTo(1));
            Assert.That(entities.GetComponent<MechComponent>(mech).Energy.Int(), Is.Positive);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task CircuitImprinterUnlocksAFlatpackableBoardAfterS3Research()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
        await pair.Server.WaitAssertion(() =>
        {
            var stationTech = prototypes.Index<TechnologyPrototype>("MechChargingStations");
            Assert.That(stationTech.Cost, Is.EqualTo(40000));
            Assert.That(stationTech.TechnologyPrerequisites.Select(id => id.Id), Is.EqualTo(new[] { "Broadsword" }));
            var imprinter = entities.SpawnEntity("CircuitImprinter", map.GridCoords);
            var server = entities.SpawnEntity("ResearchAndDevelopmentServer", map.GridCoords);
            var board = entities.SpawnEntity("MechChargingStationCircuitboard", map.GridCoords);
            var boardComponent = entities.GetComponent<MachineBoardComponent>(board);
            Assert.That(boardComponent.Flatpackable, Is.True);
            Assert.That(boardComponent.Prototype.Id, Is.EqualTo("MechChargingStation"));

            var database = entities.EnsureComponent<TechnologyDatabaseComponent>(imprinter);
            var research = entities.System<ResearchSystem>();
            var lathe = entities.System<LatheSystem>();
            research.Sync(imprinter, server, database);
            Assert.That(research.IsTechnologyAvailable(database, stationTech), Is.False);
            research.AddTechnology(imprinter, "Broadsword", database);
            Assert.That(research.IsTechnologyAvailable(database, stationTech), Is.True);
            Assert.That(lathe.TryGetAvailableRecipes(imprinter, out var locked), Is.True);
            Assert.That(locked!.Any(r => r.Id == "MechChargingStationCircuitboard"), Is.False);
            research.AddTechnology(imprinter, stationTech, database);
            Assert.That(lathe.TryGetAvailableRecipes(imprinter, out var unlocked), Is.True);
            Assert.That(unlocked!.Any(r => r.Id == "MechChargingStationCircuitboard"), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task FlatpackerBuildsTheStationPackageFromItsBoard()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        var tickRate = pair.Server.ResolveDependency<IGameTiming>().TickRate;
        EntityUid packer = default, board = default;
        await pair.Server.WaitAssertion(() =>
        {
            packer = entities.SpawnEntity("MachineFlatpacker", map.GridCoords);
            board = entities.SpawnEntity("MechChargingStationCircuitboard", map.GridCoords);
            entities.System<PowerReceiverSystem>().SetNeedsPower(packer, false);
            var creator = entities.GetComponent<FlatpackCreatorComponent>(packer);
            var boardComp = entities.GetComponent<MachineBoardComponent>(board);
            var cost = entities.System<FlatpackSystem>().GetFlatpackCreationCost((packer, creator), (board, boardComp));
            var storage = entities.System<SharedMaterialStorageSystem>();
            foreach (var (material, amount) in cost)
                Assert.That(storage.TryChangeMaterialAmount(packer, material, -amount), Is.True);

            Assert.That(entities.System<ItemSlotsSystem>().TryInsert(packer, creator.SlotId, board, null), Is.True);
        });
        await pair.Server.WaitRunTicks(tickRate);
        await pair.Server.WaitAssertion(() =>
            entities.EventBus.RaiseLocalEvent(packer, new FlatpackCreatorStartPackBuiMessage()));
        await pair.Server.WaitRunTicks(tickRate * 5);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.EntityExists(board), Is.False);
            Assert.That(entities.EntityQuery<FlatpackComponent>().Any(pack => pack.Entity?.Id == "MechChargingStation"), Is.True);
        });
        await pair.CleanReturnAsync();
    }
}
