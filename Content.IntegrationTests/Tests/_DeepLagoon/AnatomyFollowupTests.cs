using System.Linq;
using System.Numerics;
using Content.Server.Administration.Systems;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Body.Systems;
using Content.Server.EntityEffects.Effects;
using Content.Server.Lathe;
using Content.Server.Medical;
using Content.Server.Medical.Components;
using Content.Server.Power.Components;
using Content.Server.Research.Systems;
using Content.Server.Vampiric;
using Content.Server._Shitmed.Medical.Surgery;
using Content.Shared._DeepLagoon.Medical;
using Content.Shared._Shitmed.Medical.Surgery;
using Content.Shared._Shitmed.Medical.Surgery.Conditions;
using Content.Shared._Shitmed.Medical.Surgery.Steps.Parts;
using Content.Shared._Shitmed.Medical.Surgery.Traumas.Components;
using Content.Shared._Shitmed.Medical.Surgery.Traumas.Systems;
using Content.Shared._Shitmed.Medical.Surgery.Wounds;
using Content.Shared._Shitmed.Medical.Surgery.Wounds.Components;
using Content.Shared._Shitmed.Medical.Surgery.Wounds.Systems;
using Content.Shared._Shitmed.Targeting;
using Content.Shared.Armor;
using Content.Shared.Atmos;
using Content.Shared.Body.Part;
using Content.Shared.Buckle;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.EntityEffects;
using Content.Shared.FixedPoint;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Inventory;
using Content.Shared.Materials;
using Content.Shared.MedicalScanner;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared._Shitmed.CCVar;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Research.Prototypes;
using Content.Shared.Tag;
using Robust.Shared.GameObjects;
using Robust.Shared.Containers;
using Robust.Shared.Localization;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

