using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server.Database;
using Content.Server.CartridgeLoader;
using Content.Server.Implants;
using Content.Server.Preferences.Managers;
using Content.Server.Station.Systems;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared._NF.Bank.Components;
using Content.Shared.CartridgeLoader;
using Content.Shared.CCVar;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Implants.Components;
using Content.Shared.Inventory;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Radio.Components;
using Content.Shared.Station;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class LoadoutStorageSpawnTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task RoleStorageArrivesInThePersonalBag(bool originalBackpack, bool removeSurvivalKit)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(CCVars.PersonalLoadoutsEnabled, true);
            var entities = pair.Server.EntMan;
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            var inventory = entities.System<InventorySystem>();
            var spawning = entities.System<StationSpawningSystem>();
            var role = new RoleLoadout("JobMercenary");
            role.SelectedLoadouts["MercenaryEars"] = new() { new() { Prototype = "MercenaryClothingHeadsetAltMercenaryCommon" } };
            role.SelectedLoadouts["MercenaryFace"] = new() { new() { Prototype = "MercenaryClothingMaskGasMercenary" } };
            role.SelectedLoadouts["ContractorEncryptionKey"] = new() { new() { Prototype = "ContractorEncryptionKeyTraffic" } };
            role.SelectedLoadouts["ContractorCartridge"] = new() { new() { Prototype = "ContractorAppraisalCartridge" } };
            role.SelectedLoadouts["MercenaryPistol"] = new() { new() { Prototype = "MercenaryPollockLoadout" } };
            const string personalBag = "DLEELoadoutItemBackpackSatchelLeather";
            var personal = new RoleLoadout(PersonalLoadoutSystem.Role);
            var group = prototypes.Index<RoleLoadoutPrototype>(PersonalLoadoutSystem.Role).Groups
                .First(g => prototypes.Index(g).Loadouts.Any(item => item.Id == personalBag));
            personal.SelectedLoadouts[group] = new() { new() { Prototype = personalBag } };
            if (removeSurvivalKit)
                personal.BackpackLayout[SharedStationSpawningSystem.DefaultSurvivalKit] = new(true, 0, 0, 0);
            var player = pair.Player!;
            var profile = CacheProfile(pair.Server.ResolveDependency<IServerPreferencesManager>(), player,
                HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role).WithLoadout(personal));

            var mob = spawning.SpawnPlayerMob(map.GridCoords, "Mercenary", profile, null, session: player, deferStartingGear: true);
            if (inventory.TryGetSlotEntity(mob, "back", out var fallback))
            {
                Assert.That(inventory.TryUnequip(mob, "back", silent: true, force: true), Is.True);
                entities.DeleteEntity(fallback!.Value);
            }
            if (originalBackpack)
            {
                var oldBag = entities.SpawnEntity("ClothingBackpackMercenary", map.GridCoords);
                Assert.That(inventory.TryEquip(mob, oldBag, "back", silent: true, force: true), Is.True);
                var pen = entities.SpawnEntity("Pen", map.GridCoords);
                Assert.That(entities.System<SharedStorageSystem>().Insert(oldBag, pen, out _, playSound: false), Is.True);
            }

            Assert.That(entities.System<PersonalLoadoutEquipSystem>().Apply(mob, profile, "Mercenary", player), Is.Empty);
            spawning.FinishDeferredStartingGear(mob);
            spawning.FinishDeferredStartingGear(mob);

            Assert.That(inventory.TryGetSlotEntity(mob, "back", out var backpack), Is.True);
            Assert.That(entities.GetComponent<MetaDataComponent>(backpack!.Value).EntityPrototype?.ID, Is.EqualTo("ClothingBackpackSatchelLeather"));
            var contents = entities.GetComponent<StorageComponent>(backpack.Value).Container.ContainedEntities
                .Select(item => entities.GetComponent<MetaDataComponent>(item).EntityPrototype?.ID).ToArray();
            Assert.That(inventory.TryGetSlotEntity(mob, "id", out var pda), Is.True);
            Assert.That(entities.System<CartridgeLoaderSystem>().GetInstalled(pda!.Value)
                .Count(uid => entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "AppraisalCartridge"), Is.EqualTo(1));
            Assert.That(contents, Does.Not.Contain("AppraisalCartridge"));
            var expected = new List<string> { "ClothingMaskGasMercenary", "WeaponPistolPollock" };
            if (originalBackpack)
                expected.Add("Pen");
            if (!removeSurvivalKit)
                expected.Add("BoxSurvivalMonoOxygenExtended");
            Assert.That(contents, Is.SupersetOf(expected));
            Assert.That(contents.Count(id => id == "BoxSurvivalMonoOxygenExtended"), Is.EqualTo(removeSurvivalKit ? 0 : 1));
            Assert.That(contents.Contains("Pen"), Is.EqualTo(originalBackpack));

            Assert.That(inventory.TryGetSlotEntity(mob, "ears", out var headset), Is.True);
            var keys = entities.GetComponent<EncryptionKeyHolderComponent>(headset!.Value).KeyContainer.ContainedEntities
                .Select(item => entities.GetComponent<MetaDataComponent>(item).EntityPrototype?.ID);
            Assert.That(keys.Count(id => id == "EncryptionKeyTraffic"), Is.EqualTo(1));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SavedLayoutIsAppliedInTheModsuitModule(bool invalidPistolPosition)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var inventory = entities.System<InventorySystem>();
            var spawning = entities.System<StationSpawningSystem>();
            var role = new RoleLoadout("JobMercenary");
            role.SelectedLoadouts["MercenaryFace"] = new() { new() { Prototype = "MercenaryClothingMaskGasMercenary" } };
            role.SelectedLoadouts["ContractorCartridge"] = new() { new() { Prototype = "ContractorAppraisalCartridge" } };
            role.SelectedLoadouts["MercenaryPistol"] = new() { new() { Prototype = "MercenaryPollockLoadout" } };
            role.BackpackLayout["loadout/ContractorAppraisalCartridge/0/AppraisalCartridge"] = new(true, 0, 0, 0);
            role.BackpackLayout["loadout/MercenaryClothingMaskGasMercenary/0/ClothingMaskGasMercenary"] = new(false, 4, 2, 90);
            if (invalidPistolPosition)
                role.BackpackLayout["loadout/MercenaryPollockLoadout/0/WeaponPistolPollock"] = new(false, 40, 20, 180);
            var player = pair.Player!;
            var profile = CacheProfile(pair.Server.ResolveDependency<IServerPreferencesManager>(), player,
                HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role));
            var mob = spawning.SpawnPlayerMob(map.GridCoords, "Mercenary", profile, null, session: player, deferStartingGear: true);
            if (inventory.TryGetSlotEntity(mob, "back", out var initialBag))
            {
                Assert.That(inventory.TryUnequip(mob, "back", silent: true, force: true), Is.True);
                entities.DeleteEntity(initialBag!.Value);
            }
            var modsuit = entities.SpawnEntity("ClothingModsuitSecurityPowerCell", map.GridCoords);
            Assert.That(inventory.TryEquip(mob, modsuit, "back", silent: true, force: true), Is.True);
            spawning.FinishDeferredStartingGear(mob);

            Assert.That(inventory.TryGetSlotEntity(mob, "back", out var suit), Is.True);
            Assert.That(entities.HasComponent<StorageComponent>(suit!.Value), Is.False);
            var backpack = spawning.GetBackpackStorage(mob);
            Assert.That(backpack, Is.Not.Null);
            var bag = backpack!.Value;
            Assert.That(entities.GetComponent<MetaDataComponent>(bag.Owner).EntityPrototype?.ID, Is.EqualTo("ModModuleStorage"));
            var contents = bag.Comp.StoredItems.ToDictionary(
                entry => entities.GetComponent<MetaDataComponent>(entry.Key).EntityPrototype!.ID, entry => entry.Value);
            Assert.That(contents.Keys, Does.Contain("BoxSurvivalMonoOxygenExtended"));
            Assert.That(contents.ContainsKey("WeaponPistolPollock"), Is.EqualTo(!invalidPistolPosition));
            Assert.That(contents.Keys, Does.Not.Contain("AppraisalCartridge"));
            Assert.That(inventory.TryGetSlotEntity(mob, "id", out var pda), Is.True);
            Assert.That(entities.System<CartridgeLoaderSystem>().GetInstalled(pda!.Value)
                .Any(uid => entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "AppraisalCartridge"), Is.False);
            if (invalidPistolPosition)
            {
                var pistol = entities.EntityQuery<MetaDataComponent>().Single(meta => meta.EntityPrototype?.ID == "WeaponPistolPollock").Owner;
                Assert.That(entities.System<SharedTransformSystem>().GetMapCoordinates(pistol), Is.EqualTo(entities.System<SharedTransformSystem>().GetMapCoordinates(mob)));
                Assert.That(entities.System<Content.Shared.Hands.EntitySystems.SharedHandsSystem>().EnumerateHeld(mob), Does.Not.Contain(pistol));
            }
            var mask = contents["ClothingMaskGasMercenary"];
            Assert.That(mask.Position, Is.EqualTo(new Robust.Shared.Maths.Vector2i(4, 2)));
            Assert.That(mask.Rotation.Degrees, Is.EqualTo(90).Within(0.01));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SelectedProgramsAndImplantsAreIssuedOnce(bool alreadyInstalled)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var spawning = entities.System<StationSpawningSystem>();
            var cartridges = entities.System<CartridgeLoaderSystem>();
            var role = new RoleLoadout("JobContractor");
            role.SelectedLoadouts["ContractorPDA"] = [new() { Prototype = "ContractorClearNFPDA" }];
            role.SelectedLoadouts["ContractorCartridge"] =
            [
                new() { Prototype = "ContractorNetProbeCartridge" },
                new() { Prototype = "ContractorLogProbeCartridge" },
                new() { Prototype = "ContractorAppraisalCartridge" },
            ];
            role.SelectedLoadouts["ContractorImplanter"] =
            [
                new() { Prototype = "ContractorLightImplanter" },
                new() { Prototype = "ContractorMedicalTrackingImplanter" },
            ];
            // Adding items from the grid records coordinates even when no further edits are made.
            role.BackpackLayout["loadout/ContractorNetProbeCartridge/0/NetProbeCartridge"] = new(false, 0, 0, 0);
            role.BackpackLayout["loadout/ContractorLightImplanter/0/LightImplanter"] = new(false, 2, 0, 0);
            role.BackpackLayout["loadout/ContractorAppraisalCartridge/0/AppraisalCartridge"] = new(true, 0, 0, 0);
            var player = pair.Player!;
            var profile = CacheProfile(pair.Server.ResolveDependency<IServerPreferencesManager>(), player,
                HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role));
            var before = profile.Loadouts["JobContractor"].Clone();
            before.Points = profile.Loadouts["JobContractor"].Points;
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            var amount = before.SelectedLoadouts.Values.SelectMany(items => items)
                .Where(entry => entry.Prototype.Id != "ContractorAppraisalCartridge")
                .Sum(entry => prototypes.Index(entry.Prototype).Price);
            var mob = spawning.SpawnPlayerMob(map.GridCoords, "Contractor", profile, null, session: player, deferStartingGear: true);
            var inventory = entities.System<InventorySystem>();
            Assert.That(inventory.TryGetSlotEntity(mob, "id", out var id), Is.True);
            var pda = id!.Value;
            var loader = entities.GetComponent<CartridgeLoaderComponent>(pda);
            var card = entities.GetComponent<Content.Shared.PDA.PdaComponent>(pda).ContainedId;
            Assert.That(card, Is.Not.Null);
            if (alreadyInstalled)
            {
                Assert.That(cartridges.InstallProgram(pda, "NetProbeCartridge"), Is.True);
                entities.System<Content.Shared.Implants.SharedSubdermalImplantSystem>().AddImplant(mob, "LightImplant");
            }

            spawning.FinishDeferredStartingGear(mob);
            spawning.FinishDeferredStartingGear(mob);
            string Id(EntityUid uid) => entities.GetComponent<MetaDataComponent>(uid).EntityPrototype!.ID;
            var programs = cartridges.GetInstalled(pda).Select(Id).ToArray();
            Assert.That(programs.Count(program => program == "NetProbeCartridge"), Is.EqualTo(1));
            Assert.That(programs.Count(program => program == "LogProbeCartridge"), Is.EqualTo(1));
            Assert.That(programs, Does.Not.Contain("AppraisalCartridge"));
            Assert.That(loader.CartridgeSlot.HasItem, Is.False);
            Assert.That(entities.GetComponent<Content.Shared.PDA.PdaComponent>(pda).ContainedId, Is.EqualTo(card));
            var installed = entities.GetComponent<ImplantedComponent>(mob).ImplantContainer.ContainedEntities;
            Assert.That(installed.Count(uid => Id(uid) == "LightImplant"), Is.EqualTo(1));
            Assert.That(installed.Count(uid => Id(uid) == "MedicalTrackingImplant"), Is.EqualTo(1));
            var bag = spawning.GetBackpackStorage(mob)!.Value.Comp;
            var items = bag.Container.ContainedEntities;
            Assert.That(items.Count(uid => Id(uid) == "NetProbeCartridge"), Is.EqualTo(alreadyInstalled ? 1 : 0));
            Assert.That(items.Select(Id), Does.Not.Contain("LogProbeCartridge"));
            var light = items.Single(uid => Id(uid) == "LightImplanter");
            Assert.That(entities.GetComponent<ImplanterComponent>(light).ImplanterSlot.HasItem, Is.EqualTo(alreadyInstalled));
            Assert.That(entities.GetComponent<ImplanterComponent>(items.Single(uid => Id(uid) == "MedicalTrackingImplanter"))
                .ImplanterSlot.HasItem, Is.False);
            Assert.That(entities.GetComponent<BankAccountComponent>(mob).Balance, Is.EqualTo(profile.BankBalance - amount));
            Assert.That(profile.Loadouts["JobContractor"], Is.EqualTo(before));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RefusedInstallsPreserveTheExactItems()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            EntityUid Spawn(string id) => entities.SpawnAtPosition(id, map.GridCoords);
            var pda = Spawn("MedicalPDA");
            var loader = entities.GetComponent<CartridgeLoaderComponent>(pda);
            var cartridges = entities.System<CartridgeLoaderSystem>();
            var spare = Spawn("MedTekCartridge");
            Assert.That(entities.System<ItemSlotsSystem>().TryInsert(pda, loader.CartridgeSlot, spare, null), Is.True);
            var requested = Spawn("NetProbeCartridge");
            Assert.That(cartridges.TryInstallStartingCartridge(pda, requested), Is.False);
            Assert.That(loader.CartridgeSlot.Item, Is.EqualTo(spare));
            Assert.That(entities.IsQueuedForDeletion(spare), Is.False);
            Assert.That(entities.System<ItemSlotsSystem>().TryEject(pda, loader.CartridgeSlot, null, out _), Is.True);
            loader.DiskSpace = cartridges.GetInstalled(pda).Count;
            Assert.That(cartridges.TryInstallStartingCartridge(pda, requested), Is.False);
            Assert.That(entities.IsQueuedForDeletion(requested), Is.False);
            loader.DiskSpace++;
            Assert.That(cartridges.TryInstallStartingCartridge(pda, requested), Is.True);
            Assert.That(entities.IsQueuedForDeletion(requested), Is.True);
            Assert.That(cartridges.TryInstallStartingCartridge(pda, requested), Is.False);

            var device = Spawn("MimePowersImplanter");
            var slot = entities.GetComponent<ImplanterComponent>(device).ImplanterSlot;
            var implant = slot.Item!.Value;
            var implants = entities.System<ImplanterSystem>();
            Assert.That(implants.TryImplantSelfOnSpawn(pda, device), Is.False);
            Assert.That(slot.Item, Is.EqualTo(implant));
            var mob = Spawn("MobHuman");
            Assert.That(implants.TryImplantSelfOnSpawn(mob, device), Is.True);
            Assert.That(slot.HasItem, Is.False);
            Assert.That(entities.GetComponent<ImplantedComponent>(mob).ImplantContainer.Contains(implant), Is.True);
            Assert.That(entities.GetComponent<SubdermalImplantComponent>(implant).ImplantedEntity, Is.EqualTo(mob));
            Assert.That(implants.TryImplantSelfOnSpawn(mob, device), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("missing")]
    [TestCase("occupied")]
    [TestCase("full")]
    public async Task UnavailablePdaKeepsThePaidCartridge(string reason)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var spawning = entities.System<StationSpawningSystem>();
            var cartridges = entities.System<CartridgeLoaderSystem>();
            var role = new RoleLoadout("JobContractor");
            role.SelectedLoadouts["ContractorPDA"] = [new() { Prototype = "ContractorClearNFPDA" }];
            role.SelectedLoadouts["ContractorCartridge"] = [new() { Prototype = "ContractorNetProbeCartridge" }];
            role.BackpackLayout["loadout/ContractorNetProbeCartridge/0/NetProbeCartridge"] = new(false, 0, 0, 0);
            var player = pair.Player!;
            var profile = CacheProfile(pair.Server.ResolveDependency<IServerPreferencesManager>(), player,
                HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role));
            var mob = spawning.SpawnPlayerMob(map.GridCoords, "Contractor", profile, null, session: player, deferStartingGear: true);
            var inventory = entities.System<InventorySystem>();
            Assert.That(inventory.TryGetSlotEntity(mob, "id", out var id), Is.True);
            var pda = id!.Value;
            var loader = entities.GetComponent<CartridgeLoaderComponent>(pda);
            var programs = cartridges.GetInstalled(pda).ToArray();
            EntityUid? spare = null;
            switch (reason)
            {
                case "missing":
                    Assert.That(inventory.TryUnequip(mob, "id", silent: true, force: true), Is.True);
                    break;
                case "occupied":
                    spare = entities.SpawnAtPosition("NetProbeCartridge", map.GridCoords);
                    // Simulate an existing cartridge that stays in the drive.
                    entities.GetComponent<CartridgeComponent>(spare.Value).AutoInstall = false;
                    Assert.That(entities.System<ItemSlotsSystem>().TryInsert(pda, loader.CartridgeSlot, spare.Value, null), Is.True);
                    break;
                case "full":
                    loader.DiskSpace = programs.Length;
                    break;
            }

            var balance = entities.GetComponent<BankAccountComponent>(mob).Balance;
            Assert.That(balance, Is.EqualTo(profile.BankBalance - 1000));
            spawning.FinishDeferredStartingGear(mob);
            var bag = spawning.GetBackpackStorage(mob)!.Value.Comp;
            EntityUid Find() => bag.Container.ContainedEntities.Single(uid =>
                entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "NetProbeCartridge");
            var kept = Find();
            spawning.FinishDeferredStartingGear(mob);
            Assert.That(Find(), Is.EqualTo(kept));
            Assert.That(bag.StoredItems[kept].Position, Is.EqualTo(new Robust.Shared.Maths.Vector2i(0, 0)));
            Assert.That(entities.IsQueuedForDeletion(kept), Is.False);
            Assert.That(loader.CartridgeSlot.Item, Is.EqualTo(spare));
            if (spare is { } inserted)
                Assert.That(entities.IsQueuedForDeletion(inserted), Is.False);
            Assert.That(cartridges.GetInstalled(pda), Is.EquivalentTo(programs));
            Assert.That(entities.GetComponent<BankAccountComponent>(mob).Balance, Is.EqualTo(balance));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PendingRecoveryKeepsTheReplacementCharged(bool registered)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var spawning = entities.System<StationSpawningSystem>();
            var role = new RoleLoadout("JobContractor");
            role.SelectedLoadouts["ContractorImplanter"] =
            [
                new() { Prototype = "ContractorMedicalTrackingImplanter" },
                new() { Prototype = "ContractorMimePowersImplanter" },
            ];
            var player = pair.Player!;
            var profile = CacheProfile(pair.Server.ResolveDependency<IServerPreferencesManager>(), player,
                HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role));
            var mob = spawning.SpawnPlayerMob(map.GridCoords, "Contractor", profile, null, session: player, deferStartingGear: true);
            var recovery = entities.System<CrashRecoverySystem>();
            var user = player.UserId.UserId;
            if (registered)
                recovery.RegisterBody(mob, user, 123);
            else
            {
                entities.RemoveComponent<RecoveryBodyComponent>(mob);
                var bank = entities.EnsureComponent<Content.Server._NF.Bank.BankCharacterComponent>(mob);
                bank.User = user;
                bank.Profile = 123;
            }

            // Supply a prepared automatic claim for this body and an unrelated claim for another character.
            RecoveryAsset Pending(int slot, string implant) => new(Guid.NewGuid(), 1, user, slot, slot, implant,
                RecoveryLocation.Carried, null, [ImplanterComponent.ImplantSlotId], "");
            var incident = new RecoveryIncident(new(Guid.NewGuid(), "crashed", DateTime.UtcNow),
                [Pending(123, "MimePowersImplant"), Pending(124, "MedicalTrackingImplant")], [], TransactionsOnly: true);
            const BindingFlags helper = BindingFlags.Static | BindingFlags.NonPublic;
            var type = typeof(CrashRecoverySystem);
            var prepared = (Array) type.GetMethod("BuildIncidentBundles", helper)!
                .Invoke(null, new object[] { new RecoveryBoot([incident]), new HashSet<Guid>() })!;
            var bundles = (IList) type.GetField("_bundles", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(recovery)!;
            foreach (var bundle in prepared)
            {
                type.GetMethod("ReleasePreparedPayload", helper)!.Invoke(null, new[] { bundle });
                bundles.Add(bundle);
            }
            spawning.FinishDeferredStartingGear(mob);
            spawning.FinishDeferredStartingGear(mob);
            string Id(EntityUid uid) => entities.GetComponent<MetaDataComponent>(uid).EntityPrototype!.ID;
            var devices = spawning.GetBackpackStorage(mob)!.Value.Comp.Container.ContainedEntities;
            var mime = devices.Single(uid => Id(uid) == "MimePowersImplanter");
            var replacement = entities.GetComponent<ImplanterComponent>(mime).ImplanterSlot.Item;
            Assert.That(replacement, Is.Not.Null);
            Assert.That(Id(replacement!.Value), Is.EqualTo("MimePowersImplant"));
            var installed = entities.GetComponent<ImplantedComponent>(mob).ImplantContainer.ContainedEntities;
            Assert.That(installed.Select(Id), Does.Not.Contain("MimePowersImplant"));
            Assert.That(installed.Select(Id), Does.Contain("MedicalTrackingImplant"));
            var original = entities.SpawnAtPosition("MimePowersImplant", map.GridCoords);
            entities.System<Content.Shared.Implants.SharedSubdermalImplantSystem>()
                .ForceImplant(mob, original, entities.GetComponent<SubdermalImplantComponent>(original));
            Assert.That(installed.Single(uid => Id(uid) == "MimePowersImplant"), Is.EqualTo(original));
            Assert.That(entities.GetComponent<ImplanterComponent>(mime).ImplanterSlot.Item, Is.EqualTo(replacement));
        });
        await pair.CleanReturnAsync();
    }

    private static HumanoidCharacterProfile CacheProfile(IServerPreferencesManager preferences, ICommonSession player,
        HumanoidCharacterProfile profile)
    {
        var prefs = preferences.GetPreferences(player.UserId);
        preferences.SetProfile(player.UserId, prefs.SelectedCharacterIndex,
            profile.WithBankBalance(((HumanoidCharacterProfile)prefs.SelectedCharacter).BankBalance), persist: false).GetAwaiter().GetResult();
        return (HumanoidCharacterProfile)preferences.GetPreferences(player.UserId).SelectedCharacter;
    }
}
