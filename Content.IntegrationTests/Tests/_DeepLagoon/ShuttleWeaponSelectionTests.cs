using System;
using System.Collections.Generic;
using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Client._Mono.FireControl.UI;
using Content.Server._DeepLagoon.Shuttles;
using Content.Shared._Mono.FireControl;
using Content.Shared._Mono.ShipGuns;
using Content.Shared.Shuttles.BUIStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Serialization.Manager;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ShuttleWeaponSelectionTests
{
    [Test]
    public async Task CategoryAndAllTogglesPreserveOtherSelectionsAndSavedBindingsKeepAccountAndWeaponIdentity()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true, PreloadClientResources = true });
        await pair.Server.WaitAssertion(() =>
        {
            var serialization = pair.Server.ResolveDependency<ISerializationManager>();
            var first = Guid.NewGuid(); var second = Guid.NewGuid(); var weapon = Guid.NewGuid();
            var stored = new ShuttleWeaponBindingsComponent
            {
                Players = new Dictionary<Guid, Dictionary<Guid, string>>
                {
                    [first] = new() { [weapon] = "Num1" },
                    [second] = new() { [weapon] = "Num2" }
                }
            };
            var loaded = serialization.Read<ShuttleWeaponBindingsComponent>(serialization.WriteValue(stored, alwaysWrite: true));
            var gun = new ShuttleWeaponIdentityComponent { Identity = weapon };
            var loadedGun = serialization.Read<ShuttleWeaponIdentityComponent>(serialization.WriteValue(gun, alwaysWrite: true));
            Assert.That(loaded.Players[first][loadedGun.Identity], Is.EqualTo("Num1"));
            Assert.That(loaded.Players[second][loadedGun.Identity], Is.EqualTo("Num2"));
            loaded.Players[first].Remove(loadedGun.Identity);
            Assert.That(loaded.Players[second][loadedGun.Identity], Is.EqualTo("Num2"), "One pilot cannot change another pilot's binding.");
        });
        await pair.Client.WaitAssertion(() =>
        {
            var entities = pair.Client.EntMan;
            using var radar = new FireControlNavControl();
            using var panel = new FireControlPanel(radar);
            var ids = new List<EntityUid>();
            foreach (var type in new[] { ShipGunType.Ballistic, ShipGunType.Ballistic, ShipGunType.Energy, ShipGunType.Missile })
            {
                var uid = entities.SpawnEntity(null, MapCoordinates.Nullspace);
                entities.AddComponent<ShipGunTypeComponent>(uid).Type = type;
                ids.Add(uid);
            }
            var net = ids.Select(uid => entities.GetNetEntity(uid)).ToArray();
            var nav = new NavInterfaceState(512, null, null, new(), Content.Shared._NF.Shuttles.Events.InertiaDampeningMode.Dampen);
            var state = new FireControlConsoleBoundInterfaceState(true,
                net.Select((id, index) => new FireControllableEntry(id, default, "Gun " + index)).ToArray(), nav);
            panel.UpdateStatus(state);
            void Click(int index, string scope)
            {
                Assert.That(TguiActionData.TryParse(new TguiData().String("id", net[index].ToString()).String("scope", scope).ToString(), out var args), Is.True);
                panel.TguiAction(args!);
            }
            bool Selected(int index) => panel.WeaponsList[net[index]].Pressed;
            Click(2, "single"); Click(0, "single"); Click(0, "category");
            Assert.That(new[] { Selected(0), Selected(1), Selected(2), Selected(3) }, Is.EqualTo(new[] { true, true, true, false }));
            Click(1, "category");
            Assert.That(new[] { Selected(0), Selected(1), Selected(2) }, Is.EqualTo(new[] { false, false, true }));
            Click(0, "all"); Assert.That(panel.WeaponsList.Values.All(button => button.Pressed), Is.True);
            Click(0, "all"); Assert.That(panel.WeaponsList.Values.All(button => !button.Pressed), Is.True);
            panel.SetKeyBindings(new() { [net[0]] = "Num1", [net[1]] = "Num1" });
            panel.ToggleWeapons(net.Where(id => panel.WeaponKey(id) == "Num1"));
            Assert.That(Selected(0) && Selected(1) && !Selected(2), Is.True);
            panel.WeaponsList[net[1]].Disabled = true;
            panel.ToggleWeapons(net.Where(id => panel.WeaponKey(id) == "Num1"));
            Assert.That(Selected(0), Is.False, "Unavailable guns must not change the enabled part of a group toggle.");
            var fallback = new FireControllableEntry(net[0], default, "Remote weapon")
            {
                Prototype = "WeaponTurretBofors", WeaponType = ShipGunType.Energy
            };
            panel.UpdateStatus(new FireControlConsoleBoundInterfaceState(true, new[] { fallback }, nav));
            using (var published = System.Text.Json.JsonDocument.Parse(panel.TguiState().ToString()))
            {
                var entry = published.RootElement.GetProperty("entries")[0];
                Assert.That(entry.GetProperty("type").GetString(), Is.EqualTo("energy"), "The server's category wins over a stale client component.");
                Assert.That(entry.GetProperty("images").GetArrayLength(), Is.GreaterThan(0), "A remote gun still gets its prototype sprite outside PVS.");
            }
            panel.ClearWeapons();
            Assert.That(panel.WeaponsList, Is.Empty);
            foreach (var uid in ids) entities.DeleteEntity(uid);
        });
        await pair.CleanReturnAsync();
    }
}
