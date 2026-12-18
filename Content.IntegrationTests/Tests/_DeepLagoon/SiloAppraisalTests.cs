using System.Collections.Generic;
using System.Linq;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server.Cargo.Components;
using Content.Server.Cargo.Systems;
using Content.Server.Power.Components;
using Content.Shared.Popups;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed class SiloAppraisalTests : InteractionTest
{
    [Test]
    public async Task BuiltSiloReportsLocalStockWithoutIncreasingResale()
    {
        await StartConstruction("MachineFrame");
        await InteractUsing(Steel, 5);
        await Interact(Wrench, Cable);
        const string brick = "ComponentBrickEconomy1";
        await Interact("MaterialSiloMachineCircuitboard", Bin1, Bin1, Bin1, Bin1, Cable,
            "MicroprocessorEconomy1", brick, brick, brick, brick, Screw);
        AssertPrototype("MachineMaterialSilo");

        var silo = STarget!.Value;
        var pricing = SEntMan.System<PricingSystem>();
        var messages = new List<string>();
        var network = (IEntityNetworkManager) CEntMan;
        void Record(object sender, object message)
        {
            if (message is PopupEntityEvent popup)
                messages.Add(popup.Message);
        }

        double empty = 0;
        await Server.WaitAssertion(() =>
        {
            var power = SEntMan.GetComponent<ApcPowerReceiverComponent>(silo);
            power.NeedsPower = false;
            power.Powered = true;
            Assert.That(SEntMan.HasComponent<CraftedPriceComponent>(silo), Is.True);
            empty = pricing.GetPrice(silo);
        });
        await Client.WaitPost(() => network.ReceivedSystemMessage += Record);
        try
        {
            await InteractUsing("AppraisalTool");
            await InteractUsing("SteelOre1", 10);
            await InteractUsing("SheetSteel1", 10);
            await InteractUsing("IngotGold1", 5);
            await InteractUsing("AppraisalTool");
            await RunTicks(8);
        }
        finally
        {
            await Client.WaitPost(() => network.ReceivedSystemMessage -= Record);
        }

        await Server.WaitAssertion(() =>
        {
            Assert.That(pricing.GetPrice(silo), Is.EqualTo(empty));
            var loc = Server.ResolveDependency<ILocalizationManager>();
            string Hint(double value) => loc.GetString("dl-price-gun-silo-contents-limited", ("value", $"{value:F2}"));
            Assert.That(messages.Count(m => m.Contains(Hint(0))), Is.EqualTo(1));
            // 10 iron ore, 10 steel sheets and 5 gold bars.
            Assert.That(messages.Count(m => m.Contains(Hint(50 + 59 + 100))), Is.EqualTo(1));
        });
    }
}
