using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MegaCrit.Sts2.Core.Models;

namespace StsTierOverlay;

/// <summary>
/// Estimated tier for cards Mobalytics has not rated yet (a new character, colorless and event cards, future cards).
/// The model is trained offline by tools/TierModel on the rated cards and stored in data/tier-model.json:
/// <code>
/// {
///   "_updated": "2026-11-25", "featureVersion": 1, "model": "ordinal l=30 (no text)",
///   "tiersUpdated": "2026-11-11", "trainedOn": 424,
///   "accuracy": { "exact": 0.31, "within1": 0.67, "newCharacterExact": 0.34, "newCharacterWithin1": 0.71 },
///   "bias": 0, "theta": [4 thresholds, ordinal models only], "cuts": [D|C, C|B, B|A, A|S],
///   "features": [ { "name": "cost", "mean": 1.2, "std": 0.8, "w": -0.1 }, { "name": "t:kw=Exhaust", ... } ]
/// }
/// </code>
/// eta = bias + sum(w * (x - mean) / std), where x is a numeric feature or 1/0 for a "t:" token. An ordinal model
/// turns eta into the expected tier index with its thresholds; the cut points then give the letter.
/// The same code checks the exported file in tools/TierModel, so the mod and the tool always agree.
/// </summary>
internal sealed class TierEstimator
{
    private static readonly string[] Letters = { "D", "C", "B", "A", "S" };

    /// <summary>Rarities that are offered as picks. Starters, curses, statuses, tokens and quest cards get no estimate.</summary>
    private static readonly HashSet<string> Rarities = new() { "Common", "Uncommon", "Rare", "Ancient", "Event" };

    // Feature extraction is not thread-safe (caches) and is only ever needed one card at a time.
    private static readonly object ExtractLock = new();

    private readonly record struct Feature(string Key, bool Token, double Mean, double Std, double W);

    private readonly Feature[] _features;
    private readonly double _bias;
    private readonly double[]? _theta;
    private readonly double[] _cuts;
    private readonly Dictionary<Type, (string tier, double score)?> _cache = new();

    public string Updated { get; private init; } = "";   // "yyyy-MM-dd"; the newest model wins
    public string Model { get; private init; } = "";
    public string TiersUpdated { get; private init; } = "";
    public string Source { get; private init; } = "";
    public int TrainedOn { get; private init; }
    public double Exact { get; private init; }
    public double Within1 { get; private init; }
    public double NewCharacterExact { get; private init; }
    public double NewCharacterWithin1 { get; private init; }

    private TierEstimator(Feature[] features, double bias, double[]? theta, double[] cuts)
    {
        _features = features;
        _bias = bias;
        _theta = theta;
        _cuts = cuts;
    }

    public static bool CanEstimate(string rarity) => Rarities.Contains(rarity);

    public static TierEstimator Parse(string json, string source)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        int version = root.TryGetProperty("featureVersion", out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : -1;
        if (version != CardFeatures.Version)
            throw new InvalidDataException($"model is for feature version {version}, this mod uses {CardFeatures.Version}");

        double[] cuts = Numbers(root, "cuts") ?? throw new InvalidDataException("no cuts");
        if (cuts.Length != 4) throw new InvalidDataException("expected 4 cuts");
        double[]? theta = Numbers(root, "theta");
        if (theta != null && theta.Length != 4) throw new InvalidDataException("expected 4 thresholds");

        var features = new List<Feature>();
        if (root.TryGetProperty("features", out JsonElement fs) && fs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in fs.EnumerateArray())
            {
                string name = f.GetProperty("name").GetString() ?? "";
                double std = f.GetProperty("std").GetDouble();
                if (name.Length == 0 || std <= 1e-9) continue;
                bool token = name.StartsWith("t:", StringComparison.Ordinal);
                features.Add(new Feature(token ? name[2..] : name, token, f.GetProperty("mean").GetDouble(), std, f.GetProperty("w").GetDouble()));
            }
        }
        if (features.Count == 0) throw new InvalidDataException("no features");

        JsonElement acc = root.TryGetProperty("accuracy", out JsonElement a) && a.ValueKind == JsonValueKind.Object ? a : default;
        return new TierEstimator(features.ToArray(), Number(root, "bias"), theta, cuts)
        {
            Source = source,
            Updated = Text(root, "_updated"),
            Model = Text(root, "model"),
            TiersUpdated = Text(root, "tiersUpdated"),
            TrainedOn = (int)Number(root, "trainedOn"),
            Exact = Number(acc, "exact"),
            Within1 = Number(acc, "within1"),
            NewCharacterExact = Number(acc, "newCharacterExact"),
            NewCharacterWithin1 = Number(acc, "newCharacterWithin1"),
        };
    }

    /// <summary>Continuous score on the tier scale (higher is better).</summary>
    public double Score(CardInfo info)
    {
        double eta = _bias;
        foreach (Feature f in _features)
        {
            double x = f.Token ? (info.Tokens.Contains(f.Key) ? 1 : 0) : info.Num.TryGetValue(f.Key, out double n) ? n : 0;
            eta += f.W * ((x - f.Mean) / f.Std);
        }
        if (_theta == null) return eta;

        // Ordinal model: expected tier index, P(tier <= k) = sigmoid(theta_k - eta).
        double prev = 0, score = 0;
        for (int k = 0; k < 4; k++)
        {
            double cdf = 1 / (1 + Math.Exp(-(_theta[k] - eta)));
            score += k * (cdf - prev);
            prev = cdf;
        }
        return score + 4 * (1 - prev);
    }

    public string Tier(double score)
    {
        int t = 0;
        while (t < 4 && score > _cuts[t]) t++;
        return Letters[t];
    }

    public string Tier(CardInfo info) => Tier(Score(info));

    /// <summary>
    /// Estimated tier letter, or null if the card is never offered as a pick or its features cannot be read.
    /// Works on the canonical card, so upgrades and enchantments in a run do not change the estimate. Cached per class.
    /// </summary>
    public string? Estimate(CardModel card) => EstimateWithScore(card)?.tier;

    /// <summary>Same as <see cref="Estimate"/>, also returning the continuous score on the 0..4 tier scale.</summary>
    public (string tier, double score)? EstimateWithScore(CardModel card)
    {
        Type type = card.GetType();
        lock (ExtractLock)
        {
            if (_cache.TryGetValue(type, out (string tier, double score)? cached)) return cached;
            (string tier, double score)? result = null;
            try
            {
                CardModel canonical = card.CanonicalInstance;
                if (CanEstimate(canonical.Rarity.ToString()))
                {
                    double score = Score(CardFeatures.Extract(canonical, ""));
                    result = (Tier(score), score);
                }
            }
            catch (Exception) { result = null; }
            _cache[type] = result;
            return result;
        }
    }

    private static string Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double Number(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static double[]? Numbers(JsonElement e, string key) =>
        e.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.GetDouble()).ToArray() : null;
}
