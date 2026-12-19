using System.Linq;
using Content.Server._Mono.AmmoLoader;
using Content.Shared._Lua.AmmoLoader;
using Content.Shared._Mono.AmmoLoader;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.DeviceLinking;
using Content.Shared.Foldable;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class AmmoLoaderTests
{
    [TestCase("WeaponTurretASM220", "HardpointMissileHeavy", false, "Asm220TorpedoECM")]
    [TestCase("WeaponTurretASM220", "HardpointMissileHeavy", true, "Asm220TorpedoHE")]
    [TestCase("WeaponTurretCharonReload", "HardpointBallisticSuperheavy", false, "CharonSlugAmmo")]
    public async Task RepeatingNextShotPreservesFullLoad(string weapon, string mount, bool reverseOrder, string next)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            e.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            var position = new EntityCoordinates(map.Grid, 1.5f, 0.5f);
            e.SpawnAttachedTo(mount, position);
            var gun = e.SpawnAttachedTo(weapon, position);
            var ammo = e.GetComponent<BallisticAmmoProviderComponent>(gun);
            var original = new EntityUid[weapon == "WeaponTurretASM220" ? 4 : 0];
            if (weapon == "WeaponTurretASM220")
            {
                var user = e.SpawnAttachedTo("MobHuman", map.GridCoords);
                for (var i = 0; i < 4; i++)
                {
                    var round = e.SpawnAttachedTo(i == (reverseOrder ? 3 : 0) ? "Asm220TorpedoHE" : "Asm220TorpedoECM", map.GridCoords);
                    original[i] = round;
                    Assert.That(e.System<SharedHandsSystem>().TryPickup(user, round), Is.True);
                    Assert.That(e.System<SharedInteractionSystem>().InteractUsing(user, round, gun, position), Is.True);
                }
            }
            else
                Assert.That(ammo.UnspawnedCount, Is.EqualTo(1));

            Assert.That(ammo.Entities, Is.EqualTo(original));
            var uid = e.SpawnAttachedTo("AmmoLoader", map.GridCoords);
            var storage = e.GetComponent<AmmoLoaderComponent>(uid);
            e.System<SharedDeviceLinkSystem>().SaveLinks(null, uid, gun, [("AmmoLoaderLoad", "SpaceArtilleryLoad")]);
            var spare = e.SpawnAttachedTo(next, map.GridCoords);
            Assert.That(e.System<SharedContainerSystem>().Insert(spare, storage.Container), Is.True);
            var loader = e.System<AmmoLoaderSystem>();
            Assert.That(loader.TryGetTurretAmmoState(gun, out var shown, out var count, out var capacity, out _), Is.True);
            Assert.That(count, Is.EqualTo(capacity));
            Assert.That(shown?.Id, Is.EqualTo(next));
            Assert.That(loader.TryLoadAmmoToTurret((uid, storage), gun, next), Is.False);
            Assert.That(ammo.Count, Is.EqualTo(count));
            Assert.That(ammo.Entities, Is.EqualTo(original));
            Assert.That(ammo.Container.ContainedEntities, Is.EquivalentTo(original));
            Assert.That(storage.Container.ContainedEntities, Is.EqualTo(new[] { spare }));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("WeaponTurretLightMunitionsBay", "LightFighterOrdinanceZenithItem", "LightFighterOrdinanceGPOItem", 2)]
    [TestCase("WeaponTurretASM220", "Asm220TorpedoHE", "Asm220TorpedoECM", 4)]
    public async Task RepeatedLoadAndFailedSwapKeepEveryMissile(string weapon, string round, string replacement, int capacity)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;

        await pair.Server.WaitAssertion(() =>
        {
            entities.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            var position = new EntityCoordinates(map.Grid, 1.5f, 0.5f);
            entities.SpawnAttachedTo("HardpointMissileHeavy", position);
            var gun = entities.SpawnAttachedTo(weapon, position);
            var ammo = entities.GetComponent<BallisticAmmoProviderComponent>(gun);
            var uid = entities.SpawnAttachedTo("AmmoLoader", map.GridCoords);
            var storage = entities.GetComponent<AmmoLoaderComponent>(uid);
            Entity<AmmoLoaderComponent> loader = (uid, storage);
            entities.System<SharedDeviceLinkSystem>().SaveLinks(null, uid, gun, [("AmmoLoaderLoad", "SpaceArtilleryLoad")]);
            var system = entities.System<AmmoLoaderSystem>();
            var containers = entities.System<SharedContainerSystem>();
            EntityUid Store(string prototype)
            {
                var item = entities.SpawnAttachedTo(prototype, map.GridCoords);
                Assert.That(containers.Insert(item, storage.Container), Is.True);
                return item;
            }

            var loaded = new EntityUid[capacity];
            for (var i = 0; i < capacity; i++)
            {
                loaded[i] = Store(round);
                Assert.That(system.TryLoadAmmoToTurret(loader, gun, round), Is.True);
                Assert.That(ammo.Count, Is.EqualTo(i + 1));
            }

            var spare = Store(round);
            var other = Store(replacement);
            Assert.That(system.TryLoadAmmoToTurret(loader, gun, round), Is.False);
            Assert.That(ammo.Entities, Is.EqualTo(loaded));

            storage.MaxCapacity = capacity + 1; // One space short of accepting the whole salvo.
            Assert.That(system.TryLoadAmmoToTurret(loader, gun, replacement), Is.False);
            Assert.That(system.TryUnloadTurretToLoader(loader, gun), Is.False);
            Assert.That(ammo.Entities, Is.EqualTo(loaded));
            Assert.That(ammo.Container.ContainedEntities, Is.EquivalentTo(loaded));
            Assert.That(storage.Container.ContainedEntities, Is.EquivalentTo(new[] { spare, other }));

            storage.MaxCapacity++;
            // The replacement is already in storage. Veto only its subsequent insertion.
            entities.AddComponent<FoldableComponent>(other);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Assert.That(system.TryLoadAmmoToTurret(loader, gun, replacement), Is.False);
                Assert.That(ammo.Entities, Is.EqualTo(loaded));
                Assert.That(ammo.Container.ContainedEntities, Is.EquivalentTo(loaded));
                Assert.That(storage.Container.ContainedEntities, Is.EqualTo(new[] { spare, other }));
                Assert.That(entities.System<SharedUserInterfaceSystem>().TryGetUiState<AmmoLoaderBoundUserInterfaceState>(
                    uid, AmmoLoaderUiKey.Key, out var state), Is.True);
                Assert.That(state!.CurrentCount, Is.EqualTo(2));
                Assert.That(state.LinkedTurrets.Single().AmmoCount, Is.EqualTo(capacity));
                Assert.That(state.LinkedTurrets.Single().LoadedAmmoPrototype?.Id, Is.EqualTo(round));
            }
            entities.RemoveComponent<FoldableComponent>(other);
            Assert.That(system.TryLoadAmmoToTurret(loader, gun, replacement), Is.True);
            Assert.That(ammo.Entities, Is.EqualTo(new[] { other }));
            Assert.That(storage.Container.ContainedEntities, Is.EquivalentTo(loaded.Append(spare)));
            Assert.That(system.TryUnloadTurretToLoader(loader, gun), Is.True);
            Assert.That(ammo.Count, Is.Zero);
            Assert.That(storage.Container.ContainedEntities, Is.EquivalentTo(loaded.Append(spare).Append(other)));
        });

        await pair.CleanReturnAsync();
    }

    [TestCase("WeaponTurretASM220", "Asm220TorpedoHE")]
    [TestCase("WeaponTurretVanyk", "VanykMagazine")]
    public async Task BulkLoadPublishesFinalTurretState(string weapon, string round)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            e.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            var position = new EntityCoordinates(map.Grid, 1.5f, 0.5f);
            e.SpawnAttachedTo("HardpointMissileHeavy", position);
            var gun = e.SpawnAttachedTo(weapon, position);
            if (weapon == "WeaponTurretVanyk")
            {
                var slot = e.GetComponent<ItemSlotsComponent>(gun).Slots["gun_magazine"];
                Assert.That(e.System<ItemSlotsSystem>().TryEject(gun, slot, null, out _, excludeUserAudio: true), Is.True);
            }

            var uid = e.SpawnAttachedTo("AmmoLoader", map.GridCoords);
            var storage = e.GetComponent<AmmoLoaderComponent>(uid);
            e.System<SharedDeviceLinkSystem>().SaveLinks(null, uid, gun, [("AmmoLoaderLoad", "SpaceArtilleryLoad")]);
            var ammo = e.SpawnAttachedTo(round, map.GridCoords);
            var expected = weapon == "WeaponTurretVanyk"
                ? e.GetComponent<BallisticAmmoProviderComponent>(ammo).Count
                : 1;
            Assert.That(expected, Is.Positive);
            Assert.That(e.System<SharedContainerSystem>().Insert(ammo, storage.Container), Is.True);
            var system = e.System<AmmoLoaderSystem>();
            Assert.That(system.TryTransferAmmoTo((uid, storage), gun), Is.True);
            Assert.That(system.TryGetTurretAmmoState(gun, out var next, out var count, out _, out _), Is.True);
            Assert.That(count, Is.EqualTo(expected));
            Assert.That(next?.Id, Is.EqualTo(round));
            Assert.That(e.System<SharedUserInterfaceSystem>().TryGetUiState<AmmoLoaderBoundUserInterfaceState>(
                uid, AmmoLoaderUiKey.Key, out var state), Is.True);
            Assert.That(state!.CurrentCount, Is.Zero);
            Assert.That(state.LinkedTurrets.Single().AmmoCount, Is.EqualTo(expected));
            Assert.That(state.LinkedTurrets.Single().LoadedAmmoPrototype?.Id, Is.EqualTo(round));
            Assert.That(system.TryTransferAmmoTo((uid, storage), gun), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RejectedMagazineKeepsBothItemsAndAllowsRetry()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            e.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            var position = new EntityCoordinates(map.Grid, 1.5f, 0.5f);
            e.SpawnAttachedTo("HardpointMissileHeavy", position);
            var gun = e.SpawnAttachedTo("WeaponTurretVanyk", position);
            var slot = e.GetComponent<ItemSlotsComponent>(gun).Slots["gun_magazine"];
            var original = slot.Item!.Value;
            var uid = e.SpawnAttachedTo("AmmoLoader", map.GridCoords);
            var storage = e.GetComponent<AmmoLoaderComponent>(uid);
            Entity<AmmoLoaderComponent> loader = (uid, storage);
            e.System<SharedDeviceLinkSystem>().SaveLinks(null, uid, gun, [("AmmoLoaderLoad", "SpaceArtilleryLoad")]);
            var system = e.System<AmmoLoaderSystem>();
            var other = e.SpawnAttachedTo("VanykMagazine", map.GridCoords);
            storage.MaxCapacity = e.GetComponent<BallisticAmmoProviderComponent>(other).Count;
            Assert.That(e.System<SharedContainerSystem>().Insert(other, storage.Container), Is.True);
            e.AddComponent<FoldableComponent>(other);
            Assert.That(system.TryLoadAmmoToTurret(loader, gun, "VanykMagazine"), Is.False);
            Assert.That(slot.Item, Is.EqualTo(original));
            Assert.That(storage.Container.ContainedEntities, Is.EqualTo(new[] { other }));
            e.RemoveComponent<FoldableComponent>(other);
            Assert.That(system.TryLoadAmmoToTurret(loader, gun, "VanykMagazine"), Is.True);
            Assert.That(slot.Item, Is.EqualTo(other));
            Assert.That(storage.Container.ContainedEntities, Is.EqualTo(new[] { original }));
            Assert.That(system.TryUnloadTurretToLoader(loader, gun), Is.False);
            Assert.That(slot.Item, Is.EqualTo(other));
            Assert.That(storage.Container.ContainedEntities, Is.EqualTo(new[] { original }));

            // Neither the full loader nor the slot can accept the ejected magazine.
            e.AddComponent<FoldableComponent>(other);
            Assert.That(system.TryUnloadTurretToLoader(loader, gun), Is.False);
            Assert.That(e.EntityExists(other), Is.True);
            Assert.That(e.IsQueuedForDeletion(other), Is.False);
            Assert.That(e.GetComponent<TransformComponent>(other).GridUid, Is.EqualTo(map.Grid.Owner));
            Assert.That(slot.Item, Is.Null);
            Assert.That(storage.Container.ContainedEntities, Is.EqualTo(new[] { original }));
        });
        await pair.CleanReturnAsync();
    }
}
