using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.Administration;
using Content.Server.Database;
using Content.Server.Storage.Components;
using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Shared.Administration;
using Content.Shared.Administration.Logs;
using Content.Shared.Database;
using Content.Server.GameTicking;
using Content.Shared.Ghost;
using Content.Shared.Implants.Components;
using Content.Shared.Preferences;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
using Robust.Shared.Map;
using Robust.Shared.Network;

namespace Content.Server._DeepLagoon.CrashRecovery;

[AdminCommand(AdminFlags.Spawn)]
public sealed partial class CrashItemsCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _entities = default!;
    public string Command => "crashitems";
    public string Description => "Однократная выдача компенсации персонажа в ящике.";
    public string Help => "crashitems list <раунд> <ckey> | crashitems give <раунд> <ckey> <ID исходного профиля>";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var profile = 0;
        if (!(args is ["list", _, _] || args is ["give", _, _, _] && int.TryParse(args[3], out profile) && profile > 0) ||
            !int.TryParse(args[1], out var round) || round <= 0)
        {
            shell.WriteError(Help);
            return;
        }
        _entities.System<CrashRecoverySystem>().ManualCommand(shell, round, args[2], profile);
    }
}

public sealed partial class CrashRecoverySystem
{
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private ISharedAdminLogManager _manualLog = default!;
    private readonly List<Bundle> _manualSources = new();
    private readonly HashSet<(int Round, Guid User, int Profile)> _manualBusy = new();
    private sealed record ManualIssue(IConsoleShell Shell, string Actor, bool Archive)
    {
        public EntityCoordinates Position;
        // A null snapshot denotes an already existing suit control that would otherwise be recreated.
        public readonly Dictionary<Guid, RecoveryAsset?> Existing = new();
        public int Skipped;
    }

    private static bool IsReservedRound(string scope, int round) => scope == "main" && round == RecoveryArchive.Round;

    private bool Recipient(Guid user, out EntityUid body, out int profile)
    {
        body = default;
        profile = 0;
        if (!_recoveryPlayers.TryGetSessionById(new NetUserId(user), out var session) || session.AttachedEntity is not { } uid ||
            !CanDeliverCompensation(uid) || HasComp<GhostComponent>(uid) || !TryComp<RecoveryBodyComponent>(uid, out var owner) ||
            owner.User != user || owner.Profile <= 0 || Transform(uid).GridUid == null && Transform(uid).MapUid == null) return false;
        body = uid;
        profile = owner.Profile;
        return true;
    }

