using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Linq;
using Content.Client._Mono.Radar;
using Content.Server.Mech.Systems;
using Content.Shared._Mono.Radar;
using Content.Shared.Shuttles.BUIStates;
using Content.Shared.Shuttles.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class RadarContactPlaybackTests
{
    [TestCase("ComputerRadar")]
    [TestCase("ComputerGunneryConsole")]
    public async System.Threading.Tasks.Task AnOpenConsoleReceivesRealProjectileContactsOverTheNetwork(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        EntityUid console = default, secondConsole = default, projectile = default;
        await pair.Server.WaitAssertion(() =>
        {
            var actor = server.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), actor);
            console = server.SpawnEntity(prototype, map.GridCoords);
            server.RemoveComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(console);
            Enum key = prototype == "ComputerRadar" ? Content.Shared.Shuttles.BUIStates.RadarConsoleUiKey.Key : Content.Shared._Mono.FireControl.FireControlConsoleUiKey.Key;
            server.System<SharedUserInterfaceSystem>().OpenUi(console, key, actor);
            secondConsole = server.SpawnEntity("ComputerRadar", map.GridCoords);
            server.RemoveComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(secondConsole);
            server.System<SharedUserInterfaceSystem>().OpenUi(secondConsole, Content.Shared.Shuttles.BUIStates.RadarConsoleUiKey.Key, actor);
            projectile = server.SpawnEntity("20mmBullet", new EntityCoordinates(map.MapUid, new Vector2(100, 100)));
            server.RemoveComponent<Robust.Shared.Spawners.TimedDespawnComponent>(projectile);
        });
        var netConsole = server.GetNetEntity(console);
        var netSecond = server.GetNetEntity(secondConsole);
        var netProjectile = server.GetNetEntity(projectile);
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            client.System<RadarBlipsSystem>().RequestBlips(client.GetEntity(netConsole));
            client.System<RadarBlipsSystem>().RequestBlips(client.GetEntity(netSecond));
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var contacts = client.System<RadarBlipsSystem>().GetCurrentBlips(client.GetEntity(netConsole));
            Assert.That(contacts.Any(b => b.NetUid == netProjectile), Is.True,
                "An authorized real console must display the actual projectile from the server response.");
            Assert.That(client.System<RadarBlipsSystem>().GetCurrentBlips(client.GetEntity(netSecond)).Any(b => b.NetUid == netProjectile), Is.True,
                "Simultaneous requests from two open consoles must both receive a response.");
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("ComputerRadar")]
    [TestCase("ComputerGunneryConsole")]
    [TestCase("ComputerShuttle")]
    [TestCase("AFInterceptor")]
    public async System.Threading.Tasks.Task SpyglassReportsOnlyAnonymousInterferenceToOtherPilots(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        var position = new Vector2(90, 101);
        var usingMechRadar = prototype == "AFInterceptor";
        EntityUid actor = default, console = default, spyglass = default, secondSpyglass = default, flail = default, distantFlail = default;
        Color secondColor = default;
        await pair.Server.WaitAssertion(() =>
        {
            actor = server.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), actor);
            console = server.SpawnEntity(prototype, usingMechRadar
                ? new EntityCoordinates(map.MapUid, -10, -10)
                : map.GridCoords);
            if (usingMechRadar)
                Assert.That(server.System<MechSystem>().TryInsert(console, actor), Is.True);
            else
                server.RemoveComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(console);
            Enum key = prototype switch
            {
                "ComputerGunneryConsole" => Content.Shared._Mono.FireControl.FireControlConsoleUiKey.Key,
                "ComputerShuttle" => ShuttleConsoleUiKey.Key,
                _ => RadarConsoleUiKey.Key,
            };
            server.System<SharedUserInterfaceSystem>().OpenUi(console, key, actor);
            spyglass = server.SpawnEntity("AFFlailE", new EntityCoordinates(map.MapUid, position));
            secondSpyglass = server.SpawnEntity("AFFlailEPDV", new EntityCoordinates(map.MapUid, 155, 101));
            flail = server.SpawnEntity("AFFlail", new EntityCoordinates(map.MapUid, position + new Vector2(12, 0)));
            distantFlail = server.SpawnEntity("AFFlail", new EntityCoordinates(map.MapUid, 2700, 0));
        });

        var netConsole = server.GetNetEntity(console);
        var netSpyglass = server.GetNetEntity(spyglass);
        var netSecondSpyglass = server.GetNetEntity(secondSpyglass);
        var netFlail = server.GetNetEntity(flail);
        var netDistantFlail = server.GetNetEntity(distantFlail);
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() => client.System<RadarBlipsSystem>().RequestBlips(client.GetEntity(netConsole)));
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var contacts = client.System<RadarBlipsSystem>().GetCurrentBlips(client.GetEntity(netConsole));
            Assert.That(contacts.Any(b => b.NetUid == netSpyglass || b.NetUid == netSecondSpyglass), Is.False);
            var flailContact = contacts.Single(b => b.NetUid == netFlail);
            Assert.That(flailContact.Config.Shape, Is.EqualTo(RadarBlipShape.Square));
            Assert.That(flailContact.Config.MechContact, Is.EqualTo(usingMechRadar));
            Assert.That(contacts.Any(b => b.NetUid == netDistantFlail && b.Config.MechContact), Is.EqualTo(usingMechRadar));
            if (!usingMechRadar)
                Assert.That(contacts.Any(b => b.NetUid == netDistantFlail), Is.False);
            if (usingMechRadar)
                Assert.That(flailContact.Config.Label, Is.Not.Null.And.Not.Empty);
            var noise = contacts.Where(b => b.Config.Shape == RadarBlipShape.Interference).ToArray();
            Assert.That(noise, Has.Length.EqualTo(2));
            var interference = noise.MinBy(b => b.Position.X);
            Assert.That(interference.NetUid, Is.EqualTo(NetEntity.Invalid));
            Assert.That(Vector2.Distance(interference.Position.Position, new Vector2(76.8f, 76.8f)), Is.LessThan(0.001f));
            Assert.That(interference.Config.Bounds.Width, Is.EqualTo(51.2f).Within(0.001f));
            Assert.That(interference.Config.Label, Is.Null);
            Assert.That(interference.Config.MechContact, Is.False);
            Assert.That(interference.GridUid, Is.Null);
            secondColor = noise.MaxBy(b => b.Position.X).Config.Color;
            Assert.That(secondColor, Is.Not.EqualTo(interference.Config.Color));
        });

        await pair.Server.WaitAssertion(() =>
        {
            var mechSystem = server.System<MechSystem>();
            if (usingMechRadar)
                Assert.That(mechSystem.TryEject(console), Is.True);
            Assert.That(mechSystem.TryInsert(spyglass, actor), Is.True);
            server.System<SharedUserInterfaceSystem>().OpenUi(spyglass, RadarConsoleUiKey.Key, actor);
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() => client.System<RadarBlipsSystem>().RequestBlips(client.GetEntity(netSpyglass)));
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var contacts = client.System<RadarBlipsSystem>().GetCurrentBlips(client.GetEntity(netSpyglass));
            var ownContact = contacts.Single(b => b.NetUid == netSpyglass);
            Assert.That(ownContact.Config.Shape, Is.EqualTo(RadarBlipShape.Square));
            Assert.That(ownContact.Position.Position, Is.EqualTo(position));
            Assert.That(contacts.Single(b => b.Config.Shape == RadarBlipShape.Interference).Config.Color, Is.EqualTo(secondColor));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async System.Threading.Tasks.Task DelayedOutOfOrderAndForeignRadarReportsCannotReplayOldProjectiles()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var client = pair.Client; var e = client.EntMan; var system = e.System<RadarBlipsSystem>();
        EntityUid a = default, b = default, map = default, secondMap = default;
        TimeSpan sample = default;
        Robust.Shared.GameObjects.NetEntity shell = default;
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        void Track(EntityUid radar) => typeof(RadarBlipsSystem).GetMethod("Report", hidden)!.Invoke(system, [radar, true]);
        GiveBlipsEvent Packet(EntityUid radar, EntityUid reportMap, TimeSpan time, float x) => new(
            [new()], [new(shell, new(e.GetNetEntity(reportMap), new Vector2(x, 0)), new(50, 0), default, 0, null)],
            [new(shell, 100, default)], [], e.GetNetEntity(radar), e.GetNetEntity(reportMap), time);
        await client.WaitAssertion(() =>
        {
            var maps = e.System<SharedMapSystem>(); map = maps.CreateMap(out _); secondMap = maps.CreateMap(out _);
            a = e.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero)); b = e.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            shell = e.GetNetEntity(e.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero)));
            Track(a); Track(b); sample = client.ResolveDependency<IGameTiming>().CurTime - TimeSpan.FromSeconds(.2);
            Assert.That(system.ApplyReport(Packet(a, map, sample, 10)), Is.True);
            Assert.That(system.ApplyReport(Packet(b, map, sample, 1000)), Is.True);
            Assert.That(system.GetCurrentBlips(a)[0].Position.X, Is.EqualTo(20).Within(.1));
            Assert.That(system.GetCurrentBlips(b)[0].Position.X, Is.EqualTo(1010).Within(.1), "Two open consoles own independent snapshots.");
            Assert.That(system.GetMissileLines(a)[0].PositionStart.NetEntity, Is.EqualTo(e.GetNetEntity(map)), "Vectors use the map frame, never the projectile as their coordinate parent.");
            // This contact points south but moves east. The line must follow the sampled velocity.
            var velocity = system.GetMissileLines(a).Single();
            Assert.That(velocity.PositionStart.X, Is.EqualTo(20).Within(.1));
            Assert.That(velocity.PositionEnd.X - velocity.PositionStart.X, Is.EqualTo(50).Within(.001));
            Assert.That(velocity.PositionEnd.Y, Is.EqualTo(velocity.PositionStart.Y).Within(.001));

            // Heading east, 30 degrees of total scan width, range 100.
            var stopped = new GiveBlipsEvent(
                [new()], [new(shell, new(e.GetNetEntity(map), new Vector2(32, 0)), Vector2.Zero, Angle.FromDegrees(90), 0, null)],
                [new(shell, 100, Angle.FromDegrees(30))], [], e.GetNetEntity(b), e.GetNetEntity(map),
                sample + TimeSpan.FromSeconds(.05));
            Assert.That(system.ApplyReport(stopped), Is.True);
            var sector = system.GetMissileLines(b);
            Assert.That(sector, Has.Count.EqualTo(2), "A stationary contact has a scan sector but no velocity line.");
            var rays = sector.Select(line => line.PositionEnd.Position - line.PositionStart.Position)
                .OrderBy(ray => ray.Y).ToArray();
            var halfArc = Angle.FromDegrees(15).Theta;
            Assert.That(rays[0].X, Is.EqualTo(100 * Math.Cos(halfArc)).Within(.001));
            Assert.That(rays[1].X, Is.EqualTo(100 * Math.Cos(halfArc)).Within(.001));
            Assert.That(rays[0].Y, Is.EqualTo(-100 * Math.Sin(halfArc)).Within(.001));
            Assert.That(rays[1].Y, Is.EqualTo(100 * Math.Sin(halfArc)).Within(.001));
            Assert.That(system.ApplyReport(Packet(a, map, sample - TimeSpan.FromSeconds(.1), -5000)), Is.False);
            Assert.That(system.ApplyReport(Packet(a, secondMap, sample + TimeSpan.FromSeconds(.1), -5000)), Is.False);
            Assert.That(system.ApplyReport(Packet(a, map, sample - TimeSpan.FromSeconds(5), -5000)), Is.False);
            var removal = new BlipRemovalEvent(shell, sample + TimeSpan.FromSeconds(.1));
            typeof(RadarBlipsSystem).GetMethod("RemoveBlip", hidden)!.Invoke(system, [removal]);
            Assert.That(system.GetCurrentBlips(a), Is.Empty); Assert.That(system.GetMissileLines(a), Is.Empty);
            Assert.That(system.ApplyReport(Packet(a, map, sample + TimeSpan.FromSeconds(.05), 10)), Is.True);
            Assert.That(system.GetCurrentBlips(a), Is.Empty, "A delayed pre-removal report cannot resurrect an expired projectile.");
            Assert.That(system.ApplyReport(Packet(a, map, sample + TimeSpan.FromSeconds(.15), 50)), Is.True);
            Assert.That(system.GetCurrentBlips(a), Has.Count.EqualTo(1));
            e.System<SharedTransformSystem>().SetCoordinates(b, new EntityCoordinates(secondMap, Vector2.Zero));
            Assert.That(system.GetCurrentBlips(b), Is.Empty, "Jumping to another map clears the previous sector's contacts.");
        });
        await client.WaitRunTicks(240);
        await client.WaitAssertion(() =>
        {
            Assert.That(system.GetCurrentBlips(a), Is.Empty); Assert.That(system.GetMissileLines(a), Is.Empty);
            Assert.That(system.ApplyReport(Packet(a, map, sample, 10)), Is.False, "Receiving an old packet does not reset its age.");
        });
        await pair.CleanReturnAsync();
    }
}
