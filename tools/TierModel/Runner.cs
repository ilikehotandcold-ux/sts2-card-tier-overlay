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

/// <summary>Loads the cards, evaluates the models with cross-validation and writes the report.</summary>
internal static class Runner
{
    private const int MinTokenCount = 3;
    private const int Seed = 20261125;
    private const int Folds = 10;
    private const int Repeats = 3;

    // Runtime: the mod can run it (ridge or ordinal on game data only; it has no card text).
    private sealed record Candidate(string Label, Func<IScorer> Make, FeatureSpace Space, bool Runtime = false);

    private static bool IsTextFeature(string name) => name.StartsWith("t:w=") || name.StartsWith("t:w2=") || name.StartsWith("t:text=") || name == "textLength";
    private sealed record Metrics(double Exact, double Within1, double Mae, int[,] Confusion, int N);

    public static int Run(string gameDir, string tiersPath, string outDir, string modelPath)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Directory.CreateDirectory(outDir);

        // --- Cards from the game ------------------------------------------------------------------------
        InjectModels();
        Dictionary<string, string> descriptions = CardText.LoadDescriptions(gameDir);
        Console.WriteLine($"{descriptions.Count} English card descriptions read from the game's data pack");
        var cards = new List<CardInfo>();
        var models = new Dictionary<CardInfo, CardModel>();
        var seen = new HashSet<Type>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (CardPoolModel pool in ModelDb.AllCardPools)
        {
            string poolName = PoolName(pool);
            foreach (CardModel card in pool.AllCards)
            {
                if (!seen.Add(card.GetType())) continue;
                try
                {
                    CardInfo info = CardFeatures.Extract(card, poolName);
                    CardText.AddTokens(info, descriptions.GetValueOrDefault(card.Id.Entry));
                    cards.Add(info);
                    models[info] = card;
                }
                catch (Exception e) { Console.Error.WriteLine($"skip {card.GetType().Name}: {e.Message}"); }
            }
        }
        Console.WriteLine($"features of {cards.Count} cards read in {clock.ElapsedMilliseconds} ms");

        // --- Mobalytics tiers -----------------------------------------------------------------------------
        TierData tiers = TierData.Parse(File.ReadAllText(tiersPath), tiersPath);
        foreach (CardInfo c in cards) c.Tier = TierData.Lookup(tiers.Cards, c.Name);

        List<CardInfo> rated = cards.Where(c => c.Tier != null && c.Rarity != "Basic").ToList();
        // Same rule as the mod: unrated cards of a rarity that is offered as a pick.
        List<CardInfo> targets = cards.Where(c => c.Tier == null && TierEstimator.CanEstimate(c.Rarity)).ToList();
        Console.WriteLine($"{cards.Count} cards read, {rated.Count} rated (training), {targets.Count} unrated to predict");

        // Two feature sets: game data only, and game data plus the English description text.
        FeatureSpace space = FeatureSpace.Build(rated, MinTokenCount, _ => true);
        FeatureSpace noText = FeatureSpace.Build(rated, MinTokenCount, n => !IsTextFeature(n));
        Console.WriteLine($"{space.Names.Length} features ({space.Names.Count(n => n.StartsWith("t:"))} tokens, " +
                          $"{space.Names.Count(IsTextFeature)} from text)");
        WriteFeaturesCsv(Path.Combine(outDir, "features.csv"), cards);

        // --- Candidates and evaluation --------------------------------------------------------------------
        var candidates = new List<Candidate>
        {
            new("majority", () => new ConstantScorer(), space),
            new("rarity prior", () => new RarityScorer(space), space),
        };
        foreach ((string tag, FeatureSpace fs) in new[] { ("no text", noText), ("text", space) })
        {
            bool runtime = fs == noText;
            foreach (double l in new[] { 30.0, 100, 300 }) candidates.Add(new($"{tag}: ridge l={l}", () => new RidgeScorer(l), fs, runtime));
            foreach (double l in new[] { 10.0, 30, 100 }) candidates.Add(new($"{tag}: ordinal l={l}", () => new OrdinalScorer(l), fs, runtime));
            candidates.Add(new($"{tag}: knn k=10", () => new KnnScorer(10), fs));
            candidates.Add(new($"{tag}: ensemble ridge100+ordinal30+knn10",
                () => new EnsembleScorer(new RidgeScorer(100), new OrdinalScorer(30), new KnnScorer(10)), fs));
        }