    public async void ManualCommand(IConsoleShell shell, int round, string ckey, int profile)
    {
        var run = _run;
        var scope = _scope;
        var actor = shell.Player?.Name ?? "Server console";
        var archive = IsReservedRound(scope, round);
        var user = Guid.Empty;
        var reserved = false;
        try
        {
            if (!_enabled || !_open || _closing || !_incidentsPrepared || _ticker.RunLevel != GameRunLevel.InRound || round >= _ticker.RoundId)
            {
                shell.WriteError("Нужен активный раунд после указанного и готовый журнал восстановления.");
                return;
            }
            if (_recoveryPlayers.TryGetSessionByUsername(ckey, out var player) && player.Name.Equals(ckey, StringComparison.OrdinalIgnoreCase))
                user = player.UserId.UserId;
            else if (profile == 0 && await _db.GetPlayerRecordByUserName(ckey) is { } record)
                user = record.UserId.UserId;
            else { shell.WriteError("Игрок не найден. Для выдачи нужен точный ckey игрока онлайн."); return; }

            var path = archive ? Path.Combine(_resources.UserData.RootDir ?? throw new InvalidOperationException(),
                "manual-recovery", RecoveryArchive.FileName) : "";
            var issued = await _db.IssuedRecoveryProfiles(scope, round, user);
            if (run != _run || !_open || _closing) return;
            var sources = _manualSources.Where(b => b.Incident.Run.Round == round && b.User == user).ToArray();
            if (profile == 0)
            {
                var entries = archive ? await Task.Run(() => RecoveryArchive.List(path, user)) :
                    sources.ToDictionary(b => b.Profile, b => b.Count);
                foreach (var id in entries.Keys.Union(issued).Order())
                {
                    var refunds = sources.FirstOrDefault(b => b.Profile == id)?.Refunds.Length ?? 0;
                    var state = issued.Contains(id) ? "выдано" : _manualBusy.Contains((round, user, id)) ? "готовится" : "доступно";
                    shell.WriteLine($"№{round} {ckey} — профиль {id}, записей {entries.GetValueOrDefault(id)}, возвратов {refunds}, {state}");
                }
                if (entries.Count == 0 && issued.Length == 0) shell.WriteLine("Доступных компенсаций нет.");
                return;
            }
            if (issued.Contains(profile)) { shell.WriteError("По этому профилю уже выдано."); return; }
            if (!Recipient(user, out var body, out var target)) { shell.WriteError("Нужен персонаж этого аккаунта вне квартиры и транзита."); return; }
            if (!_manualBusy.Add((round, user, profile))) { shell.WriteError("Выдача уже готовится."); return; }
            reserved = true;
            Bundle bundle;
            if (archive)
            {
                var parking = EntityManager.System<ParkingSystem>().ReadRecoveryIdentitiesAsync();
                var apartments = EntityManager.System<ApartmentSystem>().ReadRecoveryIdentitiesAsync();
                var data = await Task.Run(async () =>
                {
                    var persisted = await parking;
                    persisted.UnionWith(await apartments);
                    return RecoveryArchive.Load(path, user, profile, persisted);
                });
                bundle = new(new(data.Run, [], []), user, profile, data.Assets) { MissingBases = data.Bases };
            }
            else
            {
                var source = sources.SingleOrDefault(b => b.Profile == profile);
                if (source == null) { shell.WriteError("Нет права на выдачу за этот раунд и профиль."); return; }
                var assets = await Task.Run(() => RecoveryArchive.Unpack(source.Packed));
                bundle = new(source.Incident, user, profile, assets) { Refunds = source.Refunds, MissingBases = source.MissingBases };
            }
            if (bundle.Assets.Length == 0 && bundle.Refunds.Length == 0) { shell.WriteError("В этом профиле нет доступного имущества."); return; }
            bundle.Manual = new(shell, actor, archive);
            var identities = ManualCandidates(bundle);
            var existing = identities.Count == 0 ? [] : await _db.ExistingRecoveryAssets(scope, run, identities.ToArray());
            if (run != _run || !_open || _closing || !Recipient(user, out var current, out var selected) || current != body || selected != target)
            { shell.WriteError("Раунд или получатель изменился. Повторите команду."); return; }
            bundle.Body = body;
            bundle.DestinationProfile = target;
            SkipManualConflicts(bundle, existing.Concat(FindActiveManualConflicts(identities)));
            if (FinishEmptyManualIssue(bundle)) return;
            _bundles.Add(bundle);
            _restore.Enqueue(bundle);
            reserved = false;
            shell.WriteLine($"Готовлю компенсацию №{round}, профиль {profile} → {ckey}, профиль {target}.");
        }
        catch (Exception error)
        {
            Log.Error($"Manual recovery lookup failed: {error}");
            shell.WriteError("Не удалось прочитать компенсацию. Проверьте архив и журнал сервера.");
        }
        finally
        {
            if (reserved && run == _run) _manualBusy.Remove((round, user, profile));
        }
    }

    private static HashSet<Guid> ManualCandidates(Bundle bundle)
        => bundle.Assets.Select(a => a.Identity).Concat(bundle.MissingBases.Keys).Except(bundle.Manual!.Existing.Keys).ToHashSet();

