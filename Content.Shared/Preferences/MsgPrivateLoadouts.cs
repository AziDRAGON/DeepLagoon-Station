using Lidgren.Network;
using Robust.Shared.Network;
using Robust.Shared.Serialization;

namespace Content.Shared.Preferences;

/// <summary>Only the recipient's own loadout IDs. Sent before preferences and on live changes.</summary>
public sealed class MsgPrivateLoadouts : NetMessage
{
    public override MsgGroups MsgGroup => MsgGroups.Command;
    public string[] Items = [];

    public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
    {
        var count = buffer.ReadVariableInt32();
        buffer.AssertAtLeastSize(count);
        Items = new string[count];
        for (var i = 0; i < count; i++)
            Items[i] = buffer.ReadString();
    }

    public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
    {
        buffer.WriteVariableInt32(Items.Length);
        foreach (var item in Items)
            buffer.Write(item);
    }
}