#nullable enable annotations

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class AnatomyFollowupTests
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task SurgicalRepairRestoresAnatomicalIntegrityAndFinishesAfterClosure(bool complex, bool dead)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(SurgeryCVars.TraceIntegrity, true);
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var machine = entities.SpawnEntity("Autodoc", map.GridCoords);
            SetUpSurgicalAccess(entities, map.GridCoords, patient, researched: complex, console: complex);
            var anatomy = entities.System<BodySystem>();
            var arm = anatomy.GetBodyChildrenOfType(patient, BodyPartType.Arm, symmetry: BodyPartSymmetry.Left).Single().Id;
            var torso = anatomy.GetBodyChildrenOfType(patient, BodyPartType.Torso).Single().Id;
            var woundSystem = entities.System<WoundSystem>();
            DamagePart(arm, 8.75f);
            DamagePart(torso, 112.5f);
            EntityUid? staleTrauma = null;
            if (complex)
            {
                var destroyedOrgan = entities.SpawnEntity("OrganHumanHeart", map.GridCoords);
                var wound = woundSystem.GetWoundableWounds(torso).Single();
                staleTrauma = entities.System<TraumaSystem>().AddTrauma(destroyedOrgan,
                    (torso, entities.GetComponent<WoundableComponent>(torso)),
                    (wound.Owner, entities.GetComponent<TraumaInflicterComponent>(wound)), "OrganDamage", 10);
                entities.DeleteEntity(destroyedOrgan);
            }
            var damage = entities.System<DamageableSystem>();
            var damageable = entities.GetComponent<DamageableComponent>(patient);
            damage.SetAllDamage(patient, damageable, 0);
            var mobState = entities.System<MobStateSystem>();
            if (dead)
                mobState.ChangeMobState(patient, MobState.Dead);

            var operatedPart = complex ? torso : arm;
            var root = complex ? "DeepLagoonSurgeryTendWoundsAdvanced" : "DeepLagoonSurgeryTendWounds";
            var surgery = entities.System<SharedSurgerySystem>();
            var finished = false;
            var steps = 0;
            while (steps++ < 30 && surgery.TryGetAutodocStep(machine, patient, operatedPart, root,
                       out var procedure, out var step, out _, out _))
            {
                Assert.That(surgery.CompleteAutodocStep(machine, patient, operatedPart, root,
                    procedure, step, out finished), Is.True);
                if (finished)
                    break;
            }

            Assert.That(finished, Is.True);
            Assert.That(entities.HasComponent<IncisionOpenComponent>(operatedPart), Is.False);
            Assert.That(surgery.TryGetAutodocStep(machine, patient, operatedPart, root, out _, out _, out _, out _), Is.False);
            Assert.That(woundSystem.TryGetPartIntegrity(arm, out var armIntegrity, out var armCap), Is.True);
            Assert.That(armIntegrity, Is.EqualTo(armCap));
            Assert.That(woundSystem.TryGetPartIntegrity(torso, out var torsoIntegrity, out var torsoCap), Is.True);
            Assert.That(torsoIntegrity, Is.EqualTo(complex ? torsoCap : torsoCap - FixedPoint2.New(112.5f)));
            Assert.That(entities.GetComponent<WoundableComponent>(operatedPart).WoundableSeverity, Is.EqualTo(WoundableSeverity.Healthy));
            Assert.That(damageable.TotalDamage.Float(), Is.Zero);
            Assert.That(mobState.IsDead(patient), Is.EqualTo(dead));
            if (staleTrauma is { } obsolete)
                Assert.That(entities.IsQueuedForDeletion(obsolete), Is.True);

            var analyzer = entities.System<HealthAnalyzerSystem>();
            for (var scanNumber = 0; scanNumber < 2; scanNumber++)
            {
                var scan = new HealthAnalyzerScannedUserMessage(entities.GetNetEntity(patient), 0, 1,
                    true, false, false, false, null, entities.GetNetEntity(operatedPart));
                analyzer.PopulateDiagnostics(patient, operatedPart, scan);
                Assert.That(scan.TraumaDiagnosticFractions[0], Is.EqualTo(1f));
            }

            void DamagePart(EntityUid part, float amount)
            {
                entities.System<DamageableSystem>().TryChangeDamage(part,
                    new DamageSpecifier { DamageDict = { ["Blunt"] = FixedPoint2.New(amount) } },
                    ignoreResistances: true, canSever: false, originFlag: DamageableSystem.DamageOriginFlag.Chemical);
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false, false, false, false)]
    [TestCase(true, false, true, true)]
    [TestCase(true, true, false, true)]
    [TestCase(true, true, true, false)]
    [TestCase(true, true, true, true)]
    public async Task TissueRepairRespectsItsScopeAndSurgicalAccess(bool complex, bool researched, bool console, bool table)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var machine = entities.SpawnEntity("Autodoc", map.GridCoords);
            SetUpSurgicalAccess(entities, map.GridCoords, patient, researched, console, table);
            var body = entities.System<BodySystem>();
            var torso = body.GetBodyChildrenOfType(patient, BodyPartType.Torso).Single().Id;
            var hand = body.GetBodyChildrenOfType(patient, BodyPartType.Hand).First().Id;
            var foot = body.GetBodyChildrenOfType(patient, BodyPartType.Foot).First().Id;
            var damage = entities.System<DamageableSystem>();
            var hit = new DamageSpecifier { DamageDict = { ["Heat"] = 8 } };
            damage.TryChangeDamage(hand, hit, true);
            damage.TryChangeDamage(foot, hit, true);
            var bone = entities.GetComponent<WoundableComponent>(hand).Bone!.ContainedEntities.Single();
            var boneComp = entities.GetComponent<BoneComponent>(bone);
            entities.System<TraumaSystem>().SetBoneIntegrity(bone, 0, boneComp);

            var surgery = entities.System<SurgerySystem>();
            var rootId = complex ? "DeepLagoonSurgeryTendWoundsBurnAdvanced" : "DeepLagoonSurgeryTendWoundsBurn";
            var stepId = complex ? "DeepLagoonSurgeryStepRepairTissuesBurnAdvanced" : "DeepLagoonSurgeryStepRepairTissuesBurn";
            var root = surgery.GetSingleton(rootId)!.Value;
            var step = surgery.GetSingleton(stepId)!.Value;
            var site = complex ? torso : hand;
            var available = !complex || researched && console && table;
            var validity = new SurgeryValidEvent(patient, site);
            entities.EventBus.RaiseLocalEvent(root, ref validity);
            Assert.That(validity.Cancelled, Is.EqualTo(!available));
            Assert.That(surgery.IsStepComplete(patient, site, stepId, root), Is.False);
            for (var i = 0; i < 20 && !surgery.IsStepComplete(patient, site, stepId, root); i++)
            {
                var repair = new SurgeryStepEvent(machine, patient, site, [machine], root);
                entities.EventBus.RaiseLocalEvent(step, ref repair);
            }

            Assert.That(surgery.IsStepComplete(patient, site, stepId, root), Is.EqualTo(available));
            var wounds = entities.System<WoundSystem>();
            Assert.That(wounds.TryGetPartIntegrity(hand, out var handIntegrity, out var handCap), Is.True);
            Assert.That(handIntegrity == handCap, Is.EqualTo(available));
            Assert.That(wounds.TryGetPartIntegrity(foot, out var footIntegrity, out var footCap), Is.True);
            Assert.That(footIntegrity == footCap, Is.EqualTo(complex && available));
            Assert.That(boneComp.BoneIntegrity.Float(), Is.Zero);
        });
        await pair.CleanReturnAsync();
    }

    private static void SetUpSurgicalAccess(IEntityManager entities, EntityCoordinates coords, EntityUid patient,
        bool researched = true, bool console = true, bool table = true)
    {
        EntityUid? server = null;
        if (researched)
        {
            server = entities.SpawnEntity("ResearchAndDevelopmentServer", coords);
            entities.System<ResearchSystem>().AddTechnology(server.Value, "DeepLagoonAdvancedSurgery");
        }
        if (console)
        {
            var terminal = entities.SpawnEntity("DeepLagoonSurgeryConsole", coords);
            entities.GetComponent<ApcPowerReceiverComponent>(terminal).Powered = true;
            if (server != null)
                entities.System<ResearchSystem>().RegisterClient(terminal, server.Value);
        }
        if (table)
        {
            var operatingTable = entities.SpawnEntity("OperatingTable", coords);
            Assert.That(entities.System<SharedBuckleSystem>().TryBuckle(patient, patient, operatingTable), Is.True);
        }
    }

    [Test]
    public async Task AutodocBoardOnlyGrantsClothingAccessWhileInstalled()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var machine = entities.SpawnEntity("Autodoc", map.GridCoords);
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var suit = entities.SpawnEntity("ClothingUniformJumpsuitColorGrey", map.GridCoords);
            Assert.That(entities.System<InventorySystem>().TryEquip(patient, suit, "jumpsuit", force: true), Is.True);
            var torso = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Torso).Single().Id;
            var surgery = entities.System<SurgerySystem>();
            Assert.That(surgery.CanAutodocAccessIncision(machine, patient, torso), Is.False);
            var board = entities.SpawnEntity("DeepLagoonAutodocSurgicalAccessBoard", map.GridCoords);
            var slot = DeepLagoonAutodocComponent.SurgicalAccessSlot;
            var items = entities.System<ItemSlotsSystem>();
            var fab = entities.SpawnEntity("MedicalTechFab", map.GridCoords);
            var server = entities.SpawnEntity("ResearchAndDevelopmentServer", map.GridCoords);
            var research = entities.System<ResearchSystem>();
            research.RegisterClient(fab, server);
            var lathe = entities.System<LatheSystem>();
            Assert.That(lathe.TryGetAvailableRecipes(fab, out var before), Is.True);
            Assert.That(before!.Contains("DeepLagoonAutodocSurgicalAccessBoard"), Is.False);
            research.AddTechnology(server, "DeepLagoonExpertSurgery");
            Assert.That(lathe.TryGetAvailableRecipes(fab, out var after), Is.True);
            Assert.That(after!.Contains("DeepLagoonAutodocSurgicalAccessBoard"), Is.True);

            var installer = entities.SpawnEntity("MobHuman", map.GridCoords);
            Assert.That(entities.System<SharedHandsSystem>().TryPickupAnyHand(installer, board), Is.True);
            entities.EventBus.RaiseLocalEvent(machine, new InteractUsingEvent(installer, board, machine, map.GridCoords));
            Assert.That(surgery.CanAutodocAccessIncision(machine, patient, torso), Is.True);
            Assert.That(entities.System<DeepLagoonSurgeryResearchSystem>().HasComplexAccess(patient), Is.False);
            Assert.That(items.TryInsert(machine, slot, entities.SpawnEntity("DeepLagoonAutodocSurgicalAccessBoard", map.GridCoords), null), Is.False);
            Assert.That(items.TryEject(machine, slot, null, out var ejected), Is.True);
            Assert.That(ejected, Is.EqualTo(board));
            Assert.That(surgery.CanAutodocAccessIncision(machine, patient, torso), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LimbIntegrityAndSeverityReplicateAfterRejuvenate()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        EntityUid patient = default;
        EntityUid analyzer = default;
        EntityUid armPart = default;
        NetEntity netArm = default;
        await pair.Server.WaitAssertion(() =>
        {
            patient = server.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), patient);
            armPart = server.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Arm).First().Id;
            netArm = server.GetNetEntity(armPart);
            var hit = new DamageSpecifier { DamageDict = { ["Heat"] = 35 } };
            server.System<DamageableSystem>().TryChangeDamage(armPart, hit, true, canSever: false,
                originFlag: DamageableSystem.DamageOriginFlag.Chemical);
            analyzer = server.SpawnEntity("HandheldHealthAnalyzer", map.GridCoords);
            var ui = server.System<SharedUserInterfaceSystem>();
            Assert.That(ui.TryOpenUi(patient, SurgeryUIKey.Key, patient), Is.True);
            Assert.That(ui.TryOpenUi(analyzer, HealthAnalyzerUiKey.Key, patient), Is.True);
            server.System<HealthAnalyzerSystem>().BeginAnalyzingEntity(
                (analyzer, server.GetComponent<HealthAnalyzerComponent>(analyzer)), patient, armPart);
            Assert.That(ui.TryGetUiState<SurgeryBuiState>(patient, SurgeryUIKey.Key, out var state), Is.True);
            Assert.That(state!.Choices[netArm], Does.Contain(new EntProtoId("DeepLagoonSurgeryTendWoundsBurn")));
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var arm = client.GetEntity(netArm);
            Assert.That(client.System<WoundSystem>().TryGetPartIntegrity(arm, out var current, out var max), Is.True);
            Assert.That(current.Float(), Is.LessThan(max.Float()));
            Assert.That(client.GetComponent<WoundableComponent>(arm).WoundableSeverity, Is.Not.EqualTo(WoundableSeverity.Healthy));
        });

        await pair.Server.WaitAssertion(() =>
        {
            var ui = server.System<SharedUserInterfaceSystem>();
            ui.CloseUi(patient, SurgeryUIKey.Key, patient);
            ui.CloseUi(analyzer, HealthAnalyzerUiKey.Key, patient);
            server.System<RejuvenateSystem>().PerformRejuvenate(patient);
            Assert.That(ui.TryOpenUi(patient, SurgeryUIKey.Key, patient), Is.True);
            Assert.That(ui.TryOpenUi(analyzer, HealthAnalyzerUiKey.Key, patient), Is.True);
            Assert.That(ui.TryGetUiState<SurgeryBuiState>(patient, SurgeryUIKey.Key, out var reopened), Is.True);
            Assert.That(reopened!.Choices[netArm], Does.Not.Contain(new EntProtoId("DeepLagoonSurgeryTendWoundsBurn")));
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() =>
        {
            var arm = client.GetEntity(netArm);
            Assert.That(client.System<WoundSystem>().TryGetPartIntegrity(arm, out var current, out var max), Is.True);
            Assert.That(current, Is.EqualTo(max));
            Assert.That(client.GetComponent<WoundableComponent>(arm).WoundableSeverity, Is.EqualTo(WoundableSeverity.Healthy));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RejuvenateClearsRealTraumasFromTheNextScanAtZeroGeneralDamage()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var arm = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Arm).First().Id;
            var anatomy = entities.GetComponent<WoundableComponent>(arm);
            var damage = entities.System<DamageableSystem>();
            damage.TryChangeDamage(arm, new DamageSpecifier { DamageDict = { ["Heat"] = 25 } }, true,
                canSever: false, originFlag: DamageableSystem.DamageOriginFlag.Chemical);
            var trauma = entities.System<TraumaSystem>();
            Assert.That(trauma.TryInflictTrauma((arm, anatomy), "VeinsDamage", 40), Is.True);
            Assert.That(trauma.TryInflictTrauma((arm, anatomy), "Shrapnel", 40), Is.True);
            damage.SetAllDamage(patient, entities.GetComponent<DamageableComponent>(patient), 0);
            var analyzer = entities.System<HealthAnalyzerSystem>();
            var before = Scan();
            Assert.That(before.TraumaDiagnostics, Has.Count.GreaterThanOrEqualTo(3));
            Assert.That(before.TraumaDiagnosticFractions[0], Is.LessThan(1f));

            entities.System<RejuvenateSystem>().PerformRejuvenate(patient);
            Assert.That(trauma.HasWoundableTrauma(arm), Is.False);
            Assert.That(anatomy.WoundableSeverity, Is.EqualTo(WoundableSeverity.Healthy));
            var after = Scan();
            Assert.That(after.TraumaDiagnostics, Has.Count.EqualTo(1));
            Assert.That(after.TraumaDiagnosticFractions[0], Is.EqualTo(1f));

            HealthAnalyzerScannedUserMessage Scan()
            {
                var result = new HealthAnalyzerScannedUserMessage(entities.GetNetEntity(patient), 0, 1,
                    true, false, false, false, null, entities.GetNetEntity(arm));
                analyzer.PopulateDiagnostics(patient, arm, result);
                return result;
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestPrototypes]
    private const string ArmorPrototypes = """
        - type: entity
          id: TestAnatomyHelmet
          parent: ClothingHeadBase
          components:
          - type: Armor
            coverage: Head
            coveredExplosionCoefficient: 0.4
            modifiers:
              coefficients:
                Blunt: 0.5
        """;

    [Test]
    public async Task OpenIncisionsSlowMovementUntilClosedOrDetached()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var body = entities.System<BodySystem>();
            var torso = body.GetBodyChildrenOfType(patient, BodyPartType.Torso).Single().Id;
            var arm = body.GetBodyChildrenOfType(patient, BodyPartType.Arm, symmetry: BodyPartSymmetry.Right).Single().Id;
            var hand = body.GetBodyChildrenOfType(patient, BodyPartType.Hand, symmetry: BodyPartSymmetry.Right).Single().Id;
            var speed = entities.GetComponent<MovementSpeedModifierComponent>(patient);
            var walk = speed.WalkSpeedModifier;
            var sprint = speed.SprintSpeedModifier;

            entities.AddComponent<IncisionOpenComponent>(torso);
            Assert.That(speed.WalkSpeedModifier, Is.EqualTo(walk * 0.95f).Within(0.001f));
            entities.AddComponent<IncisionOpenComponent>(hand);
            Assert.That(speed.WalkSpeedModifier, Is.EqualTo(walk * 0.90f).Within(0.001f));
            Assert.That(speed.SprintSpeedModifier, Is.EqualTo(sprint * 0.90f).Within(0.001f));

            var incisions = entities.GetComponent<DeepLagoonOpenIncisionsComponent>(patient);
            var transform = entities.GetComponent<TransformComponent>(patient);
            var coordinates = transform.Coordinates;
            var move = new MoveEvent((patient, transform, entities.GetComponent<MetaDataComponent>(patient)),
                coordinates, coordinates.Offset(Vector2.UnitX / 4), transform.LocalRotation, transform.LocalRotation);
            entities.EventBus.RaiseLocalEvent(patient, ref move);
            Assert.That(incisions.NextWarning, Is.EqualTo(TimeSpan.Zero));

            var mover = entities.GetComponent<InputMoverComponent>(patient);
            mover.HeldMoveButtons = MoveButtons.Right;
            entities.EventBus.RaiseLocalEvent(patient, ref move);
            var nextWarning = incisions.NextWarning;
            Assert.That(nextWarning, Is.GreaterThan(pair.Server.Timing.CurTime));
            entities.EventBus.RaiseLocalEvent(patient, ref move);
            Assert.That(incisions.NextWarning, Is.EqualTo(nextWarning));
            mover.HeldMoveButtons = MoveButtons.None;

            var (parent, slot) = body.GetParentPartAndSlotOrNull(arm).Value;
            var (handParent, handSlot) = body.GetParentPartAndSlotOrNull(hand).Value;
            Assert.That(body.DetachPart(parent, slot, arm), Is.True);
            Assert.That(speed.WalkSpeedModifier, Is.EqualTo(walk * 0.95f).Within(0.001f));
            Assert.That(body.AttachPart(parent, slot, arm), Is.True);
            Assert.That(speed.WalkSpeedModifier, Is.EqualTo(walk * 0.95f).Within(0.001f));
            Assert.That(body.AttachPart(handParent, handSlot, hand), Is.True);
            Assert.That(speed.WalkSpeedModifier, Is.EqualTo(walk * 0.90f).Within(0.001f));

            entities.RemoveComponent<IncisionOpenComponent>(hand);
            Assert.That(speed.WalkSpeedModifier, Is.EqualTo(walk * 0.95f).Within(0.001f));
            entities.RemoveComponent<IncisionOpenComponent>(torso);
            Assert.That(entities.HasComponent<DeepLagoonOpenIncisionsComponent>(patient), Is.False);
            Assert.That(speed.WalkSpeedModifier, Is.EqualTo(walk).Within(0.001f));
            Assert.That(speed.SprintSpeedModifier, Is.EqualTo(sprint).Within(0.001f));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MobHuman")]
    [TestCase("MobIPC")]
    [TestCase("MobSynth")]
    [TestCase("MobResomi")]
    [TestCase("MobFeroxi")]
    [TestCase("MobHuman", "SpeedRightLeg")]
    public async Task LocalIntegrityRecoversThroughHealingAndRejuvenate(string prototype, string? replacement = null)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var patient = entities.SpawnEntity(prototype, map.GridCoords);
            var body = entities.System<BodySystem>();
            var arm = body.GetBodyChildrenOfType(patient, BodyPartType.Arm).First().Id;
            if (replacement != null)
            {
                var leg = body.GetBodyChildrenOfType(patient, BodyPartType.Leg, symmetry: BodyPartSymmetry.Right).Single().Id;
                var (parent, slot) = body.GetParentPartAndSlotOrNull(leg).Value;
                var donor = entities.SpawnEntity(replacement, map.GridCoords);
                Assert.That(body.DetachPart(parent, slot, leg), Is.True);
                Assert.That(body.AttachPart(parent, slot, donor), Is.True);
                arm = donor;
            }
            var wounds = entities.System<WoundSystem>();
            var damage = entities.System<DamageableSystem>();
            Assert.That(wounds.TryGetPartIntegrity(arm, out var healthy, out var maximum), Is.True);
            Assert.That(healthy, Is.EqualTo(maximum));

            var delta = new DamageSpecifier();
            delta.DamageDict["Blunt"] = 3;
            damage.TryChangeDamage(arm, delta, ignoreResistances: true, canSever: false);
            Assert.That(wounds.TryGetPartIntegrity(arm, out var injured, out _), Is.True);
            Assert.That(injured.Float(), Is.LessThan(healthy.Float()));

            damage.TryChangeDamage(arm, delta * -1, ignoreResistances: true, canSever: false);
            Assert.That(wounds.TryGetPartIntegrity(arm, out var healed, out _), Is.True);
            Assert.That(healed, Is.EqualTo(healthy));

            damage.TryChangeDamage(arm, delta, ignoreResistances: true, canSever: false);
            foreach (var (part, _) in body.GetBodyChildren(patient).ToArray())
                damage.TryChangeDamage(part, delta, ignoreResistances: true, canSever: false,
                    originFlag: DamageableSystem.DamageOriginFlag.Chemical);
            entities.System<RejuvenateSystem>().PerformRejuvenate(patient);
            Assert.That(wounds.TryGetPartIntegrity(arm, out healed, out _), Is.True);
            Assert.That(healed, Is.EqualTo(healthy));
            foreach (var (part, _) in body.GetBodyChildren(patient))
                if (wounds.TryGetPartIntegrity(part, out var current, out var limit))
                    Assert.That(current, Is.EqualTo(limit), part.ToString());
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("Medicine")]
    [TestCase("Bandage")]
    [TestCase("Surgery")]
    [TestCase("Rejuvenate")]
    public async Task ResidualWoundIsDiagnosedAndTreatedAtZeroGeneralDamage(string treatment)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var patient = entities.SpawnEntity("MobResomi", map.GridCoords);
            var torso = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Torso).Single().Id;
            var damage = entities.System<DamageableSystem>();
            var wounds = entities.System<WoundSystem>();
            var hit = new DamageSpecifier();
            hit.DamageDict["Blunt"] = FixedPoint2.New(57.6f);
            damage.TryChangeDamage(torso, hit, ignoreResistances: true, canSever: false,
                originFlag: DamageableSystem.DamageOriginFlag.Chemical);
            damage.SetAllDamage(patient, entities.GetComponent<DamageableComponent>(patient), 0);

            Assert.That(entities.GetComponent<DamageableComponent>(patient).TotalDamage.Float(), Is.Zero);
            Assert.That(entities.GetComponent<DamageableComponent>(torso).TotalDamage.Float(), Is.Zero);
            Assert.That(wounds.TryGetPartIntegrity(torso, out var current, out var maximum), Is.True);
            Assert.That(maximum.Float(), Is.EqualTo(600));
            Assert.That(current.Float(), Is.EqualTo(542.4f).Within(0.03f));
            var analyzer = entities.System<HealthAnalyzerSystem>();
            var scan = new HealthAnalyzerScannedUserMessage(entities.GetNetEntity(patient), 0, 1,
                true, false, false, false, null, entities.GetNetEntity(torso));
            analyzer.PopulateDiagnostics(patient, torso, scan);
            Assert.That(scan.TraumaDiagnostics, Has.Count.EqualTo(1));
            Assert.That(scan.TraumaDiagnosticFractions[0], Is.LessThan(1f));

            switch (treatment)
            {
                case "Medicine":
                    new HealthChange { Damage = hit * -2f }.Effect(new EntityEffectReagentArgs(
                        patient, entities, null, null, 1, null, null, 1));
                    break;
                case "Bandage":
                    entities.System<TagSystem>().TryAddTag(patient, "InstantDoAfters");
                    var bandage = entities.SpawnEntity("MedicatedSuture", map.GridCoords);
                    Assert.That(entities.System<SharedHandsSystem>().TryPickupAnyHand(patient, bandage), Is.True);
                    for (var i = 0; i < 10 && current < maximum; i++)
                    {
                        var use = new UseInHandEvent(patient);
                        entities.EventBus.RaiseLocalEvent(bandage, use);
                        Assert.That(use.Handled, Is.True);
                        wounds.TryGetPartIntegrity(torso, out current, out _);
                    }
                    break;
                case "Surgery":
                    var surgery = entities.System<SurgerySystem>();
                    const string stepId = "DeepLagoonSurgeryStepRepairTissues";
                    var operation = surgery.GetSingleton("DeepLagoonSurgeryTendWounds").Value;
                    var step = surgery.GetSingleton(stepId).Value;
                    var machine = entities.SpawnEntity("Autodoc", map.GridCoords);
                    Assert.That(surgery.IsStepComplete(patient, torso, stepId, operation), Is.False);
                    for (var i = 0; i < 20 && !surgery.IsStepComplete(patient, torso, stepId, operation); i++)
                    {
                        var repair = new SurgeryStepEvent(machine, patient, torso, [machine], operation);
                        entities.EventBus.RaiseLocalEvent(step, ref repair);
                    }
                    Assert.That(surgery.IsStepComplete(patient, torso, stepId, operation), Is.True);
                    break;
                case "Rejuvenate":
                    entities.System<RejuvenateSystem>().PerformRejuvenate(patient);
                    break;
            }

            Assert.That(wounds.TryGetPartIntegrity(torso, out current, out _), Is.True);
            Assert.That(current, Is.EqualTo(maximum));
            var after = new HealthAnalyzerScannedUserMessage(entities.GetNetEntity(patient), 0, 1,
                true, false, false, false, null, entities.GetNetEntity(torso));
            analyzer.PopulateDiagnostics(patient, torso, after);
            Assert.That(after.TraumaDiagnostics, Has.Count.EqualTo(1));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task NaturalHealingRepairsAResidualWoundAtZeroGeneralDamage()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var entities = pair.Server.EntMan;
        var map = EntityUid.Invalid;
        var torso = EntityUid.Invalid;
        await pair.Server.WaitAssertion(() =>
        {
            map = entities.System<SharedMapSystem>().CreateMap(out var mapId);
            var air = new float[Atmospherics.AdjustedNumberOfGases];
            air[(int) Gas.Oxygen] = 21.82f;
            air[(int) Gas.Nitrogen] = 82.10f;
            entities.System<AtmosphereSystem>().SetMapAtmosphere(map, false, new GasMixture(air, Atmospherics.T20C));
            var patient = entities.SpawnEntity("MobResomi", new MapCoordinates(0, 0, mapId));
            torso = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Torso).Single().Id;
            var damage = entities.System<DamageableSystem>();
            var hit = new DamageSpecifier();
            hit.DamageDict["Blunt"] = FixedPoint2.New(0.06f);
            damage.TryChangeDamage(torso, hit, ignoreResistances: true, canSever: false);
            damage.SetAllDamage(patient, entities.GetComponent<DamageableComponent>(patient), 0);
            Assert.That(entities.System<WoundSystem>().TryGetPartIntegrity(torso, out var current, out var maximum), Is.True);
            Assert.That(current, Is.LessThan(maximum));
        });

        await pair.Server.WaitRunTicks(pair.Server.Timing.TickRate * 10);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.System<WoundSystem>().TryGetPartIntegrity(torso, out var current, out var maximum), Is.True);
            Assert.That(current, Is.EqualTo(maximum));
            entities.DeleteEntity(map);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("Oculine", "eyes")]
    [TestCase("Mannitol", "brain")]
    public async Task MedicineRepairsOnlyTheIntendedOrganAndScalesWithDose(string reagent, string slot)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var organs = entities.System<BodySystem>().GetBodyOrgans(patient).ToArray();
            var (target, organ) = organs.Single(organ => organ.Component.SlotId == slot);
            var (liverId, liver) = organs.Single(organ => organ.Component.SlotId == "liver");
            var trauma = entities.System<TraumaSystem>();
            var proto = pair.Server.ResolveDependency<IPrototypeManager>().Index<ReagentPrototype>(reagent);
            var effect = proto.Metabolisms!["Medicine"].Effects.OfType<HealOrganIntegrity>().Single();
            trauma.TrySetOrganDamageModifier(target, 20, target, "test");
            trauma.TrySetOrganDamageModifier(liverId, 20, liverId, "test");
            var before = organ.OrganIntegrity;
            var liverBefore = liver.OrganIntegrity;

            effect.Effect(new EntityEffectReagentArgs(patient, entities, null, null, 1, proto, null, 1));
            Assert.That((organ.OrganIntegrity - before).Float(), Is.EqualTo(2.5f));
            Assert.That(organ.OrganIntegrity.Float(), Is.LessThan(organ.IntegrityCap.Float()));
            Assert.That(liver.OrganIntegrity, Is.EqualTo(liverBefore));
            for (var dose = 0; dose < 7; dose++)
                effect.Effect(new EntityEffectReagentArgs(patient, entities, null, null, 1, proto, null, 1));
            Assert.That(organ.OrganIntegrity, Is.EqualTo(organ.IntegrityCap));
            Assert.That(entities.HasComponent<DeepLagoonOrganFunctionsComponent>(patient), Is.False);

            if (slot == "eyes")
            {
                var body = entities.System<BodySystem>();
                var head = body.GetBodyChildrenOfType(patient, BodyPartType.Head).Single().Id;
                var cyberneticEyes = entities.SpawnEntity("BasicCyberneticEyes", map.GridCoords);
                Assert.That(body.RemoveOrgan(target), Is.True);
                Assert.That(body.InsertOrgan(head, cyberneticEyes, "eyes"), Is.True);
                trauma.TrySetOrganDamageModifier(cyberneticEyes, 10, cyberneticEyes, "test");
                var cybernetic = entities.GetComponent<Content.Shared.Body.Organ.OrganComponent>(cyberneticEyes);
                var damaged = cybernetic.OrganIntegrity;
                effect.Effect(new EntityEffectReagentArgs(patient, entities, null, null, 5, proto, null, 1));
                Assert.That(cybernetic.OrganIntegrity, Is.EqualTo(damaged));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LocalArmorUsesExistingCoefficientExactlyOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var armored = entities.SpawnEntity("MobHuman", map.GridCoords);
            var unarmored = entities.SpawnEntity("MobHuman", map.GridCoords);
            var helmet = entities.SpawnEntity("TestAnatomyHelmet", map.GridCoords);
            Assert.That(entities.System<InventorySystem>().TryEquip(armored, helmet, "head", force: true), Is.True);

            var armoredHead = Strike(armored, BodyPartType.Head, BodyPartSymmetry.None, TargetBodyPart.Head);
            var unarmoredHead = Strike(unarmored, BodyPartType.Head, BodyPartSymmetry.None, TargetBodyPart.Head);
            Assert.That(armoredHead.Local, Is.EqualTo(unarmoredHead.Local * 0.5f).Within(0.02f));
            Assert.That(armoredHead.Body, Is.EqualTo(unarmoredHead.Body * 0.5f).Within(0.02f));

            var armoredLeg = Strike(armored, BodyPartType.Leg, BodyPartSymmetry.Left, TargetBodyPart.LeftLeg);
            var unarmoredLeg = Strike(unarmored, BodyPartType.Leg, BodyPartSymmetry.Left, TargetBodyPart.LeftLeg);
            Assert.That(armoredLeg.Local, Is.EqualTo(unarmoredLeg.Local).Within(0.02f));
            Assert.That(armoredLeg.Body, Is.EqualTo(unarmoredLeg.Body).Within(0.02f));

            var protection = entities.System<SharedArmorSystem>().GetAnatomicalBlastScales(armored)!;
            const float average = (0.4f + 5f) / 6f;
            Assert.That(protection[TargetBodyPart.Head] * average, Is.EqualTo(0.4f).Within(0.0001f));
            Assert.That(protection[TargetBodyPart.LeftLeg] * average, Is.EqualTo(1f).Within(0.0001f));

            (float Local, float Body) Strike(EntityUid patient, BodyPartType type, BodyPartSymmetry side, TargetBodyPart target)
            {
                var limb = entities.System<BodySystem>().GetBodyChildrenOfType(patient, type, symmetry: side).Single().Id;
                var wounds = entities.System<WoundSystem>();
                wounds.TryGetPartIntegrity(limb, out var before, out _);
                var hit = new DamageSpecifier();
                hit.DamageDict["Blunt"] = 8;
                var delta = entities.System<DamageableSystem>().TryChangeDamage(patient, hit, canSever: false, targetPart: target);
                wounds.TryGetPartIntegrity(limb, out var after, out _);
                return ((before - after).Float(), delta!.GetTotal().Float());
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MedicalStitches", false)]
    [TestCase("OmnimedTool", false)]
    [TestCase("MedicalStitches", true)]
    public async Task VesselRepairUsesEitherAdvertisedTool(string prototype, bool wholeBody)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();

            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            if (wholeBody)
                SetUpSurgicalAccess(entities, map.GridCoords, patient);
            var tool = entities.SpawnEntity(prototype, map.GridCoords);
            Assert.That(entities.System<SharedHandsSystem>().TryPickupAnyHand(patient, tool), Is.True);
            var torso = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Torso).Single().Id;
            var trauma = entities.System<TraumaSystem>();
            Assert.That(trauma.TryInflictTrauma((torso, entities.GetComponent<WoundableComponent>(torso)), "VeinsDamage", 40), Is.True);
            var leg = entities.System<BodySystem>().GetBodyChildrenOfType(patient, BodyPartType.Leg).First().Id;
            Assert.That(trauma.TryInflictTrauma((leg, entities.GetComponent<WoundableComponent>(leg)), "VeinsDamage", 40), Is.True);

            var damage = entities.System<DamageableSystem>();
            damage.SetAllDamage(patient, entities.GetComponent<DamageableComponent>(patient), 0);
            var healing = new DamageSpecifier();
            healing.DamageDict["Piercing"] = -100;
            damage.TryChangeDamage(torso, healing, ignoreResistances: true, canSever: false);
            Assert.That(trauma.HasWoundableTrauma(torso, "VeinsDamage"), Is.True);

            var surgery = entities.System<SurgerySystem>();
            var step = surgery.GetSingleton(wholeBody ? "DLSurgeryStepRestoreAllVessels" : "DLSurgeryStepRepairVessels").Value;
            var tools = surgery.GetStepToolRequirements(step);
            Assert.That(tools, Does.Contain(Loc.GetString("dl-surgery-tool-stitches")));
            Assert.That(tools, Does.Contain(prototypes.Index<EntityPrototype>("OmnimedTool").Name));
            Assert.That(surgery.CanPerformStep(patient, patient, torso, step, false), Is.True);
            var root = wholeBody ? "DLSurgeryRestoreAllVessels" : "DLSurgeryStopInternalBleeding";
            var repair = new SurgeryStepEvent(patient, patient, torso, [tool], surgery.GetSingleton(root).Value);
            entities.EventBus.RaiseLocalEvent(step, ref repair);
            Assert.That(trauma.HasWoundableTrauma(torso, "VeinsDamage"), Is.False);
            Assert.That(trauma.HasWoundableTrauma(leg, "VeinsDamage"), Is.EqualTo(!wholeBody));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MedicalTechFabPrintsSurgicalSuturesAndKitsSupplyThem()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var printer = entities.SpawnEntity("MedicalTechFab", map.GridCoords);
            entities.GetComponent<ApcPowerReceiverComponent>(printer).Powered = true;
            var lathe = entities.System<LatheSystem>();
            lathe.SetLatheMultipliers(printer, materialUse: 1f, time: 0f);
            var recipe = pair.Server.ProtoMan.Index<LatheRecipePrototype>("MedicalStitches");
            var materials = entities.System<SharedMaterialStorageSystem>();

            Assert.That(lathe.TryGetAvailableRecipes(printer, out var recipes), Is.True);
            Assert.That(recipes!.Contains(recipe.ID), Is.True);
            Assert.That(recipes.Contains("MedicatedSuture"), Is.False);
            Assert.That(lathe.CanProduce(printer, recipe), Is.False);
            Assert.That(materials.TryChangeMaterialAmount(printer, "Steel", 300), Is.True);
            Assert.That(materials.TryChangeMaterialAmount(printer, "Plastic", 10), Is.True);
            Assert.That(lathe.TryAddToQueue(printer, recipe, 1), Is.True);
            Assert.That(lathe.TryStartProducing(printer), Is.True);
            Assert.That(entities.EntityQuery<MetaDataComponent>().Any(meta => meta.EntityPrototype?.ID == "MedicalStitches"), Is.True);

            var containers = entities.System<SharedContainerSystem>();
            foreach (var prototype in new[] { "ClothingBackpackDuffelSurgeryFilled", "ClothingBackpackDuffelSurgeryAdvancedFilled", "ClothingBackpackDuffelSyndicateFilledMedical" })
            {
                var bag = entities.SpawnEntity(prototype, map.GridCoords);
                Assert.That(containers.TryGetContainer(bag, "storagebase", out var storage), Is.True);
                Assert.That(storage.ContainedEntities.Any(item => entities.GetComponent<MetaDataComponent>(item)
                    .EntityPrototype?.ID == "MedicalStitches"), Is.True, prototype);
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MobHuman")]
    [TestCase("MobVulpkanin")]
    [TestCase("MobFeroxi")]
    public async Task FeedingRemovesBloodAndLeavesAnatomyIntact(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var victim = entities.SpawnEntity(prototype, map.GridCoords);
            var adjacent = map.GridCoords.Offset(Vector2.UnitX);
            entities.System<SharedMapSystem>().SetTile(map.Grid, map.Grid.Comp, adjacent, map.Tile.Tile);
            var vampire = entities.SpawnEntity("MobHuman", adjacent);
            var bloodsucker = entities.AddComponent<BloodSuckerComponent>(vampire);
            bloodsucker.UnitsToSucc = 1;
            var bloodstream = entities.System<BloodstreamSystem>();
            var before = bloodstream.GetBloodLevelPercentage(victim);
            var body = entities.System<BodySystem>();
            var wounds = entities.System<WoundSystem>();
            var feeding = entities.System<BloodSuckerSystem>();
            for (var i = 0; i < 16; i++)
                Assert.That(feeding.TrySucc(vampire, victim, bloodsucker), Is.True);

            Assert.That(bloodstream.GetBloodLevelPercentage(victim), Is.LessThan(before));
            Assert.That(entities.HasComponent<DeepLagoonJawFractureComponent>(victim), Is.False);
            foreach (var (id, _) in body.GetBodyChildren(victim))
                if (wounds.TryGetPartIntegrity(id, out var current, out var maximum))
                    Assert.That(current, Is.EqualTo(maximum));
            foreach (var (_, organ) in body.GetBodyOrgans(victim))
                Assert.That(organ.OrganIntegrity, Is.EqualTo(organ.IntegrityCap));
        });
        await pair.CleanReturnAsync();
    }
}
