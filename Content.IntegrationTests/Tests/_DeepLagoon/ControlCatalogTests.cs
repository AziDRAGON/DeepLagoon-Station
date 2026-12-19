#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.IO.Compression;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.Control;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Shared._DeepLagoon.Apartments;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ControlCatalogTests
{
    private static string? Summary(StoredShuttle? ship)
    {
        if (ship == null)
            return null;
        // The parking trigger stores the same JSON without the large grid payload.
        var summary = JsonSerializer.SerializeToNode(ship)!.AsObject();
        summary.Remove(nameof(StoredShuttle.Grid));
        return summary.ToJsonString();
    }

    private static Dictionary<string, object?> Row(Guid owner, Guid id, int category, StoredShuttle? ship = null) => new()
    {
        ["id"] = id.ToString(), ["owner"] = owner.ToString(), ["category"] = category,
        ["ship"] = ship == null ? null : JsonSerializer.Serialize(ship), ["phase"] = ship == null ? "empty" : "stored",
        ["operation"] = "", ["character"] = -1, ["paid"] = 0, ["preserve_upgrades"] = 0, ["redemption_price"] = 0,
        ["summary"] = Summary(ship)
    };

    [Test]
    public async Task ParkingHotWritesAreReplaySafeRetireOldIdentityAndRejectStaleState()
    {
        using var store = new ParkingStore(":memory:");
        var owner = Guid.NewGuid(); var slot = Guid.NewGuid();
        var grant = new ParkingControlRequest { Action = "grant", Owner = owner, Id = slot, Operation = Guid.NewGuid(), Category = 2, PayloadHash = new string('a',64) };
        Assert.That(await store.ControlMutateAsync(grant, null), Is.True);
        Assert.That(await store.ControlMutateAsync(grant, null), Is.False);
        var text = "synthetic grid snapshot";
        var ship = new StoredShuttle(Guid.NewGuid(), "Test", "Owner", 1, 1000, text, ParkingStore.Hash(text), Vessel: "SyntheticVessel");
        var import = new ParkingControlRequest { Action = "import", Owner = owner, Id = slot, Operation = Guid.NewGuid(),
            Expected = ParkingStore.ControlRevision(Row(owner, slot, 2)), PayloadHash = new string('b',64) };
        Assert.That(await store.ControlMutateAsync(import, ship), Is.True);
        Assert.That(store.Slot(owner, slot).Ship!.Identity, Is.EqualTo(ship.Identity));
        var stale = new ParkingControlRequest { Action = "clear", Owner = owner, Id = slot, Operation = Guid.NewGuid(), Expected = import.Expected, PayloadHash = new string('c',64) };
        Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ControlMutateAsync(stale, null));
        stale.Expected = ParkingStore.ControlRevision(Row(owner, slot, 2, ship));
        Assert.That(await store.ControlMutateAsync(stale, null), Is.True);
        Assert.That(store.Slot(owner, slot).Ship, Is.Null);
        var witness = await store.CrashWitnessAsync(owner, [ship.Identity]);
        Assert.That(witness.Retired, Does.Contain(ship.Identity));
        Assert.That(witness.Stored, Is.Empty);
        Assert.That(await store.ControlMutateAsync(stale, null), Is.False);
    }

    [Test]
    public async Task CatalogDocumentSurvivesReloadWithPrivateOwnerAndAudit()
    {
        var folder = Path.Combine(Path.GetTempPath(), "control-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "catalog.json");
        var owner = Guid.NewGuid().ToString();
        var doc = new ApartmentControlDocument { Revision = 7 };
        doc.Entries["template:Private"] = new() { Kind = "template", Id = "Private", OwnerUid = owner, GrantOnly = true };
        doc.History.Add(new() { Operation = Guid.NewGuid().ToString(), Reason = "Personal grant", GrantOwner = owner, Granted = true });
        await doc.Save(path);
        var loaded = ApartmentControlDocument.Load(path);
        Assert.Multiple(() =>
        {
            Assert.That(loaded.Revision, Is.EqualTo(7));
            Assert.That(loaded.Entries["template:Private"].OwnerUid, Is.EqualTo(owner));
            Assert.That(loaded.History.Single().Granted, Is.True);
        });
        File.Delete(path); Directory.Delete(folder);
    }

    [Test]
    public async Task NewPrivateTemplateIsValidatedGrantedAndCannotBeSelectedOrGrantedByAnotherOwner()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true, InLobby = true });
        ApartmentSystem apartments = default!; Guid owner = default;
        await pair.Server.WaitPost(() =>
        {
            apartments = pair.Server.System<ApartmentSystem>();
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            owner = pair.Server.PlayerMan.Sessions.Single().UserId.UserId;
        });
        async Task<object> Send(ApartmentControlRequest request)
        {
            Task<object> pending = default!;
            await pair.Server.WaitPost(() => pending = apartments.ControlCatalog(JsonSerializer.SerializeToElement(request, ControlApiSystem.Json)));
            for (var i = 0; i < 2000 && !pending.IsCompleted; i++) { await pair.RunTicksSync(1); await Task.Delay(1); }
            return await pending.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var listing = (JsonElement) await Send(new());
        var id = "ControlPrivate" + Guid.NewGuid().ToString("N");
        var tiles = new byte[16*16*7];
        for (var y = 0; y < 5; y++) for (var x = 0; x < 5; x++) BinaryPrimitives.WriteInt32LittleEndian(tiles.AsSpan((y*16+x)*7,4), 1);
        var yaml = "meta: {format: 7, category: Grid, entityCount: 1}\nmaps: []\ngrids: [1]\norphans: [1]\nnullspace: []\ntilemap: {0: Space, 1: FloorWood}\nentities:\n- proto: ''\n  entities:\n  - uid: 1\n    components:\n    - type: Transform\n      parent: invalid\n    - type: MapGrid\n      chunks:\n        0,0:\n          ind: 0,0\n          size: 16\n          version: 7\n          tiles: " + Convert.ToBase64String(tiles) + "\n";
        yaml = yaml.Replace("entityCount: 1", "entityCount: 2") +
            "- proto: DLApartmentElevatorPanel\n  entities:\n  - uid: 2\n    components:\n    - type: Transform\n      parent: 1\n      pos: 2.5,4.5\n      anchored: true\n";
        using var zipped = new MemoryStream();
        using (var compressor = new ZLibStream(zipped, CompressionMode.Compress, true)) compressor.Write(Encoding.UTF8.GetBytes(yaml));
        var request = new ApartmentControlRequest { Action = "save", ExpectedRevision = listing.GetProperty("revision").GetInt32(),
            Operation = Guid.NewGuid(), Reason = "Individual apartment test", Confirmed = true, YamlZ = Convert.ToBase64String(zipped.ToArray()),
            Entry = new() { Kind = "template", Id = id, Name = "Индивидуальная квартира", Width = 5, Height = 5,
                ArrivalX = 1, ArrivalY = 1, OwnerUid = owner.ToString(), Category = "Личные", Enabled = true } };
        await Send(request);
        await pair.Server.WaitPost(() =>
        {
            var lookup = typeof(ApartmentSystem).GetMethod("Template", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var allowed = typeof(ApartmentSystem).GetMethod("CanSelectTemplate", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var template = (ApartmentTemplatePrototype) lookup.Invoke(apartments, [id])!;
            Assert.That((bool) allowed.Invoke(apartments, [new NetUserId(owner), template])!, Is.True);
            Assert.That((bool) allowed.Invoke(apartments, [new NetUserId(Guid.NewGuid()), template])!, Is.False);
            var live = (ApartmentLiveCatalog) typeof(ApartmentSystem).GetMethod("LiveCatalog", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(apartments, [template])!;
            Assert.That(live.Template.Definition().ID, Is.EqualTo(id));
            Assert.That(live.Furniture.Count, Is.GreaterThan(0));
        });
        await Send(request);
        var current = (JsonElement) await Send(new());
        Assert.That(current.GetProperty("revision").GetInt32(), Is.EqualTo(listing.GetProperty("revision").GetInt32()+1));
        var invalid = new ApartmentControlRequest { Action = "grant", ExpectedRevision = current.GetProperty("revision").GetInt32(),
            Operation = Guid.NewGuid(), Reason = "Wrong owner test", Confirmed = true, OwnerUid = Guid.NewGuid().ToString(), Entry = new() { Id = id } };
        Assert.ThrowsAsync<ArgumentException>(async () => await Send(invalid));
        await pair.CleanReturnAsync();
    }
}
