using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;

namespace Modelib.Protocol;

/// <summary>
/// visible_state/1 (decisions D15-D18): a JSON snapshot of what the player can see on screen at this decision, for
/// clients that build their own observation (adapter "none", LLM agents, other RL models) and for lockstep checks.
/// <para>Only ids, numbers and positions; no display text. Never included: RNG state, pre-generated encounter or event
/// order, the room behind an unvisited "?" node, shop stock before entering, draw-pile order, monster moves beyond the
/// displayed intent, "?" room odds. The draw pile is a sorted multiset; a Crystal Sphere item's kind is given only once
/// every one of its cells is revealed (strict).</para>
/// <para>Built on the main thread inside EncodingWriteGuard right after the adapter encoded the frame, so the card
/// damage previews it refreshes are restored and the adapter bytes are the same with or without this capability.
/// A null number means the game could not compute it at this moment.</para>
/// </summary>
internal static class VisibleState
{
    public const string Schema = "visible_state/1";

    public static Dictionary<string, object?> Build(RunSession session, Decision d, RunState s)
    {
        Player me = s.Players[0];
        bool inCombat = CombatManager.Instance.IsInProgress && me.PlayerCombatState != null;
        return new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["decision"] = new Dictionary<string, object?> { ["kind"] = d.Kind.ToString(), ["selected"] = d.Selected },
            ["run"] = Run(s, me),
            ["map"] = s.Map == null ? null : Map(s),
            ["combat"] = inCombat ? Combat(me) : null,
            ["screen"] = Screen(session, d, me),
        };
    }

    private static Dictionary<string, object?> Run(RunState s, Player me) => new()
    {
        ["character"] = me.Character.Id.Entry,
        ["ascension"] = s.AscensionLevel,
        ["act"] = s.CurrentActIndex,
        ["act_id"] = s.Act?.Id.Entry,
        ["floor"] = s.TotalFloor,
        ["room"] = s.CurrentRoom?.RoomType.ToString(),
        ["encounter_id"] = s.CurrentRoom is CombatRoom cr ? cr.Encounter?.Id.Entry : null,
        ["event_id"] = s.CurrentRoom is EventRoom er ? (er.LocalMutableEvent?.Id.Entry ?? er.CanonicalEvent?.Id.Entry) : null,
        ["gold"] = me.Gold,
        ["hp"] = me.Creature.CurrentHp,
        ["max_hp"] = me.Creature.MaxHp,
        ["deck"] = me.Deck.Cards.Select(Card).ToList(),
        ["relics"] = me.Relics.Select(r => new Dictionary<string, object?>
        {
            ["id"] = r.Id.Entry,
            ["counter"] = r.ShowCounter ? r.DisplayAmount : null,
            ["used_up"] = r.IsUsedUp,
        }).ToList(),
        ["potions"] = me.PotionSlots.Select((p, i) => new Dictionary<string, object?> { ["slot"] = i, ["id"] = p?.Id.Entry }).ToList(),
        // Both boss icons are drawn on the act map (NMapScreen: BossEncounter, SecondBossEncounter).
        ["boss_ids"] = s.Act == null ? new List<string>()
            : new[] { s.Act.BossEncounter?.Id.Entry, s.Act.SecondBossEncounter?.Id.Entry }.Where(x => x != null).Cast<string>().ToList(),
    };

    private static Dictionary<string, object?> Map(RunState s)
    {
        var map = s.Map;
        var points = map.GetAllMapPoints().Append(map.StartingMapPoint).Append(map.BossMapPoint);
        if (map.SecondBossMapPoint != null) points = points.Append(map.SecondBossMapPoint);
        var all = points.Distinct().OrderBy(p => p.coord.row).ThenBy(p => p.coord.col).ToList();
        return new Dictionary<string, object?>
        {
            ["current"] = s.CurrentMapCoord is { } cur ? Coord(cur) : null,
            ["visited"] = s.VisitedMapCoords.Select(Coord).ToList(),
            ["travelable"] = RunSessionMap.Travelable(s).Select(p => Coord(p.coord)).ToList(),
            ["nodes"] = all.Select(p => new Dictionary<string, object?>
            {
                ["col"] = p.coord.col,
                ["row"] = p.coord.row,
                ["type"] = p.PointType.ToString(),
                ["next"] = p.Children.OrderBy(c => c.coord.col).Select(c => Coord(c.coord)).ToList(),
                ["quests"] = p.Quests.Select(q => q.Id.Entry).ToList(),
            }).ToList(),
        };
    }

    private static int[] Coord(MapCoord c) => new[] { c.col, c.row };

    private static Dictionary<string, object?> Combat(Player me)
    {
        var cs = me.Creature.CombatState!;
        var pcs = me.PlayerCombatState!;
        var targets = cs.PlayerCreatures;
        return new Dictionary<string, object?>
        {
            ["turn"] = pcs.TurnNumber,
            ["energy"] = pcs.Energy,
            ["max_energy"] = pcs.MaxEnergy,
            ["stars"] = pcs.Stars,
            ["creatures"] = cs.Creatures.Select((c, i) => Creature(c, i, me, targets)).ToList(),
            ["orb_slots"] = pcs.OrbQueue.Capacity,
            ["orbs"] = pcs.OrbQueue.Orbs.Select(o => new Dictionary<string, object?>
            {
                ["id"] = o.Id.Entry,
                ["passive"] = (double)o.PassiveVal,
                ["evoke"] = (double)o.EvokeVal,
            }).ToList(),
            ["hand"] = pcs.Hand.Cards.Select(c => HandCard(c, cs, me)).ToList(),
            // The draw pile view lists its cards sorted; the order is never given.
            ["draw"] = new Dictionary<string, object?>
            {
                ["count"] = pcs.DrawPile.Cards.Count,
                ["cards"] = pcs.DrawPile.Cards.OrderBy(c => c.Id.Entry, StringComparer.Ordinal).ThenBy(c => c.CurrentUpgradeLevel)
                    .ThenBy(c => c.Enchantment?.Id.Entry ?? "", StringComparer.Ordinal).Select(Card).ToList(),
            },
            ["discard"] = pcs.DiscardPile.Cards.Select(Card).ToList(),
            ["exhaust"] = pcs.ExhaustPile.Cards.Select(Card).ToList(),
            ["play"] = pcs.PlayPile.Cards.Select(Card).ToList(),
        };
    }

    private static Dictionary<string, object?> Creature(Creature c, int pos, Player me, IEnumerable<Creature> targets)
    {
        List<Dictionary<string, object?>>? intents = null;
        if (c.Monster is { NextMove: { } move } && c.IsAlive)
        {
            intents = new();
            foreach (AbstractIntent intent in move.Intents)
            {
                var it = new Dictionary<string, object?> { ["type"] = intent.IntentType.ToString() };
                if (intent is AttackIntent atk)
                {
                    it["damage"] = IntentDamage(atk, targets, c);
                    it["hits"] = Math.Max(1, atk.Repeats);
                }
                intents.Add(it);
            }
        }
        return new Dictionary<string, object?>
        {
            ["pos"] = pos,
            ["id"] = c.IsPlayer ? "PLAYER" : c.Monster?.Id.Entry,      // same id as candidate descriptors; the character is run.character
            ["is_player"] = c.IsPlayer,
            ["side"] = c.IsPlayer || c.Side == me.Creature.Side ? "ally" : "enemy",
            ["alive"] = c.IsAlive,
            ["hp"] = c.CurrentHp,
            ["max_hp"] = c.MaxHp,
            ["block"] = c.Block,
            ["powers"] = c.Powers.Select(p => new Dictionary<string, object?>
            {
                ["id"] = p.Id.Entry,
                ["amount"] = p.Amount,
                ["display"] = p.DisplayAmount,
                ["debuff"] = p.Type == MegaCrit.Sts2.Core.Entities.Powers.PowerType.Debuff,
            }).ToList(),
            ["intents"] = intents,
        };
    }

    private static int? IntentDamage(AttackIntent atk, IEnumerable<Creature> targets, Creature owner)
    {
        try { return atk.GetSingleDamage(targets, owner); }
        catch (Exception) { return null; }  // fail-open: same guard as the AD encoder (Creatures.cs); reported as null, never as a number
    }

    private static Dictionary<string, object?> Card(CardModel c) => new()
    {
        ["id"] = c.Id.Entry,
        ["upgrade"] = c.CurrentUpgradeLevel,
        ["enchant"] = c.Enchantment?.Id.Entry,
        ["type"] = c.Type.ToString(),
        ["rarity"] = c.Rarity.ToString(),
    };

    private static Dictionary<string, object?> HandCard(CardModel c, ICombatState cs, Player me)
    {
        var card = Card(c);
        bool costsX = c.EnergyCost.CostsX;
        card["cost_x"] = costsX;
        card["cost"] = costsX ? null : c.EnergyCost.GetWithModifiers(CostModifiers.All);
        card["star_cost"] = c.HasStarCostX ? null : c.CurrentStarCost < 0 ? null : c.GetStarCostWithModifiers();
        card["playable"] = c.CanPlay();
        card["target"] = c.TargetType.ToString();
        // The numbers printed on the card face: the game's own preview with no target (restored by EncodingWriteGuard).
        c.UpdateDynamicVarPreview(CardPreviewMode.Normal, null, c.DynamicVars);
        int? dmg = null, block = null, hits = null;
        var vars = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (name, v) in c.DynamicVars)
        {
            double pv = (double)v.PreviewValue;
            if (double.IsFinite(pv)) vars[name] = pv;
            if (name is "Damage" or "CalculatedDamage" or "OstyDamage") dmg = (int)v.PreviewValue;
            else if (name is "Block" or "CalculatedBlock") block = (int)v.PreviewValue;
            else if (name is "HitCount" or "CalculatedHits") hits = (int)v.PreviewValue;
        }
        card["damage"] = dmg;
        card["block"] = block;
        card["hits"] = hits;
        card["vars"] = vars;

        // Per-target card-face damage preview for targeted cards (e.g. Vulnerable / enemy powers), restored by EncodingWriteGuard.
        Dictionary<string, int>? targetDamage = null;
        if (c.TargetType == TargetType.AnyEnemy)
        {
            var creatures = cs.Creatures;
            for (int pos = 0; pos < creatures.Count; pos++)
            {
                var enemy = creatures[pos];
                if (!enemy.IsAlive || enemy.IsPlayer || enemy.Side == me.Creature.Side) continue;
                try
                {
                    c.UpdateDynamicVarPreview(CardPreviewMode.Normal, enemy, c.DynamicVars);
                    foreach (var (name, v) in c.DynamicVars)
                    {
                        if (name is "Damage" or "CalculatedDamage" or "OstyDamage")
                        {
                            (targetDamage ??= new Dictionary<string, int>(StringComparer.Ordinal))[pos.ToString()] = (int)v.PreviewValue;
                            break;
                        }
                    }
                }
                catch (Exception) { }  // fail-open: preview unavailable for this target, omitted rather than guessing
            }
            c.UpdateDynamicVarPreview(CardPreviewMode.Normal, null, c.DynamicVars);
        }
        card["target_damage"] = targetDamage;
        return card;
    }

    private static Dictionary<string, object?> Screen(RunSession session, Decision d, Player me)
    {
        // Objects on screen that are not candidates (the AD session lists them in Decision.Shown / Locked), plus the
        // card-selection prompt and the Crystal Sphere board. Candidates themselves are in the frame header.
        // The AD session also lists the cards inside card rewards that are not open yet (zones RewardGroup1-3);
        // the reward screen does not show them, so they are left out.
        var shown = d.Shown.Where(t => !(t.Obj is CardModel && t.Zone is Zone.RewardGroup1 or Zone.RewardGroup2 or Zone.RewardGroup3))
            .Select(t => new Dictionary<string, object?>
        {
            ["ref"] = CandidateDescriptors.RefOf(t.Obj, me),
            ["zone"] = t.Zone.ToString(),
            ["price"] = t.Price > 0 ? (int)t.Price : null,
        }).ToList();
        var locked = d.Locked.Select(t => new Dictionary<string, object?>
        {
            ["ref"] = CandidateDescriptors.RefOf(t.Obj, me),
            ["price"] = (int)t.Price,
            ["short_by"] = Math.Max(0, (int)t.Price - me.Gold),
        }).ToList();
        Dictionary<string, object?>? select = null;
        if (d.Kind == DecisionKind.CardSelect && session.Selecting is { } pc)
            select = new Dictionary<string, object?>
            {
                ["min"] = pc.Min,
                ["max"] = Math.Min(pc.Max, pc.Options.Count),
                ["cancelable"] = pc.Cancelable,
                ["options"] = pc.Options.Select(Card).ToList(),
                ["selected"] = session.SelectedIndices.ToList(),
            };
        Dictionary<string, object?>? restSite = null;
        if (d.Kind == DecisionKind.RestSite)
        {
            var (actual, nominal, _) = RunSession.RestHealInfo(me);
            restSite = new Dictionary<string, object?> { ["heal_amount"] = actual, ["nominal_heal"] = nominal };
        }
        Dictionary<string, object?>? evInfo = null;
        if (d.Kind == DecisionKind.Event && me.RunState.CurrentRoom is EventRoom evRoom && (evRoom.LocalMutableEvent ?? evRoom.CanonicalEvent) is { } ev)
        {
            evInfo = new Dictionary<string, object?>
            {
                ["id"] = ev.Id.Entry,
                ["locked_options"] = ev.CurrentOptions.Where(o => o.IsLocked).Select(o => o.TextKey).ToList(),
            };
        }
        return new Dictionary<string, object?>
        {
            ["shown"] = shown,
            ["unaffordable"] = locked,
            ["card_select"] = select,
            ["crystal_sphere"] = d.Kind == DecisionKind.Minigame && FakeScreens.CrystalSphere is { } m ? Sphere(m) : null,
            ["rest_site"] = restSite,
            ["event"] = evInfo,
        };
    }

    private static Dictionary<string, object?> Sphere(MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame m)
    {
        var cells = new List<Dictionary<string, object?>>();
        for (int x = 0; x < m.GridSize.X; x++)
        for (int y = 0; y < m.GridSize.Y; y++)
        {
            var cell = m.cells[x, y];
            if (cell.IsHidden) continue;
            string? kind = null;
            if (cell.Item is { } it)
            {
                bool whole = true;
                for (int i = 0; i < it.Size.X && whole; i++)
                for (int j = 0; j < it.Size.Y; j++)
                    if (m.cells[it.Position.X + i, it.Position.Y + j].IsHidden) { whole = false; break; }
                if (whole) kind = it.GetType().Name;
            }
            cells.Add(new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["has_item"] = cell.Item != null, ["item"] = kind });
        }
        return new Dictionary<string, object?>
        {
            ["width"] = m.GridSize.X,
            ["height"] = m.GridSize.Y,
            ["divinations"] = m.DivinationCount,
            ["revealed"] = cells,
        };
    }
}
