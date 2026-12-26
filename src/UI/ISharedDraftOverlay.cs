using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using SharedRewardRps.Net;

namespace SharedRewardRps.UI;

internal interface ISharedDraftOverlay : IOverlayScreen
{
    void ShowRound(int round, RoundOpen open, IReadOnlyDictionary<int, int> votes, int? localSeat, bool acceptingVotes,
        int seconds, IReadOnlySet<int> unavailable, IReadOnlyDictionary<int, int> confirmed, bool pending, bool redraft);

    void RestoreAwards(int[] recipients);
    void ShowNetworkStatus(bool approved);

    Task ShowResult(DraftRound result, CancellationToken token);
}
