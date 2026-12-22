using Content.Shared.Administration.Logs;
using Content.Shared.Database;
using Content.Shared.DoAfter;
using Content.Shared.Doors.Components;
using Content.Shared.Interaction;
using Content.Shared.Popups;
using Content.Shared.ActionBlocker;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Placeable;
using Content.Shared.Lock;
using Content.Shared.Wall;
using Content.Shared.Storage;
using Content.Shared.SprayPainter.Components;
using Content.Shared.SprayPainter.Prototypes;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;
using System.Linq;
using Content.Shared.Decals;
using Content.Shared.Verbs;
using Robust.Shared.Audio;

namespace Content.Shared.SprayPainter;

/// <summary>
/// System for painting airlocks using a spray painter.
/// Pipes are handled serverside since AtmosPipeColorSystem is server only.
/// </summary>
public abstract partial class SharedSprayPainterSystem : EntitySystem
{
    [Dependency] protected IPrototypeManager Proto = default!;
    [Dependency] private   ISharedAdminLogManager _adminLogger = default!;
    [Dependency] protected SharedAppearanceSystem Appearance = default!;
    [Dependency] protected SharedAudioSystem Audio = default!;
    [Dependency] protected SharedDoAfterSystem DoAfter = default!;
    [Dependency] protected SharedHandsSystem Hands = default!;
    [Dependency] protected SharedInteractionSystem Interaction = default!;
    [Dependency] protected ActionBlockerSystem Blocker = default!;
    [Dependency] private   SharedPopupSystem _popup = default!;

    public List<AirlockStyle> Styles { get; private set; } = new();
    public List<AirlockGroupPrototype> Groups { get; private set; } = new();

    private static readonly SoundPathSpecifier SwitchSound = new("/Audio/Machines/quickbeep.ogg");
    private static readonly ProtoId<AirlockDepartmentsPrototype> Departments = "Departments";

