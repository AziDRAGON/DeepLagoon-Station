using Content.Server.Administration.Managers;
using Content.Server._DeepLagoon.Ahelp;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server.Administration.Commands
{
    [AnyCommand]
    public sealed class ReAdminCommand : IConsoleCommand
    {
        public string Command => "readmin";
        public string Description => "Re-admins you if you previously de-adminned.";
        public string Help => "Usage: readmin";

        public void Execute(IConsoleShell shell, string argStr, string[] args)
        {
            var player = shell.Player;
            if (player == null)
            {
                shell.WriteLine("You cannot use this command from the server console.");
                return;
            }

            var mgr = IoCManager.Resolve<IAdminManager>();
            if (mgr.GetAdminData(player, includeDeAdmin: true) == null)
            {
                IoCManager.Resolve<IEntityManager>().System<AhelpSystem>().ChangeMentorDuty(player, offDuty: false);
                return;
            }

            mgr.ReAdmin(player, selfInitiated: true);
        }
    }
}
