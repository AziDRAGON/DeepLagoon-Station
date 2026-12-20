using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Administration;
using Content.Server.Administration.Managers;
using Content.Server.Database;
using Content.Shared.Administration;
using Content.Shared.Administration.Logs;
using Content.Shared.Database;
using Microsoft.Data.Sqlite;
using Robust.Server.Player;
using Robust.Shared.Console;
using Robust.Shared.Log;
using Robust.Shared.Timing;
using YamlDotNet.Core;

namespace Content.Server._DeepLagoon.ShuttleParking;

[AdminCommand(AdminFlags.Admin | AdminFlags.Spawn)]
public sealed class ShuttleRestoreCommand : IConsoleCommand
{
    internal const string Name = "shuttlerestore";
    private const int CompletionLimit = 20;
    private const string PlayerHint = "Ник или UID игрока";
    private const string ShuttleHint = "Название шаттла или его часть";

    [Dependency] private IEntityManager _entities = default!;
    [Dependency] private IPlayerLocator _players = default!;
    [Dependency] private IPlayerManager _sessions = default!;
    [Dependency] private IServerDbManager _database = default!;
    [Dependency] private IAdminManager _admins = default!;
    [Dependency] private ISharedAdminLogManager _adminLog = default!;
    [Dependency] private ILogManager _log = default!;
    [Dependency] private IGameTiming _timing = default!;

    private readonly AdminRestoreShortCodes _codes = new();
    private readonly Dictionary<Guid, (TimeSpan Expires, Task<ParkingStore.AdminRestoreSource[]> Sources)> _completionSources = new();

    public string Command => Name;
    public string Description => "Находит полный снимок шаттла и восстанавливает его на долгосрочной парковке владельца.";
    public string Help => "shuttlerestore <игрок|UID> \"<название шаттла>\" | shuttlerestore <игрок|UID> <SHA-256 снимка> confirm";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
        => Run(shell, () => ExecuteLegacy(shell, args));

    public ValueTask<CompletionResult> GetCompletionAsync(IConsoleShell shell, string[] args, string argStr, CancellationToken cancel)
    {
        if (CanApply(shell) && args.Length == 3 && ParkingStore.IsAdminRestoreId(args[1]))
            return ValueTask.FromResult(CompletionResult.FromOptions(["confirm"]));

        return CompleteSearch(shell, args, cancel);
    }

    internal void ExecuteShortSearch(IConsoleShell shell, string[] args)
        => Run(shell, () => Search(shell, args, legacy: false));

    internal void ExecuteGive(IConsoleShell shell, string[] args)
        => Run(shell, () => Give(shell, args));

    private bool CanApply(IConsoleShell shell)
        => shell.Player is not { } player || _admins.HasAdminFlag(player, AdminFlags.Admin | AdminFlags.Spawn);

    private async Task ExecuteLegacy(IConsoleShell shell, string[] args)
    {
        var apply = args.Length == 3 && args[2].Equals("confirm", StringComparison.OrdinalIgnoreCase);
        if (args.Length == 2 && !string.IsNullOrWhiteSpace(args[1]))
        {
            await Search(shell, args, legacy: true);
            return;
        }

        if (!apply || !ParkingStore.IsAdminRestoreId(args[1]))
        {
            shell.WriteError(Help);
            return;
        }

        var result = await FindSources(shell, args[0], args[1]);
        if (result is { } found)
            await Apply(shell, found.Owner, found.Sources.Single());
    }

    private async Task Search(IConsoleShell shell, string[] args, bool legacy)
    {
        if (args.Length == 0 || string.IsNullOrWhiteSpace(args[0]))
        {
            shell.WriteError(ShortShuttleRestoreCommand.Syntax);
            return;
        }

        var selector = string.Join(' ', args, 1, args.Length - 1).Trim();
        if (await FindSources(shell, args[0], selector) is not { } found)
            return;

        var now = _timing.RealTime;
        var admin = shell.Player?.UserId.UserId;
        _codes.RemoveExpired(now);
        shell.WriteLine($"Снимки игрока {found.Owner}. Коды выдачи действуют 10 минут.");
        foreach (var source in found.Sources)
        {
            var code = _codes.Add(admin, found.Owner, source, now);
            var checksum = legacy ? $" | {source.Backup.Id}" : "";
            shell.WriteLine($"{Describe(source)}{checksum} | {ShuttleGiveCommand.Name} {code}");
        }

        if (legacy)
        {
            var first = found.Sources[0].Backup;
            shell.WriteLine($"Для записи снимка: {Command} {first.Owner} {first.Id} confirm");
        }
    }

