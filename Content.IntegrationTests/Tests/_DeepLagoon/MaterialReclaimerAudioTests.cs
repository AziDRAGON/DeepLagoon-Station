using System.Linq;
using Content.Server.Materials;
using Content.Server.Power.Components;
using Content.Server.Storage.Components;
using Content.Shared.Audio;
using Content.Shared.CCVar;
using Content.Shared.Foldable;
using Content.Shared.Materials;
using Content.Shared.Power;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Audio.Components;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class MaterialReclaimerAudioTests
{
    // These cases deliberately reconstruct broken/replicated state. Keep writes in the
    // fixture instead of relaxing the component's production Access restrictions.
    private static void SetFixtureField<T>(object component, string field, T value)
        => component.GetType().GetField(field)!.SetValue(component, value);

    [Test]
    public async Task ReplicatedEmptyProcessStopsAnIdlePredictedLoopOnTheClient()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        EntityUid machine = default, localLoop = default;
        NetEntity netMachine = default;
        await pair.Server.WaitAssertion(() =>
        {
            machine = server.SpawnEntity("Shredder", map.GridCoords);
            server.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).MagnetEnabled = false;
            netMachine = server.GetNetEntity(machine);
            server.System<Robust.Server.GameStates.PvsOverrideSystem>().AddGlobalOverride(machine);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            var uid = client.GetEntity(netMachine);
            var reclaimer = client.GetComponent<MaterialReclaimerComponent>(uid);
            SetFixtureField(reclaimer, nameof(MaterialReclaimerComponent.Stream),
                client.System<Robust.Client.Audio.AudioSystem>().PlayPvs(reclaimer.Sound, uid)?.Entity);
            Assert.That(reclaimer.Stream, Is.Not.Null);
            localLoop = reclaimer.Stream!.Value;
            Assert.That(client.HasComponent<ActiveMaterialReclaimerComponent>(uid), Is.False);
        });
        await pair.RunTicksSync(3);
        await pair.Client.WaitAssertion(() => Assert.That(client.EntityExists(localLoop), Is.True));
        await pair.Server.WaitAssertion(() =>
        {
            var active = server.AddComponent<ActiveMaterialReclaimerComponent>(machine);
            Assert.That(active.ReclaimingContainer.ContainedEntities, Is.Empty);
            SetFixtureField(active, nameof(ActiveMaterialReclaimerComponent.Duration), TimeSpan.FromSeconds(60));
            SetFixtureField(active, nameof(ActiveMaterialReclaimerComponent.EndTime),
                pair.Server.ResolveDependency<IGameTiming>().CurTime + active.Duration);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() => Assert.That(client.EntityExists(localLoop), Is.False,
            "Receiving the empty active state must invoke the existing client finish path and stop its predicted loop."));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(server.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.True);
            server.RemoveComponent<ActiveMaterialReclaimerComponent>(machine);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MagnetPlaysProcessingAmbienceOnlyOnNearbyClient()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        EntityUid machine = default;
        NetEntity netMachine = default;
        await pair.Server.WaitAssertion(() =>
        {
            var session = pair.Server.PlayerMan.Sessions.Single();
            pair.Server.PlayerMan.SetAttachedEntity(session, server.SpawnEntity("MobHuman", map.GridCoords));
            pair.Server.PlayerMan.JoinGame(session);
            machine = server.SpawnEntity("MaterialReclaimer", map.GridCoords);
            server.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
            server.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).MagnetEnabled = false;
            netMachine = server.GetNetEntity(machine);
        });
        await pair.RunSeconds(1);

        void CheckClient(bool playing)
        {
            var uid = client.GetEntity(netMachine);
            var ambient = client.GetComponent<AmbientSoundComponent>(uid);
            Assert.That(ambient.Enabled, Is.EqualTo(playing));
            Assert.That(client.System<Content.Client.Audio.AmbientSoundSystem>().IsActive((uid, ambient)), Is.EqualTo(playing));
        }

        await pair.Client.WaitAssertion(() => CheckClient(false));
        await pair.Server.WaitAssertion(() =>
        {
            var magnet = server.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine);
            magnet.MagnetEnabled = true;
            magnet.NextScan = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            server.SpawnEntity("Screwdriver", map.GridCoords);
            server.System<MaterialReclaimerMagnetPickupSystem>().Update(0);
            Assert.That(server.GetComponent<AmbientSoundComponent>(machine).Enabled, Is.True);
            Assert.That(server.GetComponent<MaterialReclaimerComponent>(machine).Stream, Is.Null);
            Assert.That(server.EntityQuery<AudioComponent>().Any(a => a.FileName == "/Audio/Ambience/Objects/crushing.ogg"), Is.False);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() => CheckClient(true));
        await pair.Server.WaitAssertion(() =>
        {
            var powerLost = new PowerChangedEvent(false, 0);
            server.EventBus.RaiseLocalEvent(machine, ref powerLost);
            Assert.That(server.GetComponent<AmbientSoundComponent>(machine).Enabled, Is.False);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() => CheckClient(false));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SimultaneousProcessingRespectsTheClientLimitForOneSound()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        var machines = new EntityUid[7];
        var netMachines = new NetEntity[machines.Length];
        await pair.Client.WaitAssertion(() =>
            pair.Client.ResolveDependency<IConfigurationManager>().SetCVar(CCVars.MaxAmbientSources, 16));
        await pair.Server.WaitAssertion(() =>
        {
            var session = pair.Server.PlayerMan.Sessions.Single();
            pair.Server.PlayerMan.SetAttachedEntity(session, server.SpawnEntity("MobHuman", map.GridCoords));
            pair.Server.PlayerMan.JoinGame(session);

            for (var i = 0; i < machines.Length; i++)
            {
                var machine = server.SpawnEntity("MaterialReclaimer", map.GridCoords);
                server.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
                server.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).MagnetEnabled = false;
                machines[i] = machine;
                netMachines[i] = server.GetNetEntity(machine);
            }
        });
        await pair.RunSeconds(1);

        await pair.Server.WaitAssertion(() =>
        {
            var reclaimer = server.System<MaterialReclaimerSystem>();
            foreach (var machine in machines)
            {
                var item = server.SpawnEntity("Screwdriver", map.GridCoords);
                Assert.That(reclaimer.TryStartProcessItem(machine, item, predictSound: false), Is.True);
            }
        });
        await pair.RunTicksSync(10);

        await pair.Client.WaitAssertion(() =>
        {
            var ambient = client.System<Content.Client.Audio.AmbientSoundSystem>();
            var active = netMachines.Count(netMachine =>
            {
                var machine = client.GetEntity(netMachine);
                var source = client.GetComponent<AmbientSoundComponent>(machine);
                Assert.That(source.Enabled, Is.True);
                return ambient.IsActive((machine, source));
            });
            Assert.That(active, Is.EqualTo(6));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RejectedInputDoesNotStartLoopAndAcceptedInputStopsItOnCompletion()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;
        EntityUid machine = default, item = default;
        await server.WaitAssertion(() =>
        {
            machine = entities.SpawnEntity("MaterialReclaimer", map.GridCoords);
            entities.GetComponent<ApcPowerReceiverComponent>(machine).NeedsPower = false;
            entities.GetComponent<MaterialReclaimerMagnetPickupComponent>(machine).MagnetEnabled = false;
        });
        await pair.RunSeconds(1);
        await server.WaitAssertion(() =>
        {
            item = entities.SpawnEntity("Screwdriver", map.GridCoords);
            entities.AddComponent<FoldableComponent>(item); // An unfolded object refuses container insertion.
            var reclaimer = entities.GetComponent<MaterialReclaimerComponent>(machine);
            var ambient = entities.GetComponent<AmbientSoundComponent>(machine);
            var started = entities.System<MaterialReclaimerSystem>().TryStartProcessItem(machine, item, predictSound: false);
            Assert.Multiple(() =>
            {
                Assert.That(ambient.Enabled, Is.False);
                Assert.That(started, Is.False, "A rejected insertion must not report successful processing.");
                Assert.That(reclaimer.Stream, Is.Null, "A rejected insertion must not start a looping sound.");
                Assert.That(entities.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.False);
                Assert.That(entities.GetComponent<TransformComponent>(item).Coordinates, Is.EqualTo(map.GridCoords));
                Assert.That(reclaimer.ItemsProcessed, Is.Zero);
            });
            entities.RemoveComponent<FoldableComponent>(item);
            Assert.That(entities.System<MaterialReclaimerSystem>().TryStartProcessItem(machine, item, predictSound: false), Is.True);
            Assert.That(ambient.Enabled, Is.True, "Accepted input must still play the processing sound.");
            Assert.That(reclaimer.Stream, Is.Null);
        });
        await pair.RunSeconds(3);
        await server.WaitAssertion(() =>
        {
            var reclaimer = entities.GetComponent<MaterialReclaimerComponent>(machine);
            Assert.That(entities.EntityExists(item), Is.False);
            Assert.That(entities.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.False);
            Assert.That(reclaimer.Stream, Is.Null);
            Assert.That(reclaimer.ItemsProcessed, Is.EqualTo(1));
            Assert.That(entities.GetComponent<AmbientSoundComponent>(machine).Enabled, Is.False);

            // Recover an old empty operation that already has an orphaned processing loop.
            item = entities.SpawnEntity("Screwdriver", map.GridCoords);
            Assert.That(entities.System<MaterialReclaimerSystem>().TryStartProcessItem(machine, item, predictSound: false), Is.True);
            var active = entities.GetComponent<ActiveMaterialReclaimerComponent>(machine);
            entities.System<Robust.Shared.Containers.SharedContainerSystem>().Remove(item, active.ReclaimingContainer);
            SetFixtureField(active, nameof(ActiveMaterialReclaimerComponent.EndTime), server.ResolveDependency<IGameTiming>().CurTime);
        });
        await pair.RunSeconds(1);
        await server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<MaterialReclaimerComponent>(machine).Stream, Is.Null);
            Assert.That(entities.HasComponent<ActiveMaterialReclaimerComponent>(machine), Is.False);
            Assert.That(entities.GetComponent<AmbientSoundComponent>(machine).Enabled, Is.False);
            Assert.That(entities.EntityExists(item), Is.True, "Cleaning up an empty process must not consume the removed input.");

            // Receiving removal of the active component can precede the client's finish callback.
            Assert.That(entities.System<MaterialReclaimerSystem>().TryStartProcessItem(machine, item, predictSound: false), Is.True);
            var active = entities.GetComponent<ActiveMaterialReclaimerComponent>(machine);
            entities.System<Robust.Shared.Containers.SharedContainerSystem>().Remove(item, active.ReclaimingContainer);
            entities.RemoveComponent<ActiveMaterialReclaimerComponent>(machine);
            Assert.That(entities.GetComponent<AmbientSoundComponent>(machine).Enabled, Is.False);
            Assert.That(entities.GetComponent<MaterialReclaimerComponent>(machine).Stream, Is.Null);
            Assert.That(entities.EntityExists(item), Is.True);
        });
        await pair.CleanReturnAsync();
    }
}