    public override void Initialize()
    {
        base.Initialize();

        CacheStyles();

        SubscribeLocalEvent<SprayPainterComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<SprayPainterComponent, SprayPainterDoorDoAfterEvent>(OnDoorDoAfter);
        Subs.BuiEvents<SprayPainterComponent>(SprayPainterUiKey.Key, subs =>
        {
            subs.Event<SprayPainterModeMessage>(OnModePicked);
            subs.Event<SprayPainterEraserMessage>(OnEraserPicked);
            subs.Event<SprayPainterSpritePickedMessage>(OnSpritePicked);
            subs.Event<SprayPainterColorPickedMessage>(OnColorPicked);
            subs.Event<SprayPainterCustomColorMessage>(OnCustomColorPicked);
            subs.Event<SprayPainterDecalSettingsMessage>(OnDecalSettings);
        });

        SubscribeLocalEvent<SprayPainterComponent, BeforeRangedInteractEvent>(OnBeforeInteract);
        SubscribeLocalEvent<SprayPainterComponent, SprayPainterStorageDoAfterEvent>(OnStorageDoAfter);
        SubscribeLocalEvent<PaintableAirlockComponent, InteractUsingEvent>(OnAirlockInteract);
        SubscribeLocalEvent<SprayPainterComponent, GetVerbsEvent<AlternativeVerb>>(GetEraserVerb);

        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);
    }

    private void OnMapInit(Entity<SprayPainterComponent> ent, ref MapInitEvent args)
    {
        if (string.IsNullOrEmpty(ent.Comp.DecalId))
            ent.Comp.DecalId = Proto.EnumeratePrototypes<DecalPrototype>().Where(p => p.ShowMenu).OrderBy(p => p.ID).FirstOrDefault()?.ID ?? "";
        if (ent.Comp.ColorPalette.Count == 0)
            return;

        SetColor(ent, ent.Comp.ColorPalette.First().Key);
    }

    private void OnDoorDoAfter(Entity<SprayPainterComponent> ent, ref SprayPainterDoorDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled || ent.Comp.Erasing)
            return;

        if (args.Args.Target is not {} target)
            return;

        if (!TryComp<PaintableAirlockComponent>(target, out var airlock))
            return;

        if (args.Sprite is { } sprite)
        {
            airlock.Department = args.Department;
            Appearance.SetData(target, DoorVisuals.BaseRSI, sprite);
        }
        airlock.PaintColor = args.Color;
        Dirty(target, airlock);

        Audio.PlayPredicted(ent.Comp.SpraySound, ent, args.Args.User);
        _adminLogger.Add(LogType.Action, LogImpact.Low, $"{ToPrettyString(args.Args.User):user} painted {ToPrettyString(args.Args.Target.Value):target}");

        args.Handled = true;
    }

    #region UI messages

    private void GetEraserVerb(EntityUid uid, SprayPainterComponent component, GetVerbsEvent<AlternativeVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || Hands.GetActiveItem(args.User) != uid)
            return;

        var enable = !component.Erasing;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString(enable ? "spray-painter-eraser-enable" : "spray-painter-eraser-disable"),
            Act = () => SetEraser((uid, component), args.User, enable),
        });
    }

    private void OnEraserPicked(Entity<SprayPainterComponent> ent, ref SprayPainterEraserMessage args)
        => SetEraser(ent, args.Actor, args.Enabled);

    private void SetEraser(Entity<SprayPainterComponent> ent, EntityUid user, bool enabled)
    {
        if (enabled == ent.Comp.Erasing || Hands.GetActiveItem(user) != ent.Owner || !Blocker.CanUseHeldEntity(user, ent))
            return;

        ent.Comp.Erasing = enabled;
        Dirty(ent);
        PlayEraserSwitch(ent, user);
        _popup.PopupClient(Loc.GetString(enabled ? "spray-painter-erase-on" : "spray-painter-erase-off"), ent, user);
    }

    private void PlayEraserSwitch(Entity<SprayPainterComponent> ent, EntityUid user)
    {
        var pitch = ent.Comp.Erasing ? 1.2f : 0.8f;
        Audio.PlayPredicted(SwitchSound, ent, user, AudioParams.Default.WithVolume(1.5f).WithPitchScale(pitch));
    }

    private void OnModePicked(Entity<SprayPainterComponent> ent, ref SprayPainterModeMessage args)
    {
        if (!Enum.IsDefined(args.Mode) || args.Mode == ent.Comp.Mode || Hands.GetActiveItem(args.Actor) != ent.Owner)
            return;

        ent.Comp.Mode = args.Mode;
        FinishSelection(ent, args.Actor);
    }

    private void FinishSelection(Entity<SprayPainterComponent> ent, EntityUid user)
    {
        if (ent.Comp.Erasing)
        {
            ent.Comp.Erasing = false;
            PlayEraserSwitch(ent, user);
        }
        Dirty(ent);
    }

    public static bool ValidColor(Color color) => float.IsFinite(color.R) && float.IsFinite(color.G)
        && float.IsFinite(color.B) && float.IsFinite(color.A) && color.R is >= 0 and <= 1
        && color.G is >= 0 and <= 1 && color.B is >= 0 and <= 1 && color.A is >= 0 and <= 1;

    private void OnCustomColorPicked(Entity<SprayPainterComponent> ent, ref SprayPainterCustomColorMessage args)
    {
        if (!ValidColor(args.Color))
            return;
        switch (ent.Comp.Mode)
        {
            case SprayPainterMode.Airlocks: ent.Comp.AirlockColor = args.Color; break;
            case SprayPainterMode.Pipes: ent.Comp.PipeColor = args.Color; ent.Comp.PickedColor = null; break;
            case SprayPainterMode.Crates: ent.Comp.CrateColor = args.Color; break;
            case SprayPainterMode.Lockers: ent.Comp.LockerColor = args.Color; break;
            case SprayPainterMode.Decals: ent.Comp.DecalColor = args.Color; break;
        }
        Dirty(ent);
    }

    private void OnDecalSettings(Entity<SprayPainterComponent> ent, ref SprayPainterDecalSettingsMessage args)
    {
        if (ent.Comp.Mode != SprayPainterMode.Decals || !ValidDecal(args.Decal))
            return;
        ent.Comp.DecalId = args.Decal.Id;
        ent.Comp.DecalColor = args.Decal.Color ?? Color.White;
        ent.Comp.DecalRotation = (float) args.Decal.Angle.Degrees;
        ent.Comp.DecalSnap = args.Snap;
        ent.Comp.DecalZIndex = args.Decal.ZIndex;
        Dirty(ent);
    }

    protected bool ValidDecal(Decal decal) => Proto.HasIndex<DecalPrototype>(decal.Id)
        && ValidColor(decal.Color ?? Color.White) && double.IsFinite(decal.Angle.Theta)
        && decal.ZIndex is >= -100 and <= 100;

    private void OnColorPicked(Entity<SprayPainterComponent> ent, ref SprayPainterColorPickedMessage args)
    {
        if (ent.Comp.Mode == SprayPainterMode.Pipes)
            SetColor(ent, args.Key);
    }

    private void OnSpritePicked(Entity<SprayPainterComponent> ent, ref SprayPainterSpritePickedMessage args)
    {
        if (args.Index < 0)
            return;

        switch (ent.Comp.Mode)
        {
            case SprayPainterMode.Crates when args.Index <= byte.MaxValue && Enum.IsDefined((CratePaintStyle) args.Index):
                ent.Comp.CrateStyle = (CratePaintStyle) args.Index;
                break;
            case SprayPainterMode.Lockers when args.Index <= byte.MaxValue && Enum.IsDefined((LockerPaintStyle) args.Index):
                ent.Comp.LockerStyle = (LockerPaintStyle) args.Index;
                break;
            case SprayPainterMode.Airlocks when args.Index < Styles.Count:
                ent.Comp.Index = args.Index;
                break;
            default:
                return;
        }

        FinishSelection(ent, args.Actor);
    }

    private void SetColor(Entity<SprayPainterComponent> ent, string? paletteKey)
    {
        if (paletteKey == null || paletteKey == ent.Comp.PickedColor)
            return;

        if (!ent.Comp.ColorPalette.ContainsKey(paletteKey))
            return;

        ent.Comp.PickedColor = paletteKey;
        ent.Comp.PipeColor = ent.Comp.ColorPalette[paletteKey];
        Dirty(ent, ent.Comp);
    }

    #endregion

    private StoragePaintGroup? StorageGroup(EntityUid target, SprayPainterMode mode)
    {
        if (mode is not (SprayPainterMode.Crates or SprayPainterMode.Lockers)
            || !HasComp<AppearanceComponent>(target) || MetaData(target).EntityPrototype is not { } proto)
            return null;

        var secure = HasComp<LockComponent>(target);
        var wall = HasComp<WallMountComponent>(target);
        if (!wall && !HasComp<PlaceableSurfaceComponent>(target))
            return null;

        // Only check the clicked object's lineage. Filled variants inherit the same visuals.
        // Lock presence matters even when the owner has unlocked the container.
        foreach (var (id, _) in Proto.EnumerateAllParents<EntityPrototype>(proto.ID, includeSelf: true))
        {
            if (mode == SprayPainterMode.Crates)
            {
                if (id == "CrateBaseSecure")
                    return secure ? StoragePaintGroup.Secure : null;
                if (id is "CrateRadiation" or "CrateWeb" or "CrateLivestock")
                    return null;
                // Other CrateGeneric descendants include cages, coffins and stealth crates.
                if (id is "CrateGenericSteel" or "CrateWood" or "CratePlastic" or "CratePlasticBiodegradable"
                    || proto.ID == "CrateGeneric")
                    return !secure ? StoragePaintGroup.Regular : null;
            }
            else
            {
                if (id == "BaseWallCloset")
                    return secure ? StoragePaintGroup.SecureWall : StoragePaintGroup.Wall;
                if (id is "LockerBase" or "ClosetSteelBase")
                    return secure ? StoragePaintGroup.Secure : StoragePaintGroup.Regular;
            }
        }

        return null;
    }

    private static bool MatchesStorage(SprayPainterMode mode, byte style, StoragePaintGroup group)
    {
        // Original only removes the override. It can never change a container's family.
        if (style == 0)
            return true;
        return mode == SprayPainterMode.Crates
            ? ((CratePaintStyle) style).Group() == group
            : ((LockerPaintStyle) style).Group() == group;
    }

    private bool CanPaintStorage(Entity<SprayPainterComponent> painter, EntityUid user, EntityUid target)
        => Hands.GetActiveItem(user) == painter.Owner && Blocker.CanUseHeldEntity(user, painter)
           && Blocker.CanInteract(user, target) && Interaction.InRangeUnobstructed(user, target);

    protected virtual void EraseAt(Entity<SprayPainterComponent> painter, EntityUid user, Robust.Shared.Map.EntityCoordinates location) { }

    private void OnBeforeInteract(Entity<SprayPainterComponent> ent, ref BeforeRangedInteractEvent args)
    {
        if (args.Handled || !args.CanReach)
            return;

        // Consume an eraser click before a door, pipe or open crate can use the tool.
        var painter = ent.Comp;
        if (painter.Erasing)
        {
            args.Handled = true;
            EraseAt(ent, args.User, args.ClickLocation);
            return;
        }

        if (args.Target is not { } target || StorageGroup(target, painter.Mode) is not { } group
            || !CanPaintStorage(ent, args.User, target) || !ValidColor(painter.SelectedColor))
            return;

        // Extra clicks must neither cancel the pending coat nor put the tool inside an open container.
        args.Handled = true;
        var style = painter.Mode == SprayPainterMode.Crates ? (byte) painter.CrateStyle : (byte) painter.LockerStyle;
        if (!MatchesStorage(painter.Mode, style, group))
        {
            _popup.PopupClient(Loc.GetString("spray-painter-wrong-storage"), ent, args.User);
            return;
        }

        var paint = new SprayPainterStorageDoAfterEvent(painter.SelectedColor, painter.Mode, style);
        DoAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, args.User, painter.AirlockSprayTime,
            paint, ent, target: target, used: ent)
        {
            CancelDuplicate = false,
            BreakOnMove = true,
            BreakOnDamage = true,
            NeedHand = true,
        });
    }

    private void OnStorageDoAfter(Entity<SprayPainterComponent> ent, ref SprayPainterStorageDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled || ent.Comp.Erasing || args.Args.Target is not { } target || !Exists(target)
            || args.Mode != ent.Comp.Mode || StorageGroup(target, args.Mode) is not { } group
            || !MatchesStorage(args.Mode, args.Style, group) || !CanPaintStorage(ent, args.Args.User, target)
            || !ValidColor(args.Color))
            return;

        // Preserve the saved alpha, but never make a solid container invisible.
        ApplyStoragePaint(target, args.Color.WithAlpha(1f), args.Mode, args.Style);
        Audio.PlayPredicted(ent.Comp.SpraySound, ent, args.Args.User);
        _adminLogger.Add(LogType.Action, LogImpact.Low, $"{ToPrettyString(args.Args.User):user} painted {ToPrettyString(target):target}");
        args.Handled = true;
    }

    protected virtual void ApplyStoragePaint(EntityUid target, Color color, SprayPainterMode mode, byte style)
    {
        Appearance.SetData(target, StorageVisuals.CratePaint, color);
        if (mode == SprayPainterMode.Lockers)
            Appearance.SetData(target, StorageVisuals.LockerStyle, (LockerPaintStyle) style);
        else
            Appearance.SetData(target, StorageVisuals.CrateStyle, (CratePaintStyle) style);
    }

    private void OnAirlockInteract(Entity<PaintableAirlockComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled)
            return;

        if (!TryComp<SprayPainterComponent>(args.Used, out var painter) || painter.Mode != SprayPainterMode.Airlocks
            || painter.Index < 0 || painter.Index >= Styles.Count)
            return;

        var group = Proto.Index<AirlockGroupPrototype>(ent.Comp.Group);

        var style = Styles[painter.Index];
        // Docking ports use dedicated animations and lights. Only tint the existing hull.
        var docking = group.ID is "Shuttle" or "ShuttleGlass";
        string? sprite = null;
        if (!docking && !group.StylePaths.TryGetValue(style.Name, out sprite))
        {
            string msg = Loc.GetString("spray-painter-style-not-available");
            _popup.PopupClient(msg, args.User, args.User);
            return;
        }

        var color = docking ? painter.AirlockColor.WithAlpha(1f) : painter.AirlockColor;
        var doAfterEventArgs = new DoAfterArgs(EntityManager, args.User, painter.AirlockSprayTime,
            new SprayPainterDoorDoAfterEvent(sprite, style.Department, color), args.Used, target: ent, used: args.Used)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            NeedHand = true,
        };
        if (!DoAfter.TryStartDoAfter(doAfterEventArgs, out var id))
            return;

        args.Handled = true;

        // Log the attempt
        _adminLogger.Add(LogType.Action, LogImpact.Low, $"{ToPrettyString(args.User):user} is painting {ToPrettyString(ent):target} to '{(docking ? color.ToHex() : style.Name)}' at {Transform(ent).Coordinates:targetlocation}");
    }

    #region Style caching

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (!args.WasModified<AirlockGroupPrototype>() && !args.WasModified<AirlockDepartmentsPrototype>())
            return;

        Styles.Clear();
        Groups.Clear();
        CacheStyles();

        // style index might be invalid now so check them all
        var max = Styles.Count - 1;
        var query = AllEntityQuery<SprayPainterComponent>();
        while (query.MoveNext(out var uid, out var comp))
        {
            if (comp.Index > max)
            {
                comp.Index = max;
                Dirty(uid, comp);
            }
        }
    }

    protected virtual void CacheStyles()
    {
        // collect every style's name
        var names = new SortedSet<string>();
        foreach (var group in Proto.EnumeratePrototypes<AirlockGroupPrototype>())
        {
            Groups.Add(group);
            foreach (var style in group.StylePaths.Keys)
            {
                names.Add(style);
            }
        }

        // get their department ids too for the final style list
        var departments = Proto.Index<AirlockDepartmentsPrototype>(Departments);
        Styles.Capacity = names.Count;
        foreach (var name in names)
        {
            departments.Departments.TryGetValue(name, out var department);
            Styles.Add(new AirlockStyle(name, department));
        }
    }

    #endregion
}

public record struct AirlockStyle(string Name, string? Department);