    private async Task<(string Owner, ParkingStore.AdminRestoreSource[] Sources)?> FindSources(
        IConsoleShell shell, string owner, string selector)
    {
        if (await _players.LookupIdByNameOrIdAsync(owner) is not { } player)
        {
            shell.WriteError("Игрок не найден.");
            return null;
        }

        var sources = await _entities.System<ParkingSystem>().FindAdminRestoreSources(player.UserId.UserId, selector);
        if (!CanApply(shell))
            return null;

        if (sources.Length != 0)
            return (player.Username, sources);

        shell.WriteError(selector.Length == 0
            ? "У выбранного владельца нет полных снимков шаттлов."
            : "Полный снимок этого шаттла у выбранного владельца не найден.");
        return null;
    }

    private async Task Give(IConsoleShell shell, string[] args)
    {
        if (args.Length != 1)
        {
            shell.WriteError(ShuttleGiveCommand.Syntax);
            return;
        }

        var now = _timing.RealTime;
        var selection = _codes.Find(shell.Player?.UserId.UserId, args[0], now);
        if (selection == null)
        {
            shell.WriteError("Код выдачи недоступен. Найдите снимок заново через sr <игрок> [название шаттла].");
            return;
        }

        await Apply(shell, selection.OwnerName, selection.Source);
    }

    private async Task Apply(IConsoleShell shell, string owner, ParkingStore.AdminRestoreSource selected)
    {
        var actor = shell.Player?.Name ?? "Серверная консоль";
        var result = await _entities.System<ParkingSystem>().AdminRestoreShuttle(selected, actor, () => CanApply(shell));
        if (result.AlreadyApplied)
        {
            shell.WriteLine($"Этот снимок уже восстановлен. Шаттл {result.Ship}, место {result.Slot}.");
            return;
        }

        var backup = selected.Backup;
        _adminLog.Add(LogType.AdminCommands, LogImpact.High,
            $"{actor} restored shuttle {backup.Name} ({backup.Identity}) for {owner} ({backup.Owner}) " +
            $"from {backup.Id} to parking slot {result.Slot} as {result.Ship}, temporary={result.Temporary}");
        shell.WriteLine($"«{backup.Name}» записан на долгосрочную парковку {owner}. ID шаттла {result.Ship}, место {result.Slot}.");
        shell.WriteLine(result.Temporary
            ? "Выдача бесплатная. Одноразовое место удалится после выдачи."
            : "Использовано существующее свободное место. Действуют обычные условия выкупа.");
    }

