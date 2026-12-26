using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using SharedRewardRps.Config;
using SharedRewardRps.Net;

namespace SharedRewardRps.Patches;

internal static class RewardsInterceptPatches
{
    private sealed record CombatDraft(RewardDraftFlow Relics, RewardDraftFlow Cards) : IDisposable
    {
        internal CombatRoom Room => Relics.Room;
        internal bool IsCurrent => Relics.IsCurrent && Cards.IsCurrent;
        internal RewardDraftFlow For(DraftKind kind) => kind == DraftKind.Card ? Cards : Relics;

        public void Dispose()
        {
            try
            {
                Relics.Dispose();
            }
            finally
            {
                Cards.Dispose();
            }
        }
    }

    private static volatile CombatDraft? _current;
    private static Task? _offerTask;

    internal static bool Prefix(CombatRoom room, ref Task result)
    {
        if (_current?.Room == room && _offerTask is not null)
        {
            result = _offerTask;
            return false;
        }

        var manager = RunManager.Instance;
        if (room.RoomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss)
            || room.CombatState.RunState is not RunState run
            || run.CurrentRoom != room
            || run.BaseRoom is EventRoom { CanonicalEvent: AncientEventModel }
            || TestMode.IsOn)
            return true;

        var settings = ModSettingsRegistration.Local;
        int ai = SoloAiCount(run, manager.NetService.Type, settings.SoloDebugAiPlayers);
        if (!HasDraftParticipants(run.Players.Count, room.CombatState.Players.Count(player => !player.Creature.IsDead), ai))
            return true;
        var config = RuntimeConfigSnapshot.From(settings);
        if (manager.NetService is not (NetClientGameService or NetHostGameService)
            && (ai == 0 || !config.Enabled || !(config.EnableSharedRelics || config.EnableSharedCards)))
            return true;

        Cancel();
        _current = new(
            new(room, run, manager.NetService, manager.RunLobby, config, ai, DraftKind.Relic),
            new(room, run, manager.NetService, manager.RunLobby, config, ai, DraftKind.Card));
        result = _offerTask = Offer(_current);
        return false;
    }

    internal static int SoloAiCount(RunState run, NetGameType type, int configured) =>
        type == NetGameType.Singleplayer && run.Players.Count == 1 ? configured : 0;

    internal static bool HasDraftParticipants(int playerCount, int livingCount, int aiCount) =>
        playerCount is >= 1 and <= SidecarMessages.MaxSeats && livingCount > 0 && livingCount + aiCount >= 2;

    internal static void Receive(ulong sender, Packet packet)
    {
        if (_current is not { } flow)
            return;

        Callable.From(() =>
        {
            if (ReferenceEquals(_current, flow) && flow.IsCurrent)
                flow.For(packet.Kind).Receive(sender, packet);
        }).CallDeferred();
    }

    internal static Task Commit(ulong owner, DraftCommit commit) =>
        _current?.For(commit.Kind).ApplyCommit(owner, commit) ?? Task.CompletedTask;

    internal static void EnteringRoom(AbstractRoom room)
    {
        if (_current is { } flow && flow.Room != room)
            Cancel();
    }

    internal static void Cancel(CombatRoom? room = null)
    {
        if (_current is null || (room is not null && _current.Room != room))
            return;

        var current = _current;
        _current = null;
        _offerTask = null;
        current.Dispose();
    }

    private static async Task Offer(CombatDraft flow)
    {
        // Mirror the verified 0.114.0 entry point through the native reward preparation hooks.
        var sets = new List<RewardsSet>();
        foreach (var player in flow.Room.CombatState.Players)
        {
            if (!flow.IsCurrent)
                return;
            sets.Add(await RewardsCmd.GenerateForRoomEnd(player, flow.Room));
        }

        foreach (var set in sets)
        {
            if (!flow.IsCurrent)
                return;
            await Hook.BeforeCombatRewardOffered(set, flow.Room.CombatState.RunState, flow.Room);
        }

        if (flow.IsCurrent)
            _ = TaskHelper.RunSafely(OfferDraft(flow, sets));
    }

    private static async Task OfferDraft(CombatDraft flow, IReadOnlyList<RewardsSet> sets)
    {
        // Saved rooms await Offer while their entry, map update and loading handle are still active.
        var manager = RunManager.Instance;
        if (manager.IsChangingRooms)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void RoomEntryChanged()
            {
                if (!manager.IsChangingRooms)
                    entered.TrySetResult();
            }

            manager.OnIsChangingRoomsModified += RoomEntryChanged;
            try
            {
                await entered.Task.WaitAsync(flow.Relics.Token);
            }
            catch (OperationCanceledException) when (flow.Relics.Token.IsCancellationRequested)
            {
                return;
            }
            finally
            {
                manager.OnIsChangingRoomsModified -= RoomEntryChanged;
            }
        }

        if (!flow.IsCurrent)
            return;

        var map = LiveMap();
        bool travelWasEnabled = map?.IsTravelEnabled ?? false;
        try
        {
            map?.SetTravelEnabled(false);
            if (map is { IsOpen: true })
                map.Close(animateOut: false);

            if (!await flow.Relics.Draft(sets) || !await flow.Cards.Draft(sets))
                return;
        }
        finally
        {
            if (map is not null && flow.Relics.IsRoomActive && !manager.IsChangingRooms
                && (_current is null || ReferenceEquals(_current, flow)) && ReferenceEquals(map, LiveMap()))
                map.SetTravelEnabled(travelWasEnabled);
        }

        // Native sets are registered for the first time here, using the same filtered indices on every peer.
        foreach (var set in sets)
        {
            if (!flow.IsCurrent)
                return;
            _ = TaskHelper.RunSafely(set.Offer());
        }
    }

    private static NMapScreen? LiveMap()
    {
        if (!GodotObject.IsInstanceValid(NGame.Instance) || !GodotObject.IsInstanceValid(NRun.Instance))
            return null;

        var map = NMapScreen.Instance;
        return GodotObject.IsInstanceValid(map) && !map!.IsQueuedForDeletion()
            && map.IsInsideTree() && map.IsNodeReady() ? map : null;
    }
}
