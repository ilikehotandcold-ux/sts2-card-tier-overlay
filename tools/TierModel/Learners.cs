using System;
using System.Collections.Generic;
using System.Linq;
using StsTierOverlay;

namespace TierModel;

/// <summary>Tier letters as numbers: D=0 .. S=4.</summary>
internal static class Tiers
{
    public static readonly string[] Letters = { "D", "C", "B", "A", "S" };
    public static int ToIndex(string tier) => Array.IndexOf(Letters, tier);
    public static string ToLetter(int index) => Letters[Math.Clamp(index, 0, Letters.Length - 1)];
}

/// <summary>Column layout and z-score scaling learned from a training set.</summary>
internal sealed class FeatureSpace
{
    public readonly string[] Names;
    private readonly Dictionary<string, int> _index;
    public double[] Mean = Array.Empty<double>();
    public double[] Std = Array.Empty<double>();

    public FeatureSpace(IEnumerable<string> names)
    {
        Names = names.ToArray();
        _index = Names.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
    }

    /// <summary>Numeric features always; tokens only if at least <paramref name="minCount"/> cards have them.</summary>
    public static FeatureSpace Build(IReadOnlyList<CardInfo> cards, int minCount, Func<string, bool> include)
    {
        var numeric = cards.SelectMany(c => c.Num.Keys).Distinct().OrderBy(n => n, StringComparer.Ordinal);
        var tokens = cards.SelectMany(c => c.Tokens).GroupBy(t => t).Where(g => g.Count() >= minCount)
            .Select(g => "t:" + g.Key).OrderBy(n => n, StringComparer.Ordinal);
        return new FeatureSpace(numeric.Concat(tokens).Where(include));
    }

    public double[] Raw(CardInfo c)
    {
        var x = new double[Names.Length];
        foreach ((string k, double v) in c.Num) if (_index.TryGetValue(k, out int i)) x[i] = v;
        foreach (string t in c.Tokens) if (_index.TryGetValue("t:" + t, out int i)) x[i] = 1;
        return x;
    }

    public void Fit(IReadOnlyList<double[]> rows)
    {
        int d = Names.Length;
        Mean = new double[d];
        Std = new double[d];
        foreach (double[] r in rows) for (int j = 0; j < d; j++) Mean[j] += r[j];
        for (int j = 0; j < d; j++) Mean[j] /= rows.Count;
        foreach (double[] r in rows) for (int j = 0; j < d; j++) Std[j] += (r[j] - Mean[j]) * (r[j] - Mean[j]);
        for (int j = 0; j < d; j++) Std[j] = Math.Sqrt(Std[j] / rows.Count);
    }

    /// <summary>Scaled copy; columns that never vary in the training set become 0 (no information).</summary>
    public double[] Scale(double[] raw)
    {
        var x = new double[raw.Length];
        for (int j = 0; j < raw.Length; j++) x[j] = Std[j] > 1e-9 ? (raw[j] - Mean[j]) / Std[j] : 0;
        return x;
    }
}

/// <summary>A model that maps a scaled feature vector to a continuous tier score (0..4).</summary>
internal interface IScorer
{
    string Name { get; }
    void Train(double[][] x, int[] y);
    double Score(double[] x);
    /// <summary>Scores of the training rows used to place the tier cut points (out-of-sample where cheap).</summary>
    double[] TrainScores(double[][] x);
}

/// <summary>Turns scores into tiers so the predicted tier mix matches the training tier mix.</summary>
internal sealed class Cutpoints
{
    private readonly double[] _cuts; // 4 increasing cut points between D|C|B|A|S

    public Cutpoints(double[] scores, int[] y)
    {
        double[] sorted = scores.OrderBy(s => s).ToArray();
        int n = sorted.Length;
        _cuts = new double[4];
        int below = 0;
        for (int k = 0; k < 4; k++)
        {
            below += y.Count(v => v == k);
            int i = Math.Clamp(below, 1, n - 1);
            _cuts[k] = (sorted[i - 1] + sorted[i]) / 2;
        }
        for (int k = 1; k < 4; k++) _cuts[k] = Math.Max(_cuts[k], _cuts[k - 1]);
    }

    public int Tier(double score)
    {
        int t = 0;
        while (t < 4 && score > _cuts[t]) t++;
        return t;
    }

    public double[] Values => _cuts;
}

internal sealed class RidgeScorer : IScorer
{
    private readonly double _lambda;
    public double[] W = Array.Empty<double>();
    public double Bias;
    public RidgeScorer(double lambda) => _lambda = lambda;
    public string Name => $"ridge(l={_lambda})";

