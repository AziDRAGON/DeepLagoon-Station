using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Database;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using YamlDotNet.RepresentationModel;

namespace Content.Tests.Server;

[TestFixture]
public sealed class ShuttleCompensationTests
{
    private string _directory = "";
    private string Database => Path.Combine(_directory, "parking.db");
    private readonly Guid _owner = Guid.NewGuid(), _identity = Guid.NewGuid(), _shift = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 5, 16, 48, 2, DateTimeKind.Utc);

    [SetUp]
    public void Init()
    {
#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#else
        SQLitePCL.Batteries_V2.Init();
#endif
        _directory = Path.Combine(Path.GetTempPath(), "shuttle-compensation-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        Assert.That(Path.GetDirectoryName(Path.GetFullPath(_directory)), Is.EqualTo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))));
        Assert.That(Path.GetFileName(_directory), Does.StartWith("shuttle-compensation-test-"));
        Directory.Delete(_directory, recursive: true);
    }

    private string Grid(string cargo) => $$"""
        meta:
          time: '2026-12-05T16:48:02Z'
        grids: [1]
        entities:
        - proto: ''
          entities:
          - uid: 1
            components:
            - type: ParkingShuttle
              owner: {{_owner}}
              identity: {{_identity}}
              parkingProfile: 42
              originalPrice: 600
              purchasedWithVoucher: true
            - type: RecoveryShipIdentity
              identity: {{Guid.NewGuid()}}
              owner: {{_owner}}
              profile: 42
          - uid: 2
            components:
            - type: ContainerManager
              cargo: {{cargo}}
        """;

    private async Task Archive(ParkingStore store, string cargo)
    {
        var saved = new FreeParkingSnapshot(_identity, _owner, 0, Guid.NewGuid(), "Test ship", "Former captain", 1, 600, "", 42, "Frontier", "TestVessel");
        await store.BeginFreeParkingAsync(saved);
        Assert.That(await store.CommitFreeParkingAsync(saved, Grid(cargo), []), Is.True);
    }

    private Task Crash(ParkingStore store, int round) => store.RegisterCompensationCrashesAsync(
        [new(Guid.NewGuid(), "crashed", Now, round, WasCrash: true)], []);

    private async Task<(ShuttleBackup Backup, StoredShuttle Ship, bool Voucher)> Prepare(ParkingStore store, string id)
    {
        var data = await store.ReadShuttleBackupAsync(_owner, id);
        var prepared = ParkingSystem.PrepareCompensation(data.Backup, data.Payload, null, _owner, 77, 3, "Syndicate", "New captain", _shift);
        return (data.Backup, prepared.Ship, prepared.Voucher);
    }

    [Test]
    public async Task RotatesPerOwnerAndShuttleAcrossImportsAndReopen()
    {
        using (var store = new ParkingStore(Database))
        {
            await Crash(store, 203);
            for (var i = 0; i < 5; i++)
                await Archive(store, $"Cargo{i}");
            var retained = store.ShuttleBackups(_owner, []);
            Assert.That(retained, Has.Length.EqualTo(4));
            for (var i = 0; i < 4; i++)
            {
                var data = await store.ReadShuttleBackupAsync(_owner, retained[i].Backup.Id);
                Assert.That(data.Payload, Does.Contain($"Cargo{4 - i}"));
            }
        }

        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$owner", _owner.ToString());
        cmd.Parameters.AddWithValue("$ship", _identity.ToString());
        cmd.Parameters.AddWithValue("$other", Guid.NewGuid().ToString());
        cmd.CommandText = """
            INSERT INTO shuttle_backup_versions VALUES
              ('old',$owner,$ship,'ship','2025-01-01T00:00:00.0000000Z',0,1,NULL,'snapshot','{}'),
              ('otherOwner',$other,$ship,'ship','2025',0,1,NULL,'snapshot','{}'),
              ('otherShip',$owner,$other,'ship','2025',0,1,NULL,'snapshot','{}'),
              ('model',$owner,$ship,'ship','2027',0,1,NULL,'model','{}');
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT count(*) FROM shuttle_backup_versions WHERE id='old'";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(0));
        cmd.CommandText = """
            DROP TRIGGER shuttle_snapshot_retention;
            INSERT INTO shuttle_backup_versions VALUES
              ('legacy',$owner,$ship,'ship','2024',0,1,NULL,'snapshot','{}'),
              ('latest',$owner,$ship,'ship','2027',0,1,NULL,'snapshot','{}');
            """;
        cmd.ExecuteNonQuery();
        using var reopened = new ParkingStore(Database);
        cmd.CommandText = "SELECT count(*) FROM shuttle_backup_versions";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(7));
        cmd.CommandText = "SELECT count(*) FROM shuttle_backup_versions WHERE id IN ('otherOwner','otherShip','model','latest')";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(4));
        cmd.CommandText = "SELECT count(*) FROM shuttle_backup_versions WHERE id='legacy'";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(0));
    }

    [Test]
    public async Task ReservedSnapshotExpiresOnlyAfterReservationIsReleased()
    {
        using var store = new ParkingStore(Database);
        await Archive(store, "Selected");
        await Crash(store, 203);
        var id = store.ShuttleBackups(_owner, []).Single().Backup.Id;
        var prepared = await Prepare(store, id);
        var slot = await store.ReserveShuttleCompensationAsync(_owner, id, prepared.Ship, prepared.Voucher);
        Assert.That(slot, Is.Not.Null);
        for (var i = 0; i < 5; i++)
            await Archive(store, $"New{i}");
        Assert.That(store.ShuttleBackups(_owner, []).Single(x => x.Selected).Backup.Id, Is.EqualTo(id));
        await store.CancelShuttleCompensationAsync(_owner, _identity, slot.Value);
        var remaining = store.ShuttleBackups(_owner, []);
        Assert.That(remaining, Has.Length.EqualTo(4));
        Assert.That(remaining.Any(x => x.Backup.Id == id), Is.False);
    }

    [Test]
    public async Task OnlyProvenInRoundCrashOpensAllOwnVersionsWithoutCreatingPlaces()
    {
        using var store = new ParkingStore(Database);
        await Archive(store, "OldCargo"); await Archive(store, "NewCargo");
        await store.RegisterCompensationCrashesAsync([new(Guid.NewGuid(), "closed", Now, 201),
            new(Guid.NewGuid(), "crashed", Now), new(Guid.NewGuid(), "crashed", Now, 202, RoundCompleted: true)], []);
        Assert.That(store.ShuttleBackups(_owner, []), Is.Empty);
        await Crash(store, 203);
        Assert.That(store.ShuttleBackups(_owner, []), Has.Length.EqualTo(2));
        Assert.That(store.ShuttleBackups(Guid.NewGuid(), []), Is.Empty);
        Assert.That(store.Slots(_owner), Is.Empty);
        Assert.That(store.StoredCompensationBlockingIdentities(), Is.Empty);
    }

    [Test]
    public async Task VersionChangeReusesPlaceAndNativeFreeReturnConsumesExactlyOneShip()
    {
        using var store = new ParkingStore(Database);
        await Archive(store, "OldCargo"); await Archive(store, "NewCargo"); await Crash(store, 203);
        var versions = store.ShuttleBackups(_owner, []);
        var first = await Prepare(store, versions[0].Backup.Id); var second = await Prepare(store, versions[1].Backup.Id);
        var slot = await store.ReserveShuttleCompensationAsync(_owner, first.Backup.Id, first.Ship, first.Voucher);
        Assert.That(await store.ReserveShuttleCompensationAsync(_owner, second.Backup.Id, second.Ship, second.Voucher), Is.EqualTo(slot));
        Assert.That(store.Slots(_owner), Has.Count.EqualTo(1));
        Assert.That((await store.FreeParkingIndexAsync()), Is.Empty);
        Assert.That(store.ShuttleBackups(_owner, []).Single(row => row.Selected).Backup.Id, Is.EqualTo(second.Backup.Id));
        var redemption = await store.BeginRedeemAsync(_owner, slot!.Value, 3, _shift, TimeSpan.FromSeconds(1), preserveUpgrades: false);
        Assert.That(redemption.Phase, Is.EqualTo("stored")); Assert.That(redemption.Paid, Is.False);
        Assert.That(store.CompensationSlot(_owner, slot.Value)!.Voucher, Is.True);
        store.CompleteFreeReturn(_owner, slot.Value, second.Ship, _shift, TimeSpan.FromSeconds(1));
        Assert.That(store.Slots(_owner), Is.Empty);
        Assert.That(store.ShuttleBackups(_owner, []).All(row => row.State == "delivered"), Is.True);
        Assert.That(await store.ReserveShuttleCompensationAsync(_owner, first.Backup.Id, first.Ship, first.Voucher), Is.Null);
    }

    [Test]
    public async Task PendingRightsSurviveRestartAndDoNotStackAcrossMultipleCrashes()
    {
        string id;
        using (var store = new ParkingStore(Database))
        {
            await Archive(store, "Cargo"); await Crash(store, 203); await Crash(store, 204);
            id = store.ShuttleBackups(_owner, []).Single().Backup.Id;
            var data = await Prepare(store, id);
            await store.ReserveShuttleCompensationAsync(_owner, id, data.Ship, data.Voucher);
            store.ResetCompensationReservations(); // Clean end, not a delivered ship.
            Assert.That(store.Slots(_owner), Is.Empty);
        }
        using var reopened = new ParkingStore(Database);
        var prepared = await Prepare(reopened, id);
        var place = await reopened.ReserveShuttleCompensationAsync(_owner, id, prepared.Ship, prepared.Voucher);
        reopened.CompleteFreeReturn(_owner, place!.Value, prepared.Ship, _shift, TimeSpan.Zero);
        Assert.That(await reopened.ReserveShuttleCompensationAsync(_owner, id, prepared.Ship, prepared.Voucher), Is.Null);
        await Crash(reopened, 205);
        Assert.That(reopened.ShuttleBackups(_owner, [_identity]).Single().State, Is.EqualTo("exists"));
        Assert.That(await reopened.ReserveShuttleCompensationAsync(_owner, id, prepared.Ship, prepared.Voucher), Is.Not.Null);
    }

    [Test]
    public async Task ChangedOrForeignSnapshotAndFailedPublicationCannotConsumeRight()
    {
        using var store = new ParkingStore(Database);
        await Archive(store, "Cargo"); await Crash(store, 203);
        var id = store.ShuttleBackups(_owner, []).Single().Backup.Id; var data = await Prepare(store, id);
        Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ReadShuttleBackupAsync(Guid.NewGuid(), id));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ReserveShuttleCompensationAsync(Guid.NewGuid(), id, data.Ship, data.Voucher));
        var place = (await store.ReserveShuttleCompensationAsync(_owner, id, data.Ship, data.Voucher))!.Value;
        Assert.Throws<InvalidOperationException>(() => store.CompleteFreeReturn(_owner, place, data.Ship with { Checksum = "wrong" }, _shift, TimeSpan.Zero));
        Assert.That(store.ShuttleBackups(_owner, []).Single().State, Is.EqualTo("reserved"));
        await store.CancelShuttleCompensationAsync(_owner, _identity, place);
        Assert.That(store.ShuttleBackups(_owner, []).Single().State, Is.EqualTo("available"));
        Assert.That(store.Slots(_owner), Is.Empty);
    }

    [Test]
    public async Task FullSnapshotKeepsCargoAndEquipmentAndRebindsOnlyAuthoritativeOwner()
    {
        using var store = new ParkingStore(Database); await Archive(store, "UniqueStoredEquipment"); await Crash(store, 203);
        var data = await Prepare(store, store.ShuttleBackups(_owner, []).Single().Backup.Id);
        Assert.That(data.Ship.Grid, Does.Contain("UniqueStoredEquipment"));
        Assert.That(data.Ship.Grid, Does.Contain("parkingProfile: 77").And.Contain("parkingCharacter: 3").And.Contain("originFaction: Syndicate"));
        Assert.That(data.Ship.OwnerProfile, Is.EqualTo(77)); Assert.That(data.Ship.UpgradesPreserved, Is.True);
        Assert.That(data.Ship.PurchasedWithVoucher, Is.False); Assert.That(data.Voucher, Is.True);
        Assert.That(data.Ship.FreeReturnDeadline(_shift), Is.EqualTo(TimeSpan.Zero));
        Assert.That(ParkingStore.ReadStoredOwnership(data.Ship), Is.EqualTo((_owner, _identity)));
    }

    [Test]
    public async Task MissingSnapshotOffersProvenStandardModelAndFullCopySupersedesFallback()
    {
        using var store = new ParkingStore(Database); var incident = Guid.NewGuid();
        var model = new RecoveryShipModel(Guid.NewGuid(), _owner, 42, "TestVessel", "Test ship", "Frontier", true, _identity, incident, OriginalPrice: 600);
        await store.RegisterCompensationCrashesAsync([new(incident, "crashed", Now, 203, WasCrash: true)], [model]);
        var fallback = (await store.ReadShuttleBackupAsync(_owner, store.ShuttleBackups(_owner, []).Single().Backup.Id));
        Assert.That(fallback.Backup.Kind, Is.EqualTo("model")); Assert.That(store.Slots(_owner), Is.Empty);
        const string stock = "grids: [1]\nentities:\n- entities:\n  - uid: 1\n    components: []\n";
        var prepared = ParkingSystem.PrepareCompensation(fallback.Backup, fallback.Payload, stock, _owner, 77, 3, "Syndicate", "Captain", _shift);
        Assert.That(prepared.Ship.Grid, Does.Contain("type: Vessel").And.Contain("vesselId: TestVessel"));
        Assert.That(prepared.Voucher, Is.True);
        await Archive(store, "FullCargo");
        Assert.That(store.ShuttleBackups(_owner, []).Single().Backup.Kind, Is.EqualTo("snapshot"));
    }

    [Test]
    public async Task ConcurrentRequestsAndFailedReceiptCommitCannotDuplicateOrConsume()
    {
        using var store = new ParkingStore(Database); await Archive(store, "Cargo"); await Crash(store, 203);
        var id = store.ShuttleBackups(_owner, []).Single().Backup.Id; var data = await Prepare(store, id);
        var places = await Task.WhenAll(store.ReserveShuttleCompensationAsync(_owner, id, data.Ship, data.Voucher),
            store.ReserveShuttleCompensationAsync(_owner, id, data.Ship, data.Voucher));
        Assert.That(places[0], Is.EqualTo(places[1])); Assert.That(store.Slots(_owner), Has.Count.EqualTo(1));
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False"); db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_receipt BEFORE UPDATE ON shuttle_compensation_claims WHEN NEW.state='delivered' BEGIN SELECT RAISE(ABORT,'simulated receipt failure'); END";
        command.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => store.CompleteFreeReturn(_owner, places[0]!.Value, data.Ship, _shift, TimeSpan.Zero));
        Assert.That(store.Slot(_owner, places[0]!.Value).Ship, Is.EqualTo(data.Ship));
        Assert.That(store.ShuttleBackups(_owner, []).Single().State, Is.EqualTo("reserved"));
        command.CommandText = "DROP TRIGGER reject_receipt"; command.ExecuteNonQuery();
        store.CompleteFreeReturn(_owner, places[0]!.Value, data.Ship, _shift, TimeSpan.Zero);
        Assert.That(store.ShuttleBackups(_owner, []).Single().State, Is.EqualTo("delivered"));
    }

    [Test]
    public async Task LegacyDeliveredReceiptsConsumeOnlyIncidentsPrecedingTheirDeliveryRound()
    {
        using var store = new ParkingStore(Database); await Archive(store, "Cargo");
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False"); db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE bot_shuttle_compensation(round INTEGER,owner TEXT,identity TEXT,slot TEXT,backup TEXT,state TEXT); INSERT INTO bot_shuttle_compensation VALUES(204,$owner,$identity,'legacy','backup','delivered')";
        command.Parameters.AddWithValue("$owner", _owner.ToString()); command.Parameters.AddWithValue("$identity", _identity.ToString()); command.ExecuteNonQuery();
        await Crash(store, 203);
        Assert.That(store.ShuttleBackups(_owner, []).Single().State, Is.EqualTo("delivered"));
        await Crash(store, 204);
        Assert.That(store.ShuttleBackups(_owner, []).Single().State, Is.EqualTo("available"));
    }

    [Test]
    public async Task BootstrapImportsExistingPaidAndFreeCopiesAndSkipsBrokenIndividualMetadata()
    {
        using var store = new ParkingStore(Database); await Archive(store, "FreeCargo");
        var paidIdentity = Guid.NewGuid(); var yaml = Grid("PaidCargo").Replace(_identity.ToString(), paidIdentity.ToString());
        var purchase = store.BeginPurchase(_owner, Guid.NewGuid(), 1); store.GrantPurchase(_owner, purchase);
        store.Save(_owner, purchase.Id, new(paidIdentity, "Paid ship", "Captain", 1, 600, yaml, ParkingStore.Hash(yaml)));
        store.FinishSave(_owner, purchase.Id);
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False"); db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            DELETE FROM shuttle_backup_versions;
            INSERT INTO parking_slots(id,owner,category,ship,phase) VALUES('broken',$owner,1,'null','stored');
            INSERT INTO free_parking(identity,owner,character,revision,phase,metadata) VALUES('broken',$owner,0,'broken','stored','null');
            """;
        command.Parameters.AddWithValue("$owner", _owner.ToString()); command.ExecuteNonQuery();
        await store.ImportShuttleBackupsAsync(); await Crash(store, 203);
        Assert.That(store.ShuttleBackups(_owner, []).Select(row => row.Backup.Identity), Is.EquivalentTo(new[] { _identity, paidIdentity }));
        command.CommandText = "SELECT ship FROM parking_slots WHERE id='broken'";
        Assert.That(command.ExecuteScalar(), Is.EqualTo("null"));
        Assert.That(store.Slot(_owner, purchase.Id).Ship!.Grid, Is.EqualTo(yaml));
    }
}