        int[] y = rated.Select(c => Tiers.ToIndex(c.Tier!)).ToArray();
        string[] groups = rated.Select(c => c.Pool).ToArray();
        var rawBySpace = new Dictionary<FeatureSpace, double[][]>
        {
            [space] = rated.Select(space.Raw).ToArray(),
            [noText] = rated.Select(noText.Raw).ToArray(),
        };

        var rows = new List<(string label, Metrics random, Metrics byPool, Dictionary<string, Metrics> perPool, int[] randomPred)>();
        foreach (Candidate cand in candidates)
        {
            Console.Write($"  {cand.Label,-46}");
            double[][] candRaw = rawBySpace[cand.Space];
            (Metrics random, int[] randomPred) = RandomCv(cand, candRaw, y);
            (Metrics byPool, Dictionary<string, Metrics> perPool) = LeaveOnePoolOut(cand, candRaw, y, groups);
            Console.WriteLine($" random: exact {random.Exact:P0} +-1 {random.Within1:P0} MAE {random.Mae:0.00} | new character: exact {byPool.Exact:P0} +-1 {byPool.Within1:P0} MAE {byPool.Mae:0.00}");
            rows.Add((cand.Label, random, byPool, perPool, randomPred));
        }

        // Best by random-CV MAE among the models the mod can run. The others stay in the report for comparison.
        var best = rows.Where(r => candidates.First(c => c.Label == r.label).Runtime)
            .OrderBy(r => r.random.Mae).ThenByDescending(r => r.random.Exact).First();
        Candidate bestCand = candidates.First(c => c.Label == best.label);
        Console.WriteLine($"best: {best.label}");

        // --- Final model on all rated cards, predictions for the unrated ones ------------------------------
        space = bestCand.Space;
        double[][] raw = rawBySpace[space];
        space.Fit(raw);
        double[][] x = raw.Select(space.Scale).ToArray();
        IScorer final = bestCand.Make();
        final.Train(x, y);
        var cuts = new Cutpoints(final.TrainScores(x), y);
        var knn = new KnnScorer(5);
        knn.Train(x, y);
        var ridge = new RidgeScorer(100);
        ridge.Train(x, y);

        var predictions = targets.Select(c =>
        {
            double[] v = space.Scale(space.Raw(c));
            double score = final.Score(v);
            string near = string.Join(", ", knn.Neighbors(v).Take(3).Select(n => $"{rated[n.index].Name} ({rated[n.index].Tier})"));
            return (card: c, score, tier: Tiers.ToLetter(cuts.Tier(score)), near);
        }).ToList();

        WritePredictionsCsv(Path.Combine(outDir, "predictions.csv"), predictions);
        string? modelDir = Path.GetDirectoryName(Path.GetFullPath(modelPath));
        if (modelDir != null) Directory.CreateDirectory(modelDir);
        WriteRuntimeModel(modelPath, space, final, cuts, best.label, tiers.Updated, rated.Count, best.random, best.byPool);

