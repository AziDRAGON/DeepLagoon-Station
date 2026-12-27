namespace Content.Shared.Storage;

/// <summary>Ask an equipped item to open its own nested storage, if available.</summary>
[ByRefEvent]
public readonly record struct OpenAttachedStorageEvent(EntityUid User);
