using Content.Shared.Chemistry.Components;
using Content.Shared.FixedPoint;
using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Shared.Fluids.Components
{
    /// <summary>
    /// Puddle on a floor
    /// </summary>
    [RegisterComponent, NetworkedComponent, Access(typeof(SharedPuddleSystem))]
    [AutoGenerateComponentState]
    public sealed partial class PuddleComponent : Component
    {
        // DeepLagoon (AGPLv3). Only opted-in floor spills lose nonvolatile residue.
        [DataField]
        public TimeSpan? DryingDelay;

        [DataField(customTypeSerializer: typeof(TimeOffsetSerializer)), AutoNetworkedField]
        public TimeSpan? DryingStart;

        // Persist the next dose even when only water remains and no work is queued.
        [DataField(customTypeSerializer: typeof(TimeOffsetSerializer))]
        public TimeSpan? NextDrying;

        [DataField]
        public SoundSpecifier SpillSound = new SoundPathSpecifier("/Audio/Effects/Fluids/splat.ogg");

        [DataField]
        public FixedPoint2 OverflowVolume = FixedPoint2.New(20);

        /// <summary>
        /// Mono - don't bother trying to spill if we're above overflow volume but below this
        /// </summary>
        [DataField]
        public FixedPoint2 OverflowThreshold = FixedPoint2.New(25);

        /// <summary>
        /// Mono - don't bother waking up for transfers below this portion of our volume
        /// </summary>
        [DataField]
        public float TransferTolerance = 0.005f;

        [DataField("solution")] public string SolutionName = "puddle";

        /// <summary>
        /// Default minimum speed someone must be moving to slip for all reagents.
        /// </summary>
        [DataField]
        public float DefaultSlippery = 5.5f;

        [ViewVariables]
        public Entity<SolutionComponent>? Solution;

    }
}
