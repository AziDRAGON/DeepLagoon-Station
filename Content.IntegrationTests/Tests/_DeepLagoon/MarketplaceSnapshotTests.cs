using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Economy;
using Content.Server.Database;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Serialization;
using Content.Shared.Movement.Pulling.Components;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class MarketplaceSnapshotTests
{
    [TestCase("ServiceTechFab")]
    [TestCase("GeneratorRTG")]
    public async Task ADraggedMachineSnapshotDoesNotKeepAPhysicalLinkToItsSeller(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var machine = entities.SpawnEntity(prototype, map.GridCoords);
            var seller = entities.SpawnEntity("MobHuman", map.GridCoords);
            var joint = entities.System<SharedJointSystem>().CreateDistanceJoint(machine, seller, id: "pull-joint-market-fixture");
            joint.MaxLength = joint.Length + .15f;
            joint.MinLength = 0f;
            var trade = entities.System<PlayerTradeSystem>();
            var capture = typeof(PlayerTradeSystem).GetMethod("Capture", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var bundle = typeof(PlayerTradeSystem).GetMethod("Bundle", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var snapshot = (TradeItem)capture.Invoke(trade, [machine, (EntityUid[])bundle.Invoke(trade, [machine])!])!;
            Assert.That(snapshot.Snapshot, Does.Not.Contain("pull-joint-market-fixture"));
            Assert.That(entities.System<MapLoaderSystem>().TryLoadEntity(new StringReader(snapshot.Snapshot),
                "cancelled service techfab", out var loaded), Is.True);
            Assert.That(loaded, Is.Not.Null);
            Assert.That(entities.TryGetComponent<JointComponent>(loaded!.Value.Owner, out var joints) && joints.JointCount > 0, Is.False);
            var contained = ((EntityUid[])bundle.Invoke(trade, [machine])!).Length;
            Assert.That(((EntityUid[])bundle.Invoke(trade, [loaded.Value.Owner])!).Length, Is.EqualTo(contained));

            // Recreate the old persisted payload without using the current capture path.
            // It must be readable after an upgrade without changing the saved database record.
            var yaml = new YamlStream(); yaml.Load(new StringReader(snapshot.Snapshot));
            var root = (YamlMappingNode)yaml.Documents[0].RootNode;
            var groups = (YamlSequenceNode)root.Children["entities"];
            foreach (YamlMappingNode group in groups.Children)
            {
                if (group.Children["proto"].ToString() != prototype) continue;
                var item = (YamlMappingNode)((YamlSequenceNode)group.Children["entities"]).Children[0];
                var components = (YamlSequenceNode)item.Children["components"];
                foreach (var existing in new System.Collections.Generic.List<YamlNode>(components.Children))
                    if (existing is YamlMappingNode component && component.Children["type"].ToString() is "Joint" or "Pullable" or "PullMoving")
                        components.Children.Remove(existing);
                var legacy = new YamlStream();
                legacy.Load(new StringReader("""
                    - type: Joint
                      joints:
                        pull-joint-legacy: !type:DistanceJoint
                          minLength: 0.005
                          maxLength: 1.8447689
                          length: 1.6947689
                          id: pull-joint-legacy
                          bodyA: 1
                          bodyB: invalid
                    - type: Pullable
                      puller: invalid
                      pullJointId: pull-joint-legacy
                      prevFixedRotation: true
                    - type: PullMoving
                    """));
                foreach (var component in ((YamlSequenceNode)legacy.Documents[0].RootNode).Children) components.Children.Add(component);
            }
            using var writer = new StringWriter(); yaml.Save(new YamlMappingFix(new Emitter(writer)), false);
            var prepare = typeof(PlayerTradeSystem).GetMethod("PrepareTradeSnapshot", BindingFlags.Static | BindingFlags.NonPublic)!;
            var repaired = (string)prepare.Invoke(null, [writer.ToString()])!;
            Assert.That(repaired, Does.Not.Contain("pull-joint-legacy"));
            Assert.That(repaired, Does.Not.Contain("type: PullMoving"));
            Assert.That(entities.System<MapLoaderSystem>().TryLoadEntity(new StringReader(repaired), "legacy service techfab", out var old), Is.True);
            Assert.That(entities.GetComponent<PullableComponent>(old!.Value.Owner).Puller, Is.Null);
            Assert.That(entities.GetComponent<PhysicsComponent>(old.Value.Owner).FixedRotation, Is.True);
            Assert.That(((EntityUid[])bundle.Invoke(trade, [old.Value.Owner])!).Length, Is.EqualTo(contained));
            // Optional read-only incident fixture; player payloads stay outside the repository.
            if (Environment.GetEnvironmentVariable(prototype == "ServiceTechFab" ? "DL_MARKET_LEGACY_SNAPSHOT" : "DL_MARKET_RTG_LEGACY_SNAPSHOT") is { Length: > 0 } path)
            {
                var saved = (string)prepare.Invoke(null, [File.ReadAllText(path)])!;
                Assert.That(entities.System<MapLoaderSystem>().TryLoadEntity(new StringReader(saved), "saved marketplace item", out var incident,
                    new DeserializationOptions { LogInvalidEntities = false }), Is.True);
                Assert.That(entities.GetComponent<MetaDataComponent>(incident!.Value.Owner).EntityPrototype?.ID, Is.EqualTo(prototype));
                Assert.That(entities.GetComponent<PullableComponent>(incident.Value.Owner).Puller, Is.Null);
                Assert.That(entities.TryGetComponent<JointComponent>(incident.Value.Owner, out var savedJoints) && savedJoints.JointCount > 0, Is.False);
                Assert.That(((EntityUid[])bundle.Invoke(trade, [incident.Value.Owner])!).Length, Is.EqualTo(prototype == "ServiceTechFab" ? 9 : 1));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public void InternalLinksAndUnrelatedItemStateSurviveSnapshotPreparation()
    {
        const string snapshot = """
            entities:
            - proto: Fixture
              entities:
              - uid: 1
                components:
                - type: Joint
                  joints:
                    internal: !type:DistanceJoint
                      bodyA: 1
                      bodyB: 2
                    external: !type:DistanceJoint
                      bodyA: 1
                      bodyB: invalid
                - type: Pullable
                  puller: 2
                  pullJointId: internal
                - type: PullMoving
                - type: Damageable
                  damage: 37
              - uid: 2
                components: []
            """;
        var prepare = typeof(PlayerTradeSystem).GetMethod("PrepareTradeSnapshot", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = (string)prepare.Invoke(null, [snapshot])!;
        Assert.That(result, Does.Contain("internal:").And.Contain("puller: 2").And.Contain("damage: 37").And.Contain("type: PullMoving"));
        Assert.That(result, Does.Not.Contain("external:"));
        Assert.That(prepare.Invoke(null, [result]), Is.EqualTo(result), "Preparation must be idempotent on delivery retries.");
    }
}
