using Content.Client.Cargo.UI;
using Content.Shared.Cargo.BUI;
using Content.Shared.Cargo.Events;
using Robust.Client.GameObjects;
using Robust.Client.UserInterface;

namespace Content.Client.Cargo.BUI;

public sealed class CargoPalletConsoleBoundUserInterface : BoundUserInterface
{
    [ViewVariables]
    private CargoPalletMenu? _menu;
    private Guid _quote;

    public CargoPalletConsoleBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();

        _menu = this.CreateWindow<CargoPalletMenu>();
        _menu.AppraiseRequested += OnAppraisal;
        _menu.SellRequested += OnSell;
    }

    private void OnAppraisal()
    {
        if (State is CargoPalletConsoleInterfaceState { PersonalAppraisal: true } state)
        {
            _quote = Guid.Empty;
            _menu?.SetEconomyStatus(state.EconomyStatus);
            _menu?.BeginAppraisal();
        }
        SendMessage(new CargoPalletAppraiseMessage());
    }

    private void OnSell()
    {
        SendMessage(new CargoPalletSellMessage(_quote));
    }

    protected override void ReceiveMessage(BoundUserInterfaceMessage message)
    {
        base.ReceiveMessage(message);
        if (message is not CargoPalletSaleQuote quote || _menu == null)
            return;

        if (quote.Quote == Guid.Empty && (_quote != Guid.Empty ||
            State is not CargoPalletConsoleInterfaceState { PersonalAppraisal: true, Enabled: true }))
            return;

        _quote = quote.Quote;
        if (State is CargoPalletConsoleInterfaceState state)
            _menu.SetEconomyStatus(state.EconomyStatus);
        _menu.SetSaleQuote(quote);
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);

        if (state is not CargoPalletConsoleInterfaceState palletState)
            return;
        _quote = Guid.Empty;
        _menu?.ClearSaleQuote();

        _menu?.SetEnabled(palletState.Enabled);
        _menu?.SetTradeCrateMultiplier(palletState.TradeCrateMultiplier);
        _menu?.SetOtherMultiplier(palletState.OtherMultiplier);
        if (palletState.PersonalAppraisal && palletState.Enabled)
        {
            OnAppraisal();
            return;
        }

        _menu?.SetAppraisal(palletState.Appraisal);
        _menu?.SetCount(palletState.Count);
        _menu?.SetEconomyStatus(palletState.EconomyStatus);
    }
}
