#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Content.Client.Lobby;
using Content.Client.Lobby.UI;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.CCVar;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Station;
using Content.Shared.Storage;
using Robust.Client.UserInterface;
using Robust.Shared.Asynchronous;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class BackpackCatalogTests
{
    [Test]
    public async Task MedkitItemReturnsWhenOnlyItsSecondCellIsOccupied()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var spawning = entities.System<SharedStationSpawningSystem>();
            var bag = pair.Server.ResolveDependency<IPrototypeManager>().Index<LoadoutPrototype>("MercenaryClothingBackpackMercenary");
            const string dressing = "kit/contents/Brutepack/0";
            foreach (var penY in new[] { 0, 1, 2 })
            {
                var mob = entities.SpawnAtPosition("MobHuman", map.GridCoords);
                spawning.EquipStartingGear(mob, bag);
                var contents = new StartingContainerContents();
                var layout = new Dictionary<string, BackpackItemPlacement>
                {
                    ["pen"] = new(false, 0, penY, 0),
                    [dressing] = new(false, 0, 0, 0),
                };
                spawning.FinishStartingGearStorage(mob,
                    [new("back", "Pen", null, "pen"), new("back", "MedkitFilled", null, "kit")], layout, contents);
                var root = entities.GetComponent<StorageComponent>(contents.Containers[""]);
                var kit = entities.GetComponent<StorageComponent>(contents.Containers["kit"]);
                var pack = contents.Items[dressing].Entity;
                var pen = contents.Items["pen"].Entity;
                Assert.That(root.StoredItems[pen].Position.Y, Is.EqualTo(penY));
                Assert.That(kit.StoredItems.ContainsKey(pack), Is.EqualTo(penY < 2), $"pen y = {penY}");
                Assert.That(root.StoredItems.ContainsKey(pack), Is.EqualTo(penY == 2));
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("move")]
    [TestCase("remove")]
    [TestCase("occupied")]
    [TestCase("root")]
    [TestCase("reselect")]
    [TestCase("parent")]
    public async Task RemovedPillCanBeRepackedOnceAfterReload(string scenario)
    {
        var removeRecipient = scenario is "remove" or "occupied";
        const string medkit = "personal/DLEELoadoutMedkitFilled/0/MedkitFilled";
        const string iron = medkit + "/contents/PillCanisterIron/0";
        const string copper = medkit + "/contents/PillCanisterCopper/0";
        const string pill = iron + "/contents/PillIron/0";
        const string second = iron + "/contents/PillIron/1";
        const string pen = "personal/DLEELoadoutPen/0/Pen";
        int originalX = 0, originalY = 0, rootX = 0, rootY = 0;
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        await pair.Server.WaitPost(() => pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(CCVars.PersonalLoadoutsEnabled, true));
        await pair.RunTicksSync(5);
        var map = await pair.CreateTestMap();
        HumanoidCharacterProfile profile = default!;
        HumanoidProfileEditor editor = default!;
        bool Act(string action, string key, int x = 0, int y = 0) =>
            editor.HandleTguiProfileAction("equipment/backpack-" + action, JsonSerializer.Serialize(new { key, x, y, rotation = 0 }));

        (int Personal, int? Job, string? Cost) Budget()
        {
            using var document = JsonDocument.Parse(editor.CreateTguiProfileState("equipment").ToString());
            var equipment = document.RootElement.GetProperty("equipment");
            return (equipment.GetProperty("points").GetInt32(),
                equipment.TryGetProperty("jobPoints", out var points) ? points.GetInt32() : null,
                equipment.GetProperty("cost").GetString());
        }

        JsonElement State()
        {
            using var document = JsonDocument.Parse(editor.CreateTguiProfileState("equipment").ToString());
            return document.RootElement.GetProperty("backpack").Clone();
        }

        JsonElement Packed(string key)
        {
            var entry = State().GetProperty("items").EnumerateArray().Single(item => item.GetProperty("key").GetString() == key);
            Assert.That(entry.GetProperty("overflow").GetBoolean(), Is.False, key);
            return entry;
        }

        void Open(HumanoidCharacterProfile selected)
        {
            editor.SetProfile(selected, editor.CharacterSlot);
            using var state = JsonDocument.Parse(editor.CreateTguiProfileState("equipment").ToString());
            var tab = state.RootElement.GetProperty("tabs").EnumerateArray()
                .Single(item => item.GetProperty("mode").GetString() == "equipment").GetProperty("id").GetInt32();
            Assert.That(editor.HandleTguiProfileAction("select-tab", JsonSerializer.Serialize(new { value = tab })), Is.True);
            Assert.That(editor.HandleTguiProfileAction("equipment/job", """{"value":"Contractor"}"""), Is.True);
            Assert.That(Act("open", ""), Is.True);
            _ = State();
        }

        (int Personal, int? Job, string? Cost) budget = default;
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            var lobby = ui.GetUIController<LobbyUIController>();
            lobby.OpenCharacterEditor();
            editor = (HumanoidProfileEditor)typeof(LobbyUIController).GetField("_profileEditor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lobby)!;
            var role = new RoleLoadout("JobContractor");
            role.SelectedLoadouts["MercenaryBackpack"] = [new() { Prototype = "MercenaryClothingBackpackMercenary" }];
            var empty = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role);
            Open(empty);
            var initial = Budget();
            Assert.That(Act("add", pill), Is.False);
            Assert.That(editor.HandleTguiProfileAction("equipment/select", """{"id":"DLEELoadoutMedkitFilled"}"""), Is.True);
            budget = Budget();
            Assert.That(budget, Is.EqualTo((initial.Personal - 2, initial.Job, initial.Cost)));
            Assert.That(Act("container", iron), Is.True);
            Assert.That(State().GetProperty("items").GetArrayLength(), Is.EqualTo(5));
            var initialPill = Packed(pill);
            originalX = initialPill.GetProperty("x").GetInt32();
            originalY = initialPill.GetProperty("y").GetInt32();
            Assert.That(Act("remove", pill), Is.True);
            var removed = State();
            Assert.That(removed.GetProperty("items").GetArrayLength(), Is.EqualTo(4));
            Assert.That(Act("remove", pill), Is.False);
            Assert.That(Budget(), Is.EqualTo(budget));
            profile = editor.Profile!.Clone();
            Open(empty);
            Assert.That(Act("add", pill), Is.False);
        });

        HumanoidCharacterProfile SaveAndReload()
        {
            var user = pair.Player!.UserId;
            var prefs = pair.Server.ResolveDependency<IServerPreferencesManager>();
            var slot = prefs.GetPreferences(user).SelectedCharacterIndex;
            var tasks = pair.Server.ResolveDependency<ITaskManager>();
            var save = prefs.SetProfile(user, slot, profile, authoritative: false);
            tasks.BlockWaitOnTask(save);
            save.GetAwaiter().GetResult();
            var read = pair.Server.ResolveDependency<IServerDbManager>().GetPlayerPreferencesAsync(user, default);
            tasks.BlockWaitOnTask(read);
            return (HumanoidCharacterProfile)read.GetAwaiter().GetResult()!.Characters[slot];
        }

        await pair.Server.WaitAssertion(() => { profile = SaveAndReload(); });
        await pair.Client.WaitAssertion(() =>
        {
            Open(profile);
            Assert.That(Act("container", copper), Is.True);
            var target = State();
            var options = target.GetProperty("catalog").EnumerateArray().Where(item => item.GetProperty("key").GetString() == pill).ToArray();
            Assert.That(options, Has.Length.EqualTo(1), "The removed pill must be available exactly once after saving and reopening.");
            var option = options[0];
            Assert.That(option.GetProperty("canSelect").GetBoolean(), Is.True);
            Assert.That(option.GetProperty("cost").GetInt32(), Is.Zero);
            var first = target.GetProperty("items")[0];
            var x = first.GetProperty("x").GetInt32();
            var y = first.GetProperty("y").GetInt32();
            Assert.That(Act("add", pill, x, y), Is.False);
            Assert.That(Act("add", pill, x, 1 - y), Is.True);
            Assert.That(State().GetProperty("items").GetArrayLength(), Is.EqualTo(6));
            Assert.That(Act("add", pill, x, 1 - y), Is.False);
            if (scenario == "occupied")
            {
                Assert.That(Act("container", iron), Is.True);
                _ = State();
                Assert.That(Act("move", second, originalX, originalY), Is.True);
                _ = Packed(second);
            }

            if (removeRecipient)
            {
                Assert.That(Act("container", medkit), Is.True);
                _ = Packed(copper);
                Assert.That(Act("remove", copper), Is.True);
                _ = State();
                Assert.That(Act("container", iron), Is.True);
                var restored = State();
                Assert.That(restored.GetProperty("items").EnumerateArray()
                    .Count(item => item.GetProperty("key").GetString() == pill), Is.EqualTo(1));
                Assert.That(restored.GetProperty("catalog").EnumerateArray()
                    .Any(item => item.GetProperty("key").GetString() == pill), Is.False);
                Assert.That(restored.GetProperty("items").GetArrayLength(), Is.EqualTo(5));
                _ = Packed(pill);
                if (scenario == "occupied")
                {
                    Assert.That(Packed(second).GetProperty("x").GetInt32(), Is.EqualTo(originalX));
                    Assert.That(Packed(second).GetProperty("y").GetInt32(), Is.EqualTo(originalY));
                }
            }

            if (scenario == "parent")
            {
                const string dressing = medkit + "/contents/Brutepack/0";
                Assert.That(Act("container", medkit), Is.True);
                var free = Packed(dressing);
                Assert.That(Act("remove", dressing), Is.True);
                _ = State();
                Assert.That(Act("add", pen, free.GetProperty("x").GetInt32(), free.GetProperty("y").GetInt32()), Is.True);
                _ = Packed(pen);
                Assert.That(Act("container", ""), Is.True);
                _ = Packed(medkit);
                Assert.That(Act("remove", medkit), Is.True);
                _ = Packed(pen);
                Assert.That(Act("add", pill), Is.False);
                Assert.That(State().GetProperty("catalog").EnumerateArray()
                    .Any(item => item.GetProperty("key").GetString() == pill), Is.False);
            }

            if (scenario is "root" or "reselect")
            {
                Assert.That(Act("container", ""), Is.True);
                var grid = State().GetProperty("grid").EnumerateArray().Last();
                rootX = grid.GetProperty("right").GetInt32();
                rootY = grid.GetProperty("top").GetInt32();
                Assert.That(Act("move", pill, rootX, rootY), Is.True);
                _ = Packed(pill);
                Assert.That(Act("remove", pill), Is.True);
                Assert.That(State().GetProperty("catalog").EnumerateArray()
                    .Count(item => item.GetProperty("key").GetString() == pill), Is.EqualTo(1));
                Assert.That(Act("add", pill, rootX, rootY), Is.True);
                _ = Packed(pill);
                Assert.That(Act("add", pill, rootX, rootY), Is.False);
                if (scenario == "reselect")
                {
                    Assert.That(Act("remove", medkit), Is.True);
                    _ = State();
                    Assert.That(Act("add", pill), Is.False);
                    Assert.That(Act("add", pen, rootX, rootY), Is.True);
                    _ = Packed(pen);
                    Assert.That(editor.HandleTguiProfileAction("equipment/select", """{"id":"DLEELoadoutMedkitFilled"}"""), Is.True);
                    _ = Packed(pen);
                    Assert.That(Act("container", iron), Is.True);
                    _ = Packed(pill);
                }
            }
            var expected = budget;
            if (scenario == "parent")
                expected.Personal += 2;
            Assert.That(Budget(), Is.EqualTo(expected));
            profile = editor.Profile!.Clone();
            pair.Client.ResolveDependency<IUserInterfaceManager>().WindowRoot.Children.OfType<CharacterEditorWindow>().Single().CloseConfirmed();
        });
        await pair.Server.WaitAssertion(() =>
        {
            var saved = SaveAndReload();
            var entities = pair.Server.EntMan;
            var mob = entities.SpawnAtPosition("MobHuman", map.GridCoords);
            var spawning = entities.System<SharedStationSpawningSystem>();
            var bag = saved.Loadouts["JobContractor"].SelectedLoadouts["MercenaryBackpack"].Single();
            spawning.EquipStartingGear(mob, pair.Server.ResolveDependency<IPrototypeManager>().Index(bag.Prototype));
            var items = new List<StartingGearStorageItem>();
            entities.System<PersonalLoadoutEquipSystem>().Apply(mob, saved, "Contractor", pair.Player, deferredStorage: items);
            Assert.That(items.Count(item => item.Key == medkit), Is.EqualTo(scenario == "parent" ? 0 : 1));
            var contents = new StartingContainerContents();
            spawning.FinishStartingGearStorage(mob, items, saved.Loadouts["JobContractor"].BackpackLayout, contents, profile: saved);
            StorageComponent Box(string key) => entities.GetComponent<StorageComponent>(contents.Containers[key]);
            if (scenario is "parent" or "reselect")
                Assert.That(Box("").StoredItems.ContainsKey(contents.Items[pen].Entity), Is.True);
            if (scenario == "parent")
            {
                Assert.That(contents.Items.ContainsKey(pill), Is.False);
                Assert.That(contents.Containers.ContainsKey(medkit), Is.False);
                return;
            }

            var inIron = removeRecipient || scenario == "reselect";
            Assert.That(Box(iron).StoredItems, Has.Count.EqualTo(inIron ? 5 : 4));
            if (removeRecipient)
                Assert.That(entities.EntityExists(contents.Containers[copper]), Is.False);
            else
                Assert.That(Box(copper).StoredItems, Has.Count.EqualTo(scenario == "move" ? 6 : 5));
            var destination = inIron ? iron : scenario == "root" ? "" : copper;
            var stored = Box(destination).StoredItems[contents.Items[pill].Entity];
            if (scenario == "root")
            {
                Assert.That(saved.Loadouts["JobContractor"].BackpackLayout[pill].Container, Is.Null);
                Assert.That((stored.Position.X, stored.Position.Y), Is.EqualTo((rootX, rootY)));
            }
            if (scenario == "occupied")
            {
                var other = Box(iron).StoredItems[contents.Items[second].Entity];
                Assert.That((other.Position.X, other.Position.Y), Is.EqualTo((originalX, originalY)));
                Assert.That(stored.Position, Is.Not.EqualTo(other.Position));
            }
            var ironPills = contents.Items.Where(item => item.Key.StartsWith(iron + "/contents/PillIron/", System.StringComparison.Ordinal))
                .Select(item => item.Value.Entity).ToArray();
            Assert.That(ironPills.Distinct().Count(), Is.EqualTo(5));
            foreach (var id in ironPills)
                Assert.That(contents.Containers.Values.Count(uid => entities.TryGetComponent<StorageComponent>(uid, out var box) &&
                    box.StoredItems.ContainsKey(id)), Is.EqualTo(1));
            Assert.That(Box("").StoredItems.ContainsKey(contents.Containers[medkit]), Is.True);
        });
        await pair.CleanReturnAsync();
    }
}
