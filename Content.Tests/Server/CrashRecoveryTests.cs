using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Shared.Preferences;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using NUnit.Framework;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;

namespace Content.Tests.Server;

[TestFixture]
public sealed class CrashRecoveryTests
{
    private string _path = "";
    private DbContextOptions<SqliteServerDbContext> _options = default!;
    private Guid _user;
    private int _profile;
    private readonly DateTime _now = new(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc);
    private SqliteServerDbContext Db() => new(_options);

    [SetUp]
    public async Task Setup()
    {
#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#else
        SQLitePCL.Batteries_V2.Init();
#endif
        _path = Path.Combine(Path.GetTempPath(), "crash-recovery-" + Guid.NewGuid() + ".db");
        _options = new DbContextOptionsBuilder<SqliteServerDbContext>().UseSqlite($"Data Source={_path};Pooling=False").Options;
        _user = Guid.NewGuid();
        await using (var db = Db())
        {
            await db.Database.MigrateAsync();
            db.Preference.Add(new Preference { UserId = _user, AdminOOCColor = "#FF0000" });
            await db.SaveChangesAsync();
        }
        var backend = new ServerDbSqlite(() => _options, true, Mock.Of<IConfigurationManager>(), true, Mock.Of<ISawmill>());
        await backend.SaveCharacterSlotAsync(new NetUserId(_user), new HumanoidCharacterProfile().WithBankBalance(1000), 0);
        await using var read = Db();
        _profile = (await read.Profile.SingleAsync()).Id;
    }

    [TearDown]
    public void Cleanup() { SqliteConnection.ClearAllPools(); File.Delete(_path); }

    private RecoveryAsset Asset(Guid? id = null, RecoveryLocation location = RecoveryLocation.Carried, long revision = 1)
        => new(id ?? Guid.NewGuid(), revision, _user, _profile, 1, "ResearchDisk", location, null, [], "uid: 1\ncomponents: []\n");

