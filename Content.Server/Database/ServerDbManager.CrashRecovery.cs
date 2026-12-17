using System.Threading.Tasks;

namespace Content.Server.Database;

public partial interface IServerDbManager
{
    Task<int[]> IssuedRecoveryProfiles(string scope, int round, Guid user);
    Task<Guid[]> ExistingRecoveryAssets(string scope, Guid run, Guid[] identities);
    Task<RecoveryClaim> ClaimManualRecovery(string scope, Guid source, Guid destination, Guid user, int profile,
        int round, int targetProfile, ManualRecoveryRequest request);
    Task<bool> CanReassignRecoveryProfile(Guid user, int sourceProfile, int destinationProfile);
    Task AcknowledgeCrashRecoveryDelivery(string scope, Guid run, Guid source, Guid user, int profile);
    Task<RecoveryBoot> BootCrashRecovery(string scope, Guid run, bool insurance = true);
    Task WriteCrashRecovery(string scope, Guid run, RecoveryAsset[] assets, RecoveryPurchase[] purchases, int round = 0);
    Task CloseCrashRecovery(string scope, Guid run, bool endRound = false);
    Task<int?> GetRecoveryProfile(Guid user, int slot);
    Task<RecoveryIncident> ReadCrashRecovery(string scope, Guid run);
    Task<RecoveryClaim> ClaimCrashRecovery(string scope, Guid incident, Guid destination, Guid user, int profile, Guid[] assets, Guid[] refunds, int round = 0, int destinationProfile = 0, Guid[]? defaultItems = null, bool external = false);
}

public sealed partial class ServerDbManager
{
    public Task<int[]> IssuedRecoveryProfiles(string scope, int round, Guid user)
        => RunRecoveryCommand(() => _db.IssuedRecoveryProfiles(scope, round, user));
    public Task<Guid[]> ExistingRecoveryAssets(string scope, Guid run, Guid[] identities)
        => RunRecoveryCommand(() => _db.ExistingRecoveryAssets(scope, run, identities));
    public Task<RecoveryClaim> ClaimManualRecovery(string scope, Guid source, Guid destination, Guid user, int profile,
        int round, int targetProfile, ManualRecoveryRequest request)
        => RunRecoveryCommand(() => _db.ClaimManualRecovery(scope, source, destination, user, profile, round, targetProfile, request));
    public Task<bool> CanReassignRecoveryProfile(Guid user, int sourceProfile, int destinationProfile)
        => RunRecoveryCommand(() => _db.CanReassignRecoveryProfile(user, sourceProfile, destinationProfile));
    public Task AcknowledgeCrashRecoveryDelivery(string scope, Guid run, Guid source, Guid user, int profile)
        => _synchronous ? RunDbCommand(() => _db.AcknowledgeCrashRecoveryDelivery(scope, run, source, user, profile))
            : Task.Run(() => RunDbCommand(() => _db.AcknowledgeCrashRecoveryDelivery(scope, run, source, user, profile)));
    private Task<T> RunRecoveryCommand<T>(Func<Task<T>> command)
        => _synchronous ? RunDbCommand(command) : Task.Run(() => RunDbCommand(command));
    public Task<RecoveryBoot> BootCrashRecovery(string scope, Guid run, bool insurance = true) => RunRecoveryCommand(() => _db.BootCrashRecovery(scope, run, insurance));
    public Task WriteCrashRecovery(string scope, Guid run, RecoveryAsset[] assets, RecoveryPurchase[] purchases, int round = 0)
        => RunDbCommand(() => _db.WriteCrashRecovery(scope, run, assets, purchases, round));
    public Task CloseCrashRecovery(string scope, Guid run, bool endRound = false) => RunDbCommand(() => _db.CloseCrashRecovery(scope, run, endRound));
    public Task<int?> GetRecoveryProfile(Guid user, int slot) => RunRecoveryCommand(() => _db.GetRecoveryProfile(user, slot));
    public Task<RecoveryIncident> ReadCrashRecovery(string scope, Guid run) => RunRecoveryCommand(() => _db.ReadCrashRecovery(scope, run));
    public Task<RecoveryClaim> ClaimCrashRecovery(string scope, Guid incident, Guid destination, Guid user, int profile, Guid[] assets, Guid[] refunds, int round = 0, int destinationProfile = 0, Guid[]? defaultItems = null, bool external = false)
        => RunRecoveryCommand(() => _db.ClaimCrashRecovery(scope, incident, destination, user, profile, assets, refunds, round, destinationProfile, defaultItems, external));
}

public abstract partial class ServerDbBase
{
    public async Task<int[]> IssuedRecoveryProfiles(string scope, int round, Guid user)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.IssuedProfiles(db.DbContext, scope, round, user);
    }

    public async Task<Guid[]> ExistingRecoveryAssets(string scope, Guid run, Guid[] identities)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.ExistingAssets(db.DbContext, scope, run, identities);
    }

    public async Task<RecoveryClaim> ClaimManualRecovery(string scope, Guid source, Guid destination, Guid user, int profile,
        int round, int targetProfile, ManualRecoveryRequest request)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.Claim(db.DbContext, scope, source, destination, user, profile,
            Array.ConvertAll(request.Assets, a => a.Identity), request.Refunds, round: round, destinationProfile: targetProfile,
            defaultItems: Array.ConvertAll(Array.FindAll(request.Assets, a => a.Data.Length == 0), a => a.Identity), manual: request);
    }

    public async Task<bool> CanReassignRecoveryProfile(Guid user, int sourceProfile, int destinationProfile)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.CanReassignProfile(db.DbContext, user, sourceProfile, destinationProfile);
    }
    public async Task AcknowledgeCrashRecoveryDelivery(string scope, Guid run, Guid source, Guid user, int profile)
    {
        await using var db = await GetDb();
        await CrashRecoveryOperations.AcknowledgeDelivery(db.DbContext, scope, run, source, user, profile);
    }
    public async Task<RecoveryIncident> ReadCrashRecovery(string scope, Guid run)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.ReadIncident(db.DbContext, scope, run);
    }
    public async Task<RecoveryBoot> BootCrashRecovery(string scope, Guid run, bool insurance = true)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.Boot(db.DbContext, scope, run, DateTime.UtcNow, insurance: insurance);
    }
    public async Task WriteCrashRecovery(string scope, Guid run, RecoveryAsset[] assets, RecoveryPurchase[] purchases, int round = 0)
    {
        await using var db = await GetDb();
        await CrashRecoveryOperations.Write(db.DbContext, scope, run, assets, purchases, DateTime.UtcNow, round: round);
    }
    public async Task CloseCrashRecovery(string scope, Guid run, bool endRound = false)
    {
        await using var db = await GetDb();
        await CrashRecoveryOperations.Close(db.DbContext, scope, run, DateTime.UtcNow, endRound: endRound);
    }
    public async Task<int?> GetRecoveryProfile(Guid user, int slot)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.ProfileId(db.DbContext, user, slot);
    }
    public async Task<RecoveryClaim> ClaimCrashRecovery(string scope, Guid incident, Guid destination, Guid user, int profile, Guid[] assets, Guid[] refunds, int round = 0, int destinationProfile = 0, Guid[]? defaultItems = null, bool external = false)
    {
        await using var db = await GetDb();
        return await CrashRecoveryOperations.Claim(db.DbContext, scope, incident, destination, user, profile, assets, refunds, round: round, destinationProfile: destinationProfile, defaultItems: defaultItems, external: external);
    }
}
