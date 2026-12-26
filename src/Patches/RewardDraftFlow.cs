using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SharedRewardRps.Compat;
using SharedRewardRps.Config;
using SharedRewardRps.Net;
using SharedRewardRps.UI;
using STS2RitsuLib;
using STS2RitsuLib.Networking.ManagedActions;

namespace SharedRewardRps.Patches;

internal sealed class RewardDraftFlow : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(20);
    private const int Skip = DraftChoice.Skip;

    private readonly RunState _run;
    private readonly INetGameService _net;
    private readonly RunLobby? _lobby;
    private readonly ulong _localNetId;
    private readonly ulong _authority;
    private RuntimeConfigSnapshot _config;
    private readonly int _aiCount;
    private readonly DraftRoom _room;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly TaskCompletionSource _commitDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<int, DraftParticipant> _players = new();
    private readonly Dictionary<ulong, ulong> _ready = new();
    private readonly Dictionary<ulong, long> _lastPulse = [];
    private readonly HashSet<ulong> _commitAcks = [];
    private bool _preparing;
    private bool _prepareSent;
    private bool _approved;
    private bool _cancelRequested;
    private bool _closed;
    private int _generation;
    private long _lastHostMessage;
    private readonly HashSet<ulong> _roundAcks = [];
    private readonly HashSet<ulong> _disconnected = [];
    private readonly Queue<Packet> _clientInbox = new();
    private readonly Queue<IRewardMessage> _voteUpdates = new();
    private readonly Dictionary<int, uint> _remoteVoteRevisions = new();
    private readonly Dictionary<int, HashSet<ModelId>> _initialBlocked = new();
    private readonly Dictionary<int, HashSet<ModelId>> _blockedRelics = new();

    private readonly Dictionary<int, CardPoolModel> _cardClasses = new();

    private ConfigSync? _hostOffer;
    private ISharedDraftOverlay? _overlay;
    private DraftItem[][] _pools = [];
    private CardDraftPool[] _cardPools = [];
    private SortedDictionary<int, int>[] _alternatives = [];
    private int[][] _recipients = [];
    private ulong _fingerprint;
    private int? _localSeat;
    private SharedDraftSession<DraftItem>? _session;
    private RoundOpen? _open;
    private readonly Dictionary<int, int> _clientVotes = new();
    private int _slot = -1;
    private int _round = -1;
    private Vote? _pendingVote;
    private uint _localVoteRevision;
    private long _openedAt;
    private long? _routeMissingSince;
    private bool _collecting;
    private bool _committing;
    private bool _applyingAwards;
    private bool _disposed;
    private int _lastPresentedSlot = -1;

    internal CombatRoom Room { get; }
    internal DraftKind Kind { get; }
    private string RewardName => Kind == DraftKind.Card ? "card" : "relic";
    internal CancellationToken Token => _token;
    internal bool IsRoomActive => RunManager.Instance.IsInProgress && !RunManager.Instance.IsCleaningUp
        && ReferenceEquals(RunManager.Instance.NetService, _net) && _run.CurrentRoom == Room;
    internal bool IsCurrent => !_disposed && !_token.IsCancellationRequested && IsRoomActive;

    private bool IsClient => _net is NetClientGameService;
    private ISharedDraftOverlay? ActiveOverlay => _overlay is Control control && IsCurrent
        && GodotObject.IsInstanceValid(control) && !control.IsQueuedForDeletion() && control.IsInsideTree()
        ? _overlay : null;

    internal RewardDraftFlow(CombatRoom room, RunState run, INetGameService net, RunLobby? lobby,
        RuntimeConfigSnapshot config, int ai, DraftKind kind)
    {
        Room = room;
        Kind = kind;
        _run = run;
        _net = net;
        _lobby = lobby;
        _localNetId = net.NetId;
        _authority = net is NetClientGameService client ? client.HostNetId : _localNetId;
        _config = config;
        _aiCount = RewardsInterceptPatches.SoloAiCount(run, net.Type, ai);
        _room = DraftRoom.From(run.RunLocation);
        _token = _lifetime.Token;

        if (net is NetHostGameService && lobby is not null)
            lobby.RemotePlayerDisconnected += OnPeerDisconnected;
        if (net is NetClientGameService clientService)
            clientService.Disconnected += OnHostDisconnected;
    }

    internal async Task<bool> Draft(IReadOnlyList<RewardsSet> sets)
    {
        try
        {
            _token.ThrowIfCancellationRequested();
            if (IsClient || Enabled(_config))
            {
                try
                {
                    BuildPools(sets);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _pools = [];
                    RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Could not prepare the shared {RewardName} pool: {exception.Message}");
                }
            }
            if (IsClient)
                await RunClient();
            else
                await RunAuthority();

            return IsCurrent
                && (!IsClient || _net.IsConnected);
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested || (IsClient && !_net.IsConnected))
        {
            return false;
        }
        finally
        {
            _closed = true;
            _collecting = false;
            _preparing = false;
            CloseOverlay();
        }
    }

    internal void Receive(ulong sender, Packet packet)
    {
        if (!IsCurrent || packet.Room != _room || packet.Kind != Kind)
            return;

        if (IsClient)
        {
            if (!_closed && !_applyingAwards && _net.IsConnected && sender == _authority)
            {
                _lastHostMessage = Stopwatch.GetTimestamp();
                if (_clientInbox.Count >= 128 && packet.Message is not ConfigSync { Draft: false })
                {
                    // A truncated round cannot safely be acknowledged.
                    RequestCancel();
                    return;
                }
                _clientInbox.Enqueue(packet);
                SignalChange();
            }
            return;
        }

        if (!ConnectedPeers().Contains(sender))
            return;

        _lastPulse[sender] = Stopwatch.GetTimestamp();
        switch (packet.Message)
        {
            case CancelRequest when !_closed && !_committing && _hostOffer is { Draft: true }:
                _cancelRequested = true;
                SignalChange();
                break;
            case CommitReady when _preparing && AtCurrentRound(packet) && _commitAcks.Add(sender):
                SignalChange();
                break;
            case Hello when _hostOffer is not null:
                var offer = _committing && _disconnected.Contains(sender) ? _hostOffer with { Draft = false } : _hostOffer;
                SidecarProtocol.SendToPeer(sender, PacketFor(offer, -1, -1));
                // An accepted packet can still disappear while the sidecar reconnects.
                // Replay the current voting state when the peer reports an older round.
                if (offer.Draft && _collecting && _open is { } open && _session is { } session
                    && !AtCurrentRound(packet) && _ready.GetValueOrDefault(sender) == _fingerprint)
                {
                    int elapsed = (int)Math.Min(ModSettingsModel.MaxTimeout, Stopwatch.GetElapsedTime(_openedAt).TotalSeconds);
                    SidecarProtocol.SendToPeer(sender, PacketFor(open with { ElapsedSeconds = elapsed }, _slot, _round));
                    foreach (var (seat, item) in session.Votes)
                        SidecarProtocol.SendToPeer(sender, PacketFor(
                            new Vote(seat, item, _remoteVoteRevisions.GetValueOrDefault(seat)), _slot, _round));
                }
                break;
            case Ready ready when _hostOffer is { Draft: true } && !_committing:
                _ready[sender] = ready.Fingerprint;
                SignalChange();
                break;
            case Vote { Seat: Skip, Revision: > 0 } vote when _collecting && AtCurrentRound(packet):
                if (_players.Values.FirstOrDefault(player => player.NetId == sender) is { } player
                    && !_disconnected.Contains(sender))
                {
                    if (_remoteVoteRevisions.GetValueOrDefault(player.Seat) == vote.Revision
                        && _session?.Votes.GetValueOrDefault(player.Seat) == vote.Item)
                        SidecarProtocol.SendToPeer(sender, PacketFor(vote with { Seat = player.Seat }, _slot, _round));
                    else
                        AcceptVote(player.Seat, vote.Item, vote.Revision);
                }
                break;
            case RoundAck when !_collecting && AtCurrentRound(packet) && _roundAcks.Add(sender):
                SignalChange();
                break;
        }
    }

    internal async Task ApplyCommit(ulong owner, DraftCommit commit)
    {
        if (_closed || !IsCurrent || owner != _authority || commit.Room != _room || commit.Kind != Kind || _committing)
            return;

        // Empty managed plans only relay a coordinated pre-submit cancellation.
        // They also reach clients whose sidecar failed just after the final handshake.
        if (commit.Slots.Length == 0)
        {
            if (IsClient && commit.Fingerprint == _fingerprint)
            {
                _closed = true;
                _commitDone.TrySetResult();
                SignalChange();
            }
            return;
        }
        if (IsClient && !_approved)
            return;

        _committing = true;
        try
        {
            _token.ThrowIfCancellationRequested();
            _applyingAwards = true;
            CloseOverlay();
            if (_pools.Length == 0 || commit.Fingerprint != _fingerprint || !ValidCommit(commit.Slots))
                throw new InvalidDataException($"The shared {RewardName} award does not match the prepared pool.");

            if (Kind == DraftKind.Card)
                await RewardAwardExecutor.ApplyCards(_cardPools, commit.Slots, _run, _token);
            else
                await RewardAwardExecutor.ApplyRelics(_pools, commit.Slots, _players, _token);

            _commitDone.TrySetResult();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
            _commitDone.TrySetCanceled(_token);
        }
        catch (Exception exception)
        {
            _commitDone.TrySetException(exception);
            throw;
        }
        finally
        {
            SignalChange();
        }
    }

    // The flow and its deferred callbacks run on the Godot thread. Capture the signal before
    // checking state so changes during an awaited operation also wake the current iteration.
    private void SignalChange()
    {
        var previous = Interlocked.Exchange(ref _changed, new(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.SetResult();
    }

    private static async Task WaitForChange(Task changed, TimeSpan maxWait, CancellationToken token)
    {
        if (!changed.IsCompleted)
            await Task.WhenAny(changed, Task.Delay(maxWait, token));
        token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_net is NetHostGameService && _lobby is not null)
            _lobby.RemotePlayerDisconnected -= OnPeerDisconnected;
        if (_net is NetClientGameService client)
            client.Disconnected -= OnHostDisconnected;
        try
        {
            _lifetime.Cancel();
        }
        finally
        {
            _lifetime.Dispose();
            CloseOverlay();
        }
    }

    private void OnHostDisconnected(NetErrorInfo _) => Callable.From(() =>
    {
        if (!IsCurrent)
            return;

        _lifetime.Cancel();
        CloseOverlay();
    }).CallDeferred();

    private void OnPeerDisconnected(ulong peer) => Callable.From(() =>
    {
        if (!IsCurrent)
            return;

        _disconnected.Add(peer);
        _ready.Remove(peer);
        SignalChange();
    }).CallDeferred();

    private void BuildPools(IReadOnlyList<RewardsSet> sets)
    {
        if (Kind == DraftKind.Card && !Sts2ApiCompat.CardDraftSupported)
            return;

        var living = sets.Where(set => !set.Player.Creature.IsDead)
            .OrderBy(set => _run.GetPlayerSlotIndex(set.Player)).ToArray();
        if (!RewardsInterceptPatches.HasDraftParticipants(_run.Players.Count, living.Length, _aiCount))
            return;

        int[] seats = living.Select(set => _run.GetPlayerSlotIndex(set.Player)).ToArray();
        bool isSingleplayer = _net.Type == NetGameType.Singleplayer;
        for (int i = 0; i < living.Length; i++)
        {
            var player = living[i].Player;
            int seat = seats[i];
            bool isLocal = player.NetId == _localNetId;
            string label = DraftOverlayText.ResolvePlayerName(
                _net.Platform, isSingleplayer, isLocal, player.NetId, player.Character.Title.GetFormattedText());
            _players.Add(seat, new(seat, player.NetId, player, label));
            if (isLocal)
                _localSeat = seat;
        }

        var avatar = living[0].Player;
        var debugCharacters = new Dictionary<int, CharacterModel>();
        if (Kind == DraftKind.Card && _aiCount > 0)
        {
            var characters = CardDraftPool.DebugCharacters(avatar.Character, _aiCount);
            for (int i = 0; i < characters.Length; i++)
                debugCharacters.Add(_run.Players.Count + i, characters[i]);
        }
        for (int i = 0; i < _aiCount; i++)
        {
            int seat = _run.Players.Count + i;
            debugCharacters.TryGetValue(seat, out var character);
            _players.Add(seat, new(seat, null, avatar, $"AI {i + 1}", character));
        }
        foreach (var (seat, participant) in _players)
            _cardClasses[seat] = debugCharacters.GetValueOrDefault(seat, participant.Avatar.Character).CardPool;

        if (Kind == DraftKind.Card)
        {
            if (_run.CurrentMapPointHistoryEntry is null)
                return;

            var debugRng = debugCharacters.Count > 0 ? RitsuLibFramework.GetModRunRng(_run, ModEntry.ModId, "shared_rps") : null;
            _cardPools = CardDraftPool.Build(living, seats, _run, debugCharacters, debugRng);
            _pools = _cardPools.Select(pool => (DraftItem[])pool.Items).ToArray();
        }
        else
            _pools = BuildRelicPools(living, seats);

        if (_net.Type != NetGameType.Singleplayer && SidecarMessages.CommitSize(_pools.Select(pool => pool.Length),
                Kind == DraftKind.Card ? living.Length : 0) > RitsuLibManagedNetActions.MaxPayloadBytes)
        {
            _pools = [];
            return;
        }

        _recipients = _pools.Select(pool => Enumerable.Repeat(Skip, pool.Length).ToArray()).ToArray();
        _alternatives = _pools.Select(_ => new SortedDictionary<int, int>()).ToArray();
        _fingerprint = PoolFingerprint();
    }

    private ulong PoolFingerprint()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(_pools.Length);
        if (Kind == DraftKind.Card)
        {
            foreach (var pool in _cardPools)
                pool.WriteFingerprint(writer);
        }
        else
        {
            foreach (var (seat, ids) in _initialBlocked.OrderBy(p => p.Key))
            {
                writer.Write(seat);
                writer.Write(ids.Count);
                foreach (string id in ids.Select(id => id.ToString()).Order(StringComparer.Ordinal))
                    writer.Write(id);
            }
            foreach (var pool in _pools)
            {
                writer.Write(pool.Length);
                foreach (var item in pool.Cast<RelicDraftItem>())
                {
                    writer.Write(item.OwnerSeat);
                    writer.Write(item.Reward.Player.NetId);
                    writer.Write(item.Reward.Relic!.Id.ToString());
                }
            }
        }
        return BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(stream.ToArray()));
    }

    private RelicDraftItem[][] BuildRelicPools(RewardsSet[] living, int[] seats)
    {
        var relics = living.Select(set => set.Rewards.OfType<RelicReward>().ToArray()).ToArray();
        int common = relics.Min(list => list.Length);
        if (common == 0 || common > SidecarMessages.MaxSlots || relics.Any(list => list.Take(common).Any(reward =>
                reward.Relic is null || reward.ParentRewardSet is not null)))
            return [];

        for (int i = 0; i < living.Length; i++)
            _blockedRelics[seats[i]] = living[i].Player.Relics.Select(relic => relic.Id)
                .Concat(relics[i].Skip(common).Select(reward => reward.Relic?.Id).OfType<ModelId>()).ToHashSet();

        foreach (var (seat, ids) in _blockedRelics)
            _initialBlocked[seat] = new(ids);

        return Enumerable.Range(0, common).Select(slot =>
        {
            var pool = living.Select((set, i) => new RelicDraftItem(seats[i], relics[i][slot], set)).ToList();
            if (_aiCount > 0)
                AddDebugItems(pool, living[0].Player, _blockedRelics[seats[0]]);
            return pool.ToArray();
        }).ToArray();
    }

    private void AddDebugItems(List<RelicDraftItem> pool, Player local,
        HashSet<ModelId> blocked)
    {
        RelicModel[] examples = [ModelDb.Relic<Vajra>(), ModelDb.Relic<OrnamentalFan>(), ModelDb.Relic<BloodVial>()];
        var available = examples.Where(relic => !blocked.Contains(relic.Id) && pool.All(item => item.Reward.Relic!.Id != relic.Id))
            .ToArray();
        for (int i = 0; i < _aiCount; i++)
        {
            var example = i < available.Length ? available[i] : ModelDb.Relic<Circlet>();
            pool.Add(new(_run.Players.Count + i, new RelicReward(example.ToMutable(), local), null));
        }
    }

    private bool Enabled(RuntimeConfigSnapshot config) => config.Enabled
        && (Kind == DraftKind.Card ? config.EnableSharedCards : config.EnableSharedRelics);

    private async Task RunAuthority()
    {
        _hostOffer = new(_config, Enabled(_config) && _pools.Length > 0);
        foreach (ulong peer in ConnectedPeers())
            SidecarProtocol.SendToPeer(peer, PacketFor(_hostOffer, -1, -1));
        if (!_hostOffer.Draft)
            return;

        bool submitted = false;
        try
        {
            await AwaitReady();
            OpenOverlay();
            if (_localSeat is not null && ActiveOverlay is null)
                throw new InvalidOperationException($"The shared {RewardName} overlay is unavailable.");
            Rng rng = RitsuLibFramework.GetModRunRng(_run, ModEntry.ModId, "shared_rps");
            int first = 0;
            while (true)
            {
                for (int slot = first; slot < _pools.Length; slot++)
                    await RunPool(slot, rng);

                CheckRoundConnections();
                first = FirstOrphanedSlot();
                if (first < 0)
                {
                    await PrepareAwards();
                    first = FirstOrphanedSlot();
                    if (first < 0)
                        break;
                }
                _preparing = false;
                if (++_generation > SidecarMessages.MaxSeats)
                    throw new InvalidOperationException("Too many changes in the party.");
                ResetFrom(first);
            }
            CheckRoundConnections();

            if (ConnectedPeers().Any(peer => !_roundAcks.Contains(peer) || _disconnected.Contains(peer) || !SidecarProtocol.SupportsDraft(peer)
                || !_ready.TryGetValue(peer, out ulong ready) || ready != _fingerprint))
                throw new InvalidOperationException("A connected peer has not prepared this reward set.");

            DropDisconnectedAwards();
            var slots = _recipients.Select((recipients, slot) => new DraftSlotCommit(recipients,
                _alternatives[slot].Select(choice => new CardAlternativeChoice(choice.Key, choice.Value)).ToArray())).ToArray();
            if (!ValidCommit(slots))
                throw new InvalidDataException("Illegal award or stale source in the host plan.");
            var commit = new DraftCommit(_room, Kind, _fingerprint, slots);
            submitted = _net.Type == NetGameType.Singleplayer;
            if (submitted)
                await ApplyCommit(_authority, commit);
            else
                submitted = RewardAwardExecutor.Request(commit);

            if (!submitted)
                throw new InvalidOperationException($"The game rejected the shared {RewardName} award action.");

            await AwaitExecution();
        }
        catch (Exception exception) when (!submitted && !_token.IsCancellationRequested)
        {
            RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Using personal {RewardName} rewards: {exception.Message}");
            _hostOffer = _hostOffer with { Draft = false };
            if (_prepareSent && _net is NetHostGameService)
            {
                try { RewardAwardExecutor.Request(new DraftCommit(_room, Kind, _fingerprint, [])); }
                catch (Exception relay) { RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Cancellation relay: {relay.Message}"); }
            }
            foreach (ulong peer in ConnectedPeers())
                SidecarProtocol.SendToPeer(peer, PacketFor(_hostOffer, -1, -1));
        }
    }

    // No client can receive an award until it has confirmed the final presentation.
    // Before this point a broken link can time out without racing a late managed grant.
    private async Task PrepareAwards()
    {
        _preparing = true;
        _commitAcks.Clear();
        long started = Stopwatch.GetTimestamp();
        long lastSend = 0;
        var prepare = PacketFor(new PrepareCommit(), _slot, _round);
        while (true)
        {
            _token.ThrowIfCancellationRequested();
            Task changed = _changed.Task;
            CheckRoundConnections();
            var waiting = ConnectedPeers().Where(peer => !_commitAcks.Contains(peer)).ToArray();
            if (waiting.Length == 0)
                return;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds >= 10)
                throw new TimeoutException("Final reward confirmation timed out.");
            if (lastSend == 0 || Stopwatch.GetElapsedTime(lastSend).TotalSeconds >= 1)
            {
                lastSend = Stopwatch.GetTimestamp();
                _prepareSent = true;
                foreach (var peer in waiting)
                    SidecarProtocol.SendToPeer(peer, prepare);
            }
            await WaitForChange(changed, PollInterval, _token);
        }
    }

    private async Task AwaitExecution()
    {
        // Request() only confirms queueing. Do not submit twice or recreate consumed
        // rewards on a timer. Native interactive effects may legitimately take minutes.
        var done = _commitDone.Task;
        if (!done.IsCompleted && await Task.WhenAny(done, Task.Delay(TimeSpan.FromSeconds(25), _token)) != done
            && !_applyingAwards && !_token.IsCancellationRequested)
        {
            ActiveOverlay?.ShowNetworkStatus(true);
            RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Waiting for the queued {RewardName} action. No local retry.");
        }
        await done.WaitAsync(_token);
    }

    private async Task AwaitReady()
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            Task changed = _changed.Task;
            _token.ThrowIfCancellationRequested();
            ulong[] connected = ConnectedPeers();
            ThrowIfCancelledByPeer();
            if (connected.Any(peer => _ready.TryGetValue(peer, out ulong digest) && digest != _fingerprint))
                throw new InvalidOperationException($"The peers generated different shared {RewardName} pools.");

            if (connected.All(peer => _ready.ContainsKey(peer) && SidecarProtocol.SupportsDraft(peer)))
            {
                _disconnected.ExceptWith(connected);
                return;
            }

            if (Stopwatch.GetElapsedTime(started).TotalSeconds >= 15)
                throw new TimeoutException($"The team did not confirm the shared {RewardName} pool.");

            await WaitForChange(changed, PollInterval, _token);
        }
    }

    private async Task RunPool(int slot, Rng rng)
    {
        _slot = slot;
        if (_localSeat is not null && ActiveOverlay is null)
            OpenOverlay();
        SetOverlayPool(slot);
        var session = new SharedDraftSession<DraftItem>(_pools[slot], _players.Keys,
            _config.LoserBehavior, rng, CanPick, AlternativeCount);
        _session = session;
        while (!session.Finished)
        {
            _round = session.Round;
            _roundAcks.Clear();
            _remoteVoteRevisions.Clear();
            _open = new(session.Active.ToArray(), session.Remaining.ToArray());
            _collecting = true;
            _openedAt = Stopwatch.GetTimestamp();
            await SendToTeam(_open);

            do
            {
                Task changed = _changed.Task;
                _token.ThrowIfCancellationRequested();
                CheckRoundConnections();
                SkipUnavailable(session);
                VoteForAi(session, rng);
                while (_voteUpdates.TryDequeue(out var update))
                    await SendToTeam(update);

                RefreshOverlay(_config);
                if (!session.CanResolve)
                    await WaitForChange(changed, PollInterval, _token);
            }
            while (!session.CanResolve || _voteUpdates.Count > 0);

            _collecting = false;
            foreach (var (seat, vote) in session.Votes)
            {
                if (vote < Skip)
                    _alternatives[slot].Add(seat, DraftChoice.AlternativeIndex(vote));
            }

            var result = session.Resolve(_players);
            RecordAwards(slot, result.Awards);
            await SendToTeam(ToWire(result));
            await Animate(result);
            await AwaitRoundAcks(result.Fights.Length);
        }
        _session = null;
        _open = null;
    }

    private void SkipUnavailable(SharedDraftSession<DraftItem> session)
    {
        var connected = ConnectedPeers();
        bool expired = DeadlinePassed;
        foreach (int seat in session.Active)
        {
            var player = _players[seat];
            bool disconnected = player.NetId is ulong id && id != _localNetId
                && (_disconnected.Contains(id) || !connected.Contains(id));
            if (disconnected)
                _disconnected.Add(player.NetId!.Value);

            if ((disconnected || expired || !session.HasChoice(seat))
                && session.ForceSkip(seat, replaceVote: disconnected))
                _voteUpdates.Enqueue(new TimeoutSkip(seat, disconnected));
        }
    }

    private void VoteForAi(SharedDraftSession<DraftItem> session, Rng rng)
    {
        if (_aiCount == 0 || _localSeat is not int localSeat)
            return;

        if (session.Active.Contains(localSeat) && !session.Votes.ContainsKey(localSeat))
            return;

        int localVote = session.Votes.GetValueOrDefault(localSeat, Skip);
        foreach (int seat in session.Active.Where(seat => _players[seat].NetId is null && !session.Votes.ContainsKey(seat)))
        {
            int[] eligible = session.Remaining.Where(item => session.CanPick(seat, item)).ToArray();
            int item = session.CanPick(seat, localVote) ? localVote : eligible.Length == 0 ? Skip : rng.NextItem(eligible);
            AcceptVote(seat, item);
        }
    }

    private async Task SendToTeam(IRewardMessage message)
    {
        var unsent = ConnectedPeers().ToHashSet();
        var packet = PacketFor(message, _slot, _round);
        long started = Stopwatch.GetTimestamp();
        while (unsent.Count > 0)
        {
            _token.ThrowIfCancellationRequested();
            unsent.IntersectWith(ConnectedPeers());
            unsent.RemoveWhere(peer => SidecarProtocol.SendToPeer(peer, packet));
            if (unsent.Count == 0)
                return;

            if (Stopwatch.GetElapsedTime(started).TotalSeconds >= 5)
                throw new TimeoutException($"The shared {RewardName} message could not reach every connected peer.");

            await Task.Delay(PollInterval, _token);
        }
    }

    private async Task AwaitRoundAcks(int fightCount)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            Task changed = _changed.Task;
            _token.ThrowIfCancellationRequested();
            CheckRoundConnections();
            if (ConnectedPeers().All(_roundAcks.Contains))
                return;
            if (Stopwatch.GetElapsedTime(started) >= RoundPlaybackTimeout(fightCount))
                throw new TimeoutException($"A connected peer did not finish the {RewardName} showdown.");

            await WaitForChange(changed, PollInterval, _token);
        }
    }

    private async Task RunClient()
    {
        RuntimeConfigSnapshot? config = null;
        long started = Stopwatch.GetTimestamp();
        long lastPing = started;
        _lastHostMessage = started;
        long? approvedAt = null;
        while (!_applyingAwards && !_commitDone.Task.IsCompleted)
        {
            Task changed = _changed.Task;
            _token.ThrowIfCancellationRequested();
            if (!_net.IsConnected)
                throw new OperationCanceledException();

            while (!_applyingAwards && _clientInbox.TryDequeue(out var packet))
            {
                if (packet.Message is ConfigSync sync)
                {
                    if (!sync.Draft || !Enabled(sync.Config))
                    {
                        if (_committing)
                            continue;
                        return;
                    }

                    if (config is null)
                    {
                        _config = config = sync.Config;
                        if (_pools.Length == 0 || !EnsureClientUi())
                            RequestCancel();
                        if (!_cancelRequested)
                            SidecarProtocol.SendToHost(PacketFor(new Ready(_fingerprint), -1, -1));
                    }
                    continue;
                }

                if (config is null || _cancelRequested)
                    continue;
                if (packet.Message is PrepareCommit && AtCurrentRound(packet)
                    && !_collecting && _lastPresentedSlot == _pools.Length - 1)
                {
                    if (!_approved && !SourcesIntact())
                    {
                        RequestCancel();
                        continue;
                    }
                    if (SidecarProtocol.SendToHost(PacketFor(new CommitReady(), _slot, _round)))
                    {
                        _approved = true;
                        approvedAt ??= Stopwatch.GetTimestamp();
                    }
                    continue;
                }
                try
                {
                    await ProcessRound(packet);
                    if (!_approved)
                        approvedAt = null;
                }
                catch (Exception error) when (!_approved && !_token.IsCancellationRequested)
                {
                    RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Cannot present round: {error.Message}");
                    RequestCancel();
                }
            }

            if (_applyingAwards || _commitDone.Task.IsCompleted)
                break;

            if ((config is null && lastPing == started) || Stopwatch.GetElapsedTime(lastPing).TotalSeconds >= 1)
            {
                lastPing = Stopwatch.GetTimestamp();
                SidecarProtocol.SendToHost(PacketFor(new Hello(), _slot, _round));
                if (_cancelRequested)
                    SidecarProtocol.SendToHost(PacketFor(new CancelRequest(), _slot, _round));
                else if (config is not null && _slot < 0)
                    SidecarProtocol.SendToHost(PacketFor(new Ready(_fingerprint), -1, -1));
                if (!_cancelRequested && _collecting && _pendingVote is { } pending)
                    SidecarProtocol.SendToHost(PacketFor(pending, _slot, _round));
            }

            if (config is null && Stopwatch.GetElapsedTime(started).TotalSeconds >= 25)
            {
                RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Host did not start a rewards protocol; using personal rewards.");
                return;
            }

            if (config is not null && !_committing)
            {
                TimeSpan silence = Stopwatch.GetElapsedTime(_lastHostMessage);
                if (!_approved && silence >= SilenceLimit)
                {
                    RequestCancel();
                    _closed = true;
                    RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] No host response before commit approval. Returning to personal rewards.");
                    return;
                }
                if (!_cancelRequested && _collecting)
                    RefreshOverlay(config);
                if (silence.TotalSeconds >= 5 || (approvedAt is long since && Stopwatch.GetElapsedTime(since).TotalSeconds >= 25))
                    ActiveOverlay?.ShowNetworkStatus(_approved);
            }
            await WaitForChange(changed, PollInterval, _token);
        }
        await _commitDone.Task.WaitAsync(_token);
    }

    private async Task ProcessRound(Packet packet)
    {
        bool restart = packet.Generation == _generation + 1 && _config.RedistributeDisconnected
            && packet.Round == 0 && !_collecting && packet.Slot <= _lastPresentedSlot;
        if (packet.Message is RoundOpen open && (restart || (packet.Generation == _generation
            && (packet.Slot > _slot || (packet.Slot == _slot && packet.Round > _round))))
            && packet.Slot >= 0 && packet.Slot < _pools.Length && packet.Round is >= 0 and < SidecarMessages.MaxSeats
            && open.Active.Length > 0 && open.Active.All(_players.ContainsKey)
            && open.Active.Distinct().Count() == open.Active.Length
            && open.Items.All(item => item >= 0 && item < _pools[packet.Slot].Length)
            && open.Items.Distinct().Count() == open.Items.Length)
        {
            if (restart)
            {
                _generation = packet.Generation;
                ResetFrom(packet.Slot);
            }
            bool poolChanged = restart || packet.Slot != _slot;
            _slot = packet.Slot;
            if (poolChanged && ActiveOverlay is not null)
                TryClientUi(() => SetOverlayPool(packet.Slot));
            _round = packet.Round;
            _openedAt = Stopwatch.GetTimestamp() - open.ElapsedSeconds * Stopwatch.Frequency;
            _open = open;
            _collecting = true;
            _clientVotes.Clear();
            _pendingVote = null;
            _localVoteRevision = 0;
            RefreshOverlay(_config);
            return;
        }

        if (!AtCurrentRound(packet) || !_collecting || _open is not { } current)
            return;

        switch (packet.Message)
        {
            case Vote vote when current.Active.Contains(vote.Seat) && (vote.Item == Skip
                || (vote.Item >= 0 ? current.Items.Contains(vote.Item) : DraftChoice.AlternativeIndex(vote.Item) < AlternativeCount(vote.Seat))):
                _clientVotes[vote.Seat] = vote.Item;
                if (vote.Seat == _localSeat && _pendingVote is { } pending && vote.Revision >= pending.Revision)
                    _pendingVote = null;
                break;
            case TimeoutSkip skip when current.Active.Contains(skip.Seat):
                _clientVotes[skip.Seat] = Skip;
                if (skip.Seat == _localSeat)
                    _pendingVote = null;
                break;
            case RoundResolved resolved when MatchesRound(resolved, current):
                _collecting = false;
                _pendingVote = null;
                var result = FromWire(resolved);
                RecordAwards(_slot, result.Awards);
                await Animate(result);
                if (result.IsFinal)
                    _lastPresentedSlot = _slot;
                // Long local playback must not be mistaken for a dead host.
                _lastHostMessage = Stopwatch.GetTimestamp();
                if (!_cancelRequested)
                    await AcknowledgeRound();
                break;
        }
    }

    private async Task AcknowledgeRound()
    {
        var packet = PacketFor(new RoundAck(), _slot, _round);
        long started = Stopwatch.GetTimestamp();
        while (!_applyingAwards && _net.IsConnected && !SidecarProtocol.SendToHost(packet))
        {
            if (Stopwatch.GetElapsedTime(started).TotalSeconds >= 5)
                return;

            await Task.Delay(PollInterval, _token);
        }
    }

    private void SubmitVote(int item)
    {
        if (!IsCurrent || _cancelRequested || !_collecting || _localSeat is not int seat || _open is not { } open || !open.Active.Contains(seat)
            || (item >= 0 && (!open.Items.Contains(item) || !CanPick(seat, _pools[_slot][item])))
            || (item < Skip && DraftChoice.AlternativeIndex(item) >= AlternativeCount(seat)))
            return;

        if (!IsClient)
            AcceptVote(seat, item);
        else
        {
            int? previous = _pendingVote?.Item;
            if (previous is null && _clientVotes.TryGetValue(seat, out int accepted))
                previous = accepted;
            if (previous == item || _clientVotes.Count == open.Active.Length)
                return;

            _pendingVote = new Vote(Skip, item, ++_localVoteRevision);
            SidecarProtocol.SendToHost(PacketFor(_pendingVote, _slot, _round));
        }
        if (ActiveOverlay is not null)
            RefreshOverlay(_config);
    }

    private bool DeadlinePassed => _config.PickTimeoutSeconds > 0
        && Stopwatch.GetElapsedTime(_openedAt).TotalSeconds >= _config.PickTimeoutSeconds;

    private void AcceptVote(int seat, int item, uint revision = 0)
    {
        if (DeadlinePassed || _session is not { CanResolve: false } session
            || (revision > 0 && revision <= _remoteVoteRevisions.GetValueOrDefault(seat)))
            return;

        if (!session.TryVote(seat, item)
            && !(revision > 0 && session.Votes.TryGetValue(seat, out int accepted) && accepted == item))
            return;

        if (revision > 0)
            _remoteVoteRevisions[seat] = revision;
        _voteUpdates.Enqueue(new Vote(seat, item, revision));
        SignalChange();
    }

    private bool CanPick(int seat, DraftItem item) => item switch
    {
        CardDraftItem card => CardDraftPool.Eligible(seat, card, _cardClasses[seat], _config.AllowCrossClassCards),
        RelicDraftItem relic => relic.Reward.Relic!.IsStackable || !_blockedRelics.TryGetValue(seat, out var blocked)
            || !blocked.Contains(relic.Reward.Relic.Id),
        _ => false
    };

    private int AlternativeCount(int seat) => Kind == DraftKind.Card ? _cardPools[_slot].Alternatives(seat).Length : 0;

    private void OpenOverlay()
    {
        if (!IsCurrent || _localSeat is null || _pools.Length == 0 || !GodotObject.IsInstanceValid(NGame.Instance)
            || !GodotObject.IsInstanceValid(NRun.Instance))
            return;

        var stack = NOverlayStack.Instance;
        if (!GodotObject.IsInstanceValid(stack) || stack!.IsQueuedForDeletion() || !stack.IsInsideTree() || !stack.IsNodeReady())
            return;

        _overlay = Kind == DraftKind.Card ? new SharedCardDraftOverlay(_players, SubmitVote, () => IsCurrent)
            : new SharedRelicDraftOverlay(_players, SubmitVote, () => IsCurrent);
        stack.Push(_overlay);
    }

    private void SetOverlayPool(int slot)
    {
        if (ActiveOverlay is SharedCardDraftOverlay cards && _localSeat is int seat)
        {
            var pool = _cardPools[slot];
            cards.SetPool(pool.Items, _players[seat].Avatar, pool.SourceFor(seat), pool.Alternatives(seat));
        }
        else if (ActiveOverlay is SharedRelicDraftOverlay relics)
            relics.SetPool((RelicDraftItem[])_pools[slot]);
    }

    private void RequestCancel()
    {
        if (_approved || _committing || _cancelRequested)
            return;
        _cancelRequested = true;
        _pendingVote = null;
        SidecarProtocol.SendToHost(PacketFor(new CancelRequest(), _slot, _round));
        SignalChange();
    }

    private bool EnsureClientUi()
    {
        if (_localSeat is null)
            return true; // Spectators still acknowledge playback.
        if (_cancelRequested)
            return false;
        for (int attempt = 0; attempt < 2 && ActiveOverlay is null; attempt++)
        {
            TryClientUi(() =>
            {
                CloseOverlay();
                OpenOverlay();
                if (_slot >= 0 && ActiveOverlay is { } overlay)
                {
                    SetOverlayPool(_slot);
                    overlay.RestoreAwards(_recipients[_slot]);
                }
            });
        }
        return ActiveOverlay is not null;
    }

    private void TryClientUi(Action show)
    {
        try
        {
            show();
        }
        catch (Exception exception)
        {
            CloseOverlay();
            RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] {RewardName} draft UI unavailable; retaining the last vote: {exception.Message}");
        }
    }

    private void CloseOverlay()
    {
        var overlay = _overlay;
        _overlay = null;
        if (overlay is Control control && GodotObject.IsInstanceValid(control) && !control.IsQueuedForDeletion())
        {
            try
            {
                if (control.GetParent() is NOverlayStack stack && GodotObject.IsInstanceValid(stack)
                    && !stack.IsQueuedForDeletion() && stack.IsInsideTree()
                    && RunManager.Instance.IsInProgress && !RunManager.Instance.IsCleaningUp)
                    stack.Remove(overlay);
                else
                    overlay.AfterOverlayClosed();
            }
            catch (Exception error)
            {
                RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Could not close the draft overlay: {error.Message}");
                if (GodotObject.IsInstanceValid(control) && !control.IsQueuedForDeletion())
                {
                    try { overlay.AfterOverlayClosed(); }
                    catch { control.QueueFree(); }
                }
            }
        }
    }

    private void RefreshOverlay(RuntimeConfigSnapshot config)
    {
        if (_open is null || !IsCurrent || _localSeat is null || _cancelRequested)
            return;
        if (IsClient && !EnsureClientUi())
        {
            RequestCancel();
            return;
        }
        if (ActiveOverlay is not { } overlay)
            throw new InvalidOperationException("The host reward overlay closed.");

        int timeout = config.PickTimeoutSeconds;
        int seconds = timeout == 0 ? -1 : Math.Max(0, timeout - (int)Stopwatch.GetElapsedTime(_openedAt).TotalSeconds);
        var unavailable = _localSeat is int seat
            ? _open.Items.Where(item => !CanPick(seat, _pools[_slot][item])).ToHashSet() : [];
        IReadOnlyDictionary<int, int> votes = IsClient ? _clientVotes : _session!.Votes;
        var confirmed = votes;
        bool acceptingVotes = _collecting && (IsClient || !DeadlinePassed) && (IsClient ? _clientVotes.Count < _open.Active.Length : !_session!.CanResolve);
        if (acceptingVotes && _localSeat is int local && _pendingVote is { } pending)
            votes = new Dictionary<int, int>(votes) { [local] = pending.Item };
        void Show() => overlay.ShowRound(_round, _open, votes, _localSeat, acceptingVotes, seconds, unavailable,
            confirmed, _pendingVote is not null, _generation > 0);
        if (IsClient)
        {
            TryClientUi(Show);
            if (ActiveOverlay is null)
            {
                if (EnsureClientUi() && ActiveOverlay is { } replacement)
                {
                    overlay = replacement;
                    TryClientUi(Show);
                }
                if (ActiveOverlay is null)
                    RequestCancel();
            }
        }
        else
            Show();
    }

    private static TimeSpan RoundPlaybackTimeout(int fightCount) =>
        TimeSpan.FromSeconds(Math.Max(45, 15 + 10 * fightCount));

    private async Task Animate(DraftRound result)
    {
        if (ActiveOverlay is not { } overlay)
        {
            if (_localSeat is not null)
                RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Shared {RewardName} showdown skipped because the overlay is unavailable.");
            return;
        }

        var control = (Control)overlay;
        using var playback = CancellationTokenSource.CreateLinkedTokenSource(_token);
        var limit = RoundPlaybackTimeout(result.Fights.Length);
        // The native tween cancellation callbacks touch Godot signals.
        var watchdog = control.GetTree().CreateTimer(limit.TotalSeconds, ignoreTimeScale: true);
        void CancelPlayback() => playback.Cancel();
        watchdog.Timeout += CancelPlayback;
        control.TreeExiting += CancelPlayback;
        try
        {
            await overlay.ShowResult(result, playback.Token);
        }
        catch (OperationCanceledException) when (!_token.IsCancellationRequested)
        {
            string reason = playback.IsCancellationRequested && ActiveOverlay is not null
                ? $"the {limit.TotalSeconds}s playback watchdog expired" : "the presentation was interrupted";
            RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Shared {RewardName} showdown playback stopped because {reason}.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] {RewardName} showdown animation failed: {exception.Message}");
        }
        finally
        {
            if (GodotObject.IsInstanceValid(watchdog))
                watchdog.Timeout -= CancelPlayback;
            if (GodotObject.IsInstanceValid(control))
                control.TreeExiting -= CancelPlayback;
        }
    }

    private void RecordAwards(int slot, DraftAward[] awards)
    {
        foreach (var award in awards)
        {
            _recipients[slot][award.Item] = award.Seat;
            if (_pools[slot][award.Item] is RelicDraftItem relic && _blockedRelics.TryGetValue(award.Seat, out var blocked))
                blocked.Add(relic.Reward.Relic!.Id);
        }
    }

    private void ThrowIfCancelledByPeer()
    {
        if (_cancelRequested)
            throw new InvalidOperationException("A teammate could not safely display or complete the draft.");
    }

    private void CheckRoundConnections()
    {
        ThrowIfCancelledByPeer();
        ulong[] connected = ConnectedPeers();
        if (_collecting && connected.Any(peer => Stopwatch.GetElapsedTime(
                Math.Max(_openedAt, _lastPulse.GetValueOrDefault(peer))) >= SilenceLimit))
            throw new TimeoutException("Missing rewards heartbeat during voting.");
        if (connected.Any(_disconnected.Contains))
            throw new InvalidOperationException("A teammate rejoined during the draft.");

        if (connected.All(SidecarProtocol.SupportsDraft))
            _routeMissingSince = null;
        else
            _routeMissingSince ??= Stopwatch.GetTimestamp();

        if (_routeMissingSince is long started && Stopwatch.GetElapsedTime(started).TotalSeconds >= 5)
            throw new TimeoutException("A connected teammate lost the shared rewards route.");
    }

    private int FirstOrphanedSlot()
    {
        if (!_config.RedistributeDisconnected || _net is not NetHostGameService)
            return -1;
        var connected = ConnectedPeers();
        return Array.FindIndex(_recipients, row => row.Any(seat => seat != Skip
            && _players[seat].NetId is ulong id && id != _localNetId
            && (_disconnected.Contains(id) || !connected.Contains(id))));
    }

    private void ResetFrom(int first)
    {
        _lastPresentedSlot = first - 1;
        _pendingVote = null;
        _approved = false;
        _voteUpdates.Clear();
        for (int slot = first; slot < _pools.Length; slot++)
        {
            Array.Fill(_recipients[slot], Skip);
            _alternatives[slot].Clear();
        }
        foreach (var (seat, ids) in _initialBlocked)
            _blockedRelics[seat] = new(ids);
        if (Kind != DraftKind.Relic)
            return;
        for (int slot = 0; slot < first; slot++)
            for (int i = 0; i < _recipients[slot].Length; i++)
                if (_blockedRelics.TryGetValue(_recipients[slot][i], out var blocked))
                    blocked.Add(((RelicDraftItem)_pools[slot][i]).Reward.Relic!.Id);
    }

    private void DropDisconnectedAwards()
    {
        if (_net is not NetHostGameService)
            return;

        var connected = ConnectedPeers();
        bool IsAbsent(int seat) => _players[seat].NetId is ulong peer && peer != _localNetId
            && (!connected.Contains(peer) || _disconnected.Contains(peer));

        for (int slot = 0; slot < _pools.Length; slot++)
        {
            var recipients = _recipients[slot];
            for (int index = 0; index < recipients.Length; index++)
            {
                if (recipients[index] != Skip && IsAbsent(recipients[index]))
                    recipients[index] = Skip;
            }

            foreach (int seat in _alternatives[slot].Keys.Where(IsAbsent).ToArray())
                _alternatives[slot].Remove(seat);
        }
    }

    private bool SourcesIntact()
    {
        try
        {
            bool intact = Kind == DraftKind.Card
                ? _cardPools.Length == _pools.Length && _cardPools.All(pool => pool.IsIntact(_run))
                : RewardAwardExecutor.RelicsIntact(_pools);
            return intact && _fingerprint == PoolFingerprint();
        }
        catch (Exception error)
        {
            RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Cannot verify {RewardName} pool: {error.Message}");
            return false;
        }
    }

    private bool ValidCommit(DraftSlotCommit[] slots)
    {
        if (slots.Length != _pools.Length || !SourcesIntact())
            return false;

        // RecordAwards has already mutated the live exclusions. Replay from the
        // initial inventory and reserved personal slots so winners do not block themselves.
        var blocked = _initialBlocked.ToDictionary(p => p.Key, p => new HashSet<ModelId>(p.Value));
        for (int slot = 0; slot < slots.Length; slot++)
        {
            var plan = slots[slot];
            var pool = _pools[slot];
            if (plan.Recipients.Length != pool.Length)
                return false;

            var decided = new HashSet<int>();
            for (int item = 0; item < pool.Length; item++)
            {
                int seat = plan.Recipients[item];
                if (seat == Skip)
                    continue;
                if (!_players.ContainsKey(seat) || !decided.Add(seat)
                    || (pool[item] is CardDraftItem card && (!CanPick(seat, card)
                        || (_players[card.OwnerSeat].NetId is null && !card.Card.IsAllowedInRun(_run)))))
                    return false;
                if (pool[item] is RelicDraftItem prize && prize.Reward.Relic is { IsStackable: false } relic
                    && blocked.TryGetValue(seat, out var ids) && !ids.Add(relic.Id))
                    return false;
            }

            foreach (var choice in plan.Alternatives)
            {
                if (Kind != DraftKind.Card || !_players.ContainsKey(choice.Seat) || !decided.Add(choice.Seat)
                    || choice.Option < 0 || choice.Option >= _cardPools[slot].Alternatives(choice.Seat).Length)
                    return false;
            }
        }
        return true;
    }

    private ulong[] ConnectedPeers() => _net is NetHostGameService host
        ? host.ConnectedPeers.Where(peer => peer.readyForBroadcasting && _run.Players.Any(p => p.NetId == peer.peerId))
            .Select(peer => peer.peerId).ToArray()
        : [];

    private Packet PacketFor(IRewardMessage message, int slot, int round) => new(_room, Kind, slot, round, message, _generation);

    private bool AtCurrentRound(Packet packet) => packet.Generation == _generation && packet.Slot == _slot && packet.Round == _round;

    private static bool MatchesRound(RoundResolved result, RoundOpen open)
    {
        var items = open.Items.ToHashSet();
        var active = open.Active.ToHashSet();
        var awards = new HashSet<int>();
        var decided = new HashSet<int>();
        return result.Awards.All(award => items.Contains(award.Item) && awards.Add(award.Item)
                && active.Contains(award.Seat) && decided.Add(award.Seat))
            && result.AutoSkipped.All(seat => active.Contains(seat) && decided.Add(seat))
            && result.Fights.Select(fight => fight.Item).Distinct().Count() == result.Fights.Length
            && result.Fights.All(fight => fight.Seats.All(active.Contains) && result.Awards.Any(award =>
                award.Item == fight.Item && award.Seat == fight.Winner && award.Type == RelicPickingResultType.FoughtOver));
    }

    internal static RoundResolved ToWire(DraftRound result) => new(result.Awards, result.Fights.Select(fight =>
        new WireFight(fight.Item, fight.Winner, fight.Seats, fight.Fight.rounds.Select(round => round.moves.ToArray()).ToArray()))
        .ToArray(), result.AutoSkipped);

    private DraftRound FromWire(RoundResolved result) => new(result.Awards, result.Fights.Select(fight =>
    {
        var native = new RelicPickingFight();
        native.playersInvolved.AddRange(fight.Seats.Select(seat => _players[seat].Avatar));
        foreach (var moves in fight.Rounds)
            native.rounds.Add(new RelicPickingFightRound { moves = moves.ToList() });

        return new DraftFight(fight.Item, fight.Winner, fight.Seats, native);
    }).ToArray(), result.AutoSkipped);
}