    public void Train(double[][] x, int[] y)
    {
        int n = x.Length, d = x[0].Length;
        Bias = y.Average();
        var a = new double[d, d];
        var b = new double[d];
        for (int i = 0; i < n; i++)
        {
            double[] r = x[i];
            double t = y[i] - Bias;
            for (int j = 0; j < d; j++)
            {
                if (r[j] == 0) continue;
                b[j] += r[j] * t;
                for (int k = j; k < d; k++) a[j, k] += r[j] * r[k];
            }
        }
        for (int j = 0; j < d; j++)
        {
            for (int k = 0; k < j; k++) a[j, k] = a[k, j];
            a[j, j] += _lambda;
        }
        W = Linear.SolveSpd(a, b);
    }

    public double Score(double[] x)
    {
        double s = Bias;
        for (int j = 0; j < x.Length; j++) s += W[j] * x[j];
        return s;
    }

    public double[] TrainScores(double[][] x) => x.Select(Score).ToArray();
}

/// <summary>
/// Proportional-odds ordinal logistic regression: P(tier &lt;= k) = sigmoid(theta_k - w.x), with L2 on w.
/// Trained by full-batch Adam; thresholds are kept ordered by learning positive gaps.
/// </summary>
internal sealed class OrdinalScorer : IScorer
{
    private readonly double _lambda;
    private readonly int _iterations;
    public double[] W = Array.Empty<double>();
    public double[] Theta = new double[4];
    public OrdinalScorer(double lambda, int iterations = 1500) { _lambda = lambda; _iterations = iterations; }
    public string Name => $"ordinal(l={_lambda})";

    private static double Sigmoid(double z) => 1 / (1 + Math.Exp(-z));

    public void Train(double[][] x, int[] y)
    {
        int n = x.Length, d = x[0].Length;
        var w = new double[d];
        var a = new double[4] { -1.5, 0, 0, 0 }; // theta_1 = a0, theta_k = theta_{k-1} + exp(a_k)
        for (int k = 1; k < 4; k++) a[k] = Math.Log(1.0);
        var mw = new double[d]; var vw = new double[d];
        var ma = new double[4]; var va = new double[4];
        const double lr = 0.05, b1 = 0.9, b2 = 0.999, eps = 1e-8;
        var theta = new double[4];

        for (int it = 1; it <= _iterations; it++)
        {
            theta[0] = a[0];
            for (int k = 1; k < 4; k++) theta[k] = theta[k - 1] + Math.Exp(a[k]);
            var gw = new double[d];
            var gTheta = new double[4];
            for (int i = 0; i < n; i++)
            {
                double eta = 0;
                double[] r = x[i];
                for (int j = 0; j < d; j++) eta += w[j] * r[j];
                int c = y[i];
                double fUp = c < 4 ? Sigmoid(theta[c] - eta) : 1;
                double fLo = c > 0 ? Sigmoid(theta[c - 1] - eta) : 0;
                double p = Math.Max(fUp - fLo, 1e-12);
                double dUp = c < 4 ? fUp * (1 - fUp) : 0;
                double dLo = c > 0 ? fLo * (1 - fLo) : 0;
                // loss = -log p
                double dEta = (dUp - dLo) / p;          // d(loss)/d(eta)
                if (c < 4) gTheta[c] -= dUp / p;
                if (c > 0) gTheta[c - 1] += dLo / p;
                for (int j = 0; j < d; j++) if (r[j] != 0) gw[j] += dEta * r[j];
            }
            for (int j = 0; j < d; j++) gw[j] = gw[j] / n + _lambda * w[j] / n;
            var ga = new double[4];
            for (int k = 0; k < 4; k++)
            {
                double gk = gTheta[k] / n;
                // theta_j depends on a_0 for all j, and on a_k (k >= 1) for j >= k with factor exp(a_k)
                ga[0] += gk;
                for (int m = 1; m <= k; m++) ga[m] += gk * Math.Exp(a[m]);
            }
            Adam(w, gw, mw, vw, it, lr, b1, b2, eps);
            Adam(a, ga, ma, va, it, lr, b1, b2, eps);
        }
        W = w;
        Theta[0] = a[0];
        for (int k = 1; k < 4; k++) Theta[k] = Theta[k - 1] + Math.Exp(a[k]);
    }

    private static void Adam(double[] p, double[] g, double[] m, double[] v, int t, double lr, double b1, double b2, double eps)
    {
        double c1 = 1 - Math.Pow(b1, t), c2 = 1 - Math.Pow(b2, t);
        for (int j = 0; j < p.Length; j++)
        {
            m[j] = b1 * m[j] + (1 - b1) * g[j];
            v[j] = b2 * v[j] + (1 - b2) * g[j] * g[j];
            p[j] -= lr * (m[j] / c1) / (Math.Sqrt(v[j] / c2) + eps);
        }
    }