    [Test]
    public async Task ArchiveClaimsSurviveRetentionAndCannotPayTwiceOrRefundMoney()
    {
        var source = Guid.NewGuid();
        var run = Guid.NewGuid();
        var archived = Asset() with { Profile = 123456 };
        var request = new ManualRecoveryRequest(236, true, [archived], [], "console");
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "main", run, _now);
        await using (var db = Db())
            Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(db, "main", source, run,
                _user, archived.Profile, [archived.Identity], [Guid.NewGuid()], round: 237, destinationProfile: _profile, manual: request));
        await using (var db = Db())
        {
            var result = await CrashRecoveryOperations.Claim(db, "main", source, run, _user, archived.Profile,
                [archived.Identity], [], round: 237, destinationProfile: _profile, manual: request);
            Assert.That(result.Assets.Single().Profile, Is.EqualTo(_profile));
            Assert.That(result.Balance, Is.EqualTo(1000));
        }
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "main", run, _now, endRound: true);
        var next = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "main", next, _now.AddDays(30));
        await using (var db = Db())
        {
            Assert.That(await CrashRecoveryOperations.IssuedProfiles(db, "main", 236, _user), Is.EqualTo(new[] { archived.Profile }));
            Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(db, "main", source, next,
                _user, archived.Profile, [archived.Identity], [], round: 250, destinationProfile: _profile, manual: request));
            Assert.That((await CrashRecoveryOperations.ReadIncident(db, "main", next)).Assets, Is.Empty);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ManualClaimRechecksDuplicatesAndRetainsOnlyTheDeliveredAssets(bool archive)
    {
        const string scope = "main";
        var sourceRound = archive ? 236 : 240;
        var source = Guid.NewGuid();
        var run = Guid.NewGuid();
        var disk = Asset(revision: 24) with { Kind = "research", Amount = 2_631_230, Data = "" };
        var bag = Asset(revision: 25) with { Prototype = "ClothingBackpack" };
        var looseChildren = Enumerable.Range(0, 143).Select(_ => Asset() with
        {
            Prototype = "Crowbar", Parent = bag.Identity, BodyPath = ["storagebase"],
        }).ToArray();
        var archivedAssets = new[] { disk, bag }.Concat(looseChildren).ToArray();
        if (!archive)
        {
            await using var db = Db();
            await CrashRecoveryOperations.Boot(db, scope, source, _now);
            foreach (var batch in archivedAssets.Chunk(64))
                await CrashRecoveryOperations.Write(db, scope, source, batch, [], _now, round: sourceRound);
        }
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, scope, run, _now.AddMinutes(1));
        await using (var db = Db())
            await CrashRecoveryOperations.Write(db, scope, run, [disk], [], _now.AddMinutes(1), round: 241);

        var ids = archivedAssets.Select(a => a.Identity).ToArray();
        await using (var db = Db())
            Assert.That(await CrashRecoveryOperations.ExistingAssets(db, scope, run, ids), Is.EqualTo(new[] { disk.Identity }));
        await using (var db = Db())
            await CrashRecoveryOperations.Write(db, scope, run, [bag], [], _now.AddMinutes(1), round: 241);

        var firstAttempt = archivedAssets.Where(a => a.Identity != disk.Identity).ToArray();
        var request = new ManualRecoveryRequest(sourceRound, archive, firstAttempt, [], "console");
        await using (var db = Db())
        {
            var conflict = Assert.ThrowsAsync<ManualRecoveryConflictException>(() => CrashRecoveryOperations.Claim(db, scope, source, run,
                _user, _profile, firstAttempt.Select(a => a.Identity).ToArray(), [], round: 241, manual: request));
            Assert.That(conflict!.Identities, Is.EqualTo(new[] { bag.Identity }));
        }
        var remaining = looseChildren.Select(a => a.Identity).ToArray();
        await using (var db = Db())
        {
            var conflict = Assert.ThrowsAsync<ManualRecoveryConflictException>(() => CrashRecoveryOperations.Claim(db, scope, source, run,
                _user, _profile, remaining, [], round: 241, manual: request with { Assets = looseChildren, ReplacementControls = [bag.Identity] }));
            Assert.That(conflict!.Identities, Is.EqualTo(new[] { bag.Identity }));
        }
        await using (var db = Db())
            Assert.That(await CrashRecoveryOperations.IssuedProfiles(db, scope, sourceRound, _user), Is.Empty);

        await using (var db = Db())
        {
            var result = await CrashRecoveryOperations.Claim(db, scope, source, run, _user, _profile, remaining, [],
                round: 241, manual: request with { Assets = looseChildren });
            Assert.That(result.Assets.Select(a => a.Identity), Is.EquivalentTo(remaining));
            Assert.That(result.Assets.All(a => a.Parent == null && a.BodyPath.Length == 0), Is.True);
        }
        await using (var db = Db())
        {
            var journal = await CrashRecoveryOperations.ReadIncident(db, scope, run);
            Assert.That(journal.Assets, Has.Length.EqualTo(145));
            var existingDisk = journal.Assets.Single(a => a.Identity == disk.Identity);
            Assert.That(existingDisk.Revision, Is.EqualTo(disk.Revision));
            Assert.That(existingDisk.Amount, Is.EqualTo(disk.Amount));
            Assert.That(journal.Assets.Single(a => a.Identity == bag.Identity).Revision, Is.EqualTo(bag.Revision));
            Assert.That(await CrashRecoveryOperations.IssuedProfiles(db, scope, sourceRound, _user), Is.EqualTo(new[] { _profile }));
            Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(db, scope, source, run,
                _user, _profile, remaining, [], round: 241, manual: request with { Assets = looseChildren }));
        }
    }

    [Test]
    public async Task ManualCrashPaysOnlyTheSelectedProfilesRefundToAnOwnedCharacter()
    {
        var backend = new ServerDbSqlite(() => _options, true, Mock.Of<IConfigurationManager>(), true, Mock.Of<ISawmill>());
        await backend.SaveCharacterSlotAsync(new NetUserId(_user), new HumanoidCharacterProfile().WithBankBalance(100), 1);
        await using var read = Db();
        var target = (await read.Profile.SingleAsync(p => p.Id != _profile)).Id;
        var source = Guid.NewGuid(); var run = Guid.NewGuid();
        var item = Asset(); var disk = Asset() with { Kind = "research", Amount = 1234, Data = "" };
        var purchase = new RecoveryPurchase(Guid.NewGuid(), _user, _profile, 150, [Guid.NewGuid()]);
        var request = new ManualRecoveryRequest(240, false, [item, disk], [purchase.Identity], "admin");
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", source, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", source, [item, disk], [purchase], _now, round: 240);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", run, _now.AddMinutes(1));
        await using (var db = Db())
            Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(db, "test", source, run,
                Guid.NewGuid(), _profile, [item.Identity, disk.Identity], [purchase.Identity], round: 241, destinationProfile: target, manual: request));
        await using (var db = Db())
        {
            var result = await CrashRecoveryOperations.Claim(db, "test", source, run, _user, _profile,
                [item.Identity, disk.Identity], [purchase.Identity], round: 241, destinationProfile: target, manual: request);
            Assert.That(result.Balance, Is.EqualTo(250));
            Assert.That(result.Assets.All(a => a.Profile == target), Is.True);
            Assert.That(result.Assets.Single(a => a.Kind == "research").Amount, Is.EqualTo(1234));
        }
        await using (var db = Db())
            Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(db, "test", source, run,
                _user, _profile, [item.Identity, disk.Identity], [purchase.Identity], round: 241, destinationProfile: _profile, manual: request));
    }

    [Test]
    public void ReadOnlyArchiveResolvesOwnershipAndFindsDiscardedControlWithoutRestoringItsCargo()
    {
        var file = _path + ".archive";
        try
        {
            var control = Asset(location: RecoveryLocation.Destroyed) with { Prototype = "Suit" };
            var part = Asset() with { Prototype = "Helmet", Data = $"uid: 1\ncomponents:\n- type: AttachedClothing\n  attachedUid: !recovery-ref {control.Identity:N}\n" };
            var nested = Asset() with { Parent = part.Identity, User = Guid.NewGuid(), Profile = 55 };
            var foreign = Asset() with { User = Guid.NewGuid() };
            var saved = Asset();
            using (var db = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TABLE assets(identity TEXT PRIMARY KEY,owner TEXT,profile INTEGER,location INTEGER,kind TEXT,parent TEXT,payload TEXT);" +
                    "CREATE TABLE metadata(key TEXT,value TEXT); INSERT INTO metadata VALUES('scope','main'),('source_head',$head);";
                cmd.Parameters.AddWithValue("$head", System.Text.Json.JsonSerializer.Serialize(new RecoveryRun(Guid.NewGuid(), "open", _now, 236)));
                cmd.ExecuteNonQuery();
                foreach (var a in new[] { control, part, nested, foreign, saved })
                {
                    cmd.Parameters.Clear();
                    cmd.CommandText = "INSERT INTO assets VALUES($id,$user,$profile,$location,'item',$parent,$data)";
                    cmd.Parameters.AddWithValue("$id", a.Identity.ToString());
                    cmd.Parameters.AddWithValue("$user", a.User.ToString());
                    cmd.Parameters.AddWithValue("$profile", a.Profile);
                    cmd.Parameters.AddWithValue("$location", (int) a.Location);
                    cmd.Parameters.AddWithValue("$parent", (object) a.Parent?.ToString() ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$data", System.Text.Json.JsonSerializer.Serialize(a));
                    cmd.ExecuteNonQuery();
                }
            }
            Assert.That(RecoveryArchive.List(file, _user)[_profile], Is.EqualTo(2));
            var data = RecoveryArchive.Load(file, _user, _profile, [saved.Identity]);
            Assert.That(data.Assets.Select(a => a.Identity), Is.EquivalentTo(new[] { part.Identity, nested.Identity }));
            Assert.That(data.Bases[control.Identity], Is.EqualTo("Suit"));
            var repaired = RecoverySuitRepair.Rebuild(RecoveryArchive.Unpack(RecoveryArchive.Pack(data.Assets)), data.Bases,
                new() { ["Suit"] = new() { ["head"] = "Helmet", ["gloves"] = "Gloves" } }).Items;
            Assert.That(repaired.Length, Is.EqualTo(4));
            Assert.That(repaired.Single(a => a.Prototype == "Helmet").Identity, Is.EqualTo(part.Identity));
            Assert.That(repaired.Single(a => a.Prototype == "Suit").Identity, Is.Not.EqualTo(control.Identity));
            Assert.That(CrashRecoverySystem.BuildDocument(repaired), Does.Not.Contain("recovery-ref:"));
        }
        finally { File.Delete(file); }
    }

    [Test]
    public void RebuildSuitKeepsExistingPartsOutOfTheCrate()
    {
        var suit = Asset() with { Prototype = "Suit" };
        var helmet = Asset() with { Prototype = "Helmet", Parent = suit.Identity,
            Data = $"uid: 1\ncomponents:\n- type: AttachedClothing\n  attachedUid: !recovery-ref {suit.Identity:N}\n" };
        var specs = new Dictionary<string, Dictionary<string, string>>
        {
            ["Suit"] = new() { ["head"] = "Helmet", ["gloves"] = "Gloves" },
        };
        var keptSuit = RecoverySuitRepair.Rebuild([suit], [], specs, new Dictionary<Guid, RecoveryAsset>
            { [helmet.Identity] = helmet }).Items;
        Assert.That(keptSuit.Select(a => a.Prototype), Is.EquivalentTo(new[] { "Suit", "Gloves" }));
        Assert.That(keptSuit.Single(a => a.Identity == suit.Identity).Data, Does.Contain("mapInit: true"));

        var keptHelmet = RecoverySuitRepair.Rebuild([helmet], new() { [suit.Identity] = suit.Prototype }, specs,
            new Dictionary<Guid, RecoveryAsset> { [suit.Identity] = suit }).Items;
        Assert.That(keptHelmet.Single().Identity, Is.EqualTo(helmet.Identity));
        Assert.That(keptHelmet.Single().Data, Does.Not.Contain("AttachedClothing"));
    }

    [Test]
    public async Task ProfileFallbackRequiresOwnedDestinationAndUnavailableSource()
    {
        var backend = new ServerDbSqlite(() => _options, true, Mock.Of<IConfigurationManager>(), true, Mock.Of<ISawmill>());
        await backend.SaveCharacterSlotAsync(new NetUserId(_user), new HumanoidCharacterProfile(), 1);
        await using var db = Db();
        var destination = (await db.Profile.SingleAsync(profile => profile.Id != _profile)).Id;
        Assert.That(await CrashRecoveryOperations.CanReassignProfile(db, _user, 0, destination), Is.True);
        Assert.That(await CrashRecoveryOperations.CanReassignProfile(db, _user, _profile, destination), Is.False);
        Assert.That(await CrashRecoveryOperations.CanReassignProfile(db, Guid.NewGuid(), 0, destination), Is.False);
        Assert.That(await CrashRecoveryOperations.CanReassignProfile(db, _user, 0, int.MaxValue), Is.False);
        await db.Profile.Where(profile => profile.Id == _profile).ExecuteDeleteAsync();
        Assert.That(await CrashRecoveryOperations.CanReassignProfile(db, _user, _profile, destination), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NormalCloseRetainsOnlyUnpublishedCompensation(bool acknowledged)
    {
        var source = Guid.NewGuid(); var middle = Guid.NewGuid(); var final = Guid.NewGuid();
        var recovered = Asset(); var ordinary = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", source, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", source, [recovered], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", middle, _now.AddMinutes(1));
        await using (var db = Db()) await CrashRecoveryOperations.Claim(db, "test", source, middle, _user, _profile, [recovered.Identity], []);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", middle, [ordinary], [], _now.AddMinutes(1));
        if (acknowledged)
            await using (var db = Db()) await CrashRecoveryOperations.AcknowledgeDelivery(db, "test", middle, source, _user, _profile);
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", middle, _now.AddMinutes(2));
        await using var read = Db();
        var boot = await CrashRecoveryOperations.Boot(read, "test", final, _now.AddMinutes(3));
        var eligible = boot.Incidents.SelectMany(incident => incident.Assets).Where(asset => asset.Location == RecoveryLocation.Carried).ToArray();
        Assert.That(eligible.Select(asset => asset.Identity), Is.EquivalentTo(acknowledged ? Array.Empty<Guid>() : new[] { recovered.Identity }));
        if (!acknowledged)
        {
            var incident = boot.Incidents.Single(item => item.Run.Identity == middle);
            Assert.That(incident.Run.State, Is.EqualTo("delivery-pending"));
            var claim = await CrashRecoveryOperations.Claim(read, "test", middle, final, _user, _profile, [recovered.Identity], []);
            Assert.That(claim.Assets.Single().Identity, Is.EqualTo(recovered.Identity));
        }
    }

    [Test]
    public async Task CompletedRoundCancelsOldIncidentsAndUnpublishedDeliveriesOnlyInItsScope()
    {
        var source = Guid.NewGuid(); var current = Guid.NewGuid();
        var claimed = Asset(); var offline = Asset();
        var research = Asset() with { Kind = "research", Amount = 47382 };
        var refund = new RecoveryPurchase(Guid.NewGuid(), _user, _profile, 700, []);
        var other = Guid.NewGuid(); var otherItem = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "other", other, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "other", other, [otherItem], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", source, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", source, [claimed, offline, research], [refund], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        await using (var db = Db()) await CrashRecoveryOperations.Claim(db, "test", source, current, _user, _profile, [claimed.Identity], []);
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", current, _now.AddMinutes(2), endRound: true);
        var next = Guid.NewGuid();
        await using (var db = Db())
        {
            Assert.That((await CrashRecoveryOperations.Boot(db, "test", next, _now.AddMinutes(3))).Incidents, Is.Empty);
            Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(db, "test", source, next,
                _user, _profile, [offline.Identity], [refund.Identity]));
        }
        await using (var db = Db())
        {
            var boot = await CrashRecoveryOperations.Boot(db, "other", Guid.NewGuid(), _now.AddMinutes(3));
            Assert.That(boot.Incidents.Single().Assets.Single().Identity, Is.EqualTo(otherItem.Identity));
            Assert.That((await db.Profile.SingleAsync()).BankBalance, Is.EqualTo(1000));
        }
    }

    [Test]
    public async Task RepeatedRoundCompletionsDoNotRenewCancelledSnapshotRetention()
    {
        var old = Guid.NewGuid(); var current = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", old, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", old, [Asset()], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", old, _now, endRound: true);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddDays(6));
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", current, _now.AddDays(6), endRound: true);
        await using var read = Db();
        await CrashRecoveryOperations.Boot(read, "test", Guid.NewGuid(), _now.AddDays(8));
        Assert.That(await read.LagoonEconomyRecords.AnyAsync(row => row.Id == "crash-v1:test:run:" + old.ToString("N")), Is.False);
        Assert.That(await read.LagoonEconomyRecords.AnyAsync(row => row.Id.StartsWith("crash-v1:test:" + old.ToString("N") + ":")), Is.False);
    }

    [Test]
    public async Task CompletedRoundUpgradesANormalStopAndStaleCompletionCannotCancelANewerCrash()
    {
        var source = Guid.NewGuid(); var current = Guid.NewGuid(); var next = Guid.NewGuid();
        var item = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", source, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", source, [item], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        await using (var db = Db()) await CrashRecoveryOperations.Claim(db, "test", source, current, _user, _profile, [item.Identity], []);
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", current, _now.AddMinutes(2));
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", current, _now.AddMinutes(2), endRound: true);
        await using (var db = Db()) Assert.That((await CrashRecoveryOperations.Boot(db, "test", next, _now.AddMinutes(3))).Incidents, Is.Empty);
        var fresh = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", next, [fresh], [], _now.AddMinutes(3));
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", current, _now.AddMinutes(4), endRound: true);
        await using var read = Db();
        var crash = await CrashRecoveryOperations.Boot(read, "test", Guid.NewGuid(), _now.AddMinutes(5));
        Assert.That(crash.Incidents.Single().Assets.Single().Identity, Is.EqualTo(fresh.Identity));
    }

    [Test]
    public async Task ExplicitDefaultReplacementIsDurableBeforeItsOriginalEntitlementIsConsumed()
    {
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var asset = Asset() with { Data = "", Prototype = "SignalTrigger" };
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", incident, [asset], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        await using (var db = Db()) Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(db, "test", incident, current,
            _user, _profile, [asset.Identity], []));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var db = Db();
            var result = await CrashRecoveryOperations.Claim(db, "test", incident, current, _user, _profile,
                [asset.Identity], [], defaultItems: [asset.Identity]);
            Assert.That(result.Assets.Single().Data, Is.EqualTo(CrashRecoveryOperations.DefaultItemSnapshot));
        }
        await using var read = Db();
        Assert.That((await CrashRecoveryOperations.ReadIncident(read, "test", incident)).Assets.Single().Location, Is.EqualTo(RecoveryLocation.Issued));
        Assert.That((await CrashRecoveryOperations.ReadIncident(read, "test", current)).Assets.Single().Data, Is.Not.Empty);
    }

    [Test]
    public async Task ManualReviewRetainsRawChildAfterItsParentWasIssuedAndNormalRetentionExpired()
    {
        var source = Guid.NewGuid(); var current = Guid.NewGuid();
        var parent = Asset();
        var child = Asset() with { Parent = parent.Identity, Prototype = "", Data = "", YamlId = 2 };
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", source, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", source, [parent, child], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        await using (var db = Db()) await CrashRecoveryOperations.Claim(db, "test", source, current, _user, _profile, [parent.Identity], []);
        await using (var db = Db()) await CrashRecoveryOperations.AcknowledgeDelivery(db, "test", current, source, _user, _profile);
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", current, _now.AddMinutes(2));
        var next = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", next, _now.AddMinutes(3));
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", next, _now.AddMinutes(4));
        await using var read = Db();
        var boot = await CrashRecoveryOperations.Boot(read, "test", Guid.NewGuid(), _now.AddDays(10));
        Assert.That(boot.Incidents.Any(incident => incident.Run.Identity == source), Is.False);
        var retained = await CrashRecoveryOperations.ReadIncident(read, "test", source);
        Assert.That(retained.Run.State, Is.EqualTo("manual-review"));
        Assert.That(retained.Assets.Single(asset => asset.Identity == child.Identity).Data, Is.Empty);
        Assert.That(retained.Assets.Single(asset => asset.Identity == child.Identity).Parent, Is.EqualTo(parent.Identity));
    }

    [Test]
    public async Task DeletedCharacterCompensationTransfersOnlyToTheSameAccountsCurrentCharacterAndReplaysOnce()
    {
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var asset = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", incident, [asset], [], _now);
        await using (var db = Db()) await db.Profile.Where(profile => profile.Id == _profile).ExecuteDeleteAsync();
        var backend = new ServerDbSqlite(() => _options, true, Mock.Of<IConfigurationManager>(), true, Mock.Of<ISawmill>());
        await backend.SaveCharacterSlotAsync(new NetUserId(_user), new HumanoidCharacterProfile().WithBankBalance(1000), 0);
        int destination;
        await using (var db = Db())
        {
            destination = (await db.Profile.SingleAsync()).Id;
            Assert.That(destination, Is.Not.EqualTo(_profile));
            var boot = await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
            Assert.That(boot.Profiles.Any(owner => owner.Profile == _profile && owner.User == _user), Is.False);
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var db = Db();
            var claim = await CrashRecoveryOperations.Claim(db, "test", incident, current, _user, _profile,
                [asset.Identity], [], destinationProfile: destination);
            Assert.That(claim.Assets.Single().Profile, Is.EqualTo(destination));
        }
        await using var read = Db();
        Assert.That((await CrashRecoveryOperations.ReadIncident(read, "test", incident)).Assets.Single().Location, Is.EqualTo(RecoveryLocation.Issued));
        Assert.That((await CrashRecoveryOperations.ReadIncident(read, "test", current)).Assets.Single().Identity, Is.EqualTo(asset.Identity));
    }

    [Test]
    public async Task ExistingCharactersPropertyCannotBeMovedToAnotherCharacterByFallback()
    {
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var asset = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", incident, [asset], [], _now);
        var backend = new ServerDbSqlite(() => _options, true, Mock.Of<IConfigurationManager>(), true, Mock.Of<ISawmill>());
        await backend.SaveCharacterSlotAsync(new NetUserId(_user), new HumanoidCharacterProfile(), 1);
        await using var read = Db();
        var target = (await read.Profile.SingleAsync(profile => profile.Slot == 1)).Id;
        await CrashRecoveryOperations.Boot(read, "test", current, _now.AddMinutes(1));
        Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(read, "test", incident, current,
            _user, _profile, [asset.Identity], [], destinationProfile: target));
    }

    [Test]
    public async Task CrashSurvivesContextRestartButNormalRoundNeverRecovers()
    {
        var clean = Guid.NewGuid(); var crashed = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", clean, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", clean, [Asset()], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", clean, _now);
        await using (var db = Db()) Assert.That((await CrashRecoveryOperations.Boot(db, "test", crashed, _now)).Incidents, Is.Empty);
        var item = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", crashed, [item], [], _now);
        await using (var db = Db())
        {
            var boot = await CrashRecoveryOperations.Boot(db, "test", Guid.NewGuid(), _now.AddMinutes(1));
            Assert.That(boot.Incidents.Single().Assets.Single().Identity, Is.EqualTo(item.Identity));
        }
    }

    [Test]
    public async Task LeaseRejectsSecondLiveWriterAndScopeIsolatesDevFromMain()
    {
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "main", Guid.NewGuid(), _now);
        await using (var db = Db()) Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Boot(db, "main", Guid.NewGuid(), _now.AddSeconds(5)));
        await using (var db = Db()) Assert.That((await CrashRecoveryOperations.Boot(db, "dev", Guid.NewGuid(), _now)).Incidents, Is.Empty);
    }

    [Test]
    public async Task StaleSnapshotCannotResurrectDepositedCash()
    {
        var run = Guid.NewGuid(); var cash = Asset();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", run, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", run, [cash], [], _now);
        await using (var db = Db())
            Assert.That(await AccountCurrencyOperations.DepositBank(db, _user, 0, 1000, 100,
                recovery: new RecoveryRemoval("test", run, [cash.Identity])), Is.EqualTo(1100));
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", run, [cash with { Revision = 999 }], [], _now);
        await using (var db = Db())
        {
            await CrashRecoveryOperations.Boot(db, "test", Guid.NewGuid(), _now.AddMinutes(1));
            var prior = await CrashRecoveryOperations.ReadIncident(db, "test", run);
            Assert.That(prior.Assets.Single().Location, Is.EqualTo(RecoveryLocation.Destroyed));
        }
    }

    [Test]
    public async Task LargeUndeliveredPurchaseRefundsOnceWithoutNarrowing()
    {
        await using (var db = Db())
            await AccountCurrencyOperations.DepositBank(db, _user, 0, 1000, 8_000_000_000L);
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var product = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db())
            await AccountCurrencyOperations.WithdrawBank(db, _user, 0, 8_000_001_000L, 5_000_000_000L,
                recovery: new RecoveryPayment("test", incident, [product], 5_000_000_000L, _user, _profile, [5_000_000_000L]));
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        for (var i = 0; i < 2; i++)
        {
            await using var db = Db();
            var result = await CrashRecoveryOperations.Claim(db, "test", incident, current, _user, _profile, [], [product]);
            Assert.That(result.Balance, Is.EqualTo(8_000_001_000L));
        }
        await using var read = Db();
        var refund = await read.BankFinancialOperations.SingleAsync(t => t.Kind == "bank_crash_refund");
        Assert.That((refund.Amount, refund.Balance), Is.EqualTo((5_000_000_000L, 8_000_001_000L)));
    }

    [Test]
    public async Task PaidButUndeliveredPurchaseRefundsExactlyOnce()
    {
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var product = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db()) await AccountCurrencyOperations.WithdrawBank(db, _user, 0, 1000, 137,
            recovery: new RecoveryPayment("test", incident, [product], 137, _user, _profile));
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        for (var i = 0; i < 2; i++)
        {
            await using var db = Db();
            var result = await CrashRecoveryOperations.Claim(db, "test", incident, current, _user, _profile, [], [product]);
            Assert.That(result.Balance, Is.EqualTo(1000));
        }
        await using var read = Db();
        Assert.That(await read.BankFinancialOperations.CountAsync(t => t.Kind == "bank_crash_refund"), Is.EqualTo(1));
    }

    [TestCase(RecoveryLocation.Carried)]
    [TestCase(RecoveryLocation.Persistent)]
    [TestCase(RecoveryLocation.Destroyed)]
    public async Task RestoredPersistedOrLegitimatelyLostPurchaseDoesNotAlsoRefund(RecoveryLocation location)
    {
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var product = Asset(location: location);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db()) await AccountCurrencyOperations.WithdrawBank(db, _user, 0, 1000, 137,
            recovery: new RecoveryPayment("test", incident, [product.Identity], 137, _user, _profile));
        // Ownership after a gift is irrelevant to whether the buyer can claim the money too.
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", incident, [product with { User = Guid.NewGuid() }], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        await using var claim = Db();
        Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Claim(claim, "test", incident, current, _user, _profile, [], [product.Identity]));
    }

    [Test]
    public async Task BootRetainsIssuedPurchaseTombstoneWhileOtherItemsRemainOutstanding()
    {
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var product = Asset();
        var incomplete = Asset() with { Data = "" };
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db()) await AccountCurrencyOperations.WithdrawBank(db, _user, 0, 1000, 137,
            recovery: new RecoveryPayment("test", incident, [product.Identity], 137, _user, _profile));
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", incident, [product, incomplete], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        await using (var db = Db()) await CrashRecoveryOperations.Claim(db, "test", incident, current, _user, _profile, [product.Identity], []);
        await using var restart = Db();
        var boot = await CrashRecoveryOperations.Boot(restart, "test", Guid.NewGuid(), _now.AddMinutes(2));
        var original = boot.Incidents.Single(i => i.Run.Identity == incident);
        Assert.That(original.Assets.Single(a => a.Identity == product.Identity).Location, Is.EqualTo(RecoveryLocation.Issued));
        Assert.That(CrashRecoveryOperations.Refundable(original.Purchases.Single(), original.Assets), Is.False);
        Assert.That(await restart.BankFinancialOperations.CountAsync(t => t.Kind == "bank_crash_refund"), Is.Zero);
    }

    [Test]
    public async Task SecondCrashBetweenClaimAndSpawnPreservesItemAndExactResearchNominal()
    {
        var incident = Guid.NewGuid(); var current = Guid.NewGuid(); var item = Asset();
        var research = Asset() with { YamlId = 0, Kind = "research", Amount = 47382, Data = "" };
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", incident, [item, research], [], _now);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", current, _now.AddMinutes(1));
        for (var retry = 0; retry < 2; retry++)
        {
            await using var db = Db();
            var claim = await CrashRecoveryOperations.Claim(db, "test", incident, current, _user, _profile, [item.Identity, research.Identity], []);
            Assert.That(claim.Assets, Has.Length.EqualTo(2), "An ambiguous successful claim must be retryable.");
        }
        await using var restart = Db();
        var boot = await CrashRecoveryOperations.Boot(restart, "test", Guid.NewGuid(), _now.AddMinutes(2));
        var outstanding = boot.Incidents.SelectMany(i => i.Assets).ToArray();
        Assert.That(outstanding.Select(a => a.Identity), Is.EquivalentTo(new[] { item.Identity, research.Identity }));
        Assert.That(outstanding.Single(a => a.Kind == "research").Amount, Is.EqualTo(47382));
    }

    [Test]
    public void SeventyPlayersContainerSpamRemainsBoundedAndFair()
    {
        var queue = new RecoveryWorkQueue<int>();
        var clock = Stopwatch.StartNew();
        for (var repetition = 0; repetition < 10000; repetition++)
            for (var player = 0; player < 70; player++) Assert.That(queue.Enqueue(player, 70), Is.True);
        Assert.That(queue.Count, Is.EqualTo(70));
        Assert.That(queue.Enqueue(70, 70), Is.False);
        for (var player = 0; player < 70; player++)
        {
            Assert.That(queue.TryDequeue(out var next), Is.True);
            Assert.That(next, Is.EqualTo(player));
        }
        TestContext.WriteLine($"700000 spam events, maximum queue=70, elapsed_ms={clock.Elapsed.TotalMilliseconds:F3}");
    }

    [Test]
    public void BackpackTransferMovesItsContentsWithoutDependingOnChildSnapshotOrder()
    {
        var owner = Guid.NewGuid();
        var bag = Asset() with { User = owner, Profile = 123 };
        var child = Asset() with { Parent = bag.Identity, YamlId = 2 };
        var normalized = CrashRecoveryOperations.Normalize([bag, child]);
        Assert.That(normalized[1].User, Is.EqualTo(owner));
        Assert.That(normalized[1].Profile, Is.EqualTo(123));
        normalized = CrashRecoveryOperations.Normalize([bag with { Location = RecoveryLocation.Loose }, child]);
        Assert.That(normalized[1].Location, Is.EqualTo(RecoveryLocation.Loose));
    }

    [Test]
    public async Task InvalidPurchaseAttributionRollsBackBothDebitAndReceipt()
    {
        var incident = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", incident, _now);
        await using (var db = Db())
            Assert.ThrowsAsync<InvalidOperationException>(() => AccountCurrencyOperations.WithdrawBank(db, _user, 0, 1000, 100,
                recovery: new RecoveryPayment("test", incident, [Guid.NewGuid()], 100, _user, _profile + 1)));
        await using var read = Db();
        Assert.That((await read.Profile.SingleAsync()).BankBalance, Is.EqualTo(1000));
        Assert.That(await read.BankFinancialOperations.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ClosedRoundRejectsDelayedWriterBatch()
    {
        var run = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", run, _now);
        await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", run, _now);
        await using var write = Db();
        Assert.ThrowsAsync<InvalidOperationException>(() => CrashRecoveryOperations.Write(write, "test", run, [Asset()], [], _now));
    }
    [TestCase("crash", true)]
    [TestCase("crash", false)]
    [TestCase("normal", true)]
    [TestCase("normal", false)]
    [TestCase("round", true)]
    [TestCase("round", false)]
    public async Task ShuttleCrashProofRequiresAnUnclosedGameRound(string ending, bool insurance)
    {
        var source = Guid.NewGuid();
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", source, _now, insurance: insurance);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", source, [], [], _now, round: 203);
        if (ending != "crash")
            await using (var db = Db()) await CrashRecoveryOperations.Close(db, "test", source, _now.AddSeconds(5), endRound: ending == "round");
        await using var read = Db();
        var boot = await CrashRecoveryOperations.Boot(read, "test", Guid.NewGuid(), _now.AddMinutes(1), insurance: insurance);
        Assert.That(boot.CrashedRuns!.Select(run => run.Identity), Is.EquivalentTo(ending == "crash" ? new[] { source } : Array.Empty<Guid>()));
        if (ending == "crash")
        {
            Assert.That(boot.CrashedRuns!.Single().Round, Is.EqualTo(203));
            // Even a run with no recoverable equipment settles without losing its crash fact.
            Assert.That(boot.CrashedRuns.Single().WasCrash, Is.True);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CrashBootReadsShipProofWithoutIssuingOrMovingTheModel(bool insurance)
    {
        var source = Guid.NewGuid();
        var model = new RecoveryShipModel(Guid.NewGuid(), _user, _profile, "TestVessel", "My ship", "Frontier", false, Guid.NewGuid(), source, Revision: 1, OriginalPrice: 600);
        await using (var db = Db()) await CrashRecoveryOperations.Boot(db, "test", source, _now, insurance: insurance);
        await using (var db = Db()) await CrashRecoveryOperations.Write(db, "test", source, [], [], _now, round: 203);
        await using (var db = Db()) await PersonalStorageOperations.RegisterShip(db, "test", source, model);
        await using var read = Db();
        var boot = await CrashRecoveryOperations.Boot(read, "test", Guid.NewGuid(), _now.AddMinutes(1), insurance: insurance);
        Assert.That(boot.CrashedShips, Has.Length.EqualTo(1));
        Assert.That(boot.CrashedShips!.Single().Identity, Is.EqualTo(model.Identity));
        Assert.That(boot.CrashedShips.Single().State, Is.EqualTo("active"));
        Assert.That(boot.CrashedShips.Single().Run, Is.EqualTo(source));
    }

}
