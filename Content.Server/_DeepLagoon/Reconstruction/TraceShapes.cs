using Content.Shared._DeepLagoon.Reconstruction;

namespace Content.Server._DeepLagoon.Reconstruction;

/// <summary>
/// Tick-thread index of observed entities. Dense runs of IDs need one byte per entity.
/// Growing the index or clearing a round touches the directory of pages, not every entity.
/// </summary>
internal sealed class TraceShapes
{
    private const int Shift = 10;
    private const int Size = 1 << Shift;

    private sealed class Page
    {
        public readonly byte[] Shapes = new byte[Size];
        public int Used;
    }

    // Split the 32-bit ID into a directory, a page and a slot. Sparse IDs allocate
    // only their own pages. Sequential scans require no hash lookups or resizing.
    private readonly Page?[]?[] _groups = new Page[1 << (32 - 2 * Shift)][];
    public int Count { get; private set; }

    private byte Slot(EntityUid uid)
    {
        var group = _groups[uid.Id >>> (2 * Shift)];
        if (group == null) return 0;
        var page = group[(uid.Id >> Shift) & (Size - 1)];
        return page == null ? (byte)0 : page.Shapes[uid.Id & (Size - 1)];
    }

    public bool ContainsKey(EntityUid uid) => Slot(uid) != 0;

    public bool TryGetValue(EntityUid uid, out TraceShape shape)
    {
        var slot = Slot(uid);
        shape = slot == 0 ? TraceShape.Unknown : (TraceShape)(slot - 1);
        return slot != 0;
    }

    public TraceShape GetValueOrDefault(EntityUid uid) => TryGetValue(uid, out var shape) ? shape : TraceShape.Unknown;

    // Zero denotes an empty slot. Even an explicitly recorded Unknown is distinguishable.
    public bool Set(EntityUid uid, TraceShape shape)
    {
        var group = _groups[uid.Id >>> (2 * Shift)] ??= new Page[Size];
        var page = group[(uid.Id >> Shift) & (Size - 1)] ??= new Page();
        ref var slot = ref page.Shapes[uid.Id & (Size - 1)];
        var first = slot == 0;
        slot = checked((byte)((int)shape + 1));
        if (first)
        {
            page.Used++;
            Count++;
        }
        return first;
    }

    public bool Remove(EntityUid uid)
    {
        var group = _groups[uid.Id >>> (2 * Shift)];
        var key = (uid.Id >> Shift) & (Size - 1);
        if (group == null || group[key] is not { } page) return false;
        ref var slot = ref page.Shapes[uid.Id & (Size - 1)];
        if (slot == 0) return false;
        slot = 0;
        Count--;
        if (--page.Used == 0) group[key] = null;
        return true;
    }

    public void Clear()
    {
        Array.Clear(_groups);
        Count = 0;
    }
}
