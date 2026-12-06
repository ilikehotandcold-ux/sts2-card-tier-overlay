using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Models;

namespace StsTierOverlay;

/// <summary>
/// Deck-aware adjustment of a card's tier: how much better or worse an offered card is in the deck you have now.
/// <list type="bullet">
/// <item>Payoff: the card wants something (Poison, orbs, exhausted cards, Shivs...). It goes up when your deck has
///   more of it than an average deck of your character, and down when your deck has none once it has taken shape.</item>
/// <item>Enabler: the card gives something that payoffs already in your deck want.</item>
/// <item>Scaling: Strength-like buffs against how many attacks (or block, orbs) your deck has, and the other way round.</item>
/// <item>AoE: area damage when the deck has none.</item>
/// </list>
/// "Average deck" is the character's starter deck plus <see cref="TypicalPicks"/> average cards of its own pool, so
/// 3 orb cards are a lot for the Ironclad and normal for the Defect, and the starter Strikes are not a bonus. The result is in tier steps (+1 = one tier better), clamped to ±<see cref="Weights.MaxShift"/>.
/// </summary>
internal static class DeckSynergy
{
    /// <summary>Tunable weights. tools/TierModel fits them on run history (see README); the defaults come from there.</summary>
    internal sealed class Weights
    {
        public double Payoff = 3.0;
        public double Enabler = 0.9;
        public double Scaling = 0.0;
        public double Aoe = 1.2;
        public double Balance = 0.6;
        public double Act = 0.4;
        public double MaxShift = 1.5;
        public static Weights Default = new();
    }

    internal sealed record Result(double Delta, List<string> Reasons);

    private sealed class Baseline
    {
        public readonly Dictionary<string, double> Give = new();  // average amount per card in the pool
        public readonly Dictionary<string, double> Soft = new();
    }

    /// <summary>Cards picked on top of the starter deck in the "average deck" used as the reference.</summary>
    public const int TypicalPicks = 10;

    private static readonly Dictionary<Type, Baseline> Baselines = new();
    private static readonly Queue<CardModel> WarmQueue = new();
    private static Type? _warmingChar;

    /// <summary>
    /// Gives per card in an average deck of the character, computed once per character (a few ms per card the first
    /// time: <see cref="CardRoles"/> reads each card's IL once and caches it).
    /// </summary>
    private static Baseline GetBaseline(CharacterModel character)
    {
        if (Baselines.TryGetValue(character.GetType(), out Baseline? b)) return b;
        var poolGive = new Dictionary<string, double>();
        var poolSoft = new Dictionary<string, double>();
        int n = 0;
        foreach (CardModel c in character.CardPool.AllCards)
        {
            if (c.Rarity.ToString() is not ("Common" or "Uncommon" or "Rare")) continue;
            CardRole r = CardRoles.Get(c);
            n++;
            foreach ((string k, double v) in r.Gives) Add(poolGive, k, v);
            foreach ((string k, double v) in r.SoftWants) Add(poolSoft, k, v);
        }
        var starterGive = new Dictionary<string, double>();
        var starterSoft = new Dictionary<string, double>();
        int s = 0;
        foreach (CardModel c in character.StartingDeck)
        {
            CardRole r = CardRoles.Get(c);
            s++;
            foreach ((string k, double v) in r.Gives) Add(starterGive, k, v);
            foreach ((string k, double v) in r.SoftWants) Add(starterSoft, k, v);
        }
        foreach (RelicModel rel in character.StartingRelics)
        {
            CardRole r = CardRoles.GetRelic(rel);
            foreach ((string k, double v) in r.Gives) Add(starterGive, k, v * 1.5);
        }
        b = new Baseline();
        double total = s + TypicalPicks;
        foreach (string k in poolGive.Keys.Union(starterGive.Keys))
            b.Give[k] = (starterGive.GetValueOrDefault(k) + TypicalPicks * poolGive.GetValueOrDefault(k) / Math.Max(n, 1)) / total;
        foreach (string k in poolSoft.Keys.Union(starterSoft.Keys))
            b.Soft[k] = (starterSoft.GetValueOrDefault(k) + TypicalPicks * poolSoft.GetValueOrDefault(k) / Math.Max(n, 1)) / total;
        return Baselines[character.GetType()] = b;
    }

