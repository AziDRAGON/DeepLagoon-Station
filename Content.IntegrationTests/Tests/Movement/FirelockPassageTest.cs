using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Robust.Client.GameObjects;
using Robust.Client.Timing;
using Robust.Shared;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Profiling;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests.Movement;

public sealed class FirelockPassageTest : InteractionTest
{
    protected override string PlayerPrototype => "MobHuman";

    [TestCase(true)]
    [TestCase(false)]
    [Explicit("Manual client CPU profile. Does not measure display or GPU times.")]
    public async Task ProfileHokkaidoPassage(bool pvs)
    {
        var profiler = Client.ResolveDependency<ProfManager>();
        var previousSize = Client.CfgMan.GetCVar(CVars.ProfBufferSize);
        var previousEnabled = Client.CfgMan.GetCVar(CVars.ProfEnabled);
        var previousPvs = Server.CfgMan.GetCVar(CVars.NetPVS);
        long start = 0;
        var groups = new Dictionary<string, List<(int Tick, float Ms)>>();
        var queue = new List<int>();
        try
        {
            await Server.WaitPost(() => Server.CfgMan.SetCVar(CVars.NetPVS, pvs));
            await Client.WaitPost(() =>
            {
                Client.CfgMan.SetCVar(CVars.ProfBufferSize, 1 << 21);
                Client.CfgMan.SetCVar(CVars.ProfEnabled, true);
                start = profiler.Buffer.LogWriteOffset;
            });
            await HokkaidoAirlockPassage(11.5f, -0.5f, true);
            await Client.WaitAssertion(() =>
            {
                var buffer = profiler.Buffer;
                Assert.That(buffer.LogWriteOffset - start, Is.LessThanOrEqualTo(buffer.LogBuffer.Length));
                for (var i = start; i < buffer.LogWriteOffset; i++)
                {
                    ref var entry = ref buffer.Log(i);
                    if (entry.Type == ProfLogType.Value && profiler.GetString(entry.Value.StringId) == "State buffer size")
                        queue.Add(entry.Value.Value.Int32);
                    if (entry.Type != ProfLogType.GroupEnd || entry.GroupEnd.Value.Type != ProfValueType.TimeAllocSample)
                        continue;
                    var name = profiler.GetString(entry.GroupEnd.StringId);
                    if (name is not ("ApplyGameState" or "Prediction" or "ResetPredictedEntities" or "FullRep" or
                        "Create uninitialized entities" or "Apply States" or "Update Broadphase" or "MergeImplicitData"))
                        continue;
                    if (!groups.TryGetValue(name, out var samples))
                        groups.Add(name, samples = new());
                    samples.Add((queue.Count, 1000 * entry.GroupEnd.Value.TimeAllocSample.Time));
                }
            });
        }
        finally
        {
            await Server.WaitPost(() => Server.CfgMan.SetCVar(CVars.NetPVS, previousPvs));
            await Client.WaitPost(() =>
            {
                Client.CfgMan.SetCVar(CVars.ProfEnabled, previousEnabled);
                Client.CfgMan.SetCVar(CVars.ProfBufferSize, previousSize);
            });
        }
        Assert.That(queue, Is.Not.Empty);
        Assert.That(groups.Keys, Does.Contain("ApplyGameState").And.Contain("Prediction"));
        TestContext.Out.WriteLine("CLIENT_PASSAGE_PROFILE " + JsonSerializer.Serialize(new { pvs, queue, groups },
            new JsonSerializerOptions { IncludeFields = true }));
    }

