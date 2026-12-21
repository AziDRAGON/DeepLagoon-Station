using System.Globalization;
using System.Linq;
using System.Numerics;
using Content.Client._DeepLagoon.VendingMachines;
using Content.Client._DeepLagoon.WebUI;
using Content.Shared._NF.Bank;
using Content.Shared.VendingMachines;
using Robust.Client.GameObjects;
using Robust.Client.UserInterface;
using Robust.Shared.Prototypes;

namespace Content.Client.VendingMachines;

public sealed partial class VendingMachineBoundUserInterface
{
    private static readonly Dictionary<EntityUid, Vector2> SavedTguiPositions = new();
    private VendingMachineTguiWindow? _tguiWindow;
    private VendingMachineTguiData? _tguiData;
    private string _catalogueKey = "";
    private string _inventoryKey = "";
    private TguiData _stockData = new();
    private static readonly HashSet<string> StockFields = new() { "stock" };
    private string _title = "";
    private bool _classic;
    private bool _hasBankAccount;
    private bool _acceptsCash;
    private float _readyWait;
    private float _refreshWait;

    private bool OpenTgui()
    {
        if (_classic || !WindowInterfaceStyle.UseTgui("VendingMachine"))
            return false;

        _title = EntMan.TryGetComponent<MetaDataComponent>(Owner, out var meta)
            ? meta.EntityName : Loc.GetString("vending-machine-nf-fallback-title");
        _tguiData = new VendingMachineTguiData(EntMan);
        _readyWait = _refreshWait = 0;
        var vendors = EntMan.System<VendingMachineSystem>();
        RefreshInventory();
        RefreshPaymentState();
        PrepareInventory();
        _catalogueKey = CatalogueKey();
        var window = vendors.TakeStorefront(Owner, _tguiData.BuildStatic(_cachedInventory, _mod, _requiresCash, _inventoryPack), _stockData);
        window.Title = _title;
        _tguiWindow = window;
        window.OnClose += Close;
        window.Frame += OnTguiFrame;
        window.Panel.OnClose += Close;
        window.Panel.OnAction += OnTguiAction;
        window.Panel.Web.Failed += DeferClassic;
        window.SwitchStyle += SwitchInterface;
        window.Panel.SetNativeFallback(DeferClassic);
        if (SavedTguiPositions.TryGetValue(Owner, out var position))
            window.Open(position);
        else
            window.OpenCenteredLeft();
        PushTguiState(inventoryChanged: false);
        return true;
    }

    private void OnTguiFrame(float seconds)
    {
        if (_tguiWindow == null)
            return;

        if (!_tguiWindow.Panel.Web.IsReady)
        {
            _readyWait += seconds;
            if (_readyWait >= 8f)
            {
                DeferClassic();
                return;
            }
        }
        else
            _readyWait = 0;

        // Bank balance, market prices and appearance can change without an inventory update.
        _refreshWait += seconds;
        if (_refreshWait < 0.25f)
            return;
        _refreshWait = 0;
        RefreshPaymentState();
        PushTguiState(inventoryChanged: false);
    }

    private void PrepareInventory()
    {
        _inventoryKey = string.Join(',', _cachedInventory.Select(entry =>
            VendingMachineTguiData.Key(entry) + ":" + entry.Price?.ToString(CultureInfo.InvariantCulture) + ":" + entry.Currency));
        _stockData = new TguiData().Array("stock", VendingMachineTguiData.Stock(_cachedInventory));
    }

    private string CatalogueKey() => _mod.ToString(CultureInfo.InvariantCulture) + ":" + _requiresCash + ":" + _inventoryPack?.ID + ":" + _inventoryKey;

