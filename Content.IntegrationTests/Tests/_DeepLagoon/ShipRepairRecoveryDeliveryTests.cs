using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._Mono.ShipRepair;
using Content.Server.Database;
using Content.Shared._Mono.ShipRepair.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ShipRepairRecoveryDeliveryTests : InteractionTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task PreparedDeliverySkipsAnOriginalInvalidatedWhileWaitingAndStillDeliversTheNextItem(bool initialized)
    {
        await Server.WaitAssertion(() =>
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var recovery = SEntMan.System<CrashRecoverySystem>();
            var type = typeof(CrashRecoverySystem);
            var original = SEntMan.SpawnEntity("WallShuttle", MapData.GridCoords);
            SEntMan.System<ShipRepairSystem>().GenerateRepairData(MapData.Grid);
            var spec = SEntMan.GetComponent<ShipRepairDataComponent>(MapData.Grid).Chunks.Values.SelectMany(c => c.Entities.Values).Single();
            var map = (EntityUid)type.GetMethod("RecoveryMap", flags)!.Invoke(recovery, null)!;
            var survivor = SEntMan.SpawnEntity("Screwdriver", new EntityCoordinates(map, 0, 0));
            var user = ServerSession.UserId.UserId;
            var lost = new RecoveryAsset(Guid.NewGuid(), 1, user, 123, 1, "WallShuttle", RecoveryLocation.Carried, null, [], "");
            var kept = lost with { Identity = Guid.NewGuid(), YamlId = 2, Prototype = "Screwdriver" };
            var bundleType = type.GetNestedType("Bundle", flags)!;
            // The interaction server runs without optional insurance. Its transaction journal still delivers claims.
            var incident = new RecoveryIncident(new RecoveryRun(Guid.NewGuid(), "recovering", DateTime.UtcNow),
                [], [], TransactionsOnly: true);
            var bundle = bundleType.GetConstructors(flags).Single().Invoke(new object[]
                { incident, user, 123, new[] { lost, kept } });
            bundleType.GetField("Body", flags)!.SetValue(bundle, SPlayer);
            bundleType.GetField("Claim", flags)!.SetValue(bundle, Task.FromResult(new RecoveryClaim(0, [lost, kept])));
            bundleType.GetField("Acknowledgement", flags)!.SetValue(bundle, Task.CompletedTask);
            bundleType.GetField("DeliveryInitialized", flags)!.SetValue(bundle, initialized);
            var entities = (Dictionary<Guid, EntityUid>)bundleType.GetField("Entities", flags)!.GetValue(bundle)!;
            entities.Add(lost.Identity, original); entities.Add(kept.Identity, survivor);
            var roots = (Queue<RecoveryAsset>)bundleType.GetField("Roots", flags)!.GetValue(bundle)!;
            if (initialized) { roots.Enqueue(lost); roots.Enqueue(kept); }
            var deliveries = type.GetField("_deliveries", flags)!.GetValue(recovery)!;
            deliveries.GetType().GetMethod("Enqueue")!.Invoke(deliveries, new[] { bundle });
            Assert.That(SEntMan.System<ShipRepairLineageSystem>().TryReconstruct(MapData.Grid, spec, "WallShuttle", out var replacement, out var error), Is.True, error);
            var process = type.GetMethod("ProcessDelivery", flags)!;
            process.Invoke(recovery, null);
            if (initialized)
            {
                Assert.That(deliveries.GetType().GetProperty("Count")!.GetValue(deliveries), Is.EqualTo(1),
                    "An invalidated first root must not acknowledge and discard the remaining delivery");
                process.Invoke(recovery, null);
            }
            Assert.That(deliveries.GetType().GetProperty("Count")!.GetValue(deliveries), Is.EqualTo(0));
            Assert.That(SEntMan.Deleted(original), Is.True);
            Assert.That(SEntMan.Deleted(replacement), Is.False);
            Assert.That(SEntMan.Deleted(survivor), Is.False);
            Assert.That(SEntMan.GetComponent<TransformComponent>(survivor).MapUid, Is.Not.EqualTo(map));
        });
    }
}
