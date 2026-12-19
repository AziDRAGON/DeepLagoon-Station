using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Moq;
using NUnit.Framework;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;

namespace Content.Tests._DeepLagoon;

[TestFixture]
public sealed class PrivateLoadoutDatabaseTests
{
    [Test]
    public void PostgresCreatesJournalWithPerItemRevision()
    {
        using var db = new PostgresServerDbContext(new DbContextOptionsBuilder<PostgresServerDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused").Options);
        Assert.That(db.Database.HasPendingModelChanges(), Is.False);
        var sql = db.GetService<IMigrator>().GenerateScript("20261128010000_LagoonEconomyPrefixIndex", "20261219120000_PrivateLoadouts");
        Assert.That(sql, Does.Contain("CREATE TABLE private_loadout_changes"));
        Assert.That(sql, Does.Contain("PRIMARY KEY (item, revision)"));
        Assert.That(sql, Does.Contain("user_id uuid NOT NULL"));
    }

    [Test]
    public async Task RegrantDoesNotRestoreOldSelectionEvenAfterDelayedSave()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<SqliteServerDbContext>().UseSqlite(connection).Options;
        ServerDbSqlite Open() => new(() => options, true, Mock.Of<IConfigurationManager>(), true, Mock.Of<ISawmill>());
        var db = Open();
        var user = new NetUserId(Guid.NewGuid());
        var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
        await db.InitPrefsAsync(user, profile);
        await db.UpdatePlayerRecord(user, "Before", IPAddress.Loopback, null);
        const string item = "PrivateCap";
        await db.ChangePrivateLoadout(item, new(user.UserId, true, 0, "admin", ""));
        await db.ChangePrivateLoadout("Another", new(user.UserId, true, 0, "admin", ""));
        var role = new RoleLoadout(PersonalLoadoutSystem.Role);
        role.SelectedLoadouts["Hats"] =
        [
            new Loadout { Prototype = item, Customization = new PersonalLoadoutCustomization { Description = "Keep this" } },
            new Loadout { Prototype = "PublicHat" }
        ];
        var draft = profile.WithLoadout(role);
        await db.SaveCharacterSlotAsync(user, draft, 0, [item]);
        await db.UpdatePlayerRecord(user, "After", IPAddress.Loopback, null);
        var details = await db.GetPrivateLoadoutDetails(item, 0);
        Assert.That(details.Owners.Single().Name, Is.EqualTo("After"));
        Assert.That(details.History.Single().Account, Is.EqualTo("Before"));
        await db.ChangePrivateLoadout(item, new(user.UserId, false, 1, "admin", "expired"));
        await db.SaveCharacterSlotAsync(user, draft, 0, [item]);
        var reopened = Open();
        Assert.That(await reopened.GetPrivateLoadouts(user, default), Is.EquivalentTo(new[] { "Another" }));
        await reopened.ChangePrivateLoadout(item, new(user.UserId, true, 2, "admin", ""));
        var saved = (HumanoidCharacterProfile) (await reopened.GetPlayerPreferencesAsync(user))!.Characters[0];
        var savedRole = saved.Loadouts[PersonalLoadoutSystem.Role];
        Assert.That(savedRole.SelectedLoadouts["Hats"].Single().Prototype.Id, Is.EqualTo("PublicHat"));
        Assert.That(savedRole.Customizations[item].Description, Is.EqualTo("Keep this"));
    }
}