    private void PushTguiState(bool inventoryChanged = true)
    {
        if (_tguiWindow == null || _tguiData == null)
            return;

        if (inventoryChanged)
        {
            PrepareInventory();
            _tguiWindow.Stock = _stockData;
        }
        var key = CatalogueKey();
        if (key != _catalogueKey)
        {
            _catalogueKey = key;
            _tguiWindow.SetCatalogue(_tguiData.BuildStatic(_cachedInventory, _mod, _requiresCash, _inventoryPack));
        }

        var visual = VendingMachineVisualState.Normal;
        if (EntMan.TryGetComponent<AppearanceComponent>(Owner, out var appearance))
            EntMan.System<SharedAppearanceSystem>().TryGetData(Owner, VendingMachineVisuals.VisualState, out visual, appearance);

        _tguiWindow.Panel.SetIncrementalState("VendingMachine", _stockData.SelectFields(StockFields)
            .String("title", _title)
            .Bool("hasBankAccount", _hasBankAccount).String("balanceText", BankSystemExtensions.ToSpesoString(_balance))
            .Bool("acceptsCash", _acceptsCash).String("cashText", BankSystemExtensions.ToSpesoString(_cashSlotBalance))
            .Bool("requiresCash", _requiresCash).String("status", visual switch
            {
                VendingMachineVisualState.Off => "off",
                VendingMachineVisualState.Broken => "broken",
                VendingMachineVisualState.Eject => "busy",
                VendingMachineVisualState.Deny => "denied",
                _ => "ready",
            }), _title);
    }

    private void OnTguiAction(string action, string payload)
    {
        if (_tguiWindow == null || _tguiData == null || !TguiActionData.TryParse(payload, out var data) || data == null)
            return;

        if (action == "vend" && data.String("id") is { } id && data.TryInt("type", out var type))
        {
            var web = _tguiWindow.Panel.Web;
            if (!_tguiWindow.IsOpen || !web.IsPresented ||
                !EntMan.TryGetComponent<VendingMachineComponent>(Owner, out var machine))
                return;

            // A contraband switch or a new price can invalidate an already rendered selection.
            var entry = EntMan.System<VendingMachineSystem>().GetAllInventory(Owner, machine)
                .FirstOrDefault(entry => entry.ID == id && (int) entry.Type == type);
            if (entry == null || !_tguiData.AcceptPurchase(data, web.Presentation, entry, machine.RequiresCash))
                return;

            ReleaseTguiKeyboard();
            SendMessage(new VendingMachineEjectMessage(entry.Type, entry.ID));
        }
        else if (action == "icons" && data.String("ids") is { } ids)
        {
            var allowed = EntMan.System<VendingMachineSystem>().GetAllInventory(Owner).Select(entry => entry.ID).ToHashSet();
            var requested = ids.Split(',').Where(allowed.Contains).Distinct().Take(100).ToList();
            if (requested.Count > 0)
                _tguiWindow.Panel.Web.Send("update", _tguiData.BuildIcons(requested));
        }
    }

    private void ReleaseTguiKeyboard()
    {
        var ui = IoCManager.Resolve<IUserInterfaceManager>();
        for (var focused = ui.KeyboardFocused; focused != null; focused = focused.Parent)
        {
            if (focused != _tguiWindow?.Panel)
                continue;
            ui.KeyboardFocused?.ReleaseKeyboardFocus();
            return;
        }
    }

    public override void OnProtoReload(PrototypesReloadedEventArgs args)
    {
        base.OnProtoReload(args);
        _catalogueKey = "";
        _tguiData?.Reset();
        Update();
    }

    private void DeferClassic() => IoCManager.Resolve<IUserInterfaceManager>().DeferAction(SwitchToClassic);

    private void SwitchToClassic()
    {
        if (_tguiWindow == null || !IsOpened)
            return;
        _classic = true;
        CloseTguiWindow();
        Open();
    }

    private void CloseTguiWindow()
    {
        if (_tguiWindow is not { } window)
            return;
        _tguiWindow = null;
        window.OnClose -= Close;
        window.Frame -= OnTguiFrame;
        window.Panel.OnClose -= Close;
        window.Panel.OnAction -= OnTguiAction;
        window.Panel.Web.Failed -= DeferClassic;
        window.SwitchStyle -= SwitchInterface;
        window.Panel.SetNativeFallback(null);
        if (SavedTguiPositions.Count > 256)
            SavedTguiPositions.Clear();
        SavedTguiPositions[Owner] = window.Position;
        EntMan.System<VendingMachineSystem>().ReturnStorefront(window);
    }

    private void SwitchInterface(bool tgui)
    {
        if (!IsOpened) return;
        CloseTguiWindow();
        if (_menu is { } native)
            WindowInterfaceStyle.HideForSwitch(this, native);
        _classic = !tgui;

        Open();
    }
}
