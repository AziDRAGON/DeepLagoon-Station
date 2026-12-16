using Content.IntegrationTests.Tests.Interaction;
using Content.Server.Traits;
using Content.Shared.Abilities.Psionics;
using Content.Shared.CCVar;
using Content.Shared.Preferences;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class PsionicsRoundstartTests : InteractionTest
{
    protected override string PlayerPrototype => "MobHuman";

    [TestCase(true, true, true, 1f, 1)]
    [TestCase(true, false, true, 1f, 0)]
    [TestCase(false, true, true, 1f, 0)]
    [TestCase(true, true, false, 1f, 0)]
    [TestCase(true, true, true, 0f, 0)]
    public async Task InitialRollRequiresAConfiguredChanceAndInputOnAnEligibleBody(
        bool latent, bool pressedKey, bool rollsEnabled, float chance, int expectedPowers)
    {
        await Server.WaitAssertion(() =>
        {
            Assert.That(Server.CfgMan.GetCVar(CCVars.PsionicRoundstartChance), Is.EqualTo(0.012f));
            Server.CfgMan.SetCVar(CCVars.PsionicRoundstartChance, chance);
            Server.CfgMan.SetCVar(CCVars.PsionicRollsEnabled, rollsEnabled);
            if (latent)
            {
                var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithTraitPreference("LatentPsychic", ProtoMan);
                SEntMan.System<TraitSystem>().ApplyTraits(SPlayer, "Sheriff", profile);
            }
        });

        if (pressedKey)
            await PressKey(EngineKeyFunctions.MoveUp);

        await RunSeconds(31);
        await AssertPowers(expectedPowers);

        if (!pressedKey || !rollsEnabled)
        {
            await Server.WaitPost(() => Server.CfgMan.SetCVar(CCVars.PsionicRollsEnabled, true));
            await PressKey(EngineKeyFunctions.MoveDown);
            await AssertPowers(expectedPowers);
        }

        Task AssertPowers(int count) => Server.WaitAssertion(() =>
        {
            var psionic = SEntMan.GetComponent<PsionicComponent>(SPlayer);
            Assert.That(psionic.ActivePowers, Has.Count.EqualTo(count));
            Assert.That(psionic.NextPowerCost, Is.EqualTo(psionic.BaselinePowerCost * MathF.Pow(2, psionic.PowerSlotsTaken)));
            Assert.That(psionic.Potentia, Is.Zero);
            Assert.That(psionic.CanReroll, Is.True);
        });
    }
}
