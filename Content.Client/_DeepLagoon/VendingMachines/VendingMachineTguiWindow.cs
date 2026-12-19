using System.Numerics;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.UserInterface.Controls;
using Robust.Shared.Timing;

namespace Content.Client._DeepLagoon.VendingMachines;

public sealed class VendingMachineTguiWindow : FancyWindow
{
    public readonly TguiPanel Panel = new(inheritChatAppearance: false);
    internal readonly EntityUid Vendor;
    internal string Catalogue { get; private set; } = "";
    internal TguiData Stock;
    public event Action<float>? Frame;
    public event Action<bool>? SwitchStyle;
    public event Action? Fallback;

    public VendingMachineTguiWindow(EntityUid vendor, string catalogue, TguiData stock)
    {
        Vendor = vendor;
        Stock = stock;
        SetCatalogue(catalogue);
        SetSize = new Vector2(760, 700);
        MinSize = new Vector2(420, 420);
        Panel.Web.ReuseDocument = true;
        Panel.BindStyle(this, "VendingMachine", () => true, next => SwitchStyle?.Invoke(next));
        Panel.SetNativeFallback(() => Fallback?.Invoke());
        ContentsContainer.AddChild(Panel);
    }

    internal void SetCatalogue(string catalogue)
    {
        Catalogue = catalogue;
        Panel.SetStaticData(catalogue);
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        Frame?.Invoke(args.DeltaSeconds);
    }
}
