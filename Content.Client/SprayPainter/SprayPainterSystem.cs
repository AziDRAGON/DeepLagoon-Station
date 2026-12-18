using Content.Shared.SprayPainter;
using Content.Shared.Hands;
using Content.Shared.Input;
using Content.Shared.Interaction;
using Robust.Client.Input;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Serialization.TypeSerializers.Implementations;
using Robust.Shared.Utility;
using System.Linq;
using Robust.Shared.Graphics;
using Content.Client.SprayPainter.UI;
using Content.Shared.SprayPainter.Components;
using Robust.Client.GameObjects;
using Content.Shared.Doors.Components;

namespace Content.Client.SprayPainter;

public sealed partial class SprayPainterSystem : SharedSprayPainterSystem
{
    [Dependency] private IInputManager _input = default!;
    [Dependency] private InputSystem _inputSystem = default!;
    [Dependency] private IResourceCache _resourceCache = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private SpriteSystem _sprites = default!;

    public List<SprayPainterEntry> Entries { get; private set; } = new();
    public List<SprayPainterEntry> CrateEntries { get; } = new();
    private readonly Dictionary<CratePaintStyle, RSI?> _crateSprites = new();
    public List<SprayPainterEntry> LockerEntries { get; } = new();

    internal sealed record LockerSkin(string Body, string? Door = null)
    {
        public readonly string Open = Body + "_open";
        public readonly string Closed = Door ?? Body + "_door";
        public RSI? Sheet;
    }

    private readonly Dictionary<LockerPaintStyle, LockerSkin> _lockerSkins = new()
    {
        [LockerPaintStyle.Tactical] = new("tac"),
        [LockerPaintStyle.Security] = new("sec"),
        [LockerPaintStyle.Medical] = new("med_secure"),
        [LockerPaintStyle.Engineering] = new("eng_secure"),
        [LockerPaintStyle.Science] = new("science"),
        [LockerPaintStyle.Cargo] = new("cargo"),
        [LockerPaintStyle.Hydroponics] = new("hydro"),
        [LockerPaintStyle.Atmospherics] = new("atmos"),
        [LockerPaintStyle.Mining] = new("mining"),
        [LockerPaintStyle.Command] = new("cap"),
        [LockerPaintStyle.Secure] = new("secure"),
        [LockerPaintStyle.Chemistry] = new("med", "chemical_door"),
        [LockerPaintStyle.Paramedic] = new("paramed"),
        [LockerPaintStyle.Quartermaster] = new("qm"),
        [LockerPaintStyle.ChiefEngineer] = new("ce"),
        [LockerPaintStyle.Warden] = new("warden"),
        [LockerPaintStyle.Tools] = new("eng", "eng_tool_door"),
        [LockerPaintStyle.Radiation] = new("eng", "eng_rad_door"),
        [LockerPaintStyle.Emergency] = new("emergency"),
        [LockerPaintStyle.Nitrogen] = new("n2"),
        [LockerPaintStyle.Fire] = new("fire"),
        [LockerPaintStyle.Bomb] = new("bomb"),
        [LockerPaintStyle.Bio] = new("bio"),
        [LockerPaintStyle.Virology] = new("bio_viro"),
        [LockerPaintStyle.Blue] = new("generic", "blue_door"),
        [LockerPaintStyle.Green] = new("generic", "green_door"),
        [LockerPaintStyle.Red] = new("generic", "red_door"),
        [LockerPaintStyle.WallGeneric] = new("generic"),
        [LockerPaintStyle.WallEmergency] = new("emergency"),
        [LockerPaintStyle.WallFire] = new("fire"),
        [LockerPaintStyle.WallAtmospherics] = new("generic", "atmos_door"),
        [LockerPaintStyle.WallBlue] = new("generic", "blue_door"),
        [LockerPaintStyle.WallGreen] = new("generic", "green_door"),
        [LockerPaintStyle.WallOrange] = new("generic", "orange_door"),
        [LockerPaintStyle.WallPink] = new("generic", "pink_door"),
        [LockerPaintStyle.WallNitrogen] = new("n2"),
        [LockerPaintStyle.WallMixedGas] = new("o2n2"),
        [LockerPaintStyle.WallMedical] = new("med"),
        [LockerPaintStyle.WallChemistry] = new("med", "chem_door"),
    };

    internal LockerSkin? GetLockerSkin(LockerPaintStyle style) => _lockerSkins.GetValueOrDefault(style);

    public RSI? CrateSprite(CratePaintStyle style) => _crateSprites.GetValueOrDefault(style);

    public override void Initialize()
    {
        base.Initialize();
        CommandBinds.Builder
            .BindBefore(ContentKeyFunctions.AltActivateItemInWorld,
                new PointerInputCmdHandler(OnAltActivate, outsidePrediction: true), typeof(SharedInteractionSystem))
            .Register<SprayPainterSystem>();
        SubscribeLocalEvent<SprayPainterComponent, AfterAutoHandleStateEvent>(OnPainterState);
        SubscribeLocalEvent<PaintableAirlockComponent, AfterAutoHandleStateEvent>(OnAirlockState);
        SubscribeLocalEvent<PaintableAirlockComponent, ComponentStartup>(OnAirlockStartup);
    }

    public override void Shutdown()
    {
        CommandBinds.Unregister<SprayPainterSystem>();
        base.Shutdown();
    }

