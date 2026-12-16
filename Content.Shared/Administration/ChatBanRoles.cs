namespace Content.Shared.Administration;

/// <summary>Account-only restrictions stored alongside role bans, outside the Job: namespace.</summary>
public static class ChatBanRoles
{
    public const string Ooc = "Chat:OOC";
    public const string Looc = "Chat:LOOC";
    public const string Dead = "Chat:Dead";

    public static string? Channel(string? role) => role switch
    {
        Ooc => "OOC",
        Looc => "LOOC",
        Dead => "Dead",
        _ => null
    };

    public static string? FromChannel(string channel) => channel.ToUpperInvariant() switch
    {
        "OOC" => Ooc,
        "LOOC" => Looc,
        "DEAD" => Dead,
        _ => null
    };
}
