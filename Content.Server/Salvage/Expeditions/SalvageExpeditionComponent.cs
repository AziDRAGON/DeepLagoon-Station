using System.Numerics;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Robust.Shared.Audio;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Server.Salvage.Expeditions;

/// <summary>
/// Designates this entity as holding a salvage expedition.
/// </summary>
[RegisterComponent, AutoGenerateComponentPause]
public sealed partial class SalvageExpeditionComponent : SharedSalvageExpeditionComponent
{
    public SalvageMissionParams MissionParams = default!;

    // Runtime surface snapshot only. Keys are local entities remapped by the map loader.
    // The value is an index into the round's trusted list, never a UID supplied by YAML.
    [DataField] public Dictionary<EntityUid, int>? SnapshotPurchaseGrids;
    [DataField] public Dictionary<EntityUid, List<Vector2i>>? SnapshotResumingChunks;

    /// <summary>
    /// Where the dungeon is located for initial announcement.
    /// </summary>
    [DataField("dungeonLocation")]
    public Vector2 DungeonLocation = Vector2.Zero;

    /// <summary>
    /// When the expeditions ends.
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField("endTime", customTypeSerializer: typeof(TimeOffsetSerializer))]
    [AutoPausedField]
    public TimeSpan EndTime;

    /// <summary>
    /// Station whose mission this is.
    /// </summary>
    [DataField("station")]
    public EntityUid Station;

    public readonly Dictionary<EntityUid, (EntityCoordinates Coordinates, Angle Rotation)> ReturnLocations = new();

    public EntityUid? DispatchConsole;
    public EntityUid? DispatchDisk;
    public TimeSpan? DispatchExpiresAt;
    public TimeSpan MissionDuration;

    [ViewVariables] public bool Completed = false;

    /// <summary>
    /// Countdown audio stream.
    /// </summary>
    [DataField, AutoNetworkedField]
    public EntityUid? Stream = null;

    /// <summary>
    /// Sound that plays when the mission end is imminent.
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField]
    public SoundSpecifier Sound = new SoundCollectionSpecifier("ExpeditionEnd")
    {
        Params = AudioParams.Default.WithVolume(-5),
    };

    /// <summary>
    /// Song selected on MapInit so we can predict the audio countdown properly.
    /// </summary>
    // Resolved specifiers are runtime/network values, not YAML data definitions.
    // Sector hibernation preserves this choice in its mission state manifest.
    [ViewVariables]
    public ResolvedSoundSpecifier SelectedSong = default!;

    // Frontier: expedition difficulty and rewards
    /// <summary>
    /// The difficulty this mission had or, in the future, was selected.
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField("difficulty")]
    public DifficultyRating Difficulty;

    /// <summary>
    /// List of items to order on mission completion
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField("rewards")]
    public List<EntProtoId> Rewards = [];
    // End Frontier: expedition difficulty and rewards
}
