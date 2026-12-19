using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server.NPC.HTN;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Actions;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.FixedPoint;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Overlays;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoredCriticalMobKeepsSavedActionsAndReleasesBlockedShip(bool originallyPaused)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var position = new Vector2(500, 500);
        var criticalPrototypes = new[] { "ActionCritFakeDeath", "ActionCritLastWords", "ActionCritSuccumb" };
        EntityUid mob = default;
        EntityUid ship = default;

        await pair.Server.WaitAssertion(() =>
        {
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            mob = em.SpawnEntity("MobMonolithicGestalt", new EntityCoordinates(map.MapUid, position));
            // Keep the health and position stable while the real streaming pipeline runs.
            em.RemoveComponent<HTNComponent>(mob);
            em.RemoveComponent<PassiveDamageComponent>(mob);
            // NightVision's independent startup/container assertions in Debug
            // precede the saved state actions this regression is exercising.
            var nightVisionAction = em.GetComponent<NightVisionComponent>(mob).ActionEntity;
            em.RemoveComponent<NightVisionComponent>(mob);
            if (nightVisionAction is { } vision) em.DeleteEntity(vision);
            em.System<MetaDataSystem>().SetEntityName(mob, "DL-restored-critical-gestalt");
            em.System<DamageableSystem>().TryChangeDamage(mob,
                new DamageSpecifier { DamageDict = { ["Blunt"] = FixedPoint2.New(94) } }, ignoreResistances: true);
            Assert.That(em.GetComponent<MobStateComponent>(mob).CurrentState, Is.EqualTo(MobState.Critical));
            var granted = em.GetComponent<MobStateActionsComponent>(mob).GrantedActions;
            Assert.That(granted, Has.Count.EqualTo(3));
            foreach (var action in granted)
            {
                var prototype = em.GetComponent<MetaDataComponent>(action).EntityPrototype!.ID;
                em.System<MetaDataSystem>().SetEntityName(action, "DL-saved-" + prototype);
                var data = em.GetComponent<InstantActionComponent>(action);
                data.Charges = 2;
                data.MaxCharges = 5;
            }
            em.System<MetaDataSystem>().SetEntityPaused(mob, true);
        });

        await WaitForDamageEffects(pair, mob);
        await pair.Server.WaitAssertion(() => ExpireIdle(em));
        await Pump(pair, () => !em.EntityExists(mob) && em.System<SpaceChunkSystem>().SleepingRegions == 1 &&
            typeof(SpaceChunkSystem).GetField("_work", Private)!.GetValue(em.System<SpaceChunkSystem>()) == null);
        await pair.Server.WaitAssertion(() =>
        {
            var chunks = em.System<SpaceChunkSystem>();
            var region = ((IDictionary)typeof(SpaceChunkSystem).GetField("_cold", Private)!.GetValue(chunks)!).Values.Cast<object>().Single();
            // Capture a stationary fixture, then also exercise the resumable
            // descriptor used by the live snapshot (no original self-pauses).
            if (!originallyPaused) region.GetType().GetField("OriginallyPaused")!.SetValue(region, Array.Empty<int>());
            var yaml = File.ReadAllText((string)region.GetType().GetField("File")!.GetValue(region)!);
            Assert.That(yaml, Does.Contain("grantedActions:"), "Exercise saved actions from the original snapshot format.");
            foreach (var prototype in criticalPrototypes) Assert.That(yaml, Does.Contain(prototype));

            // Reproduce a live ship waiting for this NPC's region, without bypassing the hold.
            var maps = em.System<SharedMapSystem>();
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, map.Tile.Tile);
            ship = grid.Owner;
            em.EnsureComponent<ShipOwnershipComponent>(ship);
            em.System<SharedTransformSystem>().SetCoordinates(ship, new EntityCoordinates(map.MapUid, position + new Vector2(40, 0)));
            em.System<MetaDataSystem>().SetEntityPaused(ship, true);
            var held = (Dictionary<EntityUid, (EntityUid Map, Box2 Bounds)>)typeof(SpaceChunkSystem).GetField("_held", Private)!.GetValue(chunks)!;
            held.Add(ship, (map.MapUid, Box2.CenteredAround(position, new Vector2(128))));
            Assert.That(chunks.PrepareArrival(new EntityCoordinates(map.MapUid, position), 64), Is.False);
        });

        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0 && !em.GetComponent<MetaDataComponent>(ship).EntityPaused);
        await pair.Server.WaitAssertion(() =>
        {
            var restored = Named(em, "DL-restored-critical-gestalt");
            Assert.That(em.GetComponent<MetaDataComponent>(restored).EntityPaused, Is.EqualTo(originallyPaused));
            Assert.That(em.GetComponent<MobStateComponent>(restored).CurrentState, Is.EqualTo(MobState.Critical));
            Assert.That(em.GetComponent<DamageableComponent>(restored).TotalDamage, Is.EqualTo(FixedPoint2.New(94)));
            var component = em.GetComponent<MobStateActionsComponent>(restored);
            var saved = component.GrantedActions.ToArray();
            Assert.That(saved, Has.Length.EqualTo(3));
            Assert.That(saved.Distinct().Count(), Is.EqualTo(3));
            var container = em.GetComponent<ActionsContainerComponent>(restored).Container;
            foreach (var prototype in criticalPrototypes)
            {
                var action = saved.Single(uid => em.GetComponent<MetaDataComponent>(uid).EntityPrototype!.ID == prototype);
                Assert.That(em.GetComponent<MetaDataComponent>(action).EntityName, Is.EqualTo("DL-saved-" + prototype));
                Assert.That(em.GetComponent<InstantActionComponent>(action).Charges, Is.EqualTo(2));
                Assert.That(em.GetComponent<InstantActionComponent>(action).MaxCharges, Is.EqualTo(5));
                Assert.That(container.ContainedEntities.Count(uid => em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == prototype), Is.EqualTo(1));
                Assert.That(em.GetComponent<ActionsComponent>(restored).Actions, Does.Contain(action));
            }
            var held = (IDictionary)typeof(SpaceChunkSystem).GetField("_held", Private)!.GetValue(em.System<SpaceChunkSystem>())!;
            Assert.That(held.Contains(ship), Is.False);

            em.System<MetaDataSystem>().SetEntityPaused(restored, false);
            var damage = em.System<DamageableSystem>();
            damage.TryChangeDamage(restored, new DamageSpecifier { DamageDict = { ["Blunt"] = FixedPoint2.New(-94) } }, ignoreResistances: true);
            Assert.That(em.GetComponent<MobStateComponent>(restored).CurrentState, Is.EqualTo(MobState.Alive));
            Assert.That(component.GrantedActions, Is.Empty);
            foreach (var action in saved) Assert.That(em.EntityExists(action), Is.False);

            damage.TryChangeDamage(restored, new DamageSpecifier { DamageDict = { ["Blunt"] = FixedPoint2.New(94) } }, ignoreResistances: true);
            Assert.That(em.GetComponent<MobStateComponent>(restored).CurrentState, Is.EqualTo(MobState.Critical));
            Assert.That(component.GrantedActions, Has.Count.EqualTo(3));
            Assert.That(component.GrantedActions.Intersect(saved), Is.Empty);
            foreach (var prototype in criticalPrototypes)
                Assert.That(container.ContainedEntities.Count(uid => em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == prototype), Is.EqualTo(1));
        });
        await Finish(pair, disk);
    }
}