    private Guid[] FindActiveManualConflicts(HashSet<Guid> identities)
    {
        if (identities.Count == 0) return [];
        var matches = identities.Where(id => _entitiesByIdentity.ContainsKey(id) || _pending.ContainsKey(id)).ToHashSet();
        // Check snapshots already handed to the writer as well as research with no tracked item.
        var writing = _inFlight.Concat(_retryAtomic ?? []).Concat(_atomic.SelectMany(batch => batch)).Select(entry => entry.Asset);
        matches.UnionWith(writing.Concat(_researchBalances.Values).Concat(_researchPrints.Values)
            .Select(asset => asset.Identity).Where(identities.Contains));
        return matches.ToArray();
    }

    private static void SkipManualConflicts(Bundle bundle, IEnumerable<Guid> identities)
    {
        var duplicates = identities.ToHashSet();
        if (duplicates.Count == 0) return;
        var issue = bundle.Manual!;
        var kept = new List<RecoveryAsset>(bundle.Assets.Length);
        foreach (var asset in bundle.Assets)
        {
            if (duplicates.Contains(asset.Identity))
            {
                issue.Existing.Add(asset.Identity, asset);
                issue.Skipped++;
            }
            else
                kept.Add(asset);
        }
        bundle.Assets = kept.ToArray();
        foreach (var id in bundle.MissingBases.Keys.Where(duplicates.Contains))
            issue.Existing.TryAdd(id, null);
    }

    private bool FinishEmptyManualIssue(Bundle bundle)
    {
        if (bundle.Assets.Length != 0 || bundle.Refunds.Length != 0) return false;
        FinishManual(bundle, $"Пропущено уже существующих записей: {bundle.Manual!.Skipped}. Компенсация остаётся доступной.", false);
        return true;
    }

    private void ReprepareManual(Bundle bundle, Guid[] existing)
    {
        SkipManualConflicts(bundle, existing);
        if (FinishEmptyManualIssue(bundle)) return;
        // Rebuild containment from the filtered snapshots. Removing a staged container directly
        // would also delete its contents, which can still be eligible for delivery.
        if (bundle.Crate is { } crate) QueueDel(crate);
        bundle.Crate = null;
        bundle.Entities.Clear();
        bundle.Claim = null;
        bundle.Prepared = false;
        _restore.Enqueue(bundle);
    }

    private IEnumerable<bool> PackManualCrate(Bundle bundle)
    {
        if (bundle.Entities.Count == 0) yield break;
        var crate = Spawn("CrateGenericSteel", new EntityCoordinates(RecoveryMap(), 0, 0));
        bundle.Crate = crate;
        EntityManager.System<MetaDataSystem>().SetEntityName(crate, $"Компенсация за раунд №{bundle.Incident.Run.Round} — {Name(bundle.Body)}");
        var contents = Comp<EntityStorageComponent>(crate).Contents;
        foreach (var uid in bundle.Entities.Values)
        {
            if (Transform(uid).ParentUid == _recoveryMap)
            {
                if (!_containers.Insert(uid, contents, force: true))
                    throw new InvalidDataException("Cannot pack recovered item.");
                // A bare subdermal implant has neither a sprite nor an Item component.
                if (HasComp<SubdermalImplantComponent>(uid))
                {
                    var injector = Spawn("Implanter", Transform(crate).Coordinates);
                    if (!_containers.Insert(injector, contents, force: true))
                    {
                        Del(injector);
                        throw new InvalidDataException("Cannot pack implanter.");
                    }
                    var tool = Comp<ImplanterComponent>(injector);
                    tool.ImplantOnly = true;
                    tool.CurrentMode = ImplanterToggleMode.Inject;
                    if (!_containers.Insert(uid, _containers.GetContainer(injector, ImplanterComponent.ImplanterSlotId), force: true))
                        throw new InvalidDataException("Cannot package implant.");
                    EntityManager.System<SharedAppearanceSystem>().SetData(injector, ImplanterVisuals.Full, true);
                    EntityManager.System<MetaDataSystem>().SetEntityName(injector, $"Имплантер — {Name(uid)}");
                    Dirty(injector, tool);
                }
            }
            yield return true;
        }
    }

