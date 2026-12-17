using System.Numerics;
using Content.Shared.Camera;
using Content.Shared.CCVar;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Movement.Systems;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Configuration;

namespace Content.Client.Mech;

public enum MechCombatCue : byte
{
    HullHit, ShieldHit, ShieldCollapse, Shot, CriticalHull, TargetLock, Reset,
}

/// <summary>
/// ScreenDirection points toward the source (toward the aim point for shots), +X right, +Y down.
/// Zero means unknown. Amount is damage, recoil weight, or 1/0 for a threshold transition.
/// </summary>
public readonly record struct MechCombatFeedback(EntityUid Mech, MechCombatCue Cue, float Amount,
    Vector2 WorldDirection, Vector2 ScreenDirection);

public sealed class MechCombatFeedbackSystem : EntitySystem
{
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private IEyeManager _eye = default!;
    [Dependency] private SharedContentEyeSystem _offsets = default!;
    [Dependency] private IConfigurationManager _config = default!;

    public event Action<MechCombatFeedback>? Feedback;
    public int PulsesReceived { get; private set; }
    public int PulsesAccepted { get; private set; }

    private EntityUid? _pilot;
    private EntityUid? _mech;
    private bool _critical;
    private Vector2 _impulse;
    private Vector2 _offset;
    private float _age;
    private float _intensity;
    private const float Duration = 0.24f;

    public override void Initialize()
    {
        SubscribeNetworkEvent<MechCombatPulse>(OnPulse);
        SubscribeLocalEvent<MechPilotComponent, GetEyeOffsetEvent>(OnOffset);
        SubscribeLocalEvent<MechPilotComponent, ComponentShutdown>(OnExit);
        Subs.CVar(_config, CCVars.ScreenShakeIntensity, value => _intensity = Math.Clamp(value, 0f, 1f), true);
    }

    private void OnOffset(Entity<MechPilotComponent> ent, ref GetEyeOffsetEvent args)
    {
        if (ent.Owner == _pilot && ent.Comp.Mech == _mech)
            args.Offset += _offset;
    }

    private void OnExit(EntityUid uid, MechPilotComponent pilot, ComponentShutdown args)
    {
        if (_pilot == uid)
            Reset();
    }

    public bool IsActiveMech(EntityUid mech)
    {
        return SyncPilot() && _mech == mech;
    }

    private void Reset()
    {
        var mech = _mech;
        _impulse = Vector2.Zero;
        SetOffset(Vector2.Zero);
        _critical = false;
        _pilot = _mech = null;
        if (mech is { } previous)
            Feedback?.Invoke(new(previous, MechCombatCue.Reset, 0, default, default));
    }

    public override void Shutdown()
    {
        Reset();
        Feedback = null;
        base.Shutdown();
    }

    private void SetOffset(Vector2 offset)
    {
        if (_offset == offset)
            return;

        _offset = offset;
        if (_pilot is { } pilot && TryComp<EyeComponent>(pilot, out var eye) && !TerminatingOrDeleted(pilot))
            _offsets.UpdateEyeOffset((pilot, eye));
    }

    private bool SyncPilot()
    {
        if (_players.LocalEntity is not { } pilot || !TryComp<MechPilotComponent>(pilot, out var rider) ||
            !HasComp<MechUpgradesComponent>(rider.Mech) || !TryComp<MechComponent>(rider.Mech, out var hull) ||
            hull.Broken || hull.PilotSlot?.ContainedEntity != pilot)
        {
            if (_pilot != null)
                Reset();
            return false;
        }

        if (pilot != _pilot || rider.Mech != _mech)
        {
            Reset();
            _pilot = pilot;
            _mech = rider.Mech;
        }

        var critical = hull.MaxIntegrity > 0 && hull.Integrity <= hull.MaxIntegrity * 0.35f;
        if (_critical != critical)
        {
            _critical = critical;
            Emit(MechCombatCue.CriticalHull, critical ? 1 : 0, default);
        }
        return true;
    }

    private void Emit(MechCombatCue cue, float amount, Vector2 world)
    {
        if (_mech is not { } mech)
            return;

        var screen = _eye.CurrentEye.Rotation.RotateVec(world);
        Feedback?.Invoke(new(mech, cue, amount, world, new Vector2(screen.X, -screen.Y)));
    }

    private void OnPulse(MechCombatPulse pulse)
    {
        PulsesReceived++;
        if (!SyncPilot() || _pilot is not { } pilot || _mech is not { } mech ||
            GetNetEntity(pilot) != pulse.Pilot || GetNetEntity(mech) != pulse.Mech)
            return;

        PulsesAccepted++;
        if (pulse.HullDamage > 0)
            Impact(MechCombatCue.HullHit, pulse.HullDamage, pulse.HullSource, 1f);
        if (pulse.ShieldDamage > 0)
            Impact(MechCombatCue.ShieldHit, pulse.ShieldDamage, pulse.ShieldSource, 0.65f);
        if (pulse.Collapsed)
        {
            Emit(MechCombatCue.ShieldCollapse, pulse.ShieldDamage, Unit(pulse.ShieldSource));
            Kick(Unit(pulse.ShieldSource), 0.12f);
        }
        if (pulse.Recoil > 0)
        {
            Emit(MechCombatCue.Shot, pulse.Recoil, pulse.Aim);
            Kick(pulse.Aim, pulse.Recoil * 0.22f);
        }
        if (pulse.Locked)
            Emit(MechCombatCue.TargetLock, 1, pulse.LockSource);
    }

    private static Vector2 Unit(Vector2 vector) =>
        vector.LengthSquared() > 0.0001f ? Vector2.Normalize(vector) : Vector2.Zero;

    private void Impact(MechCombatCue cue, float damage, Vector2 source, float scale)
    {
        var direction = Unit(source);
        Emit(cue, damage, direction);
        Kick(direction, MathF.Min(0.32f, MathF.Sqrt(damage) * 0.009f) * scale);
    }

    private void Kick(Vector2 direction, float strength)
    {
        if (_intensity <= 0)
            return;

        if (direction == Vector2.Zero)
            direction = (-_eye.CurrentEye.Rotation).RotateVec(Vector2.UnitY);
        _impulse = _impulse * 0.25f - direction * strength;
        if (_impulse.LengthSquared() > 0.36f * 0.36f)
            _impulse = Vector2.Normalize(_impulse) * 0.36f;
        _age = 0;
        SetOffset(_impulse * _intensity);
    }

    public override void FrameUpdate(float frameTime)
    {
        if (!SyncPilot() || _impulse == Vector2.Zero)
            return;

        _age += frameTime;
        if (_age >= Duration || _intensity <= 0)
        {
            _impulse = Vector2.Zero;
            SetOffset(Vector2.Zero);
            return;
        }

        var fade = 1f - _age / Duration;
        SetOffset(_impulse * (MathF.Cos(_age * 52f) * fade * fade * _intensity));
    }
}
