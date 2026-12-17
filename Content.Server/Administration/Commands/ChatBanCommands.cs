using System.Linq;
using System.Threading.Tasks;
using Content.Server.Administration.Managers;
using Content.Server.Database;
using Content.Shared.Administration;
using Content.Shared.CCVar;
using Content.Shared.Database;
using Robust.Shared.Configuration;
using Robust.Shared.Console;

namespace Content.Server.Administration.Commands;

public abstract partial class ChatBanCommandBase : LocalizedCommands
{
    [Dependency] private IPlayerLocator _locator = default!;
    [Dependency] protected IBanManager Bans = default!;

    public sealed override async void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        try
        {
            await RunAsync(shell, args);
        }
        catch (Exception e)
        {
            Logger.GetSawmill(BanManager.SawmillId).Error($"{Command} failed: {e}");
            shell.WriteError(Loc.GetString("chat-ban-error"));
        }
    }

    protected abstract Task RunAsync(IConsoleShell shell, string[] args);

    protected async Task<LocatedPlayerData?> FindPlayer(IConsoleShell shell, string target)
    {
        var player = await _locator.LookupIdByNameOrIdAsync(target);
        if (player == null)
            shell.WriteError(Loc.GetString("cmd-roleban-name-parse"));
        return player;
    }

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args) => args.Length switch
    {
        1 => CompletionResult.FromHintOptions(CompletionHelper.SessionNames(), Loc.GetString("chat-ban-hint-player")),
        2 => CompletionResult.FromHintOptions(new[] { "OOC", "LOOC", "Dead" }, Loc.GetString("chat-ban-hint-channel")),
        _ => CompletionResult.Empty
    };
}

[AdminCommand(AdminFlags.Ban)]
public sealed partial class ChatBanCommand : ChatBanCommandBase
{
    [Dependency] private IConfigurationManager _cfg = default!;

    public override string Command => "chatban";

    protected override async Task RunAsync(IConsoleShell shell, string[] args)
    {
        uint minutes = 0;
        if (!Enum.TryParse<NoteSeverity>(_cfg.GetCVar(CCVars.RoleBanDefaultSeverity), true, out var severity)
            || !Enum.IsDefined(severity))
            severity = NoteSeverity.Medium;

        if (args.Length is < 3 or > 5 || ChatBanRoles.FromChannel(args[1]) is not { } role
            || string.IsNullOrWhiteSpace(args[2])
            || args.Length >= 4 && !uint.TryParse(args[3], out minutes)
            || args.Length == 5 && (!Enum.TryParse(args[4], true, out severity) || !Enum.IsDefined(severity)))
        {
            shell.WriteError(Help);
            return;
        }

        if (await FindPlayer(shell, args[0]) is { } player)
            shell.WriteLine(await Bans.CreateChatBanAsync(player.UserId, player.Username, shell.Player?.UserId,
                role, minutes, severity, args[2], DateTimeOffset.UtcNow));
    }

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args) => args.Length switch
    {
        3 => CompletionResult.FromHint(Loc.GetString("chat-ban-hint-reason")),
        4 => CompletionResult.FromHintOptions(new[] { "0", "60", "1440", "4320", "10080", "20160", "43800" },
            Loc.GetString("cmd-roleban-hint-4")),
        5 => CompletionResult.FromHintOptions(new[] { "none", "minor", "medium", "high" }, Loc.GetString("cmd-roleban-hint-5")),
        _ => base.GetCompletion(shell, args)
    };
}

[AdminCommand(AdminFlags.Ban)]
public sealed partial class ChatUnbanCommand : ChatBanCommandBase
{
    public override string Command => "chatunban";

    protected override async Task RunAsync(IConsoleShell shell, string[] args)
    {
        if (args.Length == 1 && int.TryParse(args[0], out var id) && id > 0)
        {
            shell.WriteLine(await Bans.PardonChatBanAsync(id, shell.Player?.UserId));
            return;
        }

        if (args.Length != 2 || ChatBanRoles.FromChannel(args[1]) is not { } role)
        {
            shell.WriteError(Help);
            return;
        }

        if (await FindPlayer(shell, args[0]) is { } player)
            shell.WriteLine(await Bans.PardonChatBanAsync(player.UserId, role, shell.Player?.UserId));
    }
}

[AdminCommand(AdminFlags.Ban)]
public sealed partial class ChatBanListCommand : ChatBanCommandBase
{
    [Dependency] private IServerDbManager _db = default!;

    public override string Command => "chatbanlist";

    protected override async Task RunAsync(IConsoleShell shell, string[] args)
    {
        if (args.Length != 1)
        {
            shell.WriteError(Help);
            return;
        }
        if (await FindPlayer(shell, args[0]) is not { } player)
            return;

        var bans = await _db.GetServerRoleBansAsync(null, player.UserId, null, null);
        var found = false;
        foreach (var ban in bans.Where(b => ChatBanRoles.Channel(b.Role) != null).OrderByDescending(b => b.BanTime))
        {
            found = true;
            var status = ban.Unban != null ? "chat-ban-list-lifted"
                : ban.ExpirationTime <= DateTimeOffset.UtcNow ? "chat-ban-list-expired" : "chat-ban-list-active";
            shell.WriteLine(BanManager.Describe(status, ban));
        }
        if (!found)
            shell.WriteLine(Loc.GetString("chat-ban-list-empty", ("target", player.Username)));
    }

    public override CompletionResult GetCompletion(IConsoleShell shell, string[] args) =>
        args.Length == 1 ? base.GetCompletion(shell, args) : CompletionResult.Empty;
}