    /// <summary>Warms the per-card role cache and the character's baseline, so the first offer screen does not stall.</summary>
    public static void Prepare(CharacterModel character) => GetBaseline(character);

    /// <summary>
    /// Incrementally warms the role cache for <paramref name="character"/> up to <paramref name="budgetMs"/> ms per
    /// frame, then builds the baseline. Returns true once ready.
    /// </summary>
    public static bool PrepareStep(CharacterModel character, double budgetMs = 3)
    {
        Type type = character.GetType();
        if (Baselines.ContainsKey(type)) return true;
        if (_warmingChar != type)
        {
            _warmingChar = type;
            WarmQueue.Clear();
            var seen = new HashSet<Type>();
            foreach (CardModel c in character.CardPool.AllCards)
            {
                if (c.Rarity.ToString() is ("Common" or "Uncommon" or "Rare") && seen.Add(c.GetType()))
                    WarmQueue.Enqueue(c);
            }
            foreach (CardModel c in character.StartingDeck)
            {
                if (seen.Add(c.GetType())) WarmQueue.Enqueue(c);
            }
        }
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (WarmQueue.Count > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds < budgetMs)
            CardRoles.Get(WarmQueue.Dequeue());
        if (WarmQueue.Count > 0) return false;
        GetBaseline(character);
        return true;
    }

    public static bool IsPrepared(CharacterModel character) => Baselines.ContainsKey(character.GetType());

