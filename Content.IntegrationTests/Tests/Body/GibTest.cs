#nullable enable
using Content.Server.Body.Systems;
using Content.Shared.Gibbing.Components;
using Content.Shared.Gibbing.Events;
using Content.Shared.Gibbing.Systems;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests.Body;

[TestFixture]
public sealed class GibTest
{
    [TestCase(GibContentsOption.Drop)]
    [TestCase(GibContentsOption.Gib)]
    public async Task ContentsCanDetachDuringGibWithoutDroppingBones(GibContentsOption option)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var containers = entities.System<SharedContainerSystem>();
            var torso = entities.SpawnEntity("TorsoHuman", map.GridCoords);
            var gibbable = entities.EnsureComponent<GibbableComponent>(torso);
            var bones = containers.GetContainer(torso, "Bone");
            Assert.That(bones.Count, Is.EqualTo(1));
            var bone = bones.ContainedEntities[0];
            var contents = containers.EnsureContainer<Container>(torso, "test-contents");
            var first = entities.SpawnEntity("Pen", map.GridCoords);
            var second = entities.SpawnEntity("Pen", map.GridCoords);
            Assert.That(containers.Insert(first, contents), Is.True);
            Assert.That(containers.Insert(second, contents), Is.True);

            Assert.That(entities.System<GibbingSystem>().TryGibEntity(torso, (torso, gibbable),
                GibType.Skip, option, out var dropped, launchGibs: false, playAudio: false), Is.True);

            Assert.That(contents.Count, Is.Zero);
            Assert.That(dropped, Does.Contain(first));
            Assert.That(dropped, Does.Contain(second));
            Assert.That(dropped, Does.Not.Contain(bone));
            Assert.That(bones.Contains(bone), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TestGib()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var (server, client) = (pair.Server, pair.Client);
        var map = await pair.CreateTestMap();

        EntityUid target1 = default;
        EntityUid target2 = default;

        await server.WaitAssertion(() => target1 = server.EntMan.Spawn("MobHuman", map.MapCoords));
        await server.WaitAssertion(() => target2 = server.EntMan.Spawn("MobHuman", map.MapCoords));
        await pair.WaitCommand($"setoutfit {server.EntMan.GetNetEntity(target1)} CaptainGear");
        await pair.WaitCommand($"setoutfit {server.EntMan.GetNetEntity(target2)} CaptainGear");

        await pair.RunTicksSync(5);
        var nuid1 = pair.ToClientUid(target1);
        var nuid2 = pair.ToClientUid(target2);
        Assert.That(client.EntMan.EntityExists(nuid1));
        Assert.That(client.EntMan.EntityExists(nuid2));

        await server.WaitAssertion(() => server.System<BodySystem>().GibBody(target1, gibOrgans: false));
        await server.WaitAssertion(() => server.System<BodySystem>().GibBody(target2, gibOrgans: true));

        await pair.RunTicksSync(5);
        await pair.WaitCommand("dirty");
        await pair.RunTicksSync(5);

        Assert.That(!client.EntMan.EntityExists(nuid1));
        Assert.That(!client.EntMan.EntityExists(nuid2));

        await pair.CleanReturnAsync();
    }
}
