using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Lobby;
using Content.Client.Lobby.UI.Loadouts;
using SlotPickerRequest = Content.Client.Lobby.UI.HumanoidProfileEditor.SlotPickerRequest;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Inventory;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using NUnit.Framework;
using Robust.Shared.IoC;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;
using YamlDotNet.RepresentationModel;

namespace Content.Tests.Client;

[TestFixture]
public sealed class PersonalLoadoutCatalogueTests : ContentUnitTest
{
    private IPrototypeManager _prototypes = default!;
    private LoadoutPrototype[] _items = default!;
    private LoadoutGroupPrototype[] _groups = default!;

    [OneTimeSetUp]
    public void ReadEquipment()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "Resources", "Prototypes")))
            root = root.Parent;
        Assert.That(root, Is.Not.Null);
        IoCManager.Resolve<ISerializationManager>().Initialize();
        _prototypes = IoCManager.Resolve<IPrototypeManager>();
        _prototypes.Initialize();
        foreach (var path in new[]
                 {
                     "_DL/EinsteinCatalogue/loadouts.yml", "_DL/EinsteinCatalogue/groups.yml",
                     "_DL/EinsteinCatalogue/portable_jukebox.yml", "_DeepLagoon/Loadouts/groups.yml",
                     "_DeepLagoon/Loadouts/underwear.yml",
                 })
        {
            using var reader = File.OpenText(Path.Combine(root!.FullName, "Resources", "Prototypes", path));
            _prototypes.LoadFromStream(reader);
        }
        // The private loadout is defined alongside entities whose parents are outside this fixture.
        using (var reader = File.OpenText(Path.Combine(root!.FullName, "Resources", "Prototypes",
                   "_DeepLagoon/Loadouts/crimson_sun.yml")))
        {
            var yaml = new YamlStream();
            yaml.Load(reader);
            var definitions = (YamlSequenceNode) yaml.Documents[0].RootNode;
            var loadouts = definitions.Children.Cast<YamlMappingNode>()
                .Where(node => node["type"].ToString() is "loadout" or "loadoutGroup");
            using var output = new StringWriter();
            new YamlStream(new YamlDocument(new YamlSequenceNode(loadouts))).Save(output, false);
            _prototypes.LoadString(output.ToString());
        }

        _prototypes.LoadFromStream(new StringReader("""
            - type: roleLoadout
              id: TestPricedRole
              groups: [TestPricedGroup, TestLastGroup]
            - type: loadoutGroup
              id: TestLastGroup
              name: test-last-group
              loadouts: [TestThird]
            - type: loadoutGroup
              id: TestPricedGroup
              name: test-priced-group
              maxLimit: 2
              loadouts: [TestFirst, TestSecond, TestThird]
            - type: loadout
              id: TestFirst
              price: 250
            - type: loadout
              id: TestSecond
              price: 550
            - type: loadout
              id: TestThird
              price: 1200
            """));
        _prototypes.ResolveResults();
        _items = _prototypes.EnumeratePrototypes<LoadoutPrototype>().Where(item => item.PersonalItems.Count > 0).ToArray();
        _groups = _prototypes.Index<RoleLoadoutPrototype>(PersonalLoadoutSystem.Role).Groups
            .Select(id => _prototypes.Index(id)).ToArray();
        Assert.That(_items, Is.Not.Empty);
    }

    [Test]
    public void DollAndHandsBudgetFollowsRoleOrderAndRestoresAfterTransfer()
    {
        var role = new RoleLoadout("TestPricedRole");
        role.SelectedLoadouts["TestLastGroup"] = [new() { Prototype = "TestThird" }];
        role.SelectedLoadouts["TestPricedGroup"] = [new() { Prototype = "TestFirst" }, new() { Prototype = "TestSecond" }];
        var system = new PersonalLoadoutSystem();
        string[] Preview(long balance) => LobbyUIController.AffordableJobItems(role, balance, _prototypes, system)
            .Select(choice => choice.Item.ID).ToArray();

        Assert.That(Preview(1200), Is.EqualTo(new[] { "TestFirst", "TestSecond" }));
        Assert.That(Preview(250), Is.EqualTo(new[] { "TestFirst" }));
        Assert.That(Preview(0), Is.Empty);
        Assert.That(Preview(2000), Is.EqualTo(new[] { "TestFirst", "TestSecond", "TestThird" }));
    }

    [Test]
    public void AffordabilityMatchesTrialSelectionForFullAndPartiallyFilledGroups()
    {
        var role = new RoleLoadout(PersonalLoadoutSystem.Role);
        var index = new Dictionary<string, LoadoutGroupPrototype>();
        foreach (var group in _groups)
        {
            role.SelectedLoadouts[group.ID] = new List<Loadout>();
            foreach (var id in group.Loadouts)
                index.TryAdd(id.Id, group);
        }
        foreach (var group in _groups.Where(g => g.MaxLimit > 0 && g.Loadouts.Count > g.MaxLimit)
                     .OrderByDescending(g => g.Loadouts.Any(id => _prototypes.Index(id).PersonalCost > 0)).Take(4))
            role.AddLoadout(group.ID, group.Loadouts[0], _prototypes);
        var points = role.SelectedLoadouts.Values.SelectMany(items => items).Sum(item => _prototypes.Index(item.Prototype).PersonalCost);

        bool Trial(LoadoutPrototype item)
        {
            var candidate = role.Clone();
            var group = _groups.FirstOrDefault(g => g.Loadouts.Any(id => id.Id == item.ID));
            if (group == null)
                return false;
            if (!candidate.SelectedLoadouts.Values.SelectMany(items => items).Any(choice => choice.Prototype.Id == item.ID))
                candidate.AddLoadout(group.ID, item.ID, _prototypes);
            return candidate.SelectedLoadouts.Values.SelectMany(items => items)
                .Sum(choice => _prototypes.Index(choice.Prototype).PersonalCost) <= points;
        }

        bool[] Indexed()
        {
            var budget = new PersonalLoadoutEditor.PersonalBudget(role, index, _prototypes, points);
            return _items.Select(budget.CanAfford).ToArray();
        }

        _ = Trial(_items[0]);
        _ = Indexed();
        var expected = Measure("Trial selection", () => _items.Select(Trial).ToArray());
        var actual = Measure("Indexed selection", Indexed);
        Assert.That(actual, Is.EqualTo(expected));
        TestContext.Out.WriteLine($"{_items.Length} personal prototypes, {_groups.Length} groups, " +
            $"{_items.Sum(item => item.PersonalRequirements.Count)} top-level requirements. Budget calculation only.");
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void JobPriceMatchesAddLoadoutForSelectedAndNewItems(int count)
    {
        var group = _prototypes.Index<LoadoutGroupPrototype>("TestPricedGroup");
        var role = new RoleLoadout("TestJob");
        role.SelectedLoadouts[group.ID] = new List<Loadout>();
        foreach (var id in group.Loadouts.Take(count))
            role.AddLoadout(group.ID, id, _prototypes);

        // Include some unrelated spending. A replacement must refund only the displaced choice.
        long Total(RoleLoadout trial) => 350L + trial.SelectedLoadouts[group.ID]
            .Sum(choice => Math.Max(0, _prototypes.Index(choice.Prototype).Price));
        foreach (var id in group.Loadouts)
        {
            var candidate = role.Clone();
            if (!candidate.SelectedLoadouts[group.ID].Any(choice => choice.Prototype == id))
                candidate.AddLoadout(group.ID, id, _prototypes);
            var projected = PersonalLoadoutEditor.ProjectedJobCost(Total(role), group,
                role.SelectedLoadouts[group.ID], _prototypes.Index(id), _prototypes);
            Assert.That(projected, Is.EqualTo(Total(candidate)));
        }
    }

    [Test]
    public void OnlyUnchangedPersonalSelectionsSkipRowEnumeration()
    {
        var pages = new PersonalLoadoutEditor.EquipmentPages();
        var categories = new TguiData();
        var passes = 0;
        IEnumerable<string> Rows()
        {
            passes++;
            yield return "{}";
        }

        var validated = new RoleLoadout(PersonalLoadoutSystem.Role);
        var selection = new PersonalLoadoutEditor.PersonalPageSelection(validated, null, null, SlotFlags.NONE);
        var first = pages.Build(categories, Rows(), true, selection);
        var second = pages.Build(categories, Rows(), true, selection with { Validated = validated.Clone() });
        Assert.That(second.PatchFrom(first), Is.Null);
        Assert.That(passes, Is.EqualTo(1));
        var changed = validated.Clone();
        changed.Customizations["hat"] = new PersonalLoadoutCustomization { Color = "#123456" };
        pages.Build(categories, Rows(), true, selection with { Validated = changed });
        pages.Build(categories, Rows(), true, selection with { Validated = changed, Draft = validated });
        var filtered = selection with { Validated = changed, Draft = validated, Slot = "head", Flags = SlotFlags.HEAD };
        pages.Build(categories, Rows(), true, filtered);
        Assert.That(passes, Is.EqualTo(4));
        pages.Reset();
        pages.Build(categories, Rows(), true, filtered);
        Assert.That(passes, Is.EqualTo(5));
    }

    private static T Measure<T>(string label, Func<T> work)
    {
        var start = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        var result = work();
        timer.Stop();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        TestContext.Out.WriteLine($"{label}: {timer.Elapsed.TotalMilliseconds:F3} ms, {bytes} B");
        return result;
    }

    [Test]
    public void SelectionBreaksTiesOnlyBetweenEquallyAccessibleVariants()
    {
        var variants = _items.Take(3).ToArray();
        var preferred = variants[2];
        var selected = new HashSet<string> { preferred.ID };
        Assert.That(PersonalLoadoutSystem.CatalogueVariant(variants, selected, _ => true), Is.SameAs(preferred));
        var allowed = variants[0];
        Assert.That(PersonalLoadoutSystem.CatalogueVariant(variants, selected, item => item == allowed), Is.SameAs(allowed));
        selected.Clear();
        var first = variants.OrderBy(item => item.PersonalRequirements.Count).ThenBy(item => item.ID, StringComparer.Ordinal).First();
        Assert.That(PersonalLoadoutSystem.CatalogueVariant(variants, selected, _ => false), Is.SameAs(first));
    }

    [Test]
    public void QuickChoiceIsBoundToOneTargetAndDraft()
    {
        static TguiActionData Read(string json)
        {
            Assert.That(TguiActionData.TryParse(json, out var args), Is.True);
            return args!;
        }

        var open = Read("""{"request":2,"draftId":5,"target":"neck3","hand":"false"}""");
        Assert.That(SlotPickerRequest.Open(open, 4), Is.Null);
        Assert.That(SlotPickerRequest.Open(Read("""{"request":1,"draftId":5,"hand":"true"}"""), 5), Is.Null);
        var slot = SlotPickerRequest.Open(open, 5)!;
        var hand = SlotPickerRequest.Open(Read("""{"request":3,"draftId":5,"target":"right","hand":"true"}"""), 5)!;
        var personal = Read("""{"request":2,"draftId":5,"revision":0,"kind":"personal"}""");
        var job = Read("""{"request":2,"draftId":5,"revision":0,"kind":"job"}""");
        var held = Read("""{"request":3,"draftId":5,"revision":0,"kind":"hand"}""");
        Assert.That(slot.Target, Is.EqualTo("neck3"));
        Assert.That(slot.Accepts(personal, 5), Is.True);
        Assert.That(slot.Accepts(job, 5), Is.True);
        Assert.That(hand.Accepts(held, 5), Is.True);
        Assert.That(hand.Accepts(personal, 5), Is.False);
        Assert.That(hand.Accepts(Read("""{"request":3,"draftId":5,"revision":0,"kind":"job"}"""), 5), Is.False);
        Assert.That(slot.Accepts(Read("""{"request":2,"draftId":5,"revision":0,"kind":"hand"}"""), 5), Is.False);
        Assert.That(slot.Accepts(job, 6), Is.False);
        var refreshed = slot with { Revision = 1 };
        Assert.That(refreshed.Accepts(personal, 5), Is.False);
        Assert.That(refreshed.Accepts(Read("""{"request":2,"draftId":5,"revision":1,"kind":"personal"}"""), 5), Is.True);
    }

    [Test]
    public void QuickChoicePublishesOnlyThePickerOverTheOpenInventory()
    {
        var editor = new TguiData().String("mode", "traits")
            .Array("previewSlots", new[] { new TguiData().String("id", "eyes") })
            .Array("previewHands", Array.Empty<TguiData>());
        var picker = new TguiData().Number("request", 4).Array("personalItems",
            new[] { new TguiData().String("id", "Glasses").String("name", "Очки") });
        var opened = editor.Snapshot();
        opened.Include(new TguiData().Object("quickPicker", picker));
        using var patch = JsonDocument.Parse(opened.PatchFrom(editor)!);
        var added = patch.RootElement.GetProperty("data");
        Assert.That(added.EnumerateObject().Select(field => field.Name), Is.EqualTo(new[] { "quickPicker" }));
        Assert.That(added.GetProperty("quickPicker").GetProperty("personalItems")[0].GetProperty("name").GetString(),
            Is.EqualTo("Очки"));
        using var closed = JsonDocument.Parse(editor.PatchFrom(opened)!);
        Assert.That(closed.RootElement.GetProperty("removedData").EnumerateArray().Select(key => key.GetString()),
            Is.EqualTo(new[] { "quickPicker" }));
    }

    [Test]
    public void SlotPreviewAddsOnlyItsFieldsAndLeavesThePublishedSnapshotIntact()
    {
        var editor = new TguiData().String("mode", "equipment").Number("equipmentItemCount", 100);
        var fields = new TguiData()
            .Array("previewSlots", new[] { new TguiData().String("item", "Берет") })
            .Array("previewHands", Array.Empty<TguiData>());
        var opened = editor.Snapshot();
        opened.Include(fields);
        using var patch = JsonDocument.Parse(opened.PatchFrom(editor)!);
        var added = patch.RootElement.GetProperty("data");
        Assert.That(added.EnumerateObject().Count(), Is.EqualTo(2));
        Assert.That(added.GetProperty("previewSlots")[0].GetProperty("item").GetString(), Is.EqualTo("Берет"));
        Assert.That(added.GetProperty("previewHands").GetArrayLength(), Is.Zero);
        var same = editor.Snapshot();
        same.Include(fields);
        Assert.That(same.PatchFrom(opened), Is.Null);
        using var reset = JsonDocument.Parse(editor.PatchFrom(opened)!);
        Assert.That(reset.RootElement.GetProperty("removedData").EnumerateArray().Select(key => key.GetString()),
            Is.EquivalentTo(new[] { "previewSlots", "previewHands" }));
    }

    [Test]
    public void AClickReplacesOnlyItsPageAndFilteringRemovesStalePages()
    {
        var pages = new PersonalLoadoutEditor.EquipmentPages();
        var categories = new TguiData().Array("equipmentCategories", Array.Empty<TguiData>());
        var rows = _items.Select(item => new TguiData().String("id", item.ID).Number("cost", item.PersonalCost)
            .Bool("selected", false).ToString()).ToArray();
        var baseline = pages.Build(categories, rows, true);
        var index = rows.Length / 2;
        rows[index] = new TguiData().String("id", _items[index].ID).Number("cost", _items[index].PersonalCost)
            .Bool("selected", true).ToString();
        var updated = Measure("Update one page", () => pages.Build(categories, rows, true));
        var patch = updated.PatchFrom(baseline)!;
        using var json = JsonDocument.Parse(patch);
        Assert.That(json.RootElement.GetProperty("data").EnumerateObject().Single().Name,
            Is.EqualTo($"equipmentItems{index / PersonalLoadoutEditor.EquipmentPages.PageSize}"));
        Assert.That(pages.Build(categories, rows, true).PatchFrom(updated), Is.Null);
        var standalone = pages.Build(new TguiData(), rows, false);
        using var complete = JsonDocument.Parse(standalone.ToString());
        Assert.That(complete.RootElement.GetProperty("items").GetArrayLength(), Is.EqualTo(rows.Length));
        var hand = pages.Build(categories, Array.Empty<string>(), true);
        using var removal = JsonDocument.Parse(hand.PatchFrom(updated)!);
        Assert.That(removal.RootElement.GetProperty("data").GetProperty("equipmentItemCount").GetInt32(), Is.Zero);
        Assert.That(removal.RootElement.GetProperty("removedData").GetArrayLength(),
            Is.EqualTo((rows.Length + PersonalLoadoutEditor.EquipmentPages.PageSize - 1) / PersonalLoadoutEditor.EquipmentPages.PageSize));
        Assert.That(pages.Build(categories, rows, true).PatchFrom(updated), Is.Null);
        pages.Reset();
        Assert.That(pages.Build(categories, rows, true).PatchFrom(updated), Is.Null);
        TestContext.Out.WriteLine($"Reduced row model: {updated.ToString().Length} full characters, {patch.Length} patch characters.");
    }

    [Test]
    public void RequirementsDependOnCharacterFieldsButNotSelectedItems()
    {
        var original = HumanoidCharacterProfile.DefaultWithSpecies("Human");
        var equipped = original.WithLoadout(new RoleLoadout(PersonalLoadoutSystem.Role));
        Assert.That(PersonalLoadoutEditor.SamePersonalRequirements(original, equipped), Is.True);
        Assert.That(PersonalLoadoutEditor.SamePersonalRequirements(original, original.WithAge(original.Age + 1)), Is.False);
        Assert.That(PersonalLoadoutEditor.SamePersonalRequirements(original, original.WithCompany("Example")), Is.False);
        Assert.That(PersonalLoadoutEditor.SamePersonalRequirements(original, original.WithSpecies("Moth")), Is.False);
    }
}