    /// <param name="offered">The card being offered.</param>
    /// <param name="deck">Your deck right now (without the offered card).</param>
    /// <param name="floor">Floor of the run (1 = first floor). Early on, missing support is not held against payoffs.</param>
    /// <param name="character">Your character: its starter deck and card pool define the average deck.</param>
    /// <param name="w">Optional weight override (defaults to <see cref="Weights.Default"/>).</param>
    /// <param name="relics">Your current relics, if available.</param>
    /// <param name="actIndex">0-based act index, or -1 to infer from <paramref name="floor"/>.</param>
    /// <param name="maxEnergy">Player's base max energy per turn (default 3).</param>
    public static Result Evaluate(CardModel offered, IReadOnlyList<CardModel> deck, int floor, CharacterModel character,
        Weights? w = null, IReadOnlyList<RelicModel>? relics = null, int actIndex = -1, int maxEnergy = 3)
    {
        w ??= Weights.Default;
        var reasons = new List<string>();
        Baseline baseline = GetBaseline(character);
        CardRole card = CardRoles.Get(offered);

        int n = Math.Max(deck.Count, 5);
        var supply = new Dictionary<string, double>();
        var demand = new Dictionary<string, double>();
        var softDemand = new Dictionary<string, double>();
        var relicSupplyNames = new Dictionary<string, string>();
        var relicDemandNames = new Dictionary<string, string>();
        int aoe = 0, playableCount = 0;
        double costSum = 0;
        foreach (CardModel d in deck)
        {
            CardRole r = CardRoles.Get(d);
            foreach ((string k, double v) in r.Gives) Add(supply, k, v);
            foreach ((string k, double v) in r.Wants) Add(demand, k, v);
            foreach ((string k, double v) in r.SoftWants) Add(softDemand, k, v);
            if (r.AoeDamage) aoe++;
            if (r.Cost >= 0) { costSum += r.Cost; playableCount++; }
        }
        if (relics != null)
        {
            foreach (RelicModel rel in relics)
            {
                CardRole r = CardRoles.GetRelic(rel);
                foreach ((string k, double v) in r.Gives)
                {
                    Add(supply, k, v * 1.5);
                    if (!IsGeneric(k)) relicSupplyNames.TryAdd(k, r.Name);
                }
                foreach ((string k, double v) in r.Wants)
                {
                    Add(demand, k, v * 1.5);
                    if (!IsGeneric(k)) relicDemandNames.TryAdd(k, r.Name);
                }
            }
        }
        // How settled the deck is: missing support only counts against a payoff after the first few floors.
        double maturity = Math.Clamp((floor - 3) / 10.0, 0, 1);

        // Payoff: what the card wants, compared with an average deck of this character.
        double payoff = 0;
        foreach ((string k, double want) in card.Wants)
        {
            double s = Relative(supply.GetValueOrDefault(k) / n, baseline.Give.GetValueOrDefault(k));
            if (s < 0) s *= maturity;
            payoff += want * s;
            if (Math.Abs(s) >= 0.25)
            {
                if (s > 0)
                {
                    string relNote = relicSupplyNames.TryGetValue(k, out string? rn) ? $" + {rn}" : "";
                    reasons.Add($"+ deck has {Label(k)} ({supply.GetValueOrDefault(k):0.#}{relNote})");
                }
                else reasons.Add($"- deck lacks {Label(k)}");
            }
        }

        // Enabler: what the card gives that payoffs already in the deck (or relics) want.
        // Generic resources (attacks, block, draw...) are in every deck, so skip them here to avoid noise.
        var contributions = new List<double>();
        foreach ((string k, double give) in card.Gives)
        {
            if (IsGeneric(k)) continue;
            double need = demand.GetValueOrDefault(k);
            if (need <= 0) continue;
            double ratio = supply.GetValueOrDefault(k) / n / Math.Max(baseline.Give.GetValueOrDefault(k), 0.02);
            double scarcity = 1 / (1 + ratio);
            double c = Math.Min(1, give) * (1 - Math.Exp(-need)) * scarcity;
            contributions.Add(c);
            if (c >= 0.3)
            {
                string relNote = relicDemandNames.TryGetValue(k, out string? rn) ? $" ({rn})" : "";
                reasons.Add($"+ feeds {Label(k)} payoffs{relNote}");
            }
        }
        contributions.Sort((a, b) => b.CompareTo(a));
        double enabler = contributions.Count == 0 ? 0 : contributions[0] + 0.5 * contributions.Skip(1).Take(2).Sum();

        // Scaling: Strength-like buffs for attack-heavy decks, and attacks for decks with Strength.
        double scaling = 0;
        foreach ((string k, double soft) in card.SoftWants)
        {
            double s = Relative(supply.GetValueOrDefault(k) / n, baseline.Give.GetValueOrDefault(k));
            if (s > 0) scaling += soft * s;
        }
        foreach ((string k, double give) in card.Gives)
        {
            if (!baseline.Soft.TryGetValue(k, out double avg) || avg <= 0) continue;
            double s = Relative(softDemand.GetValueOrDefault(k) / n, avg);
            if (s < 0) s *= maturity;
            scaling += 0.5 * Math.Min(1, give) * s;
            if (Math.Abs(s) >= 0.3 && w.Scaling > 0) reasons.Add(s > 0 ? $"+ deck uses {Label(k)} well" : $"- few cards use {Label(k)}");
        }

        // Area damage: worth more while the deck has none.
        double area = 0;
        if (card.AoeDamage)
        {
            area = aoe == 0 ? 1 : aoe == 1 ? 0.3 : -0.3;
            if (aoe == 0) reasons.Add("+ deck has no area damage");
        }

        // Deck balance: attack/block deficit and energy cost curve.
        double balance = 0;
        if (floor >= 4)
        {
            double blockBase = Math.Max(baseline.Give.GetValueOrDefault("block"), 0.15);
            double blockDensity = supply.GetValueOrDefault("block") / n;
            if (card.Gives.ContainsKey("block") && blockDensity < blockBase * 0.75)
            {
                balance += 0.5;
                if (w.Balance > 0) reasons.Add("+ deck low on block");
            }
            double atkBase = Math.Max(baseline.Give.GetValueOrDefault("attack"), 0.25);
            double atkDensity = supply.GetValueOrDefault("attack") / n;
            if (card.Attack && atkDensity < atkBase * 0.75)
            {
                balance += 0.5;
                if (w.Balance > 0) reasons.Add("+ deck low on attacks");
            }
        }
        if (playableCount >= 6)
        {
            double avgCost = costSum / playableCount;
            double heavyCutoff = maxEnergy >= 4 ? 1.55 : 1.30;
            if (avgCost > heavyCutoff)
            {
                if (card.Cost >= 2)
                {
                    balance -= 0.5;
                    if (w.Balance > 0) reasons.Add("- deck already high-cost");
                }
                else if (card.Cost == 0 || card.Gives.ContainsKey("energy"))
                {
                    balance += 0.5;
                    if (w.Balance > 0) reasons.Add("+ helps high-cost deck");
                }
            }
        }

        // Act pacing: Act 1 needs immediate damage; later acts need defense, draw and scaling.
        int act = actIndex >= 0 ? actIndex : (floor <= 17 ? 0 : floor <= 34 ? 1 : 2);
        double actTerm = 0;
        if (act == 0 && floor <= 12)
        {
            if (card.Attack)
            {
                actTerm += 0.4;
                if (w.Act > 0) reasons.Add("+ early Act 1 damage");
            }
            else if (card.Type == "Power" && card.Cost >= 2)
            {
                actTerm -= 0.35;
                if (w.Act > 0) reasons.Add("- slow power in Act 1");
            }
        }
        else if (act >= 1)
        {
            if (card.Type == "Power" || card.Gives.ContainsKey("block") || card.Gives.ContainsKey("draw") || card.Gives.ContainsKey("energy"))
            {
                actTerm += 0.25;
                if (w.Act > 0) reasons.Add("+ late-act utility/defense");
            }
        }

        double delta = w.Payoff * payoff + w.Enabler * enabler + w.Scaling * scaling + w.Aoe * area
                     + w.Balance * balance + w.Act * actTerm;
        return new Result(Math.Clamp(delta, -w.MaxShift, w.MaxShift), reasons);
    }

