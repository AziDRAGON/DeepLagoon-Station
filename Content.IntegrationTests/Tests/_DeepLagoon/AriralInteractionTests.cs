using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Content.Server.Atmos.EntitySystems;
using Content.Server._DeepLagoon.InteractionPanel;
using Content.Server._DeepLagoon.Species.Ariral;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Drugs;
using Content.Shared.Mind;
using Content.Shared._DeepLagoon.InteractionPanel;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared.Damage;
using Content.Shared.Humanoid;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Components;
using Content.Shared.Inventory;
using Robust.Shared.Audio.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class AriralInteractionTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task BodyAndMouthChecksFollowTheParticipantUsingThem()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            var panels = e.System<InteractionPanelSystem>();
            var actions = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>()).ToDictionary(a => a.Id);
            var allowed = typeof(InteractionPanelSystem).GetMethod("Allowed", PrivateInstance)!;
            bool Can(EntityUid user, EntityUid target, string id) =>
                (bool) allowed.Invoke(panels, [user, target, actions[id]])!;
            EntityUid Spawn(string id)
            {
                var uid = e.SpawnEntity(id, coords);
                var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(uid);
                prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
                return uid;
            }

            var partner = Spawn("MobAriral");
            const string direct = "molot-lewd-facefuck";
            const string reverse = "molot-lewd-oral-blowjob";
            const string kiss = "molot-lewd-kiss";
            foreach (var species in new[] { "MobHuman", "MobArachnid", "MobAriral" })
            {
                var user = Spawn(species);
                var body = e.GetComponent<HumanoidAppearanceComponent>(user);
                body.Sex = Sex.Male;
                body.BodyFeatures = [new() { Part = "breasts", Enabled = true }];
                Assert.That(Can(user, partner, "molot-lewd-do-breastsmother"), Is.True, species);
                Assert.That(Can(user, partner, direct), Is.False, species);
                body.BodyFeatures = [new() { Part = "penis", Enabled = false }];
                Assert.That(Can(user, partner, direct), Is.False, species);
                body.BodyFeatures.Clear();
                Assert.That(Can(user, partner, direct), Is.True, "Legacy profile " + species);
            }

            var ariral = Spawn("MobAriral");
            foreach (var uid in new[] { ariral, partner })
            {
                var body = e.GetComponent<HumanoidAppearanceComponent>(uid);
                body.Sex = Sex.Female;
                body.BodyFeatures = [new() { Part = "penis", Enabled = true }];
            }
            var inventory = e.System<InventorySystem>();
            Assert.That(inventory.TryEquip(partner, e.SpawnEntity("ClothingEyesGlasses", coords), "eyes", force: true), Is.True);
            Assert.That(Can(ariral, partner, kiss), Is.True);
            Assert.That(Can(ariral, partner, direct), Is.True);
            const string cheek = "molot-cheekkiss";
            const string neck = "molot-lewd-neckkiss";
            Assert.That(Can(ariral, partner, cheek), Is.True);
            Assert.That(Can(ariral, partner, neck), Is.True);
            Assert.That(inventory.TryEquip(partner, e.SpawnEntity("ClothingNeckScarfStripedRed", coords), "neck", force: true), Is.True);
            Assert.That(Can(ariral, partner, neck), Is.False);
            Assert.That(Can(ariral, partner, cheek), Is.True);
            Assert.That(Can(partner, ariral, neck), Is.True);
            Assert.That(inventory.TryUnequip(partner, "neck", out _, force: true), Is.True);
            var mask = e.SpawnEntity("ClothingMaskGas", coords);
            Assert.That(inventory.TryEquip(partner, mask, "mask", force: true), Is.True);
            Assert.That(Can(ariral, partner, direct), Is.False);
            Assert.That(Can(partner, ariral, reverse), Is.False);
            Assert.That(Can(ariral, partner, reverse), Is.True);
            Assert.That(Can(partner, ariral, direct), Is.True);
            Assert.That(Can(ariral, partner, kiss), Is.False);
            Assert.That(Can(partner, ariral, kiss), Is.False);
            Assert.That(Can(ariral, partner, cheek), Is.False);
            Assert.That(Can(ariral, partner, neck), Is.False);
            Assert.That(Can(ariral, partner, "hug"), Is.True);
            e.System<MaskSystem>().SetToggled(mask, true, force: true);
            Assert.That(Can(ariral, partner, kiss), Is.True);
            Assert.That(Can(ariral, partner, cheek), Is.True);
            Assert.That(Can(ariral, partner, neck), Is.True);
            Assert.That(inventory.TryEquip(partner, e.SpawnEntity("ClothingHeadHelmetHardsuitEngineering", coords), "head", force: true), Is.True);
            Assert.That(Can(ariral, partner, cheek), Is.False);
            Assert.That(Can(ariral, partner, neck), Is.False);
            Assert.That(Can(ariral, partner, direct), Is.False);
        });
        await pair.Server.WaitPost(() => pair.Server.EntMan.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task WornUniformBlocksDirectAccessOnTheCorrectParticipant()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            var inventory = e.System<InventorySystem>();
            var coverage = e.System<InteractionPanelCoverageSystem>();
            var panels = e.System<InteractionPanelSystem>();
            var actions = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>()).ToDictionary(a => a.Id);
            var allowed = typeof(InteractionPanelSystem).GetMethod("Allowed", PrivateInstance)!;
            bool Can(EntityUid user, EntityUid target, string id) =>
                (bool) allowed.Invoke(panels, [user, target, actions[id]])!;

            var a = e.SpawnEntity("MobAriral", coords);
            var b = e.SpawnEntity("MobHuman", coords);
            foreach (var uid in new[] { a, b })
            {
                var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(uid);
                prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
                e.GetComponent<HumanoidAppearanceComponent>(uid).BodyFeatures =
                [
                    new() { Part = "penis", Enabled = true, Visibility = 2, ShowThroughClothing = true },
                    new() { Part = "anus", Enabled = true, Visibility = 2, ShowThroughClothing = true },
                    new() { Part = "butt", Enabled = true },
                    new() { Part = "vagina", Enabled = true },
                ];
            }

            const string direct = "molot-lewd-fuck-anal";
            const string reverse = "molot-lewd-mountass";
            const string touch = "molot-lewd-fingerass";
            const string self = "molot-lewd-jack";
            const string selfTouch = "molot-lewd-fingerass-self";
            foreach (var (wearer, other, item) in new[]
                     {
                         (a, b, "ClothingUniformRoguePants"),
                         (b, a, "ClothingUniformJumpsuitColorBlack"),
                     })
            {
                Assert.That(Can(a, b, direct), Is.True);
                Assert.That(Can(b, a, reverse), Is.True);
                Assert.That(Can(wearer, wearer, self), Is.True);
                Assert.That(Can(wearer, wearer, selfTouch), Is.True);
                Assert.That(inventory.TryEquip(wearer, e.SpawnEntity(item, coords), "jumpsuit", force: true), Is.True);
                Assert.That(coverage.IsCovered(wearer, "urethra"), Is.True);
                Assert.That(Can(other, wearer, "molot-lewd-finger"), Is.False);
                Assert.That(e.System<InteractionPanelArousalSystem>().CanExposePart(wearer, "penis"), Is.False);
                Assert.That(Can(a, b, direct), Is.False);
                Assert.That(Can(b, a, reverse), Is.False);
                Assert.That(Can(other, wearer, touch), Is.False);
                Assert.That(Can(wearer, other, touch), Is.True);
                Assert.That(Can(wearer, wearer, self), Is.False);
                Assert.That(Can(wearer, wearer, selfTouch), Is.False);
                Assert.That(Can(wearer, other, "molot-lewd-oral-blowjob"), Is.True);
                Assert.That(Can(other, wearer, "molot-lewd-oral-blowjob"), Is.False);
                Assert.That(Can(other, wearer, "molot-lewd-slap"), Is.True);
                Assert.That(Can(other, wearer, "hug"), Is.True);
                Assert.That(inventory.TryUnequip(wearer, "jumpsuit", out _, force: true), Is.True);
                Assert.That(Can(a, b, direct), Is.True);
                Assert.That(Can(b, a, reverse), Is.True);

                var skirt = e.SpawnEntity(wearer == a ? "ClothingUniformJumpskirtColorBlack" : "ClothingSkirtUniformRandomStandard", coords);
                var underwear = e.SpawnEntity("ClothingUnderBottomGrey", coords);
                Assert.That(inventory.TryEquip(wearer, skirt, "jumpsuit", force: true), Is.True);
                Assert.That(Can(a, b, direct), Is.True);
                Assert.That(Can(b, a, reverse), Is.True);
                Assert.That(Can(other, wearer, "molot-lewd-finger"), Is.True);
                var arousal = e.System<InteractionPanelArousalSystem>();
                Assert.That(arousal.CanExposePart(wearer, "vagina"), Is.True);
                Assert.That(inventory.TryEquip(wearer, underwear, "underwearbottom", force: true), Is.True);
                Assert.That(Can(a, b, direct), Is.False);
                Assert.That(Can(b, a, reverse), Is.False);
                Assert.That(Can(wearer, wearer, self), Is.False);
                Assert.That(Can(wearer, wearer, selfTouch), Is.False);
                Assert.That(Can(other, wearer, "molot-lewd-finger"), Is.False);
                Assert.That(Can(wearer, other, touch), Is.True);
                Assert.That(arousal.CanExposePart(wearer, "penis"), Is.False);
                Assert.That(arousal.CanExposePart(wearer, "vagina"), Is.False);
                Assert.That(inventory.TryUnequip(wearer, "jumpsuit", out _, force: true), Is.True);
                Assert.That(Can(a, b, direct), Is.False, "Underwear alone still covers the wearer");
                Assert.That(inventory.TryUnequip(wearer, "underwearbottom", out _, force: true), Is.True);
                Assert.That(Can(a, b, direct), Is.True);
            }

            var special = e.SpawnEntity("BitrunSourceObjItemClothingUnderSyndicateSkirt", coords);
            Assert.That(inventory.TryEquip(a, special, "jumpsuit", force: true), Is.True);
            Assert.That(Can(a, b, direct), Is.True);
            var preferences = e.GetComponent<InteractionPanelPreferencesComponent>(a);
            preferences.Profile = preferences.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.No);
            Assert.That(Can(a, b, direct), Is.False);
        });
        await pair.Server.WaitPost(() => pair.Server.EntMan.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task HardsuitCoversBareBodyButAllowsHugsAndUsesSeparateHelmet()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            var inventory = e.System<InventorySystem>();
            var panels = e.System<InteractionPanelSystem>();
            var actions = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>()).ToDictionary(a => a.Id);
            var allowed = typeof(InteractionPanelSystem).GetMethod("Allowed", PrivateInstance)!;
            bool Can(EntityUid user, EntityUid target, string id) =>
                (bool) allowed.Invoke(panels, [user, target, actions[id]])!;

            var wearer = e.SpawnEntity("MobAriral", coords);
            var partner = e.SpawnEntity("MobHuman", coords);
            foreach (var uid in new[] { wearer, partner })
            {
                var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(uid);
                prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
                e.GetComponent<HumanoidAppearanceComponent>(uid).BodyFeatures =
                [
                    new() { Part = "breasts", Enabled = true, Visibility = 2, ShowThroughClothing = true },
                    new() { Part = "penis", Enabled = true, Visibility = 2, ShowThroughClothing = true },
                    new() { Part = "butt", Enabled = true, Visibility = 2, ShowThroughClothing = true },
                    new() { Part = "anus", Enabled = true },
                    new() { Part = "vagina", Enabled = true },
                ];
            }

            void CheckBody(bool accessible)
            {
                foreach (var id in new[] { "molot-lewd-titgrope", "molot-lewd-slap", "molot-lewd-finger",
                             "molot-lewd-fingerass", "molot-lewd-handjob", "molot-lewd-nuzzle-belly",
                             "molot-lewd-lick-armpit", "molot-lewd-lickfeet", "molot-lick", "molot-scratch" })
                    Assert.That(Can(partner, wearer, id), Is.EqualTo(accessible), id);
                Assert.That(Can(wearer, wearer, "molot-lewd-jack"), Is.EqualTo(accessible));
                Assert.That(Can(wearer, partner, "molot-lewd-do-breastsmother"), Is.EqualTo(accessible));
                Assert.That(Can(wearer, partner, "molot-lewd-do-thighjob"), Is.EqualTo(accessible));
                Assert.That(Can(wearer, partner, "molot-lewd-titgrope"), Is.True);
                var coverage = e.System<InteractionPanelCoverageSystem>().GetCoverage(wearer);
                foreach (var part in new[] { "belly", "nipples", "testicles", "urethra" })
                    Assert.That(coverage.Covers(part), Is.EqualTo(!accessible), part);
                Assert.That(coverage.Covers("surface"), Is.False);
                Assert.That(e.System<InteractionPanelArousalSystem>().CanExposePart(wearer, "breasts"), Is.EqualTo(accessible));
            }

            void CheckHeadAndHugs(bool helmet)
            {
                foreach (var id in new[] { "hug", "molot-cuddle" })
                {
                    Assert.That(Can(partner, wearer, id), Is.True, id);
                    Assert.That(Can(wearer, partner, id), Is.True, id);
                }
                foreach (var id in new[] { "molot-lewd-kiss", "molot-cheekkiss", "molot-lewd-neckkiss" })
                    Assert.That(Can(partner, wearer, id), Is.EqualTo(!helmet), id);
                Assert.That(Can(wearer, partner, "molot-lewd-kiss"), Is.EqualTo(!helmet));
            }

            Assert.That(inventory.TryGetSlotEntity(wearer, "jumpsuit", out _), Is.False);
            Assert.That(inventory.TryGetSlotEntity(wearer, "underwearbottom", out _), Is.False);
            CheckBody(true);
            foreach (var suit in new[] { "ClothingOuterHardsuitEngineering", "ClothingOuterHardsuitEVA",
                         "ClothingOuterHardsuitM86Mk4", "ClothingModsuitChestplateStandard",
                         "ClothingOuterHardsuitCarp", "ClothingOuterSuitSpaceNinja", "BitrunSourceObjItemClothingSuitSpaceEva" })
            {
                Assert.That(inventory.TryEquip(wearer, e.SpawnEntity(suit, coords), "outerClothing", force: true), Is.True, suit);
                CheckBody(false);
                CheckHeadAndHugs(false);
                if (suit == "ClothingOuterHardsuitEngineering")
                {
                    var helmet = e.SpawnEntity("ClothingHeadHelmetHardsuitEngineering", coords);
                    Assert.That(inventory.TryEquip(wearer, helmet, "head", force: true), Is.True);
                    CheckHeadAndHugs(true);
                    Assert.That(inventory.TryUnequip(wearer, "head", out _, force: true), Is.True);
                    CheckHeadAndHugs(false);
                    CheckBody(false);
                }
                Assert.That(inventory.TryUnequip(wearer, "outerClothing", out _, force: true), Is.True, suit);
                CheckBody(true);
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("ClothingUniformRoguePants", "jumpsuit")]
    [TestCase("ClothingOuterHardsuitEngineering", "outerClothing")]
    public async Task EquippingClothingRefreshesTheOpenPanelAndCancelsRepeat(string prototype, string slot)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        EntityUid body = default;
        const string id = "molot-lewd-jack";
        await pair.Server.WaitPost(() =>
        {
            var e = pair.Server.EntMan;
            body = e.SpawnEntity("MobAriral", new EntityCoordinates(map.Grid, new Vector2(.5f, .5f)));
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), body);
            var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(body);
            prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
            e.GetComponent<HumanoidAppearanceComponent>(body).BodyFeatures = [new() { Part = "penis", Enabled = true }];
            e.System<InteractionPanelSystem>().OpenPanel(body, body);
        });

        object window = null;
        async Task CheckPanel(bool visible, bool repeating = false)
        {
            await pair.RunTicksSync(15);
            await pair.Client.WaitAssertion(() =>
            {
                var system = pair.Client.EntMan.System<Content.Client._DeepLagoon.InteractionPanel.InteractionPanelSystem>();
                var current = system.GetType().GetField("_panel", PrivateInstance)!.GetValue(system)!;
                window ??= current;
                Assert.That(current, Is.SameAs(window));
                var tgui = window.GetType().GetField("_panel", PrivateInstance)!.GetValue(window)!;
                using var data = JsonDocument.Parse((string)tgui.GetType().GetField("_data", PrivateInstance)!.GetValue(tgui)!);
                var actions = data.RootElement.GetProperty("actions").EnumerateArray()
                    .Where(a => a.GetProperty("id").GetString() == id).ToArray();
                Assert.That(actions.Length, Is.EqualTo(visible ? 1 : 0));
                if (visible)
                    Assert.That(actions.Single().GetProperty("repeating").GetBoolean(), Is.EqualTo(repeating));
            });
        }

        await CheckPanel(true);
        await pair.Client.WaitPost(() =>
        {
            window.GetType().GetMethod("OnAction", PrivateInstance)!.Invoke(window,
                ["repeat", JsonSerializer.Serialize(new { id })]);
        });
        await CheckPanel(true, true);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var clothing = e.SpawnEntity(prototype, new EntityCoordinates(map.Grid, new Vector2(.5f, .5f)));
            Assert.That(e.System<InventorySystem>().TryEquip(body, clothing, slot, force: true), Is.True);
        });
        await CheckPanel(false);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(pair.Server.EntMan.System<InventorySystem>().TryUnequip(body, slot, out _, force: true), Is.True);
        });
        await CheckPanel(true);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            var inventory = e.System<InventorySystem>();
            Assert.That(inventory.TryEquip(body, e.SpawnEntity("ClothingUniformJumpskirtColorBlack", coords), "jumpsuit", force: true), Is.True);
            Assert.That(inventory.TryEquip(body, e.SpawnEntity("ClothingUnderBottomGrey", coords), "underwearbottom", force: true), Is.True);
        });
        await CheckPanel(false);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(pair.Server.EntMan.System<InventorySystem>().TryUnequip(body, "underwearbottom", out _, force: true), Is.True);
        });
        await CheckPanel(true);
        await pair.Server.WaitPost(() => pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), null));
        await pair.Server.WaitPost(() => pair.Server.EntMan.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    private static float Reagent(IEntityManager entities, EntityUid uid, string id)
    {
        Assert.That(entities.System<SharedSolutionContainerSystem>()
            .TryGetSolution(uid, "chemicals", out _, out var solution), Is.True);
        return (float)solution!.GetTotalPrototypeQuantity(id);
    }

    [Test]
    public async Task OpenPanelFollowsMaskedIdentityAndBlocksCoveredKisses()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        var viewer = pair.Server.PlayerMan.Sessions.Single();
        var partner = (await pair.Server.AddDummySessions(1)).Single();
        var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
        EntityUid user = default, target = default;
        string original = null!;
        await pair.Server.WaitPost(() =>
        {
            user = e.SpawnEntity("MobAriral", coords);
            target = e.SpawnEntity("MobHuman", coords);
            original = e.GetComponent<MetaDataComponent>(target).EntityName;
            pair.Server.PlayerMan.SetAttachedEntity(viewer, user);
            pair.Server.PlayerMan.SetStatus(partner, Robust.Shared.Enums.SessionStatus.InGame);
            pair.Server.PlayerMan.SetAttachedEntity(partner, target);
            foreach (var uid in new[] { user, target })
            {
                var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(uid);
                prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
            }
            e.System<InteractionPanelSystem>().OpenPanel(user, target);
        });

        object window = null;
        async Task Check(bool masked)
        {
            await pair.RunTicksSync(15);
            string expected = null!;
            await pair.Server.WaitAssertion(() =>
            {
                expected = Content.Shared.IdentityManagement.Identity.Name(target, e);
                Assert.That(expected, Is.Not.Empty);
                Assert.That(expected == original, Is.EqualTo(!masked));
            });
            await pair.Client.WaitAssertion(() =>
            {
                var system = pair.Client.EntMan.System<Content.Client._DeepLagoon.InteractionPanel.InteractionPanelSystem>();
                var current = system.GetType().GetField("_panel", PrivateInstance)!.GetValue(system)!;
                window ??= current;
                Assert.That(current, Is.SameAs(window));
                var tgui = current.GetType().GetField("_panel", PrivateInstance)!.GetValue(current)!;
                using var data = JsonDocument.Parse((string)tgui.GetType().GetField("_data", PrivateInstance)!.GetValue(tgui)!);
                Assert.That(data.RootElement.GetProperty("name").GetString(), Is.EqualTo(expected));
                var ids = data.RootElement.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()).ToHashSet();
                foreach (var id in new[] { "molot-cheekkiss", "molot-lewd-neckkiss", "molot-lewd-kiss" })
                    Assert.That(ids.Contains(id), Is.EqualTo(!masked), id);
            });
        }

        await Check(false);
        await pair.Server.WaitAssertion(() =>
        {
            var mask = e.SpawnEntity("ClothingMaskGasSwat", coords);
            Assert.That(e.System<InventorySystem>().TryEquip(target, mask, "mask", force: true), Is.True);
            var click = typeof(InteractionPanelSystem).GetMethod("OnAction", PrivateInstance)!;
            click.Invoke(e.System<InteractionPanelSystem>(),
                [new InteractionPanelActionEvent(e.GetNetEntity(target), "molot-lewd-neckkiss"), new EntitySessionEventArgs(viewer)]);
            Assert.That((float)e.GetComponent<DamageableComponent>(target).Damage.DamageDict["Caustic"], Is.Zero);
        });
        await Check(true);
        window = null;
        await pair.Server.WaitPost(() => e.System<InteractionPanelSystem>().OpenPanel(user, target));
        await Check(true);
        await pair.Server.WaitAssertion(() =>
            Assert.That(e.System<InventorySystem>().TryUnequip(target, "mask", out _, force: true), Is.True));
        await Check(false);
        await pair.Server.WaitPost(() =>
        {
            pair.Server.PlayerMan.SetAttachedEntity(viewer, null);
            pair.Server.PlayerMan.SetAttachedEntity(partner, null);
            e.DeleteEntity(map.MapUid);
        });
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SalivaAndSweatAreDirectionalAndNeverStack()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        EntityUid human = default, single = default;
        await pair.Server.WaitAssertion(() =>
        {
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            var actions = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>()).ToDictionary(a => a.Id);
            var contact = e.System<AriralContactSystem>();
            var ariral = e.SpawnEntity("MobAriral", coords);
            var other = e.SpawnEntity("MobAriral", coords);
            human = e.SpawnEntity("MobHuman", coords);
            float Damage(string type) => (float)e.GetComponent<DamageableComponent>(human).Damage.DamageDict[type];
            foreach (var id in new[] { "molot-lewd-kiss", "molot-lewd-neckkiss", "molot-lewd-kiss-breasts" })
                Assert.That(actions[id].SalivaDamage, Is.EqualTo(12.5f), id);
            single = e.SpawnEntity("MobHuman", coords);
            Assert.That(contact.TryContact(ariral, single, actions["hug"]), Is.True);
            var lick = actions["molot-lick"];
            var kiss = actions["molot-lewd-kiss"];
            var distant = e.SpawnEntity("MobHuman", new EntityCoordinates(map.Grid, new Vector2(12f, .5f)));
            Assert.That(contact.TryContact(ariral, distant, kiss), Is.False);
            Assert.That(contact.TryContact(ariral, distant, actions["hug"]), Is.False);
            Assert.That(contact.TryContact(ariral, other, kiss), Is.False);
            Assert.That(contact.TryContact(ariral, human, actions["molot-cheekkiss"]), Is.False);
            Assert.That(contact.TryContact(human, ariral, kiss), Is.True);
            Assert.That(Damage("Caustic"), Is.EqualTo(12.5f));
            Assert.That(contact.TryContact(ariral, human, lick), Is.True);
            Assert.That(Damage("Caustic"), Is.EqualTo(13f));
            Assert.That(Reagent(e, human, "AriralSweat"), Is.Zero);
            Assert.That(contact.TryContact(human, ariral, lick), Is.True);
            Assert.That(contact.TryContact(ariral, human, actions["hug"]), Is.True);
            Assert.That(Reagent(e, human, "AriralSweat"), Is.EqualTo(2f));
            Assert.That(Damage("Poison"), Is.Zero, "Metabolism, not contact, should apply poison damage");
            Assert.That(Damage("Caustic"), Is.EqualTo(13f));
        });
        await pair.RunTicksSync(pair.SecondsToTicks(4));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That((float)e.GetComponent<DamageableComponent>(single).Damage.DamageDict["Poison"], Is.EqualTo(2.5f));
            Assert.That(e.HasComponent<SeeingRainbowsComponent>(human), Is.True);
            Assert.That((float)e.GetComponent<DamageableComponent>(human).Damage.DamageDict["Poison"], Is.EqualTo(7.5f));
        });
        await pair.Server.WaitPost(() => e.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AriralToxinsUseIndependentDoseThresholds()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        var samples = new List<(EntityUid Body, string Reagent, float Dose, float Damage, bool Vision)>();
        await pair.Server.WaitAssertion(() =>
        {
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            var solutions = e.System<SharedSolutionContainerSystem>();
            void Sample(string reagent, float dose, float damage, bool vision)
            {
                var body = e.SpawnEntity("MobHuman", coords);
                Assert.That(solutions.TryGetSolution(body, "chemicals", out var chemicals), Is.True);
                Assert.That(solutions.TryAddReagent(chemicals!.Value, reagent, Content.Shared.FixedPoint.FixedPoint2.New(dose)), Is.True);
                samples.Add((body, reagent, dose, damage, vision));
            }

            Sample("AriralSweat", 0.99f, 0, false);
            Sample("AriralSweat", 1.49f, 2.5f, false);
            Sample("AriralSweat", 1.5f, 5, true);
            Sample("AriralBlood", 1, 1.25f, false);
            Sample("AriralBlood", 1.99f, 2.5f, false);
            Sample("AriralBlood", 2, 3.75f, true);
        });
        await pair.RunTicksSync(pair.SecondsToTicks(4));
        await pair.Server.WaitAssertion(() =>
        {
            foreach (var (body, reagent, dose, damage, vision) in samples)
            {
                var label = $"{reagent} {dose}";
                Assert.That((float)e.GetComponent<DamageableComponent>(body).Damage.DamageDict["Poison"], Is.EqualTo(damage), label);
                Assert.That(e.HasComponent<SeeingRainbowsComponent>(body), Is.EqualTo(vision), label);
            }
        });
        await pair.Server.WaitPost(() => e.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ArinaxProtectsOnlyTheTreatedBodyFromSweatAndBlood()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
        EntityUid human = default, control = default, clone = default;
        EntityUid poisoned = default, sweaty = default, mixed = default;
        Entity<MindComponent> mind = default;
        void Dose(EntityUid uid, string reagent, int units)
        {
            var solutions = e.System<SharedSolutionContainerSystem>();
            Assert.That(solutions.TryGetSolution(uid, "chemicals", out var chemicals), Is.True);
            Assert.That(solutions.TryAddReagent(chemicals!.Value, reagent, units), Is.True);
        }
        float Damage(EntityUid uid, string type) => (float)e.GetComponent<DamageableComponent>(uid).Damage.DamageDict[type];

        await pair.Server.WaitAssertion(() =>
        {
            var beaker = e.SpawnEntity("Beaker", coords);
            var solutions = e.System<SharedSolutionContainerSystem>();
            Assert.That(solutions.TryGetSolution(beaker, "beaker", out var mix, out var contents), Is.True);
            Assert.That(solutions.TryAddReagent(mix!.Value, "AriralBlood", 5), Is.True);
            Assert.That(solutions.TryAddReagent(mix.Value, "Dylovene", 3), Is.True);
            Assert.That(solutions.TryAddReagent(mix.Value, "Cryoxadone", 2), Is.True);
            Assert.That((float)contents!.GetTotalPrototypeQuantity("Arinax"), Is.EqualTo(10f));
            human = e.SpawnEntity("MobHuman", coords);
            control = e.SpawnEntity("MobHuman", coords);
            var minds = e.System<SharedMindSystem>();
            mind = minds.CreateMind(null);
            minds.TransferTo(mind, human, mind: mind.Comp);
            // Test removal before natural clearance. A human heart processes two reagents per tick.
            poisoned = e.SpawnEntity("MobHuman", coords);
            Dose(poisoned, "AriralBlood", 4);
            Dose(poisoned, "Arinax", 10);
            sweaty = e.SpawnEntity("MobHuman", coords);
            Dose(sweaty, "AriralSweat", 4);
            Dose(sweaty, "Arinax", 10);
            // Either toxin can trigger vomiting before a queued dose is metabolized.
            mixed = e.SpawnEntity("MobHuman", coords);
            Dose(mixed, "AriralBlood", 5);
            Dose(mixed, "AriralSweat", 5);
            Dose(mixed, "Arinax", 10);
            Dose(human, "Arinax", 10);
            Dose(control, "Arinax", 9);
        });
        await pair.RunTicksSync(pair.SecondsToTicks(3));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(e.System<AriralContactSystem>().IsProtected(human), Is.True);
            Assert.That(e.System<AriralContactSystem>().IsProtected(control), Is.False);
            Assert.That(Reagent(e, human, "Arinax"), Is.Zero);
            Assert.That(e.System<AriralContactSystem>().IsProtected(poisoned), Is.True);
            Assert.That(Reagent(e, poisoned, "AriralBlood"), Is.Zero);
            Assert.That(e.System<AriralContactSystem>().IsProtected(sweaty), Is.True);
            Assert.That(Reagent(e, sweaty, "AriralSweat"), Is.Zero);
            var minds = e.System<SharedMindSystem>();
            var lateMind = minds.CreateMind(null);
            minds.TransferTo(lateMind, poisoned, mind: lateMind.Comp);
            Assert.That(e.System<AriralContactSystem>().IsProtected(poisoned), Is.True);
            Assert.That(e.HasComponent<ArinaxImmunityComponent>(lateMind.Owner), Is.False);
            Assert.That(e.HasComponent<ArinaxImmunityComponent>(poisoned), Is.True);
            foreach (var uid in new[] { human, control })
            {
                Dose(uid, "AriralSweat", 3);
                Dose(uid, "AriralBlood", 3);
            }
        });
        await pair.RunTicksSync(pair.SecondsToTicks(3));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Damage(human, "Poison"), Is.Zero);
            Assert.That(e.HasComponent<SeeingRainbowsComponent>(human), Is.False);
            Assert.That(Damage(control, "Poison"), Is.Positive);
            clone = e.SpawnEntity("MobHuman", coords);
            e.System<SharedMindSystem>().TransferTo(mind, clone, mind: mind.Comp);
            Assert.That(e.System<AriralContactSystem>().IsProtected(human), Is.True);
            Assert.That(e.System<AriralContactSystem>().IsProtected(clone), Is.False);
            Assert.That(e.HasComponent<ArinaxImmunityComponent>(mind.Owner), Is.False);
            var ariral = e.SpawnEntity("MobAriral", coords);
            var actions = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>()).ToDictionary(a => a.Id);
            var contact = e.System<AriralContactSystem>();
            Assert.That(contact.TryContact(ariral, human, actions["hug"]), Is.False);
            Assert.That(contact.TryContact(ariral, clone, actions["hug"]), Is.True);
            Assert.That(Reagent(e, clone, "AriralSweat"), Is.EqualTo(1f));
            Assert.That(contact.TryContact(ariral, human, actions["molot-lewd-kiss"]), Is.True);
            Assert.That(Damage(human, "Caustic"), Is.EqualTo(12.5f));
            Dose(human, "Toxin", 3);
        });
        await pair.RunTicksSync(pair.SecondsToTicks(3));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Damage(clone, "Poison"), Is.EqualTo(2.5f));
            Assert.That(Damage(human, "Poison"), Is.Positive);
            Dose(clone, "Arinax", 10);
        });
        // Even if both toxins were picked every tick, the full dose must still take effect.
        await pair.RunTicksSync(pair.SecondsToTicks(6));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(e.System<AriralContactSystem>().IsProtected(mixed), Is.True);
            Assert.That(e.System<AriralContactSystem>().IsProtected(clone), Is.True);
        });
        await pair.Server.WaitPost(() => e.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BareHandedHugPoisonsOnlyTheNonAriralInEitherDirection()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.RunTicksSync(pair.SecondsToTicks(2));
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            var ariral = e.SpawnEntity("MobAriral", coords);
            var other = e.SpawnEntity("MobAriral", coords);
            var human = e.SpawnEntity("MobHuman", coords);
            var spider = e.SpawnEntity("MobArachnid", coords);
            var inventory = e.System<InventorySystem>();
            void Hug(EntityUid user, EntityUid target) =>
                e.EventBus.RaiseLocalEvent(target, new InteractHandEvent(user, target));
            float Sweat(EntityUid uid) => Reagent(e, uid, "AriralSweat");

            Assert.That(e.GetComponent<InteractionPopupComponent>(ariral).SuccessChance, Is.EqualTo(1f));
            Hug(ariral, other);
            Assert.That(Sweat(ariral), Is.Zero);
            Assert.That(Sweat(other), Is.Zero);
            Hug(ariral, human);
            Assert.That(Sweat(human), Is.EqualTo(1f));
            Hug(ariral, human);
            Assert.That(Sweat(human), Is.EqualTo(1f), "A failed repeat is not a new hug");
            Hug(spider, ariral);
            Assert.That(Sweat(spider), Is.GreaterThan(0));
            Assert.That(Sweat(ariral), Is.Zero);
            Assert.That(inventory.TryEquip(ariral, e.SpawnEntity("ClothingHandsGlovesColorBlack", coords), "gloves", force: true), Is.True);
            var protectedTarget = e.SpawnEntity("MobHuman", coords);
            Hug(ariral, protectedTarget);
            Assert.That(Sweat(protectedTarget), Is.Zero);
            Assert.That(inventory.TryEquip(human, e.SpawnEntity("ClothingHandsGlovesColorBlack", coords), "gloves", force: true), Is.True);
            var third = e.SpawnEntity("MobAriral", coords);
            Hug(human, third);
            Assert.That(Sweat(human), Is.EqualTo(1f));
        });
        await pair.Server.WaitPost(() => pair.Server.EntMan.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task HugProtectionUsesTheWornChestpieceOfEitherParticipant()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        await pair.RunTicksSync(pair.SecondsToTicks(2));
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var inventory = e.System<InventorySystem>();
            var contact = e.System<AriralContactSystem>();
            var actions = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>()).ToDictionary(a => a.Id);
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            foreach (var suit in new[] { "ClothingOuterHardsuitEngineering", "ClothingModsuitChestplateStandard" })
            foreach (var suitOnAriral in new[] { false, true })
            {
                var ariral = e.SpawnEntity("MobAriral", coords);
                var human = e.SpawnEntity("MobHuman", coords);
                var wearer = suitOnAriral ? ariral : human;
                Assert.That(inventory.TryEquip(wearer, e.SpawnEntity(suit, coords), "outerClothing", force: true), Is.True);
                e.EventBus.RaiseLocalEvent(ariral, new InteractHandEvent(human, ariral));
                foreach (var hug in new[] { actions["hug"], actions["molot-cuddle"] })
                {
                    Assert.That(contact.TryContact(human, ariral, hug), Is.False, suit);
                    Assert.That(contact.TryContact(ariral, human, hug), Is.False, suit);
                }
                Assert.That(Reagent(e, human, "AriralSweat"), Is.Zero, suit);
                Assert.That(contact.TryContact(ariral, human, actions["molot-lewd-kiss"]), Is.True,
                    "An uncovered mouth still allows saliva contact");
                Assert.That(inventory.TryUnequip(wearer, "outerClothing", out _, force: true), Is.True);
                Assert.That(contact.TryContact(ariral, human, actions["hug"]), Is.True);
                Assert.That(Reagent(e, human, "AriralSweat"), Is.EqualTo(1f));
            }

            var source = e.SpawnEntity("MobAriral", coords);
            var other = e.SpawnEntity("MobHuman", coords);
            Assert.That(inventory.TryEquip(other, e.SpawnEntity("ClothingModsuitStandard", coords), "back", force: true), Is.True);
            Assert.That(contact.TryContact(other, source, actions["molot-cuddle"]), Is.True, "Folded MOD");
            Assert.That(inventory.TryEquip(other, e.SpawnEntity("ClothingOuterCoatLab", coords), "outerClothing", force: true), Is.True);
            Assert.That(contact.TryContact(source, other, actions["hug"]), Is.True, "Ordinary coat");
            Assert.That(Reagent(e, other, "AriralSweat"), Is.EqualTo(2f));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RemovingModsuitStopsBothHugRepeatsOnNextExposure()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var sessions = await pair.Server.AddDummySessions(2);
        var e = pair.Server.EntMan;
        var panels = e.System<InteractionPanelSystem>();
        var repeat = typeof(InteractionPanelSystem).GetMethod("OnRepeat", PrivateInstance)!;
        int Count(string field) =>
            ((System.Collections.IDictionary)typeof(InteractionPanelSystem).GetField(field, PrivateInstance)!.GetValue(panels)!).Count;
        EntityUid ariral = default, human = default;
        await pair.Server.WaitAssertion(() =>
        {
            e.System<AtmosphereSystem>().SetSafeGridAtmosphere(map.Grid.Owner);
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            ariral = e.SpawnEntity("MobAriral", coords);
            human = e.SpawnEntity("MobHuman", coords);
            for (var i = 0; i < 2; i++)
            {
                var uid = i == 0 ? ariral : human;
                pair.Server.PlayerMan.SetStatus(sessions[i], Robust.Shared.Enums.SessionStatus.InGame);
                pair.Server.PlayerMan.SetAttachedEntity(sessions[i], uid);
                var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(uid);
                prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
            }

            var chest = e.SpawnEntity("ClothingModsuitChestplateStandard", coords);
            Assert.That(e.System<InventorySystem>().TryEquip(human, chest, "outerClothing", force: true), Is.True);
            void Start(int i, EntityUid user, EntityUid target, string id)
            {
                panels.OpenPanel(user, target);
                repeat.Invoke(panels, [new InteractionPanelRepeatEvent(e.GetNetEntity(target), id, true, 1),
                    new EntitySessionEventArgs(sessions[i])]);
            }
            Start(0, ariral, human, "hug");
            Start(1, human, ariral, "molot-cuddle");
        });
        await pair.RunTicksSync(pair.SecondsToTicks(1.5f));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Count("_repeats"), Is.EqualTo(2));
            Assert.That(Reagent(e, human, "AriralSweat"), Is.Zero);
            Assert.That(e.System<InventorySystem>().TryUnequip(human, "outerClothing", out _, force: true), Is.True);
        });
        await pair.RunTicksSync(pair.SecondsToTicks(1));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Count("_repeats"), Is.Zero);
            Assert.That(Reagent(e, human, "AriralSweat"), Is.GreaterThan(1f), "Both due hugs must execute");
            Assert.That(Reagent(e, ariral, "AriralSweat"), Is.Zero);
            foreach (var session in sessions)
                pair.Server.PlayerMan.SetAttachedEntity(session, null);
        });
        await pair.RunTicksSync(pair.SecondsToTicks(2));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Count("_panels"), Is.Zero);
            Assert.That(Count("_cooldowns"), Is.Zero);
        });
        await pair.Server.RemoveAllDummySessions();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PanelContactUsesTheTouchingHandAndStopsRepeatsOnExposure()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var sessions = await pair.Server.AddDummySessions(2);
        var e = pair.Server.EntMan;
        EntityUid ariral = default, human = default;
        var panels = e.System<InteractionPanelSystem>();
        var click = typeof(InteractionPanelSystem).GetMethod("OnAction", PrivateInstance)!;
        var repeat = typeof(InteractionPanelSystem).GetMethod("OnRepeat", PrivateInstance)!;
        float Burn(EntityUid uid) => (float)e.GetComponent<DamageableComponent>(uid).Damage.DamageDict["Caustic"];
        float Sweat(EntityUid uid) => Reagent(e, uid, "AriralSweat");
        void Act(int from, string id, bool loop = false)
        {
            var user = from == 0 ? ariral : human;
            var target = from == 0 ? human : ariral;
            panels.OpenPanel(user, target);
            var session = new EntitySessionEventArgs(sessions[from]);
            if (loop)
                repeat.Invoke(panels, [new InteractionPanelRepeatEvent(e.GetNetEntity(target), id, true, 1), session]);
            else
                click.Invoke(panels, [new InteractionPanelActionEvent(e.GetNetEntity(target), id), session]);
        }
        var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
        await pair.Server.WaitAssertion(() =>
        {
            e.System<AtmosphereSystem>().SetSafeGridAtmosphere(map.Grid.Owner);
            ariral = e.SpawnEntity("MobAriral", coords);
            human = e.SpawnEntity("MobHuman", coords);
            for (var i = 0; i < 2; i++)
            {
                var uid = i == 0 ? ariral : human;
                pair.Server.PlayerMan.SetStatus(sessions[i], Robust.Shared.Enums.SessionStatus.InGame);
                pair.Server.PlayerMan.SetAttachedEntity(sessions[i], uid);
                var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(uid);
                prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
            }
            Act(0, "wave");
            Assert.That(Sweat(human), Is.Zero);
            Act(0, "molot-lewd-kiss", true);
            Assert.That(Burn(human), Is.EqualTo(12.5f));
            Assert.That(Burn(ariral), Is.Zero);
            Assert.That(Sweat(human), Is.Zero);
            var repeats = (System.Collections.IDictionary)typeof(InteractionPanelSystem).GetField("_repeats", PrivateInstance)!.GetValue(panels)!;
            Assert.That(repeats.Count, Is.Zero);
        });
        await pair.RunTicksSync(pair.SecondsToTicks(2));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Burn(human), Is.EqualTo(12.5f));
            Act(1, "molot-cuddle");
            Assert.That(Sweat(human), Is.EqualTo(1f));
            Assert.That(e.System<InventorySystem>().TryEquip(ariral, e.SpawnEntity("ClothingHandsGlovesColorBlack", coords), "gloves", force: true), Is.True);
            Act(0, "hug");
            Assert.That(Sweat(human), Is.EqualTo(1f));
            Act(0, "molot-lewd-kiss");
            Assert.That(Burn(human), Is.EqualTo(25f), "Gloves cannot protect a kiss");
        });
        await pair.RunTicksSync(pair.SecondsToTicks(2));
        await pair.Server.WaitAssertion(() =>
        {
            var inventory = e.System<InventorySystem>();
            Assert.That(inventory.TryEquip(human, e.SpawnEntity("ClothingMaskGas", coords), "mask", force: true), Is.True);
            Act(1, "molot-lewd-kiss");
            Assert.That(Burn(human), Is.EqualTo(25f), "Blocked contact cannot cause damage");
            var before = Sweat(human);
            Act(1, "molot-handshake");
            Assert.That(Sweat(human), Is.EqualTo(before), "Either gloved hand blocks a handshake");
            Assert.That(inventory.TryUnequip(ariral, "gloves", out _, force: true), Is.True);
            Act(0, "hug");
            Assert.That(Sweat(human), Is.EqualTo(before + 1));
            Assert.That(Sweat(ariral), Is.Zero);
            Assert.That(inventory.TryUnequip(human, "mask", out _, force: true), Is.True);
            Assert.That(inventory.TryEquip(human, e.SpawnEntity("ClothingShoesColorBlack", coords), "shoes", force: true), Is.True);
            Act(0, "molot-lewd-lickfeet");
            Act(1, "molot-lewd-grindface");
            Assert.That(Sweat(human), Is.EqualTo(before + 1));
            Assert.That(Burn(human), Is.EqualTo(25f));
        });
        await pair.RunTicksSync(pair.SecondsToTicks(2));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(e.System<InventorySystem>().TryUnequip(human, "shoes", out _, force: true), Is.True);
            var before = Sweat(human);
            Act(1, "molot-lewd-grindface");
            Assert.That(Sweat(human), Is.EqualTo(before + 1));
            var prefs = e.GetComponent<InteractionPanelPreferencesComponent>(human);
            prefs.Profile = prefs.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.No);
            Act(0, "molot-lewd-kiss");
            Assert.That(Burn(human), Is.EqualTo(25f), "An opted-out target cannot take ERP contact damage");
            Assert.That(Sweat(human), Is.EqualTo(before + 1));
            Assert.That(Burn(ariral), Is.Zero);

            var catalog = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>());
            foreach (var action in catalog.Where(action => action.Category == InteractionPanelCategory.Erotic && action.Supports(false)))
            {
                if (action.Id == "molot-cheekkiss")
                    Assert.That(action.Contact, Is.EqualTo(InteractionPanelContact.None));
                else
                    Assert.That(action.Contact, Is.Not.EqualTo(InteractionPanelContact.None), action.Id);
            }
            Assert.That(new InteractionPanelCustomAction { Id = "custom:test" }.Definition().Contact, Is.EqualTo(InteractionPanelContact.None));
            foreach (var session in sessions)
                pair.Server.PlayerMan.SetAttachedEntity(session, null);
        });
        await pair.Server.WaitPost(() => pair.Server.EntMan.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.Server.RemoveAllDummySessions();
        await pair.CleanReturnAsync();
    }

    [TestCase("Ariral", 6)]
    [TestCase("Arachnid", 4)]
    public async Task PrivateSoundsExcludeNearbyPlayersAndAvoidConsecutiveDuplicates(string species, int variants)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var sessions = await pair.Server.AddDummySessions(3);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var coords = new EntityCoordinates(map.Grid, new Vector2(.5f, .5f));
            foreach (var session in sessions)
            {
                pair.Server.PlayerMan.SetStatus(session, Robust.Shared.Enums.SessionStatus.InGame);
                pair.Server.PlayerMan.SetAttachedEntity(session, e.SpawnEntity("Mob" + species, coords));
            }
            var user = sessions[0].AttachedEntity!.Value;
            var target = sessions[1].AttachedEntity!.Value;
            var system = e.System<InteractionPanelArousalSystem>();
            var actions = InteractionPanelActionCatalog.Load(pair.Server.ResolveDependency<IPrototypeManager>()).ToDictionary(a => a.Id);
            var state = e.GetComponent<BlueMoonPhysiologyComponent>(target);
            for (var i = 0; i < 6; i++)
            {
                var last = state.LastPrivateSound;
                system.PlayActionSound(user, target, actions[i % 2 == 0 ? "molot-lewd-slap" : "molot-lewd-slap-breasts"]);
                Assert.That(state.LastPrivateSound, Is.Not.Null.And.Not.EqualTo(last));
            }
            static string AudioPath(AudioComponent audio) => audio.FileName;
            var sounds = e.EntityQuery<AudioComponent>().Where(a => AudioPath(a).StartsWith("/Audio/_DeepLagoon/Interactions/slap", StringComparison.Ordinal)).ToArray();
            Assert.That(sounds, Has.Length.EqualTo(6));
            foreach (var sound in sounds)
                Assert.That(sound.IncludedEntities, Is.EquivalentTo(new[] { user, target }));

            var arousal = e.GetComponent<InteractionPanelArousalComponent>(target);
            var partner = e.GetComponent<InteractionPanelPreferencesComponent>(user);
            var speaker = e.GetComponent<InteractionPanelPreferencesComponent>(target);
            speaker.Profile = speaker.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
            partner.Profile = partner.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.No);
            void Trigger()
            {
                arousal.Current = system.Maximum(target);
                system.AdjustArousal(user, target, 1, interaction: false);
            }
            Trigger();
            Assert.That(state.LastTrill, Is.EqualTo(-1));
            partner.Profile = partner.Profile.WithInteractionPanelConsent(InteractionPanelCategory.Erotic, InteractionPanelConsent.Yes);
            Trigger();
            Assert.That(state.LastTrill, Is.InRange(0, variants - 1));
            Trigger();
            var trill = e.EntityQuery<AudioComponent>().Single(a => AudioPath(a).StartsWith($"/Audio/_DeepLagoon/Voice/{species}/trill", StringComparison.Ordinal));
            Assert.That(trill.IncludedEntities, Is.EquivalentTo(new[] { user, target }));
            if (species == "Arachnid")
            {
                system.PlayActionSound(user, target, actions["molot-handwave"]);
                system.PlayActionSound(user, target, actions["molot-sniff"]);
                Assert.That(e.EntityQuery<AudioComponent>().Any(a => AudioPath(a).StartsWith("/Audio/_DeepLagoon/Voice/Arachnid/soft", StringComparison.Ordinal)), Is.True);
                Assert.That(e.EntityQuery<AudioComponent>().Any(a => AudioPath(a).EndsWith("/Arachnid/sniff.ogg", StringComparison.Ordinal)), Is.True);
                arousal.NextMoanAttempt = TimeSpan.Zero;
                typeof(InteractionPanelArousalSystem).GetMethod("Discharge", PrivateInstance)!
                    .Invoke(system, [user, target, arousal]);
                var reactions = e.EntityQuery<AudioComponent>().Where(a => AudioPath(a).Contains("/Arachnid/trill", StringComparison.Ordinal)).ToArray();
                Assert.That(reactions, Has.Length.EqualTo(2));
                Assert.That(reactions[0].FileName, Is.Not.EqualTo(reactions[1].FileName));
                Assert.That(e.EntityQuery<AudioComponent>().Any(a => AudioPath(a).Contains("/final_", StringComparison.Ordinal)), Is.False);
            }
            foreach (var session in sessions)
                pair.Server.PlayerMan.SetAttachedEntity(session, null);
        });
        await pair.Server.WaitPost(() => pair.Server.EntMan.DeleteEntity(map.MapUid));
        await pair.ReallyBeIdle();
        await pair.Server.RemoveAllDummySessions();
        await pair.CleanReturnAsync();
    }
}
