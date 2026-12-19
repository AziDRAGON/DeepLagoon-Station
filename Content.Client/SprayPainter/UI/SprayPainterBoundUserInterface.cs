using Content.Shared.SprayPainter;
using Content.Shared.SprayPainter.Components;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Timing;

namespace Content.Client.SprayPainter.UI;

public sealed class SprayPainterBoundUserInterface : BoundUserInterface
{
    [ViewVariables]
    private SprayPainterWindow? _window;
    private bool _refreshQueued;
    private GameTick? _modeTick;

    public SprayPainterBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();

        _window = this.CreateWindowCenteredLeft<SprayPainterWindow>();

        // Sliders can emit several colors and a mode switch in the same tick.
        // Predicted UI messages share the sequence numbers used for input ordering.
        _window.OnModePicked = mode =>
        {
            _modeTick = EntMan.CurrentTick;
            SendPredictedMessage(new SprayPainterModeMessage(mode));
            // The shared handler has already validated and applied the local choice.
            UpdateFromComponent();
        };
        _window.OnEraserPicked = enabled =>
        {
            _modeTick = EntMan.CurrentTick;
            SendPredictedMessage(new SprayPainterEraserMessage(enabled));
            UpdateFromComponent();
        };
        _window.OnSpritePicked = index => SendPredictedMessage(new SprayPainterSpritePickedMessage(index));
        _window.OnColorPicked = OnColorPicked;
        _window.OnCustomColorPicked = color => SendPredictedMessage(new SprayPainterCustomColorMessage(color));

        _window.OnDecalSettings = (decal, snap) => SendPredictedMessage(new SprayPainterDecalSettingsMessage(decal, snap));
        _window.OnPlace = (decal, location) =>
            SendDecalAction(new SprayPainterPlaceDecalMessage(EntMan.GetNetCoordinates(location), decal));
        UpdateFromComponent();
    }

    private void SendDecalAction(BoundUserInterfaceMessage message)
    {
        // Only a click in the same tick needs an explicit order relative to the switch.
        if (_modeTick == EntMan.CurrentTick)
            SendPredictedMessage(message);
        else
            SendMessage(message);
    }

    public void QueueRefresh()
    {
        if (_refreshQueued || _window == null)
            return;

        // Component state also arrives during rollback. Read it once after the
        // engine has replayed outstanding inputs, including any later tab clicks.
        _refreshQueued = true;
        _window.UserInterfaceManager.DeferAction(() =>
        {
            _refreshQueued = false;
            if (IsOpened && _window.IsOpen)
                UpdateFromComponent();
        });
    }

    private void UpdateFromComponent()
    {
        if (EntMan.TryGetComponent(Owner, out SprayPainterComponent? comp))
        {
            var painter = EntMan.System<SprayPainterSystem>();
            var entries = comp.Mode switch
            {
                SprayPainterMode.Crates => painter.CrateEntries,
                SprayPainterMode.Lockers => painter.LockerEntries,
                _ => painter.Entries,
            };
            _window?.Populate(entries, comp);
        }
    }

    private void OnColorPicked(ItemList.ItemListSelectedEventArgs args)
    {
        var key = _window?.IndexToColorKey(args.ItemIndex);
        SendPredictedMessage(new SprayPainterColorPickedMessage(key));
    }
}
