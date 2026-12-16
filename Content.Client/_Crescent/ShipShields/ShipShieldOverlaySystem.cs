using Robust.Client.Graphics;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Content.Client.Mech;

namespace Content.Client._Crescent.ShipShields;

public sealed partial class ShipShieldOverlaySystem : EntitySystem
{
    [Dependency] private IOverlayManager _overlayManager = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    private ShipShieldOverlay? _overlay;
    [Dependency] private IGameTiming _timing = default!;
    private MechShieldOverlay? _mechOverlay;

    public override void Initialize()
    {
        base.Initialize();
        _overlay = new ShipShieldOverlay(EntityManager, _prototypeManager);
        _overlayManager.AddOverlay(_overlay);
        _mechOverlay = new MechShieldOverlay(EntityManager, _prototypeManager, _timing);
        _overlayManager.AddOverlay(_mechOverlay);
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _overlayManager.RemoveOverlay<ShipShieldOverlay>();
        _overlay?.Dispose();
        _overlay = null;
        _overlayManager.RemoveOverlay<MechShieldOverlay>();
        _mechOverlay?.Dispose();
        _mechOverlay = null;
    }
}
