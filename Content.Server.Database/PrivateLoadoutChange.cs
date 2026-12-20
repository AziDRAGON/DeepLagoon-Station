using System;

namespace Content.Server.Database;

/// <summary>Append-only. The latest revision for each (item, user) determines ownership.</summary>
public sealed class PrivateLoadoutChange
{
    public string Item { get; set; } = "";
    public long Revision { get; set; }
    public Guid UserId { get; set; }
    public string Account { get; set; } = "";
    public bool Granted { get; set; }
    public string OperatorName { get; set; } = "";
    public string Comment { get; set; } = "";
    public long ChangedAt { get; set; }
}