        // Load the file back with the mod's own code and check it gives the same tier for every card. Unrated cards
        // go through the mod's whole path (TierEstimator.Estimate on the game's card), the way the badges get them.
        TierEstimator modFile = TierEstimator.Parse(File.ReadAllText(modelPath), modelPath);
        int mismatches = 0;
        foreach (CardInfo c in rated.Concat(targets))
        {
            string expected = Tiers.ToLetter(cuts.Tier(final.Score(space.Scale(space.Raw(c)))));
            string? got = c.Tier == null ? modFile.Estimate(models[c]) : modFile.Tier(c);
            if (got == expected) continue;
            mismatches++;
            Console.Error.WriteLine($"runtime mismatch {c.Name}: model file says {got ?? "nothing"}, trained model {expected}");
        }
        Console.WriteLine($"model for the mod: {Path.GetFullPath(modelPath)} ({space.Names.Length} features; " +
                          $"runtime check: {rated.Count + targets.Count - mismatches}/{rated.Count + targets.Count} cards match)");
        string reportPath = Path.Combine(outDir, "report.md");
        File.WriteAllText(reportPath, BuildReport(cards, rated, targets, space, rows.Select(r => (r.label, r.random, r.byPool, r.perPool)).ToList(),
            best.label, best.randomPred, y, ridge, predictions));
        Console.WriteLine($"report: {Path.GetFullPath(reportPath)}");
        return mismatches == 0 ? 0 : 1;
    }

    internal static string PoolName(CardPoolModel pool) => pool.GetType().Name.Replace("CardPool", "");

    /// <summary>Registers every model with the game's database, the way the game's own tests do.</summary>
    internal static void InjectModels()
    {
        foreach (Type t in typeof(CardModel).Assembly.GetTypes())
        {
            if (t.IsAbstract || !typeof(AbstractModel).IsAssignableFrom(t)) continue;
            if (!(typeof(CardModel).IsAssignableFrom(t) || typeof(CardPoolModel).IsAssignableFrom(t)
                || typeof(CharacterModel).IsAssignableFrom(t) || typeof(PowerModel).IsAssignableFrom(t)
                || typeof(RelicModel).IsAssignableFrom(t) || typeof(RelicPoolModel).IsAssignableFrom(t))) continue;
            try { ModelDb.Inject(t); }
            catch (Exception e) { Console.Error.WriteLine($"inject {t.Name}: {e.Message}"); }
        }
    }

    /// <summary>k-fold CV repeated with different shuffles: "a new card for a character we already know".</summary>
    private static (Metrics, int[]) RandomCv(Candidate cand, double[][] raw, int[] y)
    {
        int n = y.Length;
        var confusion = new int[5, 5];
        int exact = 0, within = 0, total = 0;
        double absErr = 0;
        var firstPred = new int[n];
        for (int rep = 0; rep < Repeats; rep++)
        {
            var rng = new Random(Seed + rep);
            int[] order = Enumerable.Range(0, n).OrderBy(_ => rng.Next()).ToArray();
            for (int f = 0; f < Folds; f++)
            {
                var test = order.Where((_, i) => i % Folds == f).ToArray();
                var train = order.Where((_, i) => i % Folds != f).ToArray();
                int[] pred = FitPredict(cand, raw, y, train, test);
                for (int i = 0; i < test.Length; i++)
                {
                    int t = y[test[i]], p = pred[i];
                    confusion[t, p]++;
                    if (p == t) exact++;
                    if (Math.Abs(p - t) <= 1) within++;
                    absErr += Math.Abs(p - t);
                    total++;
                    if (rep == 0) firstPred[test[i]] = p;
                }
            }
        }
        return (new Metrics((double)exact / total, (double)within / total, absErr / total, confusion, total), firstPred);
    }

    /// <summary>Hold out a whole character: "a new character like the Fool, with no rated cards at all".</summary>
    private static (Metrics, Dictionary<string, Metrics>) LeaveOnePoolOut(Candidate cand, double[][] raw, int[] y, string[] groups)
    {
        var per = new Dictionary<string, Metrics>();
        var confusion = new int[5, 5];
        int exact = 0, within = 0, total = 0;
        double absErr = 0;
        foreach (string g in groups.Distinct().Where(g => groups.Count(x => x == g) >= 30))
        {
            int[] test = Enumerable.Range(0, y.Length).Where(i => groups[i] == g).ToArray();
            int[] train = Enumerable.Range(0, y.Length).Where(i => groups[i] != g).ToArray();
            int[] pred = FitPredict(cand, raw, y, train, test);
            var conf = new int[5, 5];
            int e = 0, w = 0;
            double a = 0;
            for (int i = 0; i < test.Length; i++)
            {
                int t = y[test[i]], p = pred[i];
                conf[t, p]++;
                confusion[t, p]++;
                if (p == t) { e++; exact++; }
                if (Math.Abs(p - t) <= 1) { w++; within++; }
                a += Math.Abs(p - t);
                absErr += Math.Abs(p - t);
                total++;
            }
            per[g] = new Metrics((double)e / test.Length, (double)w / test.Length, a / test.Length, conf, test.Length);
        }
        return (new Metrics((double)exact / total, (double)within / total, absErr / total, confusion, total), per);
    }

    private static int[] FitPredict(Candidate cand, double[][] raw, int[] y, int[] train, int[] test)
    {
        var fold = new FeatureSpace(cand.Space.Names);
        fold.Fit(train.Select(i => raw[i]).ToArray());
        double[][] xTrain = train.Select(i => fold.Scale(raw[i])).ToArray();
        int[] yTrain = train.Select(i => y[i]).ToArray();
        IScorer s = cand.Make();
        s.Train(xTrain, yTrain);
        if (s is ConstantScorer) return test.Select(_ => (int)s.Score(Array.Empty<double>())).ToArray();
        var cuts = new Cutpoints(s.TrainScores(xTrain), yTrain);
        return test.Select(i => cuts.Tier(s.Score(fold.Scale(raw[i])))).ToArray();
    }

    // --- Output -----------------------------------------------------------------------------------------

    private static void WriteFeaturesCsv(string path, List<CardInfo> cards)
    {
        var sb = new StringBuilder();
        sb.AppendLine("card,pool,rarity,tier,summary,tokens");
        foreach (CardInfo c in cards.OrderBy(c => c.Pool).ThenBy(c => c.Name))
            sb.AppendLine($"{c.Name},{c.Pool},{c.Rarity},{c.Tier ?? ""},\"{c.Summary}\",\"{string.Join(" ", c.Tokens)} {string.Join(" ", c.Num.Select(kv => $"{kv.Key}={kv.Value:0.##}"))}\"");
        File.WriteAllText(path, sb.ToString());
    }

    private static void WritePredictionsCsv(string path, List<(CardInfo card, double score, string tier, string near)> preds)
    {
        var sb = new StringBuilder();
        sb.AppendLine("card,pool,rarity,predicted,score,summary,most_similar_rated");
        foreach (var p in preds.OrderBy(p => p.card.Pool).ThenByDescending(p => p.score))
            sb.AppendLine($"{p.card.Name},{p.card.Pool},{p.card.Rarity},{p.tier},{p.score:0.00},\"{p.card.Summary}\",\"{p.near}\"");
        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>The model the mod loads (format: see <see cref="TierEstimator"/>).</summary>
    private static void WriteRuntimeModel(string path, FeatureSpace space, IScorer model, Cutpoints cuts, string label,
        string tiersUpdated, int trainedOn, Metrics random, Metrics byPool)
    {
        (double bias, double[] w, double[]? theta) = model switch
        {
            RidgeScorer r => (r.Bias, r.W, (double[]?)null),
            OrdinalScorer o => (0.0, o.W, o.Theta),
            _ => throw new InvalidOperationException($"{model.Name} cannot be exported"),
        };
        var obj = new Dictionary<string, object?>
        {
            ["_updated"] = DateTime.Now.ToString("yyyy-MM-dd"),
            ["_note"] = "Generated by tools/tier-model.ps1 from data/tiers.json and the card data of the game. Do not edit by hand.",
            ["featureVersion"] = CardFeatures.Version,
            ["model"] = label.Replace("no text: ", "") + " (no text)",
            ["tiersUpdated"] = tiersUpdated,
            ["trainedOn"] = trainedOn,
            ["accuracy"] = new Dictionary<string, double>
            {
                ["exact"] = Math.Round(random.Exact, 3),
                ["within1"] = Math.Round(random.Within1, 3),
                ["mae"] = Math.Round(random.Mae, 3),
                ["newCharacterExact"] = Math.Round(byPool.Exact, 3),
                ["newCharacterWithin1"] = Math.Round(byPool.Within1, 3),
                ["newCharacterMae"] = Math.Round(byPool.Mae, 3),
            },
            ["bias"] = bias,
            ["theta"] = theta,
            ["cuts"] = cuts.Values,
            ["features"] = space.Names.Select((n, j) => new { name = n, mean = space.Mean[j], std = space.Std[j], w = w[j] })
                .Where(f => f.std > 1e-9).ToArray(),
        };
        if (theta == null) obj.Remove("theta");
        File.WriteAllText(path, JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static string BuildReport(List<CardInfo> cards, List<CardInfo> rated, List<CardInfo> targets, FeatureSpace space,
        List<(string label, Metrics random, Metrics byPool, Dictionary<string, Metrics> perPool)> rows, string bestLabel,
        int[] bestPred, int[] y, RidgeScorer ridge, List<(CardInfo card, double score, string tier, string near)> preds)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Tier predictor prototype report");
        sb.AppendLine();
        sb.AppendLine($"Generated {DateTime.Now:yyyy-MM-dd HH:mm}. Cards read from the game: {cards.Count}. " +
                      $"Rated (training, no starters): {rated.Count}. Unrated cards that can be offered: {targets.Count}. " +
                      $"Features: {space.Names.Length} ({space.Names.Count(n => n.StartsWith("t:"))} binary tokens seen on at least {MinTokenCount} rated cards).");
        sb.AppendLine();
        sb.AppendLine("Two tests:");
        sb.AppendLine($"- **Random**: {Folds}-fold cross-validation, {Repeats} shuffles. Simulates a new card for a character that already has ratings.");
        sb.AppendLine("- **New character**: train on every character but one, predict the one left out. Simulates the Fool or a future character.");
        sb.AppendLine();
        sb.AppendLine("Exact = same tier as Mobalytics. ±1 = at most one tier off. MAE = average tiers off. Tiers are mapped so the predicted mix of S/A/B/C/D matches the training mix.");
        sb.AppendLine();
        sb.AppendLine("| Model | Random: exact | ±1 | MAE | New character: exact | ±1 | MAE |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var r in rows)
            sb.AppendLine($"| {(r.label == bestLabel ? "**" + r.label + "**" : r.label)} | {r.random.Exact:P0} | {r.random.Within1:P0} | {r.random.Mae:0.00} | {r.byPool.Exact:P0} | {r.byPool.Within1:P0} | {r.byPool.Mae:0.00} |");
        sb.AppendLine();
        sb.AppendLine("The best row is picked among the models the mod can run (no card text; ridge or ordinal), on these same numbers, so its figures are slightly optimistic.");
        sb.AppendLine();

        var bestRow = rows.First(r => r.label == bestLabel);
        sb.AppendLine($"## Best model: {bestLabel}");
        sb.AppendLine();
        sb.AppendLine("Random test, rows = real tier, columns = predicted:");
        sb.AppendLine();
        sb.AppendLine(Confusion(bestRow.random.Confusion));
        sb.AppendLine("New character test, one row per held-out character:");
        sb.AppendLine();
        sb.AppendLine("| Held out | Cards | Exact | ±1 | MAE |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach ((string g, Metrics m) in bestRow.perPool.OrderBy(k => k.Key))
            sb.AppendLine($"| {g} | {m.N} | {m.Exact:P0} | {m.Within1:P0} | {m.Mae:0.00} |");
        sb.AppendLine();

        sb.AppendLine("### Biggest misses (random test, first shuffle)");
        sb.AppendLine();
        sb.AppendLine("| Card | Pool | Real | Predicted | Card data |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (int i in Enumerable.Range(0, rated.Count).Where(i => Math.Abs(bestPred[i] - y[i]) >= 2).OrderByDescending(i => Math.Abs(bestPred[i] - y[i])).Take(30))
            sb.AppendLine($"| {rated[i].Name} | {rated[i].Pool} | {rated[i].Tier} | {Tiers.ToLetter(bestPred[i])} | {rated[i].Summary} |");
        sb.AppendLine();

        sb.AppendLine("## What the linear model (ridge l=100) learned");
        sb.AppendLine();
        sb.AppendLine("Weights on scaled features (one standard deviation of the feature moves the score by this many tiers).");
        sb.AppendLine();
        var weights = space.Names.Select((n, j) => (n, w: ridge.W[j])).Where(t => Math.Abs(t.w) > 1e-9).OrderByDescending(t => t.w).ToList();
        sb.AppendLine("| Raises the tier | w | Lowers the tier | w |");
        sb.AppendLine("|---|---|---|---|");
        var up = weights.Take(20).ToList();
        var down = weights.AsEnumerable().Reverse().Take(20).ToList();
        for (int i = 0; i < 20; i++)
            sb.AppendLine($"| {(i < up.Count ? up[i].n : "")} | {(i < up.Count ? up[i].w.ToString("0.000") : "")} | {(i < down.Count ? down[i].n : "")} | {(i < down.Count ? down[i].w.ToString("0.000") : "")} |");
        sb.AppendLine();

        sb.AppendLine("## Predictions for unrated cards");
        sb.AppendLine();
        sb.AppendLine("Most similar rated cards are by feature similarity, shown to make each guess easy to sanity-check.");
        foreach (var group in preds.GroupBy(p => p.card.Pool).OrderBy(g => g.Key))
        {
            sb.AppendLine();
            sb.AppendLine($"### {group.Key} ({group.Count()})");
            sb.AppendLine();
            sb.AppendLine("| Card | Predicted | Score | Card data | Most similar rated |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var p in group.OrderByDescending(p => p.score))
                sb.AppendLine($"| {p.card.Name} | **{p.tier}** | {p.score:0.00} | {p.card.Summary} | {p.near} |");
        }
        return sb.ToString();
    }

    private static string Confusion(int[,] m)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| real \\ predicted | S | A | B | C | D |");
        sb.AppendLine("|---|---|---|---|---|---|");
        for (int t = 4; t >= 0; t--)
        {
            sb.Append($"| **{Tiers.ToLetter(t)}** |");
            for (int p = 4; p >= 0; p--) sb.Append($" {m[t, p]} |");
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

/// <summary>Baseline: always the most common training tier.</summary>
internal sealed class ConstantScorer : IScorer
{
    private double _value;
    public string Name => "majority";
    public void Train(double[][] x, int[] y) => _value = y.GroupBy(v => v).OrderByDescending(g => g.Count()).First().Key;
    public double Score(double[] x) => _value;
    public double[] TrainScores(double[][] x) => x.Select(_ => _value).ToArray();
}

/// <summary>Baseline: average tier of training cards with the same rarity and type.</summary>
internal sealed class RarityScorer : IScorer
{
    private readonly int[] _cols;
    private readonly Dictionary<string, double> _mean = new();
    private double _global;
    public string Name => "rarity prior";

    public RarityScorer(FeatureSpace space)
    {
        _cols = space.Names.Select((n, j) => (n, j)).Where(t => t.n.StartsWith("t:rarity=") || t.n.StartsWith("t:type=")).Select(t => t.j).ToArray();
    }

    // Scaled vectors keep the sign pattern of binary columns (above/below mean), so the key works on either.
    private string Key(double[] x) => string.Join("", _cols.Select(j => x[j] > 0 ? '1' : '0'));

    public void Train(double[][] x, int[] y)
    {
        _global = y.Average();
        foreach (var g in x.Select((r, i) => (k: Key(r), y: y[i])).GroupBy(t => t.k)) _mean[g.Key] = g.Average(t => t.y);
    }

    public double Score(double[] x) => _mean.TryGetValue(Key(x), out double m) ? m : _global;
    public double[] TrainScores(double[][] x) => x.Select(Score).ToArray();
}