    [TestCase(11.5f, -0.5f, true)]
    [TestCase(11.5f, -0.5f, false)]
    [TestCase(37.5f, 12.5f, true)]
    [TestCase(37.5f, 12.5f, false)]
    public async Task HokkaidoAirlockPassage(float x, float y, bool keepFirelock)
    {
        await Client.WaitPost(() => Client.CfgMan.SetCVar(CVars.NetPredictTickBias, 6));
        await PlaceInHands("MieyoEmployeePDA");
        var center = new Vector2(x, y);
        NetEntity firelock = default, airlock = default;
        EntityCoordinates start = default;

        await Server.WaitAssertion(() =>
        {
            var loader = SEntMan.System<MapLoaderSystem>();
            Assert.That(loader.TryLoadGrid(MapId, new ResPath("/Maps/_Mono/POI/hokkaido.yml"),
                out var grid, offset: new Vector2(1676.0868f, 5505.629f)), Is.True);
            var gridUid = grid!.Value.Owner;
            var query = SEntMan.EntityQueryEnumerator<DoorComponent, TransformComponent>();
            while (query.MoveNext(out var id, out _, out var xform))
            {
                if (xform.GridUid != gridUid || Vector2.Distance(xform.LocalPosition, center) > 0.01f)
                    continue;

                if (SEntMan.HasComponent<FirelockComponent>(id))
                    firelock = SEntMan.GetNetEntity(id);
                else if (SEntMan.HasComponent<AirlockComponent>(id))
                    airlock = SEntMan.GetNetEntity(id);
            }

            Assert.That(firelock, Is.Not.EqualTo(NetEntity.Invalid));
            Assert.That(airlock, Is.Not.EqualTo(NetEntity.Invalid));
            AssertOpen(SEntMan, firelock);
            if (!keepFirelock)
                SEntMan.DeleteEntity(SEntMan.GetEntity(firelock));

            // Contact falls between physics steps, rather than exactly at the end of one.
            start = new EntityCoordinates(gridUid, center - new Vector2(1.805f, 0));
            Transform.SetCoordinates(SPlayer, start);
        });
        await RunTicks(40);
        await Server.WaitPost(() =>
        {
            if (!SEntMan.GetComponent<AirlockComponent>(SEntMan.GetEntity(airlock)).Powered)
                SEntMan.SpawnAtPosition("APCBasic", start.WithPosition(center + Vector2.UnitY));
        });
        await RunTicks(180);
        var serverDoor = SEntMan.GetEntity(airlock);
        var clientDoor = CEntMan.GetEntity(airlock);
        var doors = SEntMan.System<SharedDoorSystem>();
        Assert.That(SEntMan.GetComponent<DoorComponent>(serverDoor).State, Is.EqualTo(DoorState.Closed));
        Assert.That(SEntMan.GetComponent<AirlockComponent>(serverDoor).Powered, Is.True);

        await Walk(1, true);
        AssertOpen(SEntMan, airlock);
        AssertOpen(CEntMan, airlock);

        // A server-side cancellation must also stop the predicted auto-close timer.
        Assert.That(CEntMan.GetComponent<DoorComponent>(clientDoor).NextStateChange, Is.Not.Null);
        await Server.WaitPost(() => doors.SetNextStateChange(serverDoor, null));
        await RunTicks(12);
        Assert.That(CEntMan.GetComponent<DoorComponent>(clientDoor).NextStateChange, Is.Null);

        await Server.WaitPost(() =>
        {
            var system = SEntMan.System<SharedAirlockSystem>();
            var airlockComp = SEntMan.GetComponent<AirlockComponent>(serverDoor);
            system.SetSafety((serverDoor, airlockComp), false);
            system.SetAutoCloseDelayModifier((serverDoor, airlockComp), 0.5f);
        });
        await RunTicks(12);
        var predicted = CEntMan.GetComponent<AirlockComponent>(clientDoor);
        Assert.That(predicted.Safety, Is.False);
        Assert.That(predicted.AutoCloseDelayModifier, Is.EqualTo(0.5f));
        await Walk(-1, true);

        await DeleteHeldEntity();
        await Server.WaitPost(() =>
        {
            Transform.SetCoordinates(SPlayer, start);
            doors.StartClosing(serverDoor);
        });
        await RunTicks(40);
        await Walk(1, false);
        Assert.That(SEntMan.GetComponent<PhysicsComponent>(serverDoor).CanCollide, Is.True);
        Assert.That(CEntMan.GetComponent<PhysicsComponent>(clientDoor).CanCollide, Is.True);

        async Task Walk(int direction, bool allowed)
        {
            var key = direction > 0 ? EngineKeyFunctions.MoveRight : EngineKeyFunctions.MoveLeft;
            var serverPeak = float.NegativeInfinity;
            var clientPeak = float.NegativeInfinity;
            var framePeak = float.NegativeInfinity;
            await SetKey(key, BoundKeyState.Down);
            for (var tick = 0; tick < 60; tick++)
            {
                await RunTicks(1);
                var server = direction * (SEntMan.GetComponent<TransformComponent>(SPlayer).LocalPosition.X - x);
                var client = direction * (CEntMan.GetComponent<TransformComponent>(CPlayer).LocalPosition.X - x);
                var frame = 0f;
                await Client.WaitPost(() =>
                {
                    var tr = CEntMan.System<TransformSystem>();
                    var timing = Client.ResolveDependency<IClientGameTiming>();
                    ClientTransformFrames.AtFraction(timing, 0.5, () => tr.FrameUpdate(0f));
                    frame = direction * (CEntMan.GetComponent<TransformComponent>(CPlayer).LocalPosition.X - x);
                });

                if (keepFirelock)
                {
                    AssertOpen(SEntMan, firelock);
                    AssertOpen(CEntMan, firelock);
                }

                Assert.That(server, Is.GreaterThanOrEqualTo(serverPeak - PhysicsConstants.LinearSlop), $"server {tick}");
                Assert.That(client, Is.GreaterThanOrEqualTo(clientPeak - PhysicsConstants.LinearSlop), $"prediction {tick}");
                Assert.That(frame, Is.GreaterThanOrEqualTo(framePeak - PhysicsConstants.LinearSlop), $"frame {tick}");
                if (direction < 0 && Math.Abs(server) < 0.8f)
                    Assert.That(server - serverPeak, Is.GreaterThan(0.05f), "Stopped in an open doorway");

                serverPeak = Math.Max(serverPeak, server);
                clientPeak = Math.Max(clientPeak, client);
                framePeak = Math.Max(framePeak, frame);
                if (server > 0.9f)
                    break;
            }

            await SetKey(key, BoundKeyState.Up);
            await RunTicks(16);
            if (allowed)
                Assert.That(serverPeak, Is.GreaterThan(0.9f));
            else
            {
                Assert.That(serverPeak, Is.InRange(-0.9f, -0.8f));
                Assert.That(clientPeak, Is.InRange(-0.9f, -0.8f));
            }
        }
    }

    private static void AssertOpen(IEntityManager entities, NetEntity door)
    {
        var uid = entities.GetEntity(door);
        Assert.That(entities.GetComponent<DoorComponent>(uid).State, Is.EqualTo(DoorState.Open));
        Assert.That(entities.GetComponent<PhysicsComponent>(uid).CanCollide, Is.False);
    }
}
