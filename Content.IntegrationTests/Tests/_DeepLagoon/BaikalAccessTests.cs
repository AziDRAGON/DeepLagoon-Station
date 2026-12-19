using Content.Server.Access.Systems;
using Content.Server.Doors.Systems;
using Content.Shared.Hands.EntitySystems;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class BaikalAccessTests
{
    [Test]
    public async Task PublicAirlocksAcceptUsspOrViperWithoutChangingParentAccess()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var doors = entities.System<DoorSystem>();
            var access = entities.System<AccessSystem>();
            var user = entities.SpawnEntity("MobHuman", map.GridCoords);
            var card = entities.SpawnEntity("ContractorIDCard", map.GridCoords);
            Assert.That(entities.System<SharedHandsSystem>().TryPickup(user, card), Is.True);

            foreach (var (baikal, parent) in new[]
                     {
                         ("AirlockBaikal", "AirlockUSSP"),
                         ("AirlockBaikalGlass", "AirlockUSSPGlass"),
                         ("AirlockExternalBaikalLocked", "AirlockExternalUSSPLocked"),
                         ("AirlockShuttleBaikalLocked", "AirlockShuttleUSSPOutpostLocked"),
                     })
            {
                CheckDoor(baikal, true);
                CheckDoor(parent, false);
            }

            void CheckDoor(string prototype, bool allowViper)
            {
                var door = entities.SpawnEntity(prototype, map.GridCoords);
                Assert.That(access.TrySetTags(card, ["USSP"]), Is.True);
                Assert.That(doors.HasAccess(door, user), Is.True, $"{prototype} with USSP");
                Assert.That(access.TrySetTags(card, ["Viper"]), Is.True);
                Assert.That(doors.HasAccess(door, user), Is.EqualTo(allowViper), $"{prototype} with Viper");
                Assert.That(access.TrySetTags(card, []), Is.True);
                Assert.That(doors.HasAccess(door, user), Is.False, $"{prototype} without access");
                entities.DeleteEntity(door);
            }
        });
        await pair.CleanReturnAsync();
    }
}
