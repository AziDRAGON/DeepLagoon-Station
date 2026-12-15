using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Content.Server._DeepLagoon.ShuttleParking;
using YamlDotNet.RepresentationModel;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ParkingCompensationSnapshotTests
{
    [TestCase("snapshot")]
    [TestCase("model")]
    public void CompensationPreservesPolymorphicEquipmentAndCargo(string kind)
    {
        var owner = Guid.NewGuid(); var identity = Guid.NewGuid(); var shift = Guid.NewGuid();
        var source = Source(owner, identity);
        var saved = new StoredShuttle(identity, "ship", "old captain", 0, 100, source, ParkingStore.Hash(source));
        var backup = new ShuttleBackup(saved.Checksum, owner, identity, "ship", "", 0, 100, "Anaconda", kind);
        var prepared = ParkingSystem.PrepareCompensation(backup,
            kind == "snapshot" ? JsonSerializer.Serialize(saved) : JsonSerializer.Serialize(new { Owner = owner, Identity = identity, Vessel = "Anaconda" }), kind == "model" ? source : null,
            owner, 42, 3, "Independent", "captain", shift).Ship;
        var root = Parse(prepared.Grid);
        var equipment = (YamlMappingNode) root["equipment"];
        Assert.Multiple(() =>
        {
            Assert.That(((YamlMappingNode) equipment["containers"])["board"].Tag.Value, Is.EqualTo("!type:Container"));
            Assert.That(((YamlMappingNode) equipment["containers"])["cell"].Tag.Value, Is.EqualTo("!type:ContainerSlot"));
            Assert.That(equipment["shape"].Tag.Value, Is.EqualTo("!type:PolygonShape"));
            Assert.That(equipment["reagent"].Tag.Value, Is.EqualTo("!type:ReagentData"));
            Assert.That(equipment["amount"].Tag.Value, Is.EqualTo("!type:Int32"));
            Assert.That(equipment["cargo"].ToString(), Is.EqualTo(Parse(source)["equipment"]["cargo"].ToString()));
            Assert.That(prepared.Checksum, Is.EqualTo(ParkingStore.Hash(prepared.Grid)));
            Assert.That(prepared.SavedShift, Is.EqualTo(shift));
            Assert.That(prepared.FreeReturnAt, Is.EqualTo(TimeSpan.Zero));
            Assert.That(ParkingStore.ReadStoredOwnership(prepared), Is.EqualTo((owner, identity)));
        });
    }

    [Test]
    public void CompensationRestoresObsoletePortAndBlueprintWithoutChangingCurrentPartsOrRegistry()
    {
        var owner = Guid.NewGuid(); var identity = Guid.NewGuid(); var old = Guid.NewGuid(); var current = Guid.NewGuid();
        var source = Source(owner, identity) + $$"""

        repairReferences: [{{old}}, {{current}}]
        """;
        var root = Parse(source);
        root.Add("repairLookup", new YamlMappingNode { { old.ToString(), "cargo reference" } });
        root.Add("repeatedBlueprints", new YamlSequenceNode(
            new YamlMappingNode { { "lineage", old.ToString() } },
            new YamlMappingNode { { "lineage", old.ToString() } }));
        var entities = (YamlSequenceNode) ((YamlMappingNode) ((YamlSequenceNode) root["entities"])[0])["entities"];
        var obsolete = new YamlMappingNode { { "type", "ShipRepairOrigin" }, { "identity", old.ToString() } };
        var valid = new YamlMappingNode { { "type", "ShipRepairOrigin" }, { "identity", current.ToString() }, { "generation", "2" } };
        entities.Add(new YamlMappingNode { { "uid", "2" }, { "components", new YamlSequenceNode(obsolete) } });
        entities.Add(new YamlMappingNode { { "uid", "3" }, { "components", new YamlSequenceNode(valid) } });
        var ledger = new Dictionary<Guid, long> { [old] = 1, [current] = 2 };
        Assert.That(ParkingCompensationSnapshot.RestoreObsoleteParts(root, ledger), Is.EqualTo(1));
        var replacement = Guid.Parse(obsolete["identity"].ToString());
        Assert.Multiple(() =>
        {
            Assert.That(replacement, Is.Not.EqualTo(old).And.Not.EqualTo(current).And.Not.EqualTo(Guid.Empty));
            Assert.That(obsolete["generation"].ToString(), Is.EqualTo("0"));
            Assert.That(((YamlSequenceNode) root["repairReferences"])[0].ToString(), Is.EqualTo(replacement.ToString()));
            Assert.That(((YamlMappingNode) root["repairLookup"])[replacement.ToString()].ToString(), Is.EqualTo("cargo reference"));
            Assert.That(((YamlSequenceNode) root["repeatedBlueprints"]).Children
                .Cast<YamlMappingNode>().Select(node => node["lineage"].ToString()), Is.All.EqualTo(replacement.ToString()));
            Assert.That(valid["identity"].ToString(), Is.EqualTo(current.ToString()));
            Assert.That(valid["generation"].ToString(), Is.EqualTo("2"));
            Assert.That(ledger, Has.Count.EqualTo(2));
            Assert.That(ledger[old], Is.EqualTo(1));
            Assert.That(ledger[current], Is.EqualTo(2));
            Assert.That(entities.Children, Has.Count.EqualTo(3));
        });
        Assert.That(ParkingCompensationSnapshot.RestoreObsoleteParts(root, ledger), Is.Zero, "Preparing an already repaired copy is idempotent.");
    }

    private static YamlMappingNode Parse(string source)
    {
        var yaml = new YamlStream(); yaml.Load(new StringReader(source));
        return (YamlMappingNode) yaml.Documents.Single().RootNode;
    }

    private static string Source(Guid owner, Guid identity) => $$"""
        grids: [1]
        entities:
        - proto: ''
          entities:
          - uid: 1
            components:
            - type: ParkingShuttle
              owner: {{owner}}
              identity: {{identity}}
        equipment:
          containers:
            board: !type:Container {ents: [2, 3]}
            cell: !type:ContainerSlot {ent: 4}
          shape: !type:PolygonShape {vertices: ['0,0', '1,0', '0,1']}
          reagent: !type:ReagentData {value: cargo}
          amount: !type:Int32 7
          cargo: {name: 'ценный груз', entities: [2, 3, 4], quantity: 17}
        """;
}