    private bool OnAltActivate(ICommonSession? session, EntityCoordinates coordinates, EntityUid target)
    {
        // Alt+E and Alt+click share the same action. Keep mouse interactions on the clicked target.
        if (_inputSystem.Predicted || session?.AttachedEntity is not { } user
            || !Hands.TryGetActiveHand(user, out var hand) || !HasComp<SprayPainterComponent>(hand.HeldEntity)
            || _input.IsKeyDown(Keyboard.Key.MouseLeft))
            return false;

        RaisePredictiveEvent(new RequestHandAltInteractEvent(hand.Name));
        return true;
    }

    private void OnPainterState(EntityUid uid, SprayPainterComponent component, ref AfterAutoHandleStateEvent args)
    {
        if (_ui.TryGetOpenUi<SprayPainterBoundUserInterface>(uid, SprayPainterUiKey.Key, out var ui))
            ui.QueueRefresh();
    }

    private void OnAirlockState(EntityUid uid, PaintableAirlockComponent component, ref AfterAutoHandleStateEvent args)
        => UpdateAirlockColor(uid, component);

    private void OnAirlockStartup(EntityUid uid, PaintableAirlockComponent component, ComponentStartup args)
        => UpdateAirlockColor(uid, component);

    private void UpdateAirlockColor(EntityUid uid, PaintableAirlockComponent component)
    {
        if (TryComp<SpriteComponent>(uid, out var sprite))
        {
            if (_sprites.LayerMapTryGet((uid, sprite), DoorVisualLayers.Base, out var layer, false))
                _sprites.LayerSetColor((uid, sprite), layer, component.PaintColor);
        }
    }

    protected override void CacheStyles()
    {
        base.CacheStyles();

        CrateEntries.Clear();
        foreach (var style in Enum.GetValues<CratePaintStyle>())
        {
            var name = style.ToString().ToLowerInvariant();
            var file = style switch
            {
                CratePaintStyle.Secure => "secure",
                CratePaintStyle.SecureMedical => "medicalcrate_secure",
                CratePaintStyle.SecureEngineering => "engicrate_secure",
                CratePaintStyle.SecureScience => "scicrate_secure",
                CratePaintStyle.SecureChemistry => "chemcrate_secure",
                CratePaintStyle.SecureHydroponics => "hydro_secure",
                CratePaintStyle.SecureSecurity => "sec_gear",
                CratePaintStyle.SecureWeapons => "weapon",
                CratePaintStyle.SecureCommand => "command",
                CratePaintStyle.SecurePrivate => "privatecrate_secure",
                _ => name,
            };
            var path = new ResPath(style == CratePaintStyle.Military
                ? "_Mono/Structures/Storage/Crates/milequipment.rsi"
                : $"Structures/Storage/Crates/{file}.rsi");
            var rsi = style == CratePaintStyle.Original ? null :
                _resourceCache.GetResource<RSIResource>(SpriteSpecifierSerializer.TextureRoot / path).RSI;
            _crateSprites[style] = rsi;
            var icon = rsi != null && rsi.TryGetState("icon", out var state) ? state.Frame0 : null;
            CrateEntries.Add(new SprayPainterEntry(Loc.GetString($"spray-painter-crate-{name}"), icon));
        }

        LockerEntries.Clear();

        foreach (var style in Enum.GetValues<LockerPaintStyle>())
        {
            var skin = GetLockerSkin(style);
            Texture? icon = null;
            if (skin != null)
            {
                var sheet = style switch
                {
                    LockerPaintStyle.WallNitrogen or LockerPaintStyle.WallMixedGas or LockerPaintStyle.WallChemistry
                        => "_NF/Structures/Storage/wall_locker.rsi",
                    _ when style.Group() is StoragePaintGroup.Wall or StoragePaintGroup.SecureWall
                        => "Structures/Storage/wall_locker.rsi",
                    _ => "Structures/Storage/closet.rsi",
                };
                var path = SpriteSpecifierSerializer.TextureRoot / new ResPath(sheet);
                skin.Sheet = _resourceCache.GetResource<RSIResource>(path).RSI;
                if (skin.Sheet.TryGetState(skin.Closed, out var state))
                    icon = state.Frame0;
            }
            var name = style.ToString().ToLowerInvariant();
            LockerEntries.Add(new SprayPainterEntry(Loc.GetString($"spray-painter-locker-{name}"), icon));
        }

        Entries.Clear();
        foreach (var style in Styles)
        {
            var name = style.Name;
            string? iconPath = Groups
              .FindAll(x => x.StylePaths.ContainsKey(name))?
              .MaxBy(x => x.IconPriority)?.StylePaths[name];
            if (iconPath == null)
            {
                Entries.Add(new SprayPainterEntry(name, null));
                continue;
            }

            RSIResource doorRsi = _resourceCache.GetResource<RSIResource>(SpriteSpecifierSerializer.TextureRoot / new ResPath(iconPath));
            if (!doorRsi.RSI.TryGetState("closed", out var icon))
            {
                Entries.Add(new SprayPainterEntry(name, null));
                continue;
            }

            Entries.Add(new SprayPainterEntry(name, icon.Frame0));
        }
    }
}

public sealed class SprayPainterEntry
{
    public string Name;
    public Texture? Icon;

    public SprayPainterEntry(string name, Texture? icon)
    {
        Name = name;
        Icon = icon;
    }
}
