using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Models;
using StsTierOverlay;

namespace TierModel;

/// <summary>
/// Reports for the deck-aware tiers: the role of every card (what it gives and wants), and a check against real card
/// picks from the game's run history (.run files).
/// </summary>
internal static class DeckTools
{
    public static int DumpRoles(string outDir)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Directory.CreateDirectory(outDir);
        Runner.InjectModels();
        var sb = new StringBuilder();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int count = 0;
        var seen = new HashSet<Type>();
        foreach (CardPoolModel pool in ModelDb.AllCardPools)
        {
            sb.AppendLine($"## {Runner.PoolName(pool)}");
            foreach (CardModel card in pool.AllCards.OrderBy(c => c.GetType().Name, StringComparer.Ordinal))
            {
                if (!seen.Add(card.GetType())) continue;
                CardRole r = CardRoles.Get(card);
                count++;
                sb.AppendLine($"- {r.Name} ({r.Type} {r.Rarity}{(r.AoeDamage ? ", AoE" : "")}): {r}");
            }
            sb.AppendLine();
        }
        string path = Path.Combine(outDir, "roles.md");
        File.WriteAllText(path, sb.ToString());
        Console.WriteLine($"{count} card roles in {clock.ElapsedMilliseconds} ms -> {path}");
        return 0;
    }

    private sealed record Choice(CardModel[] Options, int Picked, CardModel[] Deck, RelicModel[] Relics, int Floor, int ActIndex, CharacterModel Character, bool Win);
    private sealed record SkipCheck(CardModel[] Options, bool Skipped, CardModel[] Deck, RelicModel[] Relics, int Floor, int ActIndex, CharacterModel Character);

    /// <summary>
    /// Replays every run in the history folders: the deck before each card reward, the cards offered and the one
    /// picked. Then checks how often the highest tier among the options is the card that was picked, with the
    /// tier list alone and with the deck-aware adjustment, and fits the adjustment's weights on those picks.
    /// </summary>
    public static int CheckHistory(string tiersPath, string modelPath, string outDir, IReadOnlyList<string> historyDirs)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Directory.CreateDirectory(outDir);
        Runner.InjectModels();
        TierData tiers = TierData.Parse(File.ReadAllText(tiersPath), tiersPath);
        TierEstimator? model = File.Exists(modelPath) ? TierEstimator.Parse(File.ReadAllText(modelPath), modelPath) : null;

        var cardsById = new Dictionary<string, CardModel>();
        foreach (CardModel c in ModelDb.AllCards) cardsById.TryAdd(c.Id.ToString(), c);
        var relicsById = new Dictionary<string, RelicModel>();
        foreach (RelicModel r in ModelDb.All.OfType<RelicModel>()) relicsById.TryAdd(r.Id.ToString(), r);
        var charsById = ModelDb.AllCharacters.ToDictionary(c => c.Id.ToString(), c => c);

        var choices = new List<Choice>();
        var skipChecks = new List<SkipCheck>();
        int runs = 0, unknownCards = 0;
        foreach (string dir in historyDirs)
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*.run", SearchOption.AllDirectories))
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(File.ReadAllText(file)); }
                catch (Exception) { continue; }
                using (doc)
                {
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("game_mode", out JsonElement gm) && gm.GetString() != "standard") continue;
                    bool win = root.TryGetProperty("win", out JsonElement wv) && wv.ValueKind == JsonValueKind.True;
                    var players = new Dictionary<ulong, (CharacterModel ch, List<CardModel> deck, List<RelicModel> relics)>();
                    foreach (JsonElement p in root.GetProperty("players").EnumerateArray())
                    {
                        if (!charsById.TryGetValue(p.GetProperty("character").GetString() ?? "", out CharacterModel? ch)) continue;
                        players[p.GetProperty("id").GetUInt64()] = (ch, ch.StartingDeck.ToList(), ch.StartingRelics.ToList());
                    }
                    if (players.Count == 0) continue;
                    runs++;
                    int floor = 0, actIdx = -1;
                    foreach (JsonElement act in root.GetProperty("map_point_history").EnumerateArray())
                    {
                        actIdx++;
                        foreach (JsonElement node in act.EnumerateArray())
                        {
                            floor++;
                            // Shop "choices" list every card for sale: what was bought depends on prices and gold.
                            bool shop = node.TryGetProperty("map_point_type", out JsonElement mpt) && mpt.GetString() == "shop";
                            foreach (JsonElement ps in node.GetProperty("player_stats").EnumerateArray())
                            {
                                if (!players.TryGetValue(ps.GetProperty("player_id").GetUInt64(), out var pl)) continue;
                                CardModel? Card(JsonElement e)
                                {
                                    string id = e.GetProperty("id").GetString() ?? "";
                                    if (cardsById.TryGetValue(id, out CardModel? c)) return c;
                                    unknownCards++;
                                    return null;
                                }
                                if (!shop && ps.TryGetProperty("card_choices", out JsonElement cc))
                                {
                                    var opts = new List<(CardModel card, bool picked)>();
                                    bool complete = true;
                                    foreach (JsonElement o in cc.EnumerateArray())
                                    {
                                        CardModel? c = Card(o.GetProperty("card"));
                                        if (c == null) { complete = false; break; }
                                        opts.Add((c, o.GetProperty("was_picked").GetBoolean()));
                                    }
                                    if (complete && opts.Count >= 2)
                                    {
                                        int pickedCount = opts.Count(o => o.picked);
                                        if (pickedCount == 1)
                                        {
                                            choices.Add(new Choice(opts.Select(o => o.card).ToArray(), opts.FindIndex(o => o.picked),
                                                pl.deck.ToArray(), pl.relics.ToArray(), floor, actIdx, pl.ch, win));
                                            skipChecks.Add(new SkipCheck(opts.Select(o => o.card).ToArray(), false,
                                                pl.deck.ToArray(), pl.relics.ToArray(), floor, actIdx, pl.ch));
                                        }
                                        else if (pickedCount == 0)
                                        {
                                            skipChecks.Add(new SkipCheck(opts.Select(o => o.card).ToArray(), true,
                                                pl.deck.ToArray(), pl.relics.ToArray(), floor, actIdx, pl.ch));
                                        }
                                    }
                                }
                                var gained = new List<CardModel>();
                                if (ps.TryGetProperty("cards_gained", out JsonElement g))
                                    foreach (JsonElement e in g.EnumerateArray()) if (Card(e) is CardModel c) gained.Add(c);
                                if (ps.TryGetProperty("cards_removed", out JsonElement r))
                                    foreach (JsonElement e in r.EnumerateArray()) if (Card(e) is CardModel c) Remove(pl.deck, c);
                                if (ps.TryGetProperty("cards_transformed", out JsonElement t))
                                {
                                    foreach (JsonElement e in t.EnumerateArray())
                                    {
                                        if (Card(e.GetProperty("original_card")) is CardModel from) Remove(pl.deck, from);
                                        if (Card(e.GetProperty("final_card")) is CardModel to && !gained.Any(x => x.GetType() == to.GetType())) pl.deck.Add(to);
                                    }
                                }
                                pl.deck.AddRange(gained);
                                if (ps.TryGetProperty("relic_choices", out JsonElement rc) && rc.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (JsonElement e in rc.EnumerateArray())
                                    {
                                        if (e.TryGetProperty("was_picked", out JsonElement wp) && wp.ValueKind == JsonValueKind.True &&
                                            e.TryGetProperty("choice", out JsonElement rid) && rid.GetString() is string id &&
                                            relicsById.TryGetValue(id, out RelicModel? rel))
                                            pl.relics.Add(rel);
                                    }
                                }
                                if (ps.TryGetProperty("bought_relics", out JsonElement br) && br.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (JsonElement e in br.EnumerateArray())
                                    {
                                        if (e.GetString() is string id && relicsById.TryGetValue(id, out RelicModel? rel))
                                            pl.relics.Add(rel);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        Console.WriteLine($"{runs} runs, {choices.Count} card picks ({unknownCards} unknown card ids skipped)");
        if (choices.Count < 20) { Console.Error.WriteLine("not enough picks to check"); return 1; }

        // Base score of every option: Mobalytics tier, or the model's estimate (continuous) for unrated cards.
        var baseCache = new Dictionary<Type, double>();
        double Base(CardModel c)
        {
            if (baseCache.TryGetValue(c.GetType(), out double v)) return v;
            string? t = TierData.Lookup(tiers.Cards, c.GetType().Name);
            if (t != null) v = Tiers.ToIndex(t);
            else if (model != null && TierEstimator.CanEstimate(c.Rarity.ToString())) v = model.Score(CardFeatures.Extract(c, ""));
            else v = 1; // starters, events with no estimate: around C
            return baseCache[c.GetType()] = v;
        }

        // Synergy components, computed once per option with unit weights so any weighting can be scored quickly.
        var parts = choices.Select(ch => ch.Options.Select(o => new[]
        {
            DeckSynergy.Evaluate(o, ch.Deck, ch.Floor, ch.Character, Unit(1, 0, 0, 0, 0, 0), ch.Relics, ch.ActIndex).Delta,
            DeckSynergy.Evaluate(o, ch.Deck, ch.Floor, ch.Character, Unit(0, 1, 0, 0, 0, 0), ch.Relics, ch.ActIndex).Delta,
            DeckSynergy.Evaluate(o, ch.Deck, ch.Floor, ch.Character, Unit(0, 0, 1, 0, 0, 0), ch.Relics, ch.ActIndex).Delta,
            DeckSynergy.Evaluate(o, ch.Deck, ch.Floor, ch.Character, Unit(0, 0, 0, 1, 0, 0), ch.Relics, ch.ActIndex).Delta,
            DeckSynergy.Evaluate(o, ch.Deck, ch.Floor, ch.Character, Unit(0, 0, 0, 0, 1, 0), ch.Relics, ch.ActIndex).Delta,
            DeckSynergy.Evaluate(o, ch.Deck, ch.Floor, ch.Character, Unit(0, 0, 0, 0, 0, 1), ch.Relics, ch.ActIndex).Delta,
        }).ToArray()).ToArray();
        double[][] bases = choices.Select(ch => ch.Options.Select(Base).ToArray()).ToArray();

        (double top1, double logLoss) Score(double beta, double[] w, IEnumerable<int> which)
        {
            int n = 0;
            double ll = 0, hit = 0;
            foreach (int i in which)
            {
                double[] s = bases[i].Select((b, j) => b + Math.Clamp(
                    w[0] * parts[i][j][0] + w[1] * parts[i][j][1] + w[2] * parts[i][j][2] +
                    w[3] * parts[i][j][3] + w[4] * parts[i][j][4] + w[5] * parts[i][j][5],
                    -DeckSynergy.Weights.Default.MaxShift, DeckSynergy.Weights.Default.MaxShift)).ToArray();
                double max = s.Max();
                int tied = s.Count(x => Math.Abs(x - max) < 1e-9);
                if (Math.Abs(s[choices[i].Picked] - max) < 1e-9) hit += 1.0 / tied; // ties: shared credit
                double z = s.Sum(x => Math.Exp(beta * (x - max)));
                ll -= beta * (s[choices[i].Picked] - max) - Math.Log(z);
                n++;
            }
            return (n == 0 ? 0 : hit / n, n == 0 ? 0 : ll / n);
        }

        double FitBeta(double[] w, IEnumerable<int> which)
        {
            double bestB = 1, bestL = double.MaxValue;
            for (double b = 0.0; b <= 4.0; b += 0.05)
            {
                double l = Score(b, w, which).logLoss;
                if (l < bestL) { bestL = l; bestB = b; }
            }
            return bestB;
        }

        // Fit the weights with 5-fold cross-validation, so the reported gain is on picks the fit did not see.
        double[] zero = { 0, 0, 0, 0, 0, 0 };
        double[] defaults = { DeckSynergy.Weights.Default.Payoff, DeckSynergy.Weights.Default.Enabler, DeckSynergy.Weights.Default.Scaling,
            DeckSynergy.Weights.Default.Aoe, DeckSynergy.Weights.Default.Balance, DeckSynergy.Weights.Default.Act };
        int[] all = Enumerable.Range(0, choices.Count).ToArray();
        var rng = new Random(20261206);
        int[] fold = all.Select(_ => rng.Next(5)).ToArray();
        double[] FitWeights(int[] train)
        {
            double[] w = defaults.ToArray();
            double beta = FitBeta(w, train);
            double best = Score(beta, w, train).logLoss;
            double[] grid = { 0, 0.3, 0.6, 0.9, 1.2, 1.6, 2.0, 2.5, 3.0, 4.0, 5.0 };
            for (int pass = 0; pass < 3; pass++)
            {
                for (int k = 0; k < 6; k++)
                {
                    foreach (double g in grid)
                    {
                        double[] t = w.ToArray();
                        t[k] = g;
                        double b2 = FitBeta(t, train);
                        double l = Score(b2, t, train).logLoss;
                        if (l < best - 1e-6) { best = l; w = t; beta = b2; }
                    }
                }
            }
            return w;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Deck-aware tiers against real picks");
        sb.AppendLine();
        sb.AppendLine($"{runs} runs, {choices.Count} card rewards with exactly one card taken. \"Top pick\": the option with the highest " +
                      "score is the card that was taken (a tie between k options counts 1/k). Shops are left out (prices decide there). \"Log loss\": how surprised a pick model based on " +
                      "the score is by the real picks (lower is better).");
        sb.AppendLine();
        sb.AppendLine("| Score | Top pick | Log loss | Top pick (cross-validated) | Log loss (cross-validated) |");
        sb.AppendLine("|---|---|---|---|---|");
        double uniformHit = all.Average(i => 1.0 / choices[i].Options.Length);
        double uniformLl = all.Average(i => Math.Log(choices[i].Options.Length));
        sb.AppendLine($"| Random pick | {uniformHit:P1} | {uniformLl:0.000} | | |");
        foreach ((string label, double[] w) in new[] { ("Tier list only", zero), ("Tier list + deck (default weights)", defaults) })
        {
            (double t, double l) = Score(FitBeta(w, all), w, all);
            sb.AppendLine($"| {label} | {t:P1} | {l:0.000} | | |");
        }
        // Cross-validated fit.
        double cvHit = 0, cvLl = 0;
        var foldWeights = new List<double[]>();
        for (int f = 0; f < 5; f++)
        {
            int[] train = all.Where(i => fold[i] != f).ToArray();
            int[] test = all.Where(i => fold[i] == f).ToArray();
            double[] w = FitWeights(train);
            foldWeights.Add(w);
            (double t, double l) = Score(FitBeta(w, train), w, test);
            cvHit += t * test.Length;
            cvLl += l * test.Length;
        }
        double[] fitted = FitWeights(all);
        (double ft, double fl) = Score(FitBeta(fitted, all), fitted, all);
        sb.AppendLine($"| Tier list + deck (fitted weights) | {ft:P1} | {fl:0.000} | {cvHit / all.Length:P1} | {cvLl / all.Length:0.000} |");
        sb.AppendLine();
        sb.AppendLine($"Fitted weights on all picks: payoff {fitted[0]}, enabler {fitted[1]}, scaling {fitted[2]}, AoE {fitted[3]}, balance {fitted[4]}, act {fitted[5]}.");
        sb.AppendLine("Per fold: " + string.Join("; ", foldWeights.Select(w => string.Join("/", w))));
        sb.AppendLine();

        // Skip-hint check across all card rewards (including skipped ones).
        int totalSkipped = skipChecks.Count(s => s.Skipped);
        int hintShown = 0, hintCorrect = 0;
        foreach (SkipCheck sc in skipChecks)
        {
            double[] adj = sc.Options.Select(o => Base(o) + DeckSynergy.Evaluate(o, sc.Deck, sc.Floor, sc.Character, null, sc.Relics, sc.ActIndex).Delta).ToArray();
            if (DeckSynergy.ShouldSkip(adj, sc.Deck.Length, sc.Floor))
            {
                hintShown++;
                if (sc.Skipped) hintCorrect++;
            }
        }
        sb.AppendLine($"Skip hint: {totalSkipped}/{skipChecks.Count} rewards skipped ({(double)totalSkipped / Math.Max(skipChecks.Count, 1):P1} base rate); " +
                      $"hint fired {hintShown} times, player actually skipped {hintCorrect} ({(hintShown == 0 ? 0 : (double)hintCorrect / hintShown):P1}).");
        sb.AppendLine();

        // Winning runs only: picks that led to a win.
        int[] wins = all.Where(i => choices[i].Win).ToArray();
        if (wins.Length >= 20)
        {
            (double t0, double l0) = Score(FitBeta(zero, wins), zero, wins);
            (double t1, double l1) = Score(FitBeta(defaults, wins), defaults, wins);
            sb.AppendLine($"Winning runs only ({wins.Length} picks): tier list {t0:P1} / {l0:0.000}, with deck {t1:P1} / {l1:0.000}.");
            sb.AppendLine();
        }

        // Examples where the deck changed the order the most.
        sb.AppendLine("## Picks where the deck changed the ranking");
        sb.AppendLine();
        var examples = all.Select(i =>
        {
            double[] d = parts[i].Select(p => Math.Clamp(
                defaults[0] * p[0] + defaults[1] * p[1] + defaults[2] * p[2] +
                defaults[3] * p[3] + defaults[4] * p[4] + defaults[5] * p[5], -1.5, 1.5)).ToArray();
            int before = Array.IndexOf(bases[i], bases[i].Max());
            double[] after = bases[i].Select((b, j) => b + d[j]).ToArray();
            int now = Array.IndexOf(after, after.Max());
            return (i, d, before, now);
        }).Where(x => x.before != x.now).Take(60);
        foreach (var (i, d, before, now) in examples)
        {
            Choice ch = choices[i];
            string opts = string.Join(", ", ch.Options.Select((o, j) =>
                $"{(j == ch.Picked ? "**" : "")}{o.GetType().Name} {bases[i][j]:0.0}{(d[j] >= 0 ? "+" : "")}{d[j]:0.0}{(j == ch.Picked ? "**" : "")}"));
            string why = string.Join("; ", DeckSynergy.Evaluate(ch.Options[now], ch.Deck, ch.Floor, ch.Character, null, ch.Relics, ch.ActIndex).Reasons);
            sb.AppendLine($"- {ch.Character.GetType().Name} floor {ch.Floor}, deck {ch.Deck.Length}: {opts} -> {(now == ch.Picked ? "now matches" : "now differs")} ({why})");
        }
        string path = Path.Combine(outDir, "deck-check.md");
        File.WriteAllText(path, sb.ToString());
        Console.WriteLine(sb.ToString().Split("## Picks")[0]);
        Console.WriteLine($"-> {path}");
        return 0;
    }

    private static DeckSynergy.Weights Unit(double p, double e, double s, double a, double b, double act) =>
        new() { Payoff = p, Enabler = e, Scaling = s, Aoe = a, Balance = b, Act = act, MaxShift = 100 };

    private static void Remove(List<CardModel> deck, CardModel card)
    {
        int i = deck.FindIndex(c => c.GetType() == card.GetType());
        if (i >= 0) deck.RemoveAt(i);
    }
}
