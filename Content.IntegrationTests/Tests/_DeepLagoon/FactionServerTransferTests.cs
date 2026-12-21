using System;
using System.Linq;
using Content.Server._DeepLagoon.Persistence;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Storage.Components;
using Content.Shared._Mono.ShipRepair.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class FactionServerTransferTests
{
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task PaidParkingAppliesConfiguredFactionTransferPolicy(bool sameRound, bool blockTransfer)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var cvar = FactionServerTransferCVars.BlockCrossRoundTransfer;
            Assert.That(pair.Server.CfgMan.GetCVar(cvar), Is.False);
            if (blockTransfer)
                pair.Server.CfgMan.SetCVar(cvar, true);

            var entities = pair.Server.EntMan;
            var parking = entities.System<ParkingSystem>();
            var containers = entities.System<SharedContainerSystem>();
            entities.RunMapInit(map.Grid, entities.GetComponent<MetaDataComponent>(map.Grid));
            string[] servers =
            [
                "ResearchAndDevelopmentServerTSFMC", "ResearchAndDevelopmentServerRogues",
                "ResearchAndDevelopmentServerUssp", "ResearchAndDevelopmentServerMMC",
                "ResearchAndDevelopmentServerDebug",
            ];
            string[] packs = ["RDServerTSFFlatpack", "RDServerRogueFlatpack", "RDServerUSSPFlatpack"];
            const string merc = "ResearchAndDevelopmentServerMerc";
            const string mercPack = "ResearchAndDevelopmentServerMercFlatpack";
            var crate = entities.SpawnEntity("CrateGenericSteel", map.GridCoords);
            foreach (var id in packs.Append(mercPack))
                Assert.That(containers.Insert(entities.SpawnEntity(id, map.GridCoords),
                    entities.GetComponent<EntityStorageComponent>(crate).Contents), Is.True);
            foreach (var id in servers.Append(merc))
                entities.SpawnEntity(id, map.GridCoords);

            parking.RegisterPurchasedShip(map.Grid, Guid.NewGuid(), 1000, "", "Captain");
            var yaml = parking.SerializeSnapshot(map.Grid);
            var shift = Guid.NewGuid();
            var snapshot = new StoredShuttle(Guid.NewGuid(), "Test", "Captain", 0, 1000, yaml, "",
                SavedShift: shift, EquipmentSavedShift: sameRound ? shift : Guid.Empty);
            var grid = parking.LoadSnapshot(snapshot.Grid);
            var blueprint = entities.EnsureComponent<ShipRepairDataComponent>(grid);
            // Equipment already missing from the physical grid must also disappear from repair.
            blueprint.EntityPalette = [servers[0], packs[0], merc];
            var chunk = new ShipRepairChunk();
            chunk.Entities.Add(0, new ShipRepairEntitySpecifier { ProtoIndex = 0 });
            chunk.Entities.Add(1, new ShipRepairEntitySpecifier { ProtoIndex = 1 });
            chunk.Entities.Add(2, new ShipRepairEntitySpecifier { ProtoIndex = 2 });
            blueprint.Chunks.Add(default, chunk);
            foreach (var _ in parking.StoredRestorationEquipment(grid, reset: false,
                         discardFactionServers: !snapshot.IsEquipmentFrom(shift))) { }

            var restored = entities.EntityQuery<MetaDataComponent, TransformComponent>(true)
                .Where(entry => entry.Item2.GridUid == grid)
                .Select(entry => entry.Item1.EntityPrototype?.ID).ToArray();
            Assert.That(restored, Does.Contain(merc).And.Contain(mercPack).And.Contain("CrateGenericSteel"));
            var expectedToReturn = sameRound || !blockTransfer;
            foreach (var id in servers.Concat(packs))
                Assert.That(restored.Contains(id), Is.EqualTo(expectedToReturn), id);
            Assert.That(chunk.Entities.Keys, Is.EquivalentTo(expectedToReturn ? new[] { 0, 1, 2 } : new[] { 2 }));
            entities.DeleteEntity(grid);
        });
        await pair.CleanReturnAsync();
    }
}
