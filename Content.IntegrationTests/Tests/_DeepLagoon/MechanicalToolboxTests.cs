using System.Linq;
using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class MechanicalToolboxTests : InteractionTest
{
    [Test]
    public async Task ElectricalToolboxKeepsDefaultSounds()
    {
        var box = ToServer(await SpawnTarget("ToolboxElectrical"));
        await Server.WaitAssertion(() =>
        {
            var storage = SEntMan.GetComponent<StorageComponent>(box);
            Assert.That((storage.StorageOpenSound as SoundCollectionSpecifier)?.Collection?.Id, Is.EqualTo("storageRustle"));
            Assert.That(storage.StorageCloseSound, Is.Null);
        });
    }

    [TestCase("ToolboxMechanical")]
    [TestCase("ToolboxMechanicalFilled")]
    public async Task OpeningAndClosingPlayDistinctSounds(string prototype)
    {
        var box = ToServer(await SpawnTarget(prototype));
        await Server.WaitAssertion(() =>
        {
            var storage = SEntMan.System<SharedStorageSystem>();
            var ui = SEntMan.System<SharedUserInterfaceSystem>();
            const string open = "/Audio/_Goobstation/Items/handling/toolbox_pickup.ogg";
            const string close = "/Audio/Items/toolbox_drop.ogg";
            int Count(string path) => SEntMan.EntityQuery<AudioComponent>().Count(a => a.FileName == path);
            var opened = Count(open);
            var closed = Count(close);
            storage.OpenStorageUI(box, SPlayer, silent: false);
            Assert.That(ui.IsUiOpen(box, StorageComponent.StorageUiKey.Key, SPlayer), Is.True);
            Assert.That(Count(open), Is.EqualTo(opened + 1));
            Assert.That(Count(close), Is.EqualTo(closed));
            ui.CloseUi(box, StorageComponent.StorageUiKey.Key, SPlayer);
            Assert.That(Count(close), Is.EqualTo(closed + 1));
            ui.CloseUi(box, StorageComponent.StorageUiKey.Key, SPlayer);
            Assert.That(Count(close), Is.EqualTo(closed + 1));
        });
    }
}