    public double[] Probabilities(double[] x)
    {
        double eta = 0;
        for (int j = 0; j < x.Length; j++) eta += W[j] * x[j];
        var p = new double[5];
        double prev = 0;
        for (int k = 0; k < 4; k++)
        {
            double f = Sigmoid(Theta[k] - eta);
            p[k] = f - prev;
            prev = f;
        }
        p[4] = 1 - prev;
        return p;
    }

    /// <summary>Expected tier index under the predicted distribution.</summary>
    public double Score(double[] x) => Probabilities(x).Select((p, k) => p * k).Sum();

    public double[] TrainScores(double[][] x) => x.Select(Score).ToArray();
}

/// <summary>Similarity-weighted average tier of the k most similar rated cards (cosine on scaled features).</summary>
internal sealed class KnnScorer : IScorer
{
    private readonly int _k;
    private double[][] _x = Array.Empty<double[]>();
    private int[] _y = Array.Empty<int>();
    private double[] _norm = Array.Empty<double>();
    public KnnScorer(int k) => _k = k;
    public string Name => $"knn(k={_k})";

    public void Train(double[][] x, int[] y)
    {
        _x = x;
        _y = y;
        _norm = x.Select(r => Math.Sqrt(r.Sum(v => v * v)) + 1e-12).ToArray();
    }

    public IEnumerable<(int index, double sim)> Neighbors(double[] x, int skip = -1)
    {
        double nx = Math.Sqrt(x.Sum(v => v * v)) + 1e-12;
        return _x.Select((r, i) =>
        {
            double dot = 0;
            for (int j = 0; j < r.Length; j++) dot += r[j] * x[j];
            return (i, dot / (nx * _norm[i]));
        }).Where(t => t.i != skip).OrderByDescending(t => t.Item2).Take(_k);
    }

    private double ScoreSkipping(double[] x, int skip)
    {
        double sw = 0, s = 0;
        foreach ((int i, double sim) in Neighbors(x, skip))
        {
            double w = Math.Max(sim, 0) + 1e-6;
            sw += w;
            s += w * _y[i];
        }
        return s / sw;
    }

    public double Score(double[] x) => ScoreSkipping(x, -1);

    public double[] TrainScores(double[][] x) => x.Select((r, i) => ScoreSkipping(r, i)).ToArray();
}

/// <summary>Average of several scorers' scores.</summary>
internal sealed class EnsembleScorer : IScorer
{
    private readonly IScorer[] _parts;
    public EnsembleScorer(params IScorer[] parts) => _parts = parts;
    public string Name => "ensemble(" + string.Join(" + ", _parts.Select(p => p.Name)) + ")";
    public IReadOnlyList<IScorer> Parts => _parts;

    public void Train(double[][] x, int[] y) { foreach (IScorer p in _parts) p.Train(x, y); }
    public double Score(double[] x) => _parts.Average(p => p.Score(x));

    public double[] TrainScores(double[][] x)
    {
        double[][] all = _parts.Select(p => p.TrainScores(x)).ToArray();
        return Enumerable.Range(0, x.Length).Select(i => all.Average(a => a[i])).ToArray();
    }
}

internal static class Linear
{
    /// <summary>Solves A x = b for a symmetric positive definite A (Cholesky). A is overwritten.</summary>
    public static double[] SolveSpd(double[,] a, double[] b)
    {
        int n = b.Length;
        for (int j = 0; j < n; j++)
        {
            double s = a[j, j];
            for (int k = 0; k < j; k++) s -= a[j, k] * a[j, k];
            a[j, j] = Math.Sqrt(Math.Max(s, 1e-12));
            for (int i = j + 1; i < n; i++)
            {
                double t = a[i, j];
                for (int k = 0; k < j; k++) t -= a[i, k] * a[j, k];
                a[i, j] = t / a[j, j];
            }
        }
        var z = new double[n];
        for (int i = 0; i < n; i++)
        {
            double t = b[i];
            for (int k = 0; k < i; k++) t -= a[i, k] * z[k];
            z[i] = t / a[i, i];
        }
        var x = new double[n];
        for (int i = n - 1; i >= 0; i--)
        {
            double t = z[i];
            for (int k = i + 1; k < n; k++) t -= a[k, i] * x[k];
            x[i] = t / a[i, i];
        }
        return x;
    }
}
