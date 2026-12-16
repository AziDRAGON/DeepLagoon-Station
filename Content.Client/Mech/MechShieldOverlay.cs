using System.Numerics;
using Content.Client._Crescent.ShipShields;
using Content.Shared.Mech.Components;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Enums;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client.Mech;

public sealed class MechShieldOverlay : Overlay
{
    private readonly IEntityManager _entities;
    private readonly TransformSystem _transform;
    private readonly IGameTiming _timing;
    private readonly ShipShieldMesh _mesh;
    private readonly ShaderInstance _shader;
    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowFOV;

    public MechShieldOverlay(IEntityManager entities, IPrototypeManager prototypes, IGameTiming timing)
    {
        _entities = entities;
        _transform = entities.System<TransformSystem>();
        _timing = timing;
        var ring = new ChainShape();
        ring.CreateLoop(Vector2.Zero, 1.7f, count: 48);
        _mesh = new ShipShieldMesh(ring);
        _shader = prototypes.Index<ShaderPrototype>("ShipShieldSurface").InstanceUnique();
        _shader.SetParameter("shield_size", _mesh.Bounds.Size);
        _shader.SetParameter("hex_size", 0.32f);
        _shader.SetParameter("inner_width_ratio", 0.60f);
        _shader.SetParameter("inner_height_ratio", 0.60f);
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var handle = args.WorldHandle;
        var transform = handle.GetTransform();
        var shader = handle.GetShader();
        try
        {
            var query = _entities.AllEntityQueryEnumerator<MechUpgradesComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out var upgrades, out var xform))
            {
                if (!upgrades.Enabled || xform.MapID != args.MapId)
                    continue;

                var matrix = _transform.GetRenderWorldMatrix((uid, xform));
                if (!args.WorldAABB.Intersects(matrix.TransformBox(_mesh.Bounds)))
                    continue;

                var age = (_timing.CurTime - upgrades.EffectAt).TotalSeconds;
                var flash = upgrades.Effect == MechShieldEffect.None ? 0f : (float)Math.Clamp(1 - age / 0.35, 0, 1);
                if (upgrades.State == MechShieldState.Broken && flash == 0)
                    continue;

                var color = flash > 0 ? upgrades.Effect switch
                {
                    MechShieldEffect.Hit => Color.White.WithAlpha(0.45f + flash * 0.55f),
                    MechShieldEffect.Collapse => Color.OrangeRed.WithAlpha(flash),
                    MechShieldEffect.Restored => Color.SpringGreen.WithAlpha(0.8f),
                    _ => Color.Cyan.WithAlpha(0.85f),
                } : Color.DeepSkyBlue.WithAlpha(upgrades.State == MechShieldState.Recovering ? 0.2f : 0.45f);
                handle.SetTransform(matrix);
                handle.UseShader(_shader);
                handle.DrawPrimitives(DrawPrimitiveTopology.TriangleFan, Texture.White, _mesh.Vertices, color);
            }
        }
        finally
        {
            handle.SetTransform(transform);
            handle.UseShader(shader);
        }
    }

    protected override void DisposeBehavior()
    {
        _shader.Dispose();
        base.DisposeBehavior();
    }
}
