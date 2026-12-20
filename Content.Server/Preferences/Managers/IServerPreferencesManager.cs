using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared.Preferences;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server.Preferences.Managers
{
    public interface IServerPreferencesManager
    {
        void Init();

        Task LoadData(ICommonSession session, CancellationToken cancel);
        void FinishLoad(ICommonSession session);
        void SendPreferences(ICommonSession session);
        void ChangePrivateAccess(NetUserId user, string item, bool grant);
        void OnClientDisconnected(ICommonSession session);

        bool TryGetCachedPreferences(NetUserId userId, [NotNullWhen(true)] out PlayerPreferences? playerPreferences);
        PlayerPreferences GetPreferences(NetUserId userId);
        PlayerPreferences? GetPreferencesOrNull(NetUserId? userId);
        IEnumerable<KeyValuePair<NetUserId, ICharacterProfile>> GetSelectedProfilesForPlayers(List<NetUserId> userIds);
        bool HavePreferencesLoaded(ICommonSession session);
        Task RefreshPreferencesAsync(ICommonSession session, CancellationToken cancel);
        Task SetProfile(NetUserId userId, int slot, ICharacterProfile profile,
            bool authoritative = true, bool persist = true); // Mono

        /// <summary>Updates only a confirmed database balance on the same already-validated cached profile.</summary>
        bool TryUpdateCachedBankBalance(NetUserId userId, int slot, HumanoidCharacterProfile expectedProfile, long balance);
    }
}
