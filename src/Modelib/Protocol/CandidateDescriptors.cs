using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;

namespace Modelib.Protocol;

/// <summary>
/// Candidate descriptors v1 (decision D4): a JSON description of every candidate that does not depend on any model's
/// observation format, so a driver can pick a candidate without parsing adapter bytes, and a candidate can be named
/// across processes (e.g. by a simulator running the same run in lockstep).
/// <para>Shape: <c>{"kind": ActionKind name, "a": ref|null, "b": ref|null, "key": string|null, "f": [f0,f1,f2], "dup": n}</c>.
/// A ref is <c>{"t": type, ...}</c>: card (id, upgrade, pile, pos), creature (pos in combat order, id), potion
/// (slot, id), relic (id), reward (type, id, pos), event_option (key), rest_option (id), shop_entry (item),
/// map_node (col, row, type); anything else is <c>{"t":"object","type":CLR name}</c>.</para>
/// <para><c>dup</c> numbers candidates whose other fields are identical (0, 1, ... in candidate order), so every
/// descriptor in a decision is unique. Only ids, positions and numbers appear; no display text.</para>
/// Reads game objects only (no writes); called on the main thread right after the frame is encoded.
/// </summary>
internal static class CandidateDescriptors
{
    public const int Version = 1;

    public static List<Dictionary<string, object?>> Build(Decision d, RunState state)
    {
        Player? me = state.Players.Count > 0 ? state.Players[0] : null;
        var rewards = RewardsFlow.Pending?.Set.Rewards;
        var list = new List<Dictionary<string, object?>>(d.Choices.Count);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ch in d.Choices)
        {
            var desc = new Dictionary<string, object?>
            {
                ["kind"] = ch.Kind.ToString(),
                ["a"] = Ref(ch.A, me, rewards),
                ["b"] = Ref(ch.B, me, rewards),
                ["key"] = ch.Key,
                ["f"] = new[] { ch.F0, ch.F1, ch.F2 },
            };
            string sig = System.Text.Json.JsonSerializer.Serialize(desc);
            int dup = seen.TryGetValue(sig, out int n) ? n : 0;
            seen[sig] = dup + 1;
            desc["dup"] = dup;
            list.Add(desc);
        }
        return list;
    }

    /// <summary>The same typed ref as in descriptors, for objects shown on screen (visible_state).</summary>
    internal static Dictionary<string, object?>? RefOf(object? o, Player? me) => Ref(o, me, RewardsFlow.Pending?.Set.Rewards);

    private static Dictionary<string, object?>? Ref(object? o, Player? me, IReadOnlyList<Reward>? rewards) => o switch
    {
        null => null,
        CardModel c => CardRef(c),
        Creature cr => CreatureRef(cr),
        PotionModel p => new() { ["t"] = "potion", ["id"] = p.Id.Entry, ["slot"] = me == null ? -1 : IndexOf(me.PotionSlots, p) },
        RelicModel r => new() { ["t"] = "relic", ["id"] = r.Id.Entry },
        Reward rw => RewardRef(rw, rewards),
        EventOption e => new() { ["t"] = "event_option", ["key"] = e.TextKey },
        RestSiteOption ro => new() { ["t"] = "rest_option", ["id"] = ro.OptionId },
        MerchantCardRemovalEntry => new() { ["t"] = "shop_entry", ["item"] = "card_removal" },
        MerchantEntry me2 => new() { ["t"] = "shop_entry", ["item"] = me2.GetType().Name },
        MapPoint mp => new() { ["t"] = "map_node", ["col"] = mp.coord.col, ["row"] = mp.coord.row, ["type"] = mp.PointType.ToString() },
        _ => new() { ["t"] = "object", ["type"] = o.GetType().Name },
    };

    private static Dictionary<string, object?> CardRef(CardModel c)
    {
        var pile = c.Pile;
        return new()
        {
            ["t"] = "card",
            ["id"] = c.Id.Entry,
            ["upgrade"] = c.CurrentUpgradeLevel,
            ["pile"] = pile?.Type.ToString(),
            ["pos"] = pile == null ? -1 : IndexOf(pile.Cards, c),
        };
    }

    private static Dictionary<string, object?> CreatureRef(Creature cr)
    {
        var creatures = cr.CombatState?.Creatures;
        return new()
        {
            ["t"] = "creature",
            ["id"] = cr.IsPlayer ? "PLAYER" : cr.Monster?.Id.Entry,
            ["pos"] = creatures == null ? -1 : IndexOf(creatures, cr),
        };
    }

    private static Dictionary<string, object?> RewardRef(Reward rw, IReadOnlyList<Reward>? rewards) => new()
    {
        ["t"] = "reward",
        ["type"] = rw switch
        {
            GoldReward => "gold",
            PotionReward => "potion",
            RelicReward => "relic",
            CardReward => "card",
            _ => rw.GetType().Name,
        },
        ["id"] = rw switch
        {
            PotionReward p => p.Potion?.Id.Entry,
            RelicReward r => r.Relic?.Id.Entry,
            _ => null,
        },
        ["pos"] = rewards == null ? -1 : IndexOf(rewards, rw),
    };

    private static int IndexOf<T>(IEnumerable<T> items, object target)
    {
        int i = 0;
        foreach (var item in items)
        {
            if (ReferenceEquals(item, target)) return i;
            i++;
        }
        return -1;
    }
}