    /// <summary>
    /// Suggests skipping a card reward when the deck is already mature and large and every offered card scores poorly.
    /// </summary>
    public static bool ShouldSkip(IReadOnlyList<double> adjustedScores, int deckSize, int floor)
    {
        if (adjustedScores.Count == 0 || floor < 10 || deckSize < 18) return false;
        double best = adjustedScores.Max();
        // Bigger decks have a higher bar to add another mediocre card.
        double bar = deckSize >= 28 ? 1.7 : 1.3;
        return best <= bar;
    }

    /// <summary>
    /// Deck density against the pool average: 0 = average, -0.5 = none at all, +1 = three times the average or more.
    /// </summary>
    private static double Relative(double density, double average)
    {
        double r = density / Math.Max(average, 0.02);
        return Math.Clamp((r - 1) / 2, -0.5, 1.0);
    }

    private static bool IsGeneric(string key) =>
        key is "attack" or "block" or "draw" or "energy" or "debuff" or "gen" || key.StartsWith("type:");

    private static string Label(string key)
    {
        if (key.StartsWith("pow:")) key = key[4..].EndsWith("Power") ? key[4..^5] : key[4..];
        else if (key.StartsWith("card:") || key.StartsWith("tag:") || key.StartsWith("kw:")) key = key[(key.IndexOf(':') + 1)..];
        return key;
    }

    private static void Add(Dictionary<string, double> d, string k, double v) => d[k] = d.TryGetValue(k, out double o) ? o + v : v;
}
