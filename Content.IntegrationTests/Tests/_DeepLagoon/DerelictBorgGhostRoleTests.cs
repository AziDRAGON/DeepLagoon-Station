using System.Linq;
using Content.Server.Ghost.Roles;
using Content.Server.Ghost.Roles.Components;
using Content.Shared.Damage;
using Content.Shared.Mind;
using Content.Shared.Mobs.Systems;
using Content.Shared.Silicons.Borgs.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class DerelictBorgGhostRoleTests
{
    // Keep the ownership test independent of ion storm role changes during mind transfer.
    [TestPrototypes]
    private const string Prototypes = """
        - type: entity
          parent: PlayerBorgDerelictGhostRole
          id: TestDerelictBorgWithoutStorms
          components:
          - type: StartIonStormed
            ionStormAmount: 0
        """;

    [Test]
    public async Task RemovingBrainCancelsRaffleAndRepairRestoresOneOffer()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var roles = entities.System<GhostRoleSystem>();
            var containers = entities.System<SharedContainerSystem>();
            var session = pair.Server.PlayerMan.Sessions.Single();
            var ghost = entities.SpawnEntity("MobObserver", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(session, ghost);
            var borg = entities.SpawnEntity("PlayerBorgDerelictGhostRole", map.GridCoords);
            var other = entities.SpawnEntity("PlayerBorgDerelictGhostRole", map.GridCoords);
            var slot = entities.GetComponent<BorgChassisComponent>(borg).BrainContainer;
            var brain = slot.ContainedEntity!.Value;
            var role = entities.GetComponent<GhostRoleComponent>(borg);
            var oldId = role.Identifier;

            Assert.That(Offers(entities, borg), Is.EqualTo(1));
            roles.Request(session, oldId);
            Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.True);
            Assert.That(containers.Remove(brain, slot), Is.True);
            Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.False);
            Assert.That(Offers(entities, borg), Is.Zero);
            Assert.That(Offers(entities, other), Is.EqualTo(1));

            Damage(entities, borg, 310);
            Assert.That(containers.Insert(brain, slot), Is.True);
            Assert.That(Offers(entities, borg), Is.Zero);
            Damage(entities, borg, -310);
            Assert.That(Offers(entities, borg), Is.EqualTo(1));
            Assert.That(role.Identifier, Is.Not.EqualTo(oldId));
            Assert.That(roles.Takeover(session, oldId), Is.False);
            Assert.That(session.AttachedEntity, Is.EqualTo(ghost));

            roles.Request(session, role.Identifier);
            Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.True);
            Damage(entities, borg, 210);
            Assert.That(entities.System<MobStateSystem>().IsCritical(borg), Is.True);
            Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.False);
            Assert.That(Offers(entities, borg), Is.Zero);
            Damage(entities, borg, -210);
            Assert.That(Offers(entities, borg), Is.EqualTo(1));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DeadChassisCannotBeTakenWhileOwnerIsInEjectedBrain()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var roles = entities.System<GhostRoleSystem>();
            var containers = entities.System<SharedContainerSystem>();
            var minds = entities.System<SharedMindSystem>();
            var borg = entities.SpawnEntity("TestDerelictBorgWithoutStorms", map.GridCoords);
            var slot = entities.GetComponent<BorgChassisComponent>(borg).BrainContainer;
            var brain = slot.ContainedEntity!.Value;
            var owner = minds.CreateMind(null);
            minds.TransferTo(owner, borg);
            Damage(entities, borg, 310);
            Assert.That(entities.System<MobStateSystem>().IsDead(borg), Is.True);
            Assert.That(containers.Remove(brain, slot), Is.True);
            Assert.That(owner.Comp.OwnedEntity, Is.EqualTo(brain));
            Assert.That(Offers(entities, borg), Is.Zero);
            var session = pair.Server.PlayerMan.Sessions.Single();
            var ghost = entities.SpawnEntity("MobObserver", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(session, ghost);
            var role = entities.GetComponent<GhostRoleComponent>(borg);
            roles.Request(session, role.Identifier);
            Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.False);
            Assert.That(roles.Takeover(session, role.Identifier), Is.False);
            Assert.That(session.AttachedEntity, Is.EqualTo(ghost));
            Assert.That(owner.Comp.OwnedEntity, Is.EqualTo(brain));

            Damage(entities, borg, -310);
            Assert.That(Offers(entities, borg), Is.Zero);
            Assert.That(containers.Insert(brain, slot), Is.True);
            Assert.That(owner.Comp.OwnedEntity, Is.EqualTo(borg));
            Assert.That(Offers(entities, borg), Is.Zero);
            minds.TransferTo(owner, null, createGhost: false);
            Assert.That(Offers(entities, borg), Is.EqualTo(1));

            // Positive control with the same observer and a now available chassis.
            roles.Request(session, role.Identifier);
            Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.True);
            Assert.That(roles.Takeover(session, role.Identifier), Is.True);
            Assert.That(session.AttachedEntity, Is.EqualTo(borg));
            Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.False);
            Assert.That(Offers(entities, borg), Is.Zero);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task InstalledBrainMindChangesCancelAndRestoreRaffleWithoutReinsertion()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var roles = entities.System<GhostRoleSystem>();
            var minds = entities.System<SharedMindSystem>();
            var session = pair.Server.PlayerMan.Sessions.Single();
            var ghost = entities.SpawnEntity("MobObserver", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(session, ghost);
            var borg = entities.SpawnEntity("TestDerelictBorgWithoutStorms", map.GridCoords);
            var slot = entities.GetComponent<BorgChassisComponent>(borg).BrainContainer;
            var brain = slot.ContainedEntity!.Value;
            var role = entities.GetComponent<GhostRoleComponent>(borg);
            var owner = minds.CreateMind(null);

            for (var i = 0; i < 2; i++)
            {
                var oldId = role.Identifier;
                roles.Request(session, oldId);
                Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.True);
                minds.TransferTo(owner, brain);
                Assert.That(owner.Comp.OwnedEntity, Is.EqualTo(brain));
                Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.False);
                Assert.That(Offers(entities, borg), Is.Zero);
                Assert.That(roles.Takeover(session, oldId), Is.False);

                minds.TransferTo(owner, null, createGhost: false);
                Assert.That(slot.ContainedEntity, Is.EqualTo(brain));
                Assert.That(Offers(entities, borg), Is.EqualTo(1));
                Assert.That(role.Identifier, Is.Not.EqualTo(oldId));
                roles.Request(session, oldId);
                Assert.That(entities.HasComponent<GhostRoleRaffleComponent>(borg), Is.False);
                Assert.That(session.AttachedEntity, Is.EqualTo(ghost));
            }
        });
        await pair.CleanReturnAsync();
    }

    private static int Offers(IEntityManager entities, EntityUid borg)
        => entities.System<GhostRoleSystem>().GetGhostRolesInfo(null)
            .Count(role => role.PreviewEntity == entities.GetNetEntity(borg));

    private static void Damage(IEntityManager entities, EntityUid borg, int amount)
        => entities.System<DamageableSystem>().TryChangeDamage(borg,
            new DamageSpecifier { DamageDict = { ["Blunt"] = amount } }, true);
}
