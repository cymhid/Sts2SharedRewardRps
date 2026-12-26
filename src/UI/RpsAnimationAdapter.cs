using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using SharedRewardRps.Net;

namespace SharedRewardRps.UI;

internal static class RpsAnimationAdapter
{
    internal static async Task Play(DraftHands hands, DraftFight fight, CancellationToken token, float speed)
    {
        var rounds = fight.Fight.rounds;
        for (int round = 0; round < rounds.Count; round++)
        {
            token.ThrowIfCancellationRequested();
            var moves = rounds[round].moves;
            bool last = round == rounds.Count - 1;
            float pace = 1.5f / (round + 1.5f);
            var throws = new List<Task>();
            for (int i = 0; i < fight.Seats.Length; i++)
            {
                if (moves[i] is not { } move)
                    continue;
                throws.Add(Throw(hands[fight.Seats[i]], move, 1.5f * pace / speed, token));
            }
            await Task.WhenAll(throws);
            token.ThrowIfCancellationRequested();

            var effects = new List<Task>();
            float shakeDuration = Math.Clamp(pace, 0.5f, last ? 0.7f : 1f);
            for (int i = 0; i < fight.Seats.Length; i++)
            {
                bool eliminated = last ? fight.Seats[i] != fight.Winner : !rounds[round + 1].moves[i].HasValue;
                if (moves[i].HasValue && eliminated)
                    effects.Add(Lose(hands, fight.Seats[i], shakeDuration / speed, token));
            }
            if (last || effects.Count == 0)
                effects.Add(Task.Delay(TimeSpan.FromSeconds((last ? 0.7 : pace) / speed), token));
            await Task.WhenAll(effects);
        }
    }

    private static async Task Throw(NHandImage hand, RelicPickingFightMove move, float duration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!hand.IsVisibleInTree() || !hand.GetViewportRect().HasPoint(hand.GlobalPosition))
            throw new InvalidOperationException($"The RPS hand for direction {hand.Index} was off-screen.");

        var tween = hand.DoFightMove(move, duration);
        if (await tween.AwaitFinished(hand, token) == TweenOutcome.Finished)
            return;
        tween.Kill();
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException($"The RPS throw for hand direction {hand.Index} was interrupted.");
    }

    private static async Task Lose(DraftHands hands, int seat, float duration, CancellationToken token)
    {
        var hand = hands[seat];
        await hand.DoLoseShake(duration).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        hands.WithdrawFromFight(seat);
    }
}
