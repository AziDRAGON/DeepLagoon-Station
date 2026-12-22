using System.IO;
using System.Linq;
using Content.Server.Station.Systems;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Station;
using Moq;
using NUnit.Framework;
using Robust.Shared.Prototypes;
using Robust.Shared.IoC;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Utility;
using YamlDotNet.RepresentationModel;

namespace Content.Tests._DeepLagoon;

[TestFixture]
public sealed class StartingLoadoutInstallationTests : ContentUnitTest
{
    [OneTimeSetUp]
    public void InitializeSerialization() => IoCManager.Resolve<ISerializationManager>().Initialize();

    [TestCase("ContractorCartridge", 4)]
    [TestCase("ContractorImplanter", 5)]
    public void OnlySingleItemsFromTheInstallationGroupsAreEligible(string groupId, int count)
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "Resources", "Prototypes")))
            root = root.Parent;
        Assert.That(root, Is.Not.Null);

        YamlSequenceNode Read(string file)
        {
            var yaml = new YamlStream();
            using var reader = File.OpenText(Path.Combine(root!.FullName, "Resources", "Prototypes", "_NF", "Loadouts", file));
            yaml.Load(reader);
            return (YamlSequenceNode) yaml.Documents[0].RootNode;
        }

        var group = Read("contractor_loadout_groups.yml").Children.OfType<YamlMappingNode>()
            .Single(node => node.GetNode("id").AsString() == groupId);
        var choices = ((YamlSequenceNode) group.GetNode("loadouts")).Children.Select(node => node.AsString()).ToHashSet();
        Assert.That(choices, Has.Count.EqualTo(count));
        var serializer = IoCManager.Resolve<ISerializationManager>();
        foreach (var file in new[] { "cartridge", "implanter", "tools" })
        {
            foreach (var node in Read($"Jobs/Contractor/{file}.yml").Children.OfType<YamlMappingNode>())
            {
                var id = node.GetNode("id").AsString();
                if (!choices.Remove(id) && id != "ContractorBible")
                    continue;
                var item = serializer.Read<LoadoutPrototype>(new MappingDataNode(node));
                var storage = SharedStationSpawningSystem.GetStartingGearStorageItems(item).Single();
                Assert.That(storage.InstallOnSpawn, Is.False, "Preview and generic starting gear must not install anything.");
                Assert.That(storage.Key, Is.EqualTo($"loadout/{id}/0/{storage.Prototype.Id}"));

                var registry = new Mock<IPrototypeManager>();
                var selection = new Loadout { Prototype = id };
                registry.Setup(manager => manager.TryIndex(selection.Prototype, out item)).Returns(true);
                var saved = new RoleLoadout("JobContractor");
                saved.SelectedLoadouts[groupId] = [selection, selection];
                saved.BackpackLayout[storage.Key!] = new(false, 2, 1, 0);
                var copy = saved.Clone();
                var plan = StationSpawningSystem.PrepareInstallations(copy, registry.Object);
                var single = id != "ContractorBible";
                Assert.That(plan.Contains(selection.Prototype), Is.EqualTo(single), id);
                Assert.That(copy.SelectedLoadouts[groupId], Has.Count.EqualTo(single ? 1 : 2), id);
                Assert.That(saved.SelectedLoadouts[groupId], Has.Count.EqualTo(2), id);

                copy.BackpackLayout[storage.Key!] = new(true, 0, 0, 0);
                Assert.That(StationSpawningSystem.PrepareInstallations(copy, registry.Object), Is.Empty);
                Assert.That(copy.SelectedLoadouts[groupId], Has.Count.EqualTo(single ? 0 : 2), id);
                Assert.That(saved.BackpackLayout[storage.Key!].Removed, Is.False);
                var other = new RoleLoadout("JobContractor");
                other.SelectedLoadouts["ContractorUtility"] = [selection];
                Assert.That(StationSpawningSystem.PrepareInstallations(other, registry.Object), Is.Empty, id);
            }
        }
        Assert.That(choices, Is.Empty);
    }
}
