using System.Linq;
using System.Numerics;
using Content.Server.Body.Systems;
using Content.Server.Power.Components;
using Content.Server.Research.Systems;
using Content.Shared._DeepLagoon.Medical;
using Content.Shared._Shitmed.Medical.Surgery;
using Content.Shared._Shitmed.Medical.Surgery.Traumas.Components;
using Content.Shared._Shitmed.Medical.Surgery.Traumas.Systems;
using Content.Shared._Shitmed.Medical.Surgery.Wounds.Components;
using Content.Shared.Body.Part;
using Content.Shared.Buckle;
using Content.Shared.Buckle.Components;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Movement.Components;
using Content.Shared.Standing;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Content.Shared.Tag;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class OperatingTableSurgeryTests
{
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task AutodocChoosesWholeBodyBoneRepairOnlyWithResearch(bool researched, bool hasConsole)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid machine = default, surgeon = default, patient = default, console = default, server = default;
        EntityUid[] bones = [];
        await pair.Server.WaitAssertion(() =>
        {
            var machineCoords = map.GridCoords.Offset(Vector2.UnitX);
            var consoleCoords = map.GridCoords.Offset(Vector2.UnitY);
            var surgeonCoords = machineCoords.Offset(Vector2.UnitY);
            var maps = entities.System<SharedMapSystem>();
            maps.SetTile(map.Grid, map.Grid.Comp, machineCoords, map.Tile.Tile);
            maps.SetTile(map.Grid, map.Grid.Comp, consoleCoords, map.Tile.Tile);
            maps.SetTile(map.Grid, map.Grid.Comp, surgeonCoords, map.Tile.Tile);
            var table = entities.SpawnEntity("OperatingTable", map.GridCoords);
            machine = entities.SpawnEntity("Autodoc", machineCoords);
            surgeon = entities.SpawnEntity("MobHuman", surgeonCoords);
            patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            entities.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
            Assert.That(entities.System<SharedBuckleSystem>().TryBuckle(patient, patient, table), Is.True);

            if (hasConsole)
            {
                console = entities.SpawnEntity("DeepLagoonSurgeryConsole", consoleCoords);
                entities.GetComponent<ApcPowerReceiverComponent>(console).NeedsPower = false;
            }
            server = entities.SpawnEntity("ResearchAndDevelopmentServer", MapCoordinates.Nullspace);

            bones = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Leg)
                .Select(leg => entities.GetComponent<WoundableComponent>(leg.Id).Bone!.ContainedEntities.Single())
                .ToArray();
            Assert.That(bones, Has.Length.EqualTo(2));
            foreach (var bone in bones)
                Assert.That(entities.System<TraumaSystem>().SetBoneIntegrity(bone, 0), Is.True);
        });

        await pair.Server.WaitRunTicks(30);
        await pair.Server.WaitAssertion(() =>
        {
            var research = entities.System<ResearchSystem>();
            if (hasConsole)
                research.RegisterClient(console, server);
            if (researched)
                research.AddTechnology(server, "DeepLagoonAdvancedSurgery");

            var key = DeepLagoonAutodocUiKey.Key;
            var netMachine = entities.GetNetEntity(machine);
            var ui = entities.System<SharedUserInterfaceSystem>();
            entities.EventBus.RaiseLocalEvent(machine,
                new DeepLagoonAutodocRefreshMessage { Actor = surgeon, Entity = netMachine, UiKey = key });
            Assert.That(ui.TryGetUiState<DeepLagoonAutodocUiState>(machine, key, out var state), Is.True);
            Assert.That(state.Ready, Is.True);
            entities.EventBus.RaiseLocalEvent(machine, new DeepLagoonAutodocRunMessage(state.Revision, [], automatic: true)
                { Actor = surgeon, Entity = netMachine, UiKey = key });
            Assert.That(ui.TryGetUiState<DeepLagoonAutodocUiState>(machine, key, out state), Is.True);
            Assert.That(state.Progress, Is.Not.Null);
            var root = researched && hasConsole ? "DLSurgeryMendAllBones" : "DLSurgeryMendBones";
            var operation = entities.System<SharedSurgerySystem>().GetSingleton(root)!.Value;
            Assert.That(state.Progress!.Queue[0], Does.EndWith(entities.GetComponent<MetaDataComponent>(operation).EntityName));
            Assert.That(state.Progress.Duration.TotalSeconds,
                Is.EqualTo((researched && hasConsole ? 1.35 : 1.25) * 0.55).Within(0.01));
            entities.System<TagSystem>().TryAddTag(machine, "InstantDoAfters");
        });

        await pair.Server.WaitRunTicks(420);
        await pair.Server.WaitAssertion(() =>
        {
            foreach (var bone in bones)
            {
                var component = entities.GetComponent<BoneComponent>(bone);
                Assert.That(component.BoneIntegrity, Is.EqualTo(component.IntegrityCap));
            }

            entities.DeleteEntity(server);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task FootRemovalAndReattachmentRefreshMovementAndStanding()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var body = entities.System<BodySystem>();
            var standing = entities.System<StandingStateSystem>();
            var movement = entities.GetComponent<MovementSpeedModifierComponent>(patient);
            var originalSpeed = movement.WalkSpeedModifier;
            var feet = body.GetBodyChildrenOfType(patient, BodyPartType.Foot)
                .Select(foot => (foot.Id, Site: body.GetParentPartAndSlotOrNull(foot.Id).Value)).ToArray();
            Assert.That(feet, Has.Length.EqualTo(2));
            Assert.That(standing.IsDown(patient), Is.False);

            foreach (var (foot, (leg, slot)) in feet)
                Assert.That(body.DetachPart(leg, slot, foot), Is.True);

            Assert.That(movement.WalkSpeedModifier, Is.LessThan(originalSpeed));
            Assert.That(standing.IsDown(patient), Is.True);

            foreach (var (foot, (leg, slot)) in feet)
                Assert.That(body.AttachPart(leg, slot, foot), Is.True);

            Assert.That(movement.WalkSpeedModifier, Is.EqualTo(originalSpeed).Within(0.001f));
            Assert.That(standing.IsDown(patient), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LegReplacementsAndCriticalRecoveryPreserveRestraint(bool selfUnbuckle)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid table = default, machine = default, patient = default, surgeon = default;
        EntityUid[] donors = [];
        EntityUid[] originalLegs = [];

        await pair.Server.WaitAssertion(() =>
        {
            var machineCoords = map.GridCoords.Offset(Vector2.UnitX);
            var surgeonCoords = machineCoords.Offset(Vector2.UnitY);
            var maps = entities.System<SharedMapSystem>();
            maps.SetTile(map.Grid, map.Grid.Comp, machineCoords, map.Tile.Tile);
            maps.SetTile(map.Grid, map.Grid.Comp, surgeonCoords, map.Tile.Tile);
            table = entities.SpawnEntity("OperatingTable", map.GridCoords);
            machine = entities.SpawnEntity("Autodoc", machineCoords);
            patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            surgeon = entities.SpawnEntity("MobHuman", surgeonCoords);
            donors =
            [
                entities.SpawnEntity("SpeedRightLeg", surgeonCoords),
                entities.SpawnEntity("SpeedLeftLeg", surgeonCoords),
            ];
            originalLegs = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Leg)
                .Select(leg => leg.Id).ToArray();
            entities.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
            entities.System<TagSystem>().TryAddTag(machine, "InstantDoAfters");
            Assert.That(entities.System<SharedBuckleSystem>().TryBuckle(patient, patient, table), Is.True);
            foreach (var donor in donors)
                Assert.That(entities.System<SharedStorageSystem>().Insert(machine, donor, out _), Is.True);
        });

        await pair.Server.WaitRunTicks(30);
        await pair.Server.WaitAssertion(() =>
        {
            var key = DeepLagoonAutodocUiKey.Key;
            var machineNet = entities.GetNetEntity(machine);
            var refresh = new DeepLagoonAutodocRefreshMessage { Actor = surgeon, Entity = machineNet, UiKey = key };
            entities.EventBus.RaiseLocalEvent(machine, refresh);
            var ui = entities.System<SharedUserInterfaceSystem>();
            Assert.That(ui.TryGetUiState<DeepLagoonAutodocUiState>(machine, key, out var state), Is.True);
            Assert.That(state.Ready, Is.True);
            var choices = donors.Select(donor =>
            {
                var name = entities.GetComponent<MetaDataComponent>(donor).EntityName;
                return Array.FindIndex(state.Choices, choice => choice.Contains(name, StringComparison.Ordinal));
            }).ToArray();
            Assert.That(choices, Is.All.GreaterThanOrEqualTo(0));

            var run = new DeepLagoonAutodocRunMessage(state.Revision, choices)
                { Actor = surgeon, Entity = machineNet, UiKey = key };
            entities.EventBus.RaiseLocalEvent(machine, run);

            var mobState = entities.System<MobStateSystem>();
            mobState.ChangeMobState(patient, MobState.Critical);
            Assert.That(mobState.IsCritical(patient), Is.True);
            mobState.ChangeMobState(patient, MobState.Alive);
            Assert.That(mobState.IsAlive(patient), Is.True);
            Assert.That(entities.GetComponent<BuckleComponent>(patient).BuckledTo, Is.EqualTo(table));
            Assert.That(entities.System<StandingStateSystem>().IsDown(patient), Is.True);
        });

        await pair.Server.WaitRunTicks(180);
        await pair.Server.WaitAssertion(() =>
        {
            var installed = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Leg)
                .Select(leg => leg.Id).ToArray();
            Assert.That(installed, Is.EquivalentTo(donors));
            var storage = entities.GetComponent<StorageComponent>(machine).Container;
            foreach (var original in originalLegs)
                Assert.That(storage.ContainedEntities, Does.Contain(original));
            foreach (var donor in donors)
                Assert.That(storage.ContainedEntities, Does.Not.Contain(donor));
            Assert.That(entities.GetComponent<BuckleComponent>(patient).BuckledTo, Is.EqualTo(table));
            Assert.That(entities.System<StandingStateSystem>().IsDown(patient), Is.True);

            var user = selfUnbuckle ? patient : surgeon;
            Assert.That(entities.System<SharedBuckleSystem>().TryUnbuckle(patient, user), Is.True);
            Assert.That(entities.GetComponent<BuckleComponent>(patient).BuckledTo, Is.Null);
        });
        await pair.CleanReturnAsync();
    }
}
