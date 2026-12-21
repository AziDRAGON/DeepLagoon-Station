using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.ShuttleParking;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using YamlDotNet.RepresentationModel;

namespace Content.Tests.Server;

[TestFixture]
public sealed class AdminShuttleRestoreTests
{
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _identity = Guid.NewGuid();
    private string _directory = "";
    private string Database => Path.Combine(_directory, "parking.db");

    [SetUp]
    public void SetUp()
    {
#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#else
        SQLitePCL.Batteries_V2.Init();
#endif
        _directory = Directory.CreateTempSubdirectory("admin-shuttle-restore-").FullName;
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        Assert.That(Path.GetDirectoryName(Path.GetFullPath(_directory)),
            Is.EqualTo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))));
        Assert.That(Path.GetFileName(_directory), Does.StartWith("admin-shuttle-restore-"));
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task FindsLatestVerifiedOwnerExportAndKeepsArchiveSelectableById()
    {
        using var store = new ParkingStore(Database);
        var old = Snapshot("2026-12-16T19:00:00Z");
        using (var db = new SqliteConnection($"Data Source={Database}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO shuttle_backup_versions VALUES($id,$owner,$ship,'Майский жук',$time,2,100,'Example','snapshot',$payload)";
            cmd.Parameters.AddWithValue("$id", old.Backup.Id);
            cmd.Parameters.AddWithValue("$owner", _owner.ToString());
            cmd.Parameters.AddWithValue("$ship", _identity.ToString());
            cmd.Parameters.AddWithValue("$time", old.Backup.SavedAt);
            cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(old.Ship));
            cmd.ExecuteNonQuery();
        }

        var newer = Snapshot("2026-12-16T19:45:00Z");
        var folder = Path.Combine(_directory, "parking-round-exports", "round-51-236", "blocked-active");
        Directory.CreateDirectory(folder);
        var yaml = Path.Combine(folder, "example.yml");
        await File.WriteAllTextAsync(yaml, newer.Ship.Grid);
        await File.WriteAllTextAsync(Path.ChangeExtension(yaml, ".json"), JsonSerializer.Serialize(new
        {
            Owner = _owner, Identity = _identity, Name = "Лето", OriginalPrice = 100,
            Checksum = newer.Ship.Checksum, Vessel = "Example",
        }));

        Assert.That((await store.FindAdminRestoreSources(Guid.NewGuid(), "жук")), Is.Empty);
        var found = (await store.FindAdminRestoreSources(_owner, "МАЙСКИЙ ЖУК")).Single();
        Assert.That(found.Backup.Id, Is.EqualTo(newer.Backup.Id));
        Assert.That(found.Backup.Name, Is.EqualTo("Лето"));
        Assert.That((await store.FindAdminRestoreSources(_owner, "")).Single(), Is.EqualTo(found));
        Assert.That(ParkingStore.SelectAdminRestoreSources(await store.ReadAdminRestoreSources(_owner), "майский").Single(),
            Is.EqualTo(found));
        Assert.That((await store.FindAdminRestoreSources(_owner, old.Backup.Id.ToUpperInvariant())).Single().Export, Is.Null);
        var ship = await store.ReadAdminRestoreSnapshot(found);
        ParkingSystem.PrepareAdminSnapshot(found.Backup, ship);
        await File.AppendAllTextAsync(yaml, "\n# changed");
        ship = await store.ReadAdminRestoreSnapshot(found);
        Assert.Throws<InvalidDataException>(() => ParkingSystem.PrepareAdminSnapshot(found.Backup, ship));
    }

    [Test]
    public void ShortCodesKeepTheSelectedSnapshotAndAreScopedToTheIssuingAdmin()
    {
        var (old, _) = Snapshot("2026-12-16T19:00:00Z");
        var (newer, _) = Snapshot("2026-12-16T19:45:00Z");
        var codes = new AdminRestoreShortCodes();
        var admin = Guid.NewGuid();
        var otherAdmin = Guid.NewGuid();
        var now = TimeSpan.FromMinutes(1);
        var oldCode = codes.Add(admin, "Owner", new(old, null), now);
        var otherCode = codes.Add(otherAdmin, "Owner", new(newer, null), now);
        var later = now + TimeSpan.FromMinutes(1);
        var newCode = codes.Add(admin, "Owner", new(newer, null), later);

        Assert.That(codes.Find(admin, oldCode.ToLowerInvariant(), later)?.Source.Backup, Is.EqualTo(old));
        Assert.That(codes.Find(admin, newCode, later)?.Source.Backup, Is.EqualTo(newer));
        Assert.That(codes.Find(otherAdmin, oldCode, later), Is.Null);
        Assert.That(codes.Find(null, oldCode, later), Is.Null);
        Assert.That(codes.ForAdmin(admin).Select(pair => pair.Key), Is.EquivalentTo(new[] { oldCode, newCode }));

        var expires = now + TimeSpan.FromMinutes(10);
        Assert.That(codes.Find(admin, oldCode, expires), Is.Null);
        codes.RemoveExpired(expires);
        Assert.That(codes.ForAdmin(admin).Select(pair => pair.Key), Is.EqualTo(new[] { newCode }));
        Assert.That(codes.Find(otherAdmin, otherCode, expires), Is.Null);
    }

    [Test]
    public async Task RestoresSoldShipOnceAndConsumesTemporaryPlaceAfterRestart()
    {
        var (backup, snapshot) = Snapshot("2026-12-16T19:45:00Z");
        var sale = new ParkingPayout(_identity, _owner, 1, 200);
        ParkingStore.AdminRestoreResult result;
        using (var store = new ParkingStore(Database))
        {
            store.QueuePayout(sale);
            var state = await store.ReadAdminRestoreState(backup);
            Assert.That(state.Sold, Is.True);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await store.CommitAdminRestore(backup, snapshot, 1, "Admin"));
            var ship = ParkingSystem.PrepareAdminSnapshot(backup, snapshot).Build(sold: true, "Crew") with { Category = 2 };
            Assert.That(ship.Identity, Is.Not.EqualTo(_identity));
            Assert.That(ship.Grid, Does.Contain("!type:Example"));
            Assert.That(ship.Grid, Does.Not.Contain(_identity.ToString()));
            var root = new YamlStream();
            root.Load(new StringReader(ship.Grid));
            Assert.That(ship.Grid, Does.Not.Contain("- invalid"));
            Assert.That(ship.Grid, Does.Contain("valid-friend"));
            result = await store.CommitAdminRestore(backup, ship, 1, "Admin");
            Assert.That(result.Temporary, Is.True);
            Assert.That(store.PendingPayouts().Single().Amount, Is.EqualTo(200));
            Assert.That((await store.CommitAdminRestore(backup, ship, 1, "Admin")).AlreadyApplied, Is.True);
        }

        using var reopened = new ParkingStore(Database);
        var slot = reopened.BeginRedeem(_owner, result.Slot, 1, preserveUpgrades: true);
        Assert.That(slot.Ship!.Identity, Is.EqualTo(result.Ship));
        Assert.That(slot.Paid, Is.True);
        Assert.That(slot.RedemptionPrice, Is.Zero);
        reopened.CompleteRedeem(_owner, result.Slot);
        Assert.That(reopened.Slots(_owner), Is.Empty);
        Assert.That((await reopened.ReadAdminRestoreState(backup)).Previous?.AlreadyApplied, Is.True);
    }

    [Test]
    public async Task UsesSmallestFittingEmptyPlaceAndRefusesAnotherCopy()
    {
        using var store = new ParkingStore(Database);
        var small = Grant(store, 1);
        var fitting = Grant(store, 2);
        var larger = Grant(store, 3);
        var (backup, ship) = Snapshot("2026-12-16T19:00:00Z");
        var result = await store.CommitAdminRestore(backup, ship, 1, "Admin");
        Assert.That(result.Slot, Is.EqualTo(fitting));
        Assert.That(result.Temporary, Is.False);
        Assert.That(store.Slot(_owner, small).Ship, Is.Null);
        Assert.That(store.Slot(_owner, larger).Ship, Is.Null);
        var (otherBackup, otherShip) = Snapshot("2026-12-16T19:45:00Z");
        Assert.ThrowsAsync<InvalidOperationException>(async () => await store.CommitAdminRestore(otherBackup, otherShip, 1, "Admin"));
        Assert.That(store.BeginRedeem(_owner, fitting, 1).RedemptionPrice, Is.EqualTo(100));
    }

    [TestCase(5, 4)]
    [TestCase(6, 6)]
    [TestCase(7, 7)]
    public void ReadsOccupiedTileBoundsWithoutLoadingEntities(int version, int stride)
    {
        var (backup, ship) = Snapshot("2026-12-16T19:00:00Z");
        var bytes = new byte[4 * stride];
        bytes[0] = 1;
        bytes[3 * stride] = 1;
        var tiles = Convert.ToBase64String(bytes);
        var yaml = ship.Grid.Replace("tilemap: { 0: Space }", "tilemap: { 0: Space, 1: FloorSteel }")
            .Replace("chunks: {}", $"chunks: {{ '-2,0': {{ ind: '-2,0', size: 2, version: {version}, tiles: {tiles} }} }}");
        var checksum = ParkingStore.Hash(yaml);
        var prepared = ParkingSystem.PrepareAdminSnapshot(backup with { Id = checksum.ToLowerInvariant() },
            ship with { Grid = yaml, Checksum = checksum });
        Assert.That(ParkingSystem.ReadAdminHull(prepared, ["Space"]), Is.EqualTo((2, 2f, 2f)));
    }

    [Test]
    public void AdminRestorePreservesTheRoundOfStoredEquipment()
    {
        var (backup, ship) = Snapshot("2026-12-16T19:00:00Z");
        var shift = Guid.NewGuid();
        var restored = ParkingSystem.PrepareAdminSnapshot(backup, ship with { SavedShift = shift }).Build(sold: false, "Crew");
        Assert.That(restored.SavedShift, Is.EqualTo(Guid.Empty));
        Assert.That(restored.IsEquipmentFrom(shift), Is.True);
        Assert.That(restored.IsEquipmentFrom(Guid.NewGuid()), Is.False);
    }

    private Guid Grant(ParkingStore store, int category)
    {
        var purchase = store.BeginPurchase(_owner, Guid.NewGuid(), category);
        store.GrantPurchase(_owner, purchase);
        return purchase.Id;
    }

    private (ShuttleBackup Backup, StoredShuttle Ship) Snapshot(string date)
    {
        var grid = $$"""
            meta:
              time: '{{date}}'
            grids: [1]
            maps: []
            tilemap: { 0: Space }
            entities:
            - proto: ''
              entities:
              - uid: 1
                components:
                - type: MapGrid
                  chunks: {}
                - type: ParkingShuttle
                  owner: {{_owner}}
                  identity: {{_identity}}
                  parkingProfile: 42
                  originFaction: None
                  originalPrice: 100
                - type: ParkingOriginal
                  shuttle: {{_identity}}
                - type: Example
                  value: !type:Example {name: valid-friend}
            - proto: DehydratedSpaceCarp
              entities:
              - uid: 2
                components:
                - type: FactionException
                  ignored: [invalid, 1]
            """;
        var hash = ParkingStore.Hash(grid);
        return (new(hash.ToLowerInvariant(), _owner, _identity, "Майский жук", date, 2, 100, "Example"),
            new(_identity, "Майский жук", "Crew", 2, 100, grid, hash));
    }
}
