using System;
using System.IO;
using System.Runtime.Loader;

namespace TierModel;

internal static class Program
{
    private static int Main(string[] args)
    {
        // TierModel <game dir> [--tiers data/tiers.json] [--out out/tier-model] [--model <out>/tier-model.json]
        string? gameDir = null;
        string tiers = Path.Combine("data", "tiers.json");
        string outDir = Path.Combine("out", "tier-model");
        string? model = null;
        bool roles = false;
        var history = new System.Collections.Generic.List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--roles") roles = true;
            else if (args[i] == "--history" && i + 1 < args.Length) history.Add(args[++i]);
            else if (args[i] == "--tiers" && i + 1 < args.Length) tiers = args[++i];
            else if (args[i] == "--out" && i + 1 < args.Length) outDir = args[++i];
            else if (args[i] == "--model" && i + 1 < args.Length) model = args[++i];
            else gameDir = args[i];
        }
        gameDir ??= Environment.GetEnvironmentVariable("STS2_GAME_DIR");
        string? gameData = gameDir == null ? null : Path.Combine(gameDir, "data_sts2_windows_x86_64");
        if (gameData == null || !File.Exists(Path.Combine(gameData, "sts2.dll")))
        {
            Console.Error.WriteLine("usage: TierModel <Slay the Spire 2 folder> [--tiers data/tiers.json] [--out out/tier-model] [--model data/tier-model.json]");
            return 2;
        }

        // The game's assemblies are referenced but not copied: load them from the game folder.
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string p = Path.Combine(gameData, name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        if (roles) return DeckTools.DumpRoles(outDir);
        if (history.Count > 0) return DeckTools.CheckHistory(tiers, model ?? Path.Combine("data", "tier-model.json"), outDir, history);
        return Runner.Run(gameDir!, tiers, outDir, model ?? Path.Combine(outDir, "tier-model.json"));
    }
}
