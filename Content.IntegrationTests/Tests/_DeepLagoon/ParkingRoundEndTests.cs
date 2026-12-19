using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Database;
using Content.Shared.Preferences;
using Robust.Shared.Asynchronous;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;

#nullable enable annotations

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ParkingRoundEndTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task RoundEndStoresResidentOrUnloadedShuttleWithOwnerOffline(bool resident)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var directory = Directory.CreateTempSubdirectory("parking-round-end-");
        try
        {
            using var store = new ParkingStore(Path.Combine(directory.FullName, "parking.db"));
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(ParkingSystem);
            var field = type.GetField("_store", fields)!;
            var stop = type.GetMethod("StopFreeParking", fields)!;
            var parking = pair.Server.EntMan.System<ParkingSystem>();
            ParkingStore? original = null;
            var map = await pair.CreateTestMap();
            var owner = Guid.NewGuid();
            var identity = Guid.NewGuid();
            var profile = 0;
            var slot = store.BeginPurchase(owner, Guid.NewGuid(), 0);
            store.GrantPurchase(owner, slot);
            var larger = store.BeginPurchase(owner, Guid.NewGuid(), 1);
            store.GrantPurchase(owner, larger);
            try
            {
                await pair.Server.WaitAssertion(() =>
                {
                    var database = pair.Server.ResolveDependency<IServerDbManager>();
                    var tasks = pair.Server.ResolveDependency<ITaskManager>();
                    var preferences = database.InitPrefsAsync(new NetUserId(owner), new HumanoidCharacterProfile(), default);
                    tasks.BlockWaitOnTask(preferences);
                    preferences.GetAwaiter().GetResult();
                    var ownerProfile = database.GetRecoveryProfile(owner, 0);
                    tasks.BlockWaitOnTask(ownerProfile);
                    profile = ownerProfile.GetAwaiter().GetResult()!.Value;

                    stop.Invoke(parking, null);
                    original = (ParkingStore) field.GetValue(parking)!;
                    field.SetValue(parking, store);
                    var entities = pair.Server.EntMan;
                    var maps = entities.System<SharedMapSystem>();
                    var grid = maps.CreateGridEntity(map.MapId);
                    maps.SetTile(grid, Vector2i.Zero, map.Tile.Tile);
                    var ship = entities.EnsureComponent<ParkingShuttleComponent>(grid.Owner);
                    ship.Parked = true;
                    ship.Identity = identity;
                    ship.OwnerAccount = owner;
                    ship.OriginalPrice = 10;
                    ship.ParkingCharacter = 0;
                    ship.ParkingProfile = profile;
                    ship.OriginFaction = "Frontier";
                    var shift = (Guid) type.GetField("_shift", fields)!.GetValue(parking)!;
                    entities.SpawnEntity("WeaponPistolMk58", new EntityCoordinates(grid.Owner, Vector2.Zero));

                    if (resident)
                    {
                        var parked = (Dictionary<EntityUid, EntityUid>) type.GetField("_parkingMaps", fields)!.GetValue(parking)!;
                        parked.Add(grid.Owner, map.MapUid);
                    }
                    else
                    {
                        var snapshot = new FreeParkingSnapshot(identity, owner, 0, Guid.NewGuid(), "Test", "Owner",
                            -1, 10, "", Profile: profile, OriginFaction: "Frontier", SavedShift: shift);
                        store.BeginFreeParkingAsync(snapshot).GetAwaiter().GetResult();
                        Assert.That(store.CommitFreeParkingAsync(snapshot, parking.SerializeSnapshot(grid.Owner), []).GetAwaiter().GetResult(), Is.True);
                        entities.DeleteEntity(grid.Owner);
                    }

                    parking.SellParkedShuttles();
                    Assert.That(store.PendingFreeParkingSettlementsAsync().GetAwaiter().GetResult().Single().Snapshot.Identity, Is.EqualTo(identity));
                });

                await PoolManager.WaitUntil(pair.Server, () => store.Slot(owner, slot.Id).Phase == "stored", pair.SecondsToTicks(90));
                await pair.Server.WaitAssertion(() =>
                {
                    var stored = store.Slot(owner, slot.Id).Ship!;
                    Assert.That(stored.Identity, Is.EqualTo(identity));
                    Assert.That(stored.OwnerProfile, Is.EqualTo(profile));
                    Assert.That(stored.SavedShift, Is.EqualTo(Guid.Empty));
                    Assert.That(stored.Grid, Does.Not.Contain("WeaponPistolMk58"));
                    Assert.That(store.Slot(owner, larger.Id).Phase, Is.EqualTo("empty"));
                    Assert.That(store.PendingFreeParkingSettlementsAsync().GetAwaiter().GetResult(), Is.Empty);
                    Assert.That(store.FreeParkingIndexAsync().GetAwaiter().GetResult(), Is.Empty);
                });
            }
            finally
            {
                if (original != null)
                {
                    await pair.Server.WaitPost(() =>
                    {
                        stop.Invoke(parking, null);
                        field.SetValue(parking, original);
                    });
                }
            }

            await pair.CleanReturnAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
