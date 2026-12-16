using System.Numerics;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.EntitySystems;
using Content.Shared.Movement.Components;
using Robust.Shared.Physics.Components;

namespace Content.Shared.Movement.Systems;

public abstract partial class SharedMoverController
{
    [Dependency] private SharedMechSystem _mech = default!;

    public void ClearMechMovementInput(EntityUid uid)
    {
        if (!MoverQuery.TryComp(uid, out var mover))
            return;

        SetMoveInput((uid, mover), MoveButtons.None);
        mover.CurTickWalkMovement = Vector2.Zero;
        mover.CurTickSprintMovement = Vector2.Zero;
        mover.CurTickSpeedBoostTime = 0f;
        SetWishDir((uid, mover), Vector2.Zero);
    }

    protected bool TryHandleMechFlightInput(EntityUid pilot, ShuttleButtons button, bool pressed)
    {
        if (!TryComp<MechPilotComponent>(pilot, out var rider) ||
            !TryComp<MechSpaceFlightComponent>(rider.Mech, out var flight) ||
            !flight.Active || !TryComp<MechComponent>(rider.Mech, out var mech) ||
            mech.PilotSlot.ContainedEntity != pilot)
            return false;

        const ShuttleButtons flightButtons = ShuttleButtons.StrafeUp | ShuttleButtons.StrafeDown |
            ShuttleButtons.StrafeLeft | ShuttleButtons.StrafeRight | ShuttleButtons.RotateLeft |
            ShuttleButtons.RotateRight | ShuttleButtons.Brake;
        button &= flightButtons;
        var next = pressed ? flight.HeldButtons | button : flight.HeldButtons & ~button;
        if (next != flight.HeldButtons)
        {
            flight.HeldButtons = next;
            DirtyField(rider.Mech, flight, nameof(flight.HeldButtons));
        }

        return true;
    }

    private bool HandleMechFlight(EntityUid uid, MechComponent mech, PhysicsComponent body,
        TransformComponent xform, float frameTime)
    {
        if (mech.InfantrySpaceControl)
            return mech.IsPowerDisabled(Timing.CurTime);

        var unsupported = _mech.IsUnsupportedInSpace(xform);
        if (!TryComp<MechSpaceFlightComponent>(uid, out var flight))
        {
            // Off-grid, the normal mover allows pushing off actual colliders.
            // A grid parent alone does not supply footing over a missing tile.
            return unsupported && xform.GridUid != null || mech.IsPowerDisabled(Timing.CurTime);
        }

        if (_mech.UpdateFlightForSurface(uid, mech, flight, body, unsupported))
            return true;

        var powerDisabled = mech.IsPowerDisabled(Timing.CurTime);
        if (!flight.Active || body.FixedRotation)
        {
            if (unsupported || powerDisabled)
                return true;

            if (!body.FixedRotation && MechHasDrivePower(mech))
                ApplyMechAngularDrive(uid, body, 0f, 80f * frameTime);

            return false;
        }

        if (mech.Broken || mech.PilotSlot.ContainedEntity == null)
            return true;

        var emergency = powerDisabled || !MechHasDrivePower(mech);
        var buttons = flight.HeldButtons;
        var braking = (buttons & ShuttleButtons.Brake) != 0;
        var power = emergency ? 0.1f : mech.MaxEnergy > 0 && mech.Energy <= mech.MaxEnergy * 0.05f
            ? mech.CriticalPowerStateSpeedPenalty
            : 1f;
        var speedLimit = emergency ? 5f : flight.MaxSpeed * power;
        var velocity = body.LinearVelocity; // Map axes, relative to the transform parent.
        var speed = velocity.Length();
        var delta = Vector2.Zero;
        if (braking)
        {
            if (speed > 0f)
                delta = -velocity * MathF.Min(1f, flight.BrakeAcceleration * power * frameTime / speed);
        }
        else
        {
            var forward = ButtonAxis(buttons, ShuttleButtons.StrafeUp, ShuttleButtons.StrafeDown);
            var strafe = ButtonAxis(buttons, ShuttleButtons.StrafeRight, ShuttleButtons.StrafeLeft);
            var thrust = new Vector2(-strafe * flight.StrafeAcceleration,
                -forward * (forward >= 0 ? flight.ForwardAcceleration : flight.ReverseAcceleration));
            if (forward != 0 && strafe != 0)
                thrust *= 0.70710678f;

            delta = _transform.GetWorldRotation(xform).RotateVec(thrust) * (power * frameTime);
            var next = velocity + delta;
            // Project the requested acceleration onto the speed envelope. An external
            // impulse already above the limit can coast or be opposed with bounded thrust.
            var allowed = MathF.Max(speedLimit, speed);
            if (next.LengthSquared() > allowed * allowed)
                delta = next * (allowed / next.Length()) - velocity;

            if (emergency && speed > speedLimit)
            {
                next = velocity + delta;
                var nextSpeed = next.Length();
                if (nextSpeed > speedLimit)
                    delta -= next * (MathF.Min(nextSpeed - speedLimit, flight.BrakeAcceleration * power * frameTime) / nextSpeed);
            }
        }

        var turn = braking ? 0 : ButtonAxis(buttons, ShuttleButtons.RotateLeft, ShuttleButtons.RotateRight);
        var angularAcceleration = turn == 0
            ? MathF.Max(flight.AngularBrakeAcceleration, 80f)
            : flight.AngularAcceleration;

        var angularDrive = ApplyMechAngularDrive(
            uid,
            body,
            turn * flight.MaxAngularSpeed * (emergency ? 0.2f : power),
            angularAcceleration * power * frameTime);
        if (delta != Vector2.Zero)
            PhysicsSystem.ApplyLinearImpulse(uid, delta * body.Mass, body: body);

        if (!emergency && (delta != Vector2.Zero || angularDrive))
            _mech.UseFlightEnergy(uid, mech, flight, frameTime);

        return true;
    }

    private static bool MechHasDrivePower(MechComponent mech) =>
        !mech.Broken && mech.PilotSlot.ContainedEntity != null && mech.Energy > 0 &&
        mech.BatterySlot.ContainedEntity != null;

    private bool ApplyMechAngularDrive(EntityUid uid, PhysicsComponent body, float target, float maxDelta)
    {
        var delta = Math.Clamp(target - body.AngularVelocity, -maxDelta, maxDelta);
        if (delta == 0f || body.InvI <= 0f)
            return false;

        PhysicsSystem.ApplyAngularImpulse(uid, delta / body.InvI, body: body);
        return true;
    }

    private static int ButtonAxis(ShuttleButtons buttons, ShuttleButtons positive, ShuttleButtons negative) =>
        ((buttons & positive) != 0 ? 1 : 0) - ((buttons & negative) != 0 ? 1 : 0);
}