    private void ProcessManualDelivery(Bundle bundle)
    {
        var issue = bundle.Manual!;
        var source = bundle.Incident.Run;
        if (bundle.Claim == null)
        {
            if (!Recipient(bundle.User, out var body, out var profile) || body != bundle.Body || profile != bundle.DestinationProfile)
            {
                _deliveries.Dequeue();
                FinishManual(bundle, "Получатель изменился. Выдача не списана.", false);
                return;
            }
            var existing = FindActiveManualConflicts(ManualCandidates(bundle));
            if (existing.Length != 0)
            {
                _deliveries.Dequeue();
                ReprepareManual(bundle, existing);
                return;
            }
            issue.Position = Transform(body).Coordinates;
            bundle.Claim = _db.ClaimManualRecovery(_scope, source.Identity, _run, bundle.User, bundle.Profile, _ticker.RoundId, profile,
                new(source.Round, issue.Archive, bundle.Assets, bundle.Refunds, issue.Actor,
                    bundle.MissingBases.Keys.Except(issue.Existing.Keys).ToArray()));
        }
        if (!bundle.Claim.IsCompleted) { _deliveries.Enqueue(_deliveries.Dequeue()); return; }
        _deliveries.Dequeue();
        if (!bundle.Claim.IsCompletedSuccessfully)
        {
            if (bundle.Claim.Exception?.GetBaseException() is ManualRecoveryConflictException conflict)
            {
                ReprepareManual(bundle, conflict.Identities);
                return;
            }
            Log.Error($"Manual recovery claim failed: {bundle.Claim.Exception}");
            FinishManual(bundle, "База не подтвердила выдачу. Проверьте статус через crashitems list.", false);
            return;
        }
        var balance = bundle.Claim.GetAwaiter().GetResult().Balance;
        if (bundle.Crate is { } crate)
        {
            var position = !TerminatingOrDeleted(bundle.Body) && CanPublishDelivery(bundle.Body) ? Transform(bundle.Body).Coordinates : issue.Position;
            _transform.SetCoordinates(crate, position);
            _transform.AttachToGridOrMap(crate);
            var escrow = EnsureComp<RecoveryEscrowComponent>(crate);
            _escrowRoots.Add(crate);
            _discover.Enqueue(crate, 65536);
            escrow.User = bundle.User;
            escrow.Profile = bundle.DestinationProfile;
        }
        if (bundle.Refunds.Length != 0 && !TerminatingOrDeleted(bundle.Body))
        {
            _bank.SetConfirmedBankBalance(bundle.Body, balance);
            if (TryComp<RecoveryBodyComponent>(bundle.Body, out var body) && body.Slot >= 0 &&
                _preferences.TryGetCachedPreferences(new NetUserId(bundle.User), out var prefs) &&
                prefs.Characters.TryGetValue(body.Slot, out var selected) && selected is HumanoidCharacterProfile profile)
                _ = _preferences.SetProfile(new NetUserId(bundle.User), body.Slot, profile.WithBankBalance(balance), persist: false);
        }
        var publication = new Publication(CrashRecoveryOperations.ManualDeliverySource(source.Identity), bundle.User, bundle.Profile);
        _publications.Add(publication);
        BeginPublicationAcknowledgement(publication);
        FinishManual(bundle, $"Выдано за №{source.Round}. Записей {bundle.Assets.Length}, возвратов {bundle.Refunds.Length}, " +
            $"пропущено уже существующих записей: {issue.Skipped}.", true);
    }

    private void FinishManual(Bundle bundle, string message, bool success)
    {
        var issue = bundle.Manual!;
        _manualBusy.Remove((bundle.Incident.Run.Round, bundle.User, bundle.Profile));
        _bundles.Remove(bundle);
        if (!success && bundle.Crate is { } crate && !TerminatingOrDeleted(crate)) QueueDel(crate);
        _manualLog.Add(LogType.AdminCommands, LogImpact.High,
            $"{issue.Actor} crashitems {bundle.Incident.Run.Round} {bundle.User}/{bundle.Profile} -> {bundle.DestinationProfile}: {message}");
        if (success) issue.Shell.WriteLine(message);
        else issue.Shell.WriteError(message);
    }
}
