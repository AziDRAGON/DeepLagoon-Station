namespace DeepLagoon.AccountService;

public sealed record DiscordLookupRequest(string? Username);

public sealed partial class AccountOperations
{
    public object LookupDiscord(string? username)
    {
        username = username?.Trim();
        if (string.IsNullOrEmpty(username) || username.Length > 64 || username.Any(char.IsControl))
            throw new AccountError("invalid_request", 400);

        EnsureLinkLease();
        using var db = OpenLinks();
        using var command = db.CreateCommand();
        // Current links only: history and aliases must not resurrect an unlinked Discord account.
        command.CommandText = """
            SELECT ss14_uid,username,discord_id FROM discord_links
            WHERE username=$name COLLATE NOCASE LIMIT 2
            """;
        command.Parameters.AddWithValue("$name", username);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new AccountError("account_not_linked", 404);
        var uid = Guid.Parse(row.GetString(0));
        var name = row.GetString(1);
        var discord = row.GetString(2);
        if (row.Read()) throw new AccountError("ambiguous_username");
        if (uid == Guid.Empty || !DiscordId(discord)) throw new AccountError("unavailable", 503);
        return new { uid, username = name, discord_id = discord };
    }
}
