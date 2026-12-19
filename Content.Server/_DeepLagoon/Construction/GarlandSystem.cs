using System.Numerics;
using Content.Server._DeepLagoon.Apartments;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Tag;
using Content.Shared.Verbs;
using Robust.Shared.Map.Components;
using Robust.Shared.Random;

namespace Content.Server._DeepLagoon.Construction;

[RegisterComponent]
public sealed partial class DLGarlandComponent : Component
{
    [DataField]
    public Color[] LightColors = [];
}

/// <summary>Hang the held item itself, keeping its light and toggle state across moves.</summary>
public sealed class GarlandSystem : EntitySystem
{
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPointLightSystem _lights = default!;
    [Dependency] private SharedMapSystem _maps = default!;
    [Dependency] private TagSystem _tags = default!;
    [Dependency] private IRobustRandom _random = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<DLGarlandComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<DLGarlandComponent, AfterInteractEvent>(OnHang);
        SubscribeLocalEvent<DLGarlandComponent, GetVerbsEvent<Verb>>(OnVerbs);
        SubscribeLocalEvent<DLGarlandComponent, AnchorStateChangedEvent>(OnAnchorChanged);
    }

    private void OnMapInit(Entity<DLGarlandComponent> ent, ref MapInitEvent args)
    {
        // A saved garland already has its chosen colour.
        if (ent.Comp.LightColors.Length > 0 && _lights.TryGetLight(ent, out var light) && light.Color == Color.White)
            _lights.SetColor(ent, _random.Pick(ent.Comp.LightColors), light);
    }

    private bool CanDecorate(EntityUid user, EntityUid target) =>
        !HasComp<ApartmentProtectedGridComponent>(Transform(target).GridUid) ||
        EntityManager.System<ApartmentSystem>().CanDecorate(user, target);

    private void OnHang(Entity<DLGarlandComponent> ent, ref AfterInteractEvent args)
    {
        if (args.Handled || !args.CanReach || args.Target is not { } wall || !_tags.HasTag(wall, "Wall") ||
            !Transform(wall).Anchored || Transform(wall).GridUid is not { } grid ||
            !TryComp<MapGridComponent>(grid, out var mapGrid) || !_hands.IsHolding(args.User, ent, out _))
            return;

        args.Handled = true;
        if (!CanDecorate(args.User, wall))
            return;

        var tile = _maps.TileIndicesFor(grid, mapGrid, Transform(wall).Coordinates);
        foreach (var other in _maps.GetAnchoredEntities(grid, mapGrid, tile))
        {
            if (HasComp<DLGarlandComponent>(other))
                return;
        }

        if (!_hands.TryDrop(args.User, ent))
            return;

        if (!_transform.AnchorEntity(ent.Owner, (grid, mapGrid), tile))
        {
            _hands.PickupOrDrop(args.User, ent, dropNear: true);
            return;
        }

        _transform.SetLocalRotation(ent, Angle.Zero);
        // Keep the light just outside the supporting wall on the installer's side.
        var local = Vector2.Transform(_transform.GetWorldPosition(args.User), _transform.GetInvWorldMatrix(ent));
        var offset = MathF.Abs(local.X) > MathF.Abs(local.Y)
            ? new Vector2(Math.Sign(local.X) * .51f, 0)
            : new Vector2(0, Math.Sign(local.Y) * .51f);
        _lights.SetOffset(ent, offset);
    }

    private void OnAnchorChanged(Entity<DLGarlandComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!args.Anchored)
            _lights.SetOffset(ent, Vector2.Zero);
    }

    private void OnVerbs(Entity<DLGarlandComponent> ent, ref GetVerbsEvent<Verb> args)
    {
        if (!args.CanAccess || !args.CanInteract || args.Hands == null || !Transform(ent).Anchored ||
            !CanDecorate(args.User, ent))
            return;

        var user = args.User;
        args.Verbs.Add(new Verb
        {
            Text = Loc.GetString("dl-garland-remove"),
            DoContactInteraction = true,
            Act = () =>
            {
                if (!Transform(ent).Anchored || !CanDecorate(user, ent))
                    return;

                _transform.Unanchor(ent);
                _hands.PickupOrDrop(user, ent, dropNear: true);
            },
        });
    }
}