    internal async ValueTask<CompletionResult> CompleteSearch(IConsoleShell shell, string[] args, CancellationToken cancel)
    {
        if (!CanApply(shell))
            return CompletionResult.Empty;

        var hint = args.Length == 1 ? PlayerHint : ShuttleHint;
        try
        {
            switch (args.Length)
            {
                case 1:
                    return await CompletePlayer(shell, args[0], cancel);
                case 2:
                    return await CompleteShuttle(shell, args[0], args[1], cancel);
                default:
                    return CompletionResult.Empty;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return CompletionResult.Empty;
        }
        catch (Exception error)
        {
            _log.GetSawmill("parking.restore").Warning($"Не удалось получить подсказки для поиска снимков: {error}");
            return CompletionResult.FromHint(hint);
        }
    }

    private async Task<CompletionResult> CompletePlayer(IConsoleShell shell, string fragment, CancellationToken cancel)
    {
        var online = _sessions.Sessions.Select(session => session.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connected = online.Where(name => name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(name => new CompletionOption(name, "онлайн"))
            .ToArray();
        if (fragment.Length < 2 || connected.Length >= CompletionLimit)
            return CompletionResult.FromHintOptions(connected, PlayerHint);

        var names = await _database.SearchSeenUserNames(fragment, CompletionLimit, cancel);
        if (!CanApply(shell))
            return CompletionResult.Empty;

        var offline = names.Where(name => !online.Contains(name)).Select(name => new CompletionOption(name, "офлайн"));
        return CompletionResult.FromHintOptions(connected.Concat(offline).Take(CompletionLimit), PlayerHint);
    }

    private async Task<CompletionResult> CompleteShuttle(IConsoleShell shell, string player, string fragment, CancellationToken cancel)
    {
        var owner = await FindKnownAccount(player, cancel);
        if (owner == null || !CanApply(shell) || ParkingStore.IsAdminRestoreId(fragment))
            return CompletionResult.FromHint(ShuttleHint);

        var now = _timing.RealTime;
        if (!_completionSources.TryGetValue(owner.Value, out var cached) || cached.Sources.IsFaulted ||
            (cached.Expires <= now && cached.Sources.IsCompleted))
        {
            foreach (var (account, entry) in _completionSources)
            {
                if (entry.Expires <= now && entry.Sources.IsCompleted)
                    _completionSources.Remove(account);
            }

            var read = _entities.System<ParkingSystem>().ReadAdminRestoreSources(owner.Value);
            cached = (now + TimeSpan.FromSeconds(15), read);
            _completionSources[owner.Value] = cached;
        }

        var sources = await cached.Sources.WaitAsync(cancel);
        if (!CanApply(shell))
            return CompletionResult.Empty;

        var matches = ParkingStore.SelectAdminRestoreSources(sources, fragment, CompletionLimit)
            .DistinctBy(source => source.Backup.Name, StringComparer.OrdinalIgnoreCase)
            .Select(source => new CompletionOption(source.Backup.Name, SnapshotDetails(source), CompletionOptionFlags.NoFilter));
        return CompletionResult.FromHintOptions(matches, ShuttleHint);
    }

    private async Task<Guid?> FindKnownAccount(string player, CancellationToken cancel)
    {
        if (Guid.TryParse(player, out var id))
            return id;

        if (_sessions.TryGetSessionByUsername(player, out var session))
            return session.UserId.UserId;

        var record = await _database.GetPlayerRecordByUserName(player, cancel);
        return record?.UserId.UserId;
    }

    internal CompletionResult CompleteGive(IConsoleShell shell, string[] args)
    {
        if (args.Length != 1 || !CanApply(shell))
            return CompletionResult.Empty;

        _codes.RemoveExpired(_timing.RealTime);
        var options = _codes.ForAdmin(shell.Player?.UserId.UserId)
            .Where(pair => pair.Key.Contains(args[0], StringComparison.OrdinalIgnoreCase) ||
                pair.Value.OwnerName.Contains(args[0], StringComparison.OrdinalIgnoreCase) ||
                pair.Value.Source.Backup.Name.Contains(args[0], StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(pair => pair.Value.Expires)
            .Take(CompletionLimit)
            .Select(pair => new CompletionOption(pair.Key, $"{pair.Value.OwnerName} | {Describe(pair.Value.Source)}",
                CompletionOptionFlags.NoFilter));
        return CompletionResult.FromHintOptions(options, "Код выдачи из результатов sr");
    }

    private static string Describe(ParkingStore.AdminRestoreSource source) => $"{source.Backup.Name} | {SnapshotDetails(source)}";

    private static string SnapshotDetails(ParkingStore.AdminRestoreSource source)
    {
        var date = ParkingStore.ParseAdminDate(source.Backup.SavedAt);
        var time = date == DateTimeOffset.MinValue ? "дата неизвестна" :
            date.ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM.yyyy HH:mm:ss 'МСК'", CultureInfo.InvariantCulture);
        return $"{time} | {(source.Export == null ? "архив" : "ручной экспорт")}";
    }

    private async void Run(IConsoleShell shell, Func<Task> command)
    {
        if (!CanApply(shell))
            return;

        try
        {
            await command();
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

    internal static ShuttleRestoreCommand Registered(IConsoleShell shell)
        => (ShuttleRestoreCommand) shell.ConsoleHost.AvailableCommands[Name];
}

[AdminCommand(AdminFlags.Admin | AdminFlags.Spawn)]
public sealed class ShortShuttleRestoreCommand : IConsoleCommand
{
    internal const string Syntax = "sr <игрок|UID> [название шаттла]";

    public string Command => "sr";
    public string Description => "Ищет снимки шаттлов игрока и показывает короткие команды выдачи.";
    public string Help => Syntax;

    public void Execute(IConsoleShell shell, string argStr, string[] args)
        => ShuttleRestoreCommand.Registered(shell).ExecuteShortSearch(shell, args);

    public ValueTask<CompletionResult> GetCompletionAsync(IConsoleShell shell, string[] args, string argStr, CancellationToken cancel)
        => ShuttleRestoreCommand.Registered(shell).CompleteSearch(shell, args, cancel);
}

[AdminCommand(AdminFlags.Admin | AdminFlags.Spawn)]
public sealed class ShuttleGiveCommand : IConsoleCommand
{
    internal const string Name = "srgive";
    internal const string Syntax = Name + " <код из sr>";

    public string Command => Name;
    public string Description => "Записывает выбранный снимок шаттла на долгосрочную парковку владельца.";
    public string Help => Syntax;

    public void Execute(IConsoleShell shell, string argStr, string[] args)
        => ShuttleRestoreCommand.Registered(shell).ExecuteGive(shell, args);

    public CompletionResult GetCompletion(IConsoleShell shell, string[] args)
        => ShuttleRestoreCommand.Registered(shell).CompleteGive(shell, args);
}
