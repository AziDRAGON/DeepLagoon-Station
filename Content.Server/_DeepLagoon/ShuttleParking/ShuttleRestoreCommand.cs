using System.Globalization;
using System.IO;
using System.Linq;
using Content.Server.Administration;
using Content.Server.Administration.Managers;
using Content.Shared.Administration;
using Content.Shared.Administration.Logs;
using Content.Shared.Database;
using Microsoft.Data.Sqlite;
using Robust.Shared.Console;
using Robust.Shared.Log;
using YamlDotNet.Core;

namespace Content.Server._DeepLagoon.ShuttleParking;

[AdminCommand(AdminFlags.Admin | AdminFlags.Spawn)]
public sealed class ShuttleRestoreCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _entities = default!;
    [Dependency] private IPlayerLocator _players = default!;
    [Dependency] private IAdminManager _admins = default!;
    [Dependency] private ISharedAdminLogManager _adminLog = default!;
    [Dependency] private ILogManager _log = default!;

    public string Command => "shuttlerestore";
    public string Description => "Находит полный снимок шаттла и восстанавливает его на долгосрочной парковке владельца.";
    public string Help => "shuttlerestore <игрок|UID> \"<название шаттла>\" | shuttlerestore <игрок|UID> <SHA-256 снимка> confirm";

    public async void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        bool CanApply() => shell.Player is not { } player || _admins.HasAdminFlag(player, AdminFlags.Admin | AdminFlags.Spawn);
        if (!CanApply())
            return;

        var apply = args.Length == 3 && args[2].Equals("confirm", StringComparison.OrdinalIgnoreCase);
        if (!(args.Length == 2 || apply && ParkingStore.IsAdminRestoreId(args[1])) || string.IsNullOrWhiteSpace(args[1]))
        {
            shell.WriteError(Help);
            return;
        }

        try
        {
            if (await _players.LookupIdByNameOrIdAsync(args[0]) is not { } player)
            {
                shell.WriteError("Игрок не найден.");
                return;
            }

            var parking = _entities.System<ParkingSystem>();
            var sources = await parking.FindAdminRestoreSources(player.UserId.UserId, args[1].Trim());
            if (sources.Length == 0)
            {
                shell.WriteError("Полный снимок этого шаттла у выбранного владельца не найден.");
                return;
            }

            if (!apply)
            {
                foreach (var source in sources)
                {
                    var backup = source.Backup;
                    var date = ParkingStore.ParseAdminDate(backup.SavedAt);
                    var time = date == DateTimeOffset.MinValue ? "дата неизвестна" :
                        date.ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM.yyyy HH:mm:ss 'МСК'", CultureInfo.InvariantCulture);
                    shell.WriteLine($"{backup.Name} | {time} | {(source.Export == null ? "архив" : "ручной экспорт")} | {backup.Id}");
                }
                shell.WriteLine($"Для записи снимка: {Command} {player.UserId.UserId} {sources[0].Backup.Id} confirm");
                return;
            }

            var selected = sources.Single();
            var actor = shell.Player?.Name ?? "Серверная консоль";
            var result = await parking.AdminRestoreShuttle(selected, actor, CanApply);
            if (result.AlreadyApplied)
            {
                shell.WriteLine($"Этот снимок уже восстановлен. Шаттл {result.Ship}, место {result.Slot}.");
                return;
            }

            _adminLog.Add(LogType.AdminCommands, LogImpact.High,
                $"{actor} restored shuttle {selected.Backup.Name} ({selected.Backup.Identity}) for {player.Username} ({player.UserId.UserId}) " +
                $"from {selected.Backup.Id} to parking slot {result.Slot} as {result.Ship}, temporary={result.Temporary}");
            shell.WriteLine($"«{selected.Backup.Name}» записан на долгосрочную парковку {player.Username}. ID шаттла {result.Ship}, место {result.Slot}.");
            shell.WriteLine(result.Temporary
                ? "Выдача бесплатная. Одноразовое место удалится после выдачи."
                : "Использовано существующее свободное место. Действуют обычные условия выкупа.");
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            shell.WriteError(error.Message);
        }
        catch (Exception error) when (error is YamlException or ArgumentException or FormatException or
            KeyNotFoundException or InvalidCastException or OverflowException)
        {
            _log.GetSawmill("parking.restore").Warning(error.ToString());
            shell.WriteError("Не удалось прочитать структуру снимка. Место не выделено.");
        }
        catch (Exception error)
        {
            _log.GetSawmill("parking.restore").Error(error.ToString());
            shell.WriteError(error is SqliteException ? "База парковки не подтвердила запись. Проверьте журнал и повторите команду." :
                "Восстановление не завершилось. Проверьте журнал сервера.");
        }
    }
}
