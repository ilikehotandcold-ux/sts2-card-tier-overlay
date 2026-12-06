using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;

namespace StsTierOverlay;

/// <summary>Everything the predictor knows about one card.</summary>
internal sealed class CardInfo
{
    public string Name = "";        // game class name, e.g. "PommelStrike"
    public string Pool = "";        // "Ironclad", "Colorless", "Fool", ...
    public string Type = "";
    public string Rarity = "";
    public string Summary = "";     // short human-readable line for the report
    public string? Tier = null;     // Mobalytics tier, if rated (set by the training tool)
    public readonly Dictionary<string, double> Num = new();   // numeric features
    public readonly SortedSet<string> Tokens = new();         // binary features (present = 1)

    public void Add(string key, double v)
    {
        if (v == 0) return;
        Num[key] = Num.TryGetValue(key, out double old) ? old + v : v;
    }
}

/// <summary>
/// Builds feature vectors from the game's own card classes: cost, type, rarity, keywords, dynamic values
/// (damage, block, draw...), what the upgrade changes, which commands the card's effect calls, which powers it
/// applies and which game hooks those powers (or the card itself) react to.
/// Shared by the mod (estimated tiers) and tools/TierModel (training), so both see exactly the same features.
/// Only uses canonical models, so it works the same inside the game and offline.
/// </summary>
internal static class CardFeatures
{
    /// <summary>
    /// Bump when the features change in a way that makes older trained models wrong. The mod ignores a model
    /// file trained on another version (see <see cref="TierEstimator"/>).
    /// </summary>
    public const int Version = 1;

    private const string CommandsNamespace = "MegaCrit.Sts2.Core.Commands";

    // Calls that say nothing about what a card does.
    private static readonly HashSet<string> IgnoredCalls = new()
    {
        "CreatureCmd.TriggerAnim", "Cmd.Wait", "Cmd.CustomScaledWait", "SfxCmd.Play", "VfxCmd.PlayOnCreature",
        "VfxCmd.PlayOnCreatureCenter", "VfxCmd.PlayFullScreenInCombat", "VfxCmd.PlayOnSide", "TalkCmd.Play",
        "ThinkCmd.Play", "AttackCommand.WithHitFx", "AttackCommand.Execute", "AttackCommand.FromCard",
        "AttackCommand.Targeting", "AttackCommand.WithAttackerAnim", "AttackCommand.WithAttackerFx",
        "AttackCommand.WithHitVfxNode", "AttackCommand.SpawningHitVfxOnEachCreature", "AttackCommand.BeforeDamage",
        "AttackCommand.AfterAttackerAnim", "AttackCommand.WithNoAttackerAnim", "AttackCommand.WithWaitBeforeHit",
    };

    // Card members that every card overrides or that only affect visuals.
    private static readonly HashSet<string> IgnoredOverrides = new()
    {
        "OnPlay", "OnUpgrade", "get_CanonicalVars", "get_CanonicalKeywords", "get_CanonicalTags", "get_ExtraHoverTips",
        "get_Type", "get_Rarity", "get_TargetType", "get_CanonicalEnergyCost", "get_HasEnergyCostX", "get_Pool",
        "get_VisualCardPool", "get_PortraitPath", "get_BetaPortraitPath", "get_Title", "get_ExtraRunAssetPaths",
        "get_CanonicalStarCost", "get_HasStarCostX", "get_MaxUpgradeLevel", "get_HasBuiltInOverlay",
        "get_MultiplayerConstraint", "get_UpgradePreviewType", "get_DescriptionPreviewType", "AddExtraArgsToDescription",
        "get_IsBasicStrikeOrDefend", "Equals", "GetHashCode", "ToString", "get_CanBeGeneratedInCombat",
        "get_CanBeGeneratedByModifiers", "get_IsAllowedInBlitz", "get_ShouldShowInCardLibrary", "get_OrbEvokeType",
    };

    private static readonly Dictionary<Type, string[]> PowerHookCache = new();
    private static readonly FieldInfo? EnergyBaseField =
        typeof(CardEnergyCost).GetField("_base", BindingFlags.Instance | BindingFlags.NonPublic);

    // CardModel.UpgradeInternal() gained optional parameters in game v0.114.0 ("bool silent = false"). A direct call
    // only binds to the signature the mod was compiled against, so call it by name with its default arguments:
    // the same DLL then works on older and newer game versions.
    private static readonly MethodInfo? UpgradeMethod = typeof(CardModel)
        .GetMethods(BindingFlags.Instance | BindingFlags.Public)
        .Where(m => m.Name == "UpgradeInternal" && m.GetParameters().All(p => p.HasDefaultValue))
        .OrderBy(m => m.GetParameters().Length)
        .FirstOrDefault();

    public static CardInfo Extract(CardModel card, string pool)
    {
        var info = new CardInfo
        {
            Name = card.GetType().Name,
            Pool = pool,
            Type = card.Type.ToString(),
            Rarity = card.Rarity.ToString(),
        };

        // --- Cost, type, rarity, target ------------------------------------------------------------------
        int cost = card.EnergyCost.Canonical;
        bool costsX = card.EnergyCost.CostsX;
        IReadOnlyCollection<CardKeyword> keywords = card.CanonicalKeywords.ToHashSet();
        bool unplayable = keywords.Contains(CardKeyword.Unplayable) || cost < 0;
        info.Add("cost", costsX || unplayable ? 0 : Math.Min(cost, 5));
        info.Tokens.Add("cost=" + (unplayable ? "unplayable" : costsX ? "X" : Math.Min(cost, 4).ToString()));
        if (card.CanonicalStarCost >= 0) info.Add("starCost", card.CanonicalStarCost);
        if (card.HasStarCostX) info.Tokens.Add("starCost=X");
        info.Tokens.Add("type=" + card.Type);
        info.Tokens.Add("rarity=" + card.Rarity);
        info.Tokens.Add("target=" + card.TargetType);
        foreach (CardKeyword k in keywords) info.Tokens.Add("kw=" + k);
        foreach (CardTag t in card.Tags) info.Tokens.Add("tag=" + t);
        if (card.MultiplayerConstraint != CardMultiplayerConstraint.None) info.Tokens.Add("mp=" + card.MultiplayerConstraint);

        // --- Dynamic values ------------------------------------------------------------------------------
        var referencedPowers = new HashSet<Type>();
        Dictionary<string, decimal> baseVars = ReadVars(card, info, referencedPowers, prefix: "v.");

        // --- Upgrade -------------------------------------------------------------------------------------
        if (card.MaxUpgradeLevel > 0)
        {
            try
            {
                if (UpgradeMethod == null) throw new MissingMethodException(nameof(CardModel), "UpgradeInternal");
                CardModel up = card.ToMutable();
                UpgradeMethod.Invoke(up, UpgradeMethod.GetParameters().Select(p => p.DefaultValue).ToArray());
                Dictionary<string, decimal> upVars = up.DynamicVars.Values.ToDictionary(v => v.Name, v => v.BaseValue);
                double rel = 0;
                foreach ((string name, decimal b) in baseVars)
                {
                    if (!upVars.TryGetValue(name, out decimal u) || u == b) continue;
                    string kind = VarKind(card.DynamicVars[name], out _);
                    info.Add("up." + kind, (double)(u - b));
                    rel += b != 0 ? (double)((u - b) / Math.Abs(b)) : 1.0;
                }
                info.Add("up.relGain", rel);
                int upCost = EnergyBaseField?.GetValue(up.EnergyCost) is int c ? c : cost;
                if (!costsX && !unplayable && upCost != cost) info.Add("up.costDelta", upCost - cost);
                if (up.BaseStarCost != card.CanonicalStarCost && card.CanonicalStarCost >= 0)
                    info.Add("up.starCostDelta", up.BaseStarCost - card.CanonicalStarCost);
                var upKeywords = up.Keywords.ToHashSet();
                foreach (CardKeyword k in upKeywords.Except(keywords)) info.Tokens.Add("up.kw+=" + k);
                foreach (CardKeyword k in keywords.Except(upKeywords)) info.Tokens.Add("up.kw-=" + k);
            }
            catch (Exception) { info.Tokens.Add("up=error"); }
        }
        else info.Tokens.Add("up=none");

        // --- What the effect does (IL of OnPlay and everything it calls inside the card) ----------------
        var calls = new HashSet<string>();
        MethodInfo? onPlay = FindDeclared(card.GetType(), "OnPlay");
        if (onPlay != null) ScanMethod(onPlay, calls, referencedPowers, info, new HashSet<MethodBase>(), depth: 0);
        else info.Tokens.Add("onPlay=none");
        foreach (string c in calls) info.Tokens.Add("call=" + c);
        info.Add("callCount", calls.Count);

        // Card-level hooks: reacts while in hand/deck, changes how it is played, etc.
        foreach (MethodInfo m in card.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (!m.IsVirtual || m.GetBaseDefinition() == m || IgnoredOverrides.Contains(m.Name)) continue;
            info.Tokens.Add("cardHook=" + m.Name.Replace("get_", ""));
            ScanMethod(m, calls, referencedPowers, info, new HashSet<MethodBase>(), depth: 0);
        }

        // --- Powers it applies or mentions: buff/debuff and the hooks they react to -----------------------
        foreach (Type p in referencedPowers)
        {
            info.Tokens.Add("power=" + p.Name);
            PowerModel? model = TryPower(p);
            if (model != null)
            {
                info.Tokens.Add("powerType=" + model.Type);
                info.Tokens.Add("powerStack=" + model.StackType);
            }
            foreach (string h in PowerHooks(p)) info.Tokens.Add("powerHook=" + h);
            foreach (string w in Words(p.Name.EndsWith("Power") ? p.Name[..^5] : p.Name)) info.Tokens.Add("word=" + w);

            // What the power does when its hooks fire (draws, gains energy, replays cards, applies Strength...).
            var powerCalls = new HashSet<string>();
            var secondary = new HashSet<Type>();
            var seenMethods = new HashSet<MethodBase>();
            foreach (MethodInfo hook in PowerHookMethods(p))
                ScanMethod(hook, powerCalls, secondary, info, seenMethods, depth: 0);
            foreach (string c in powerCalls) info.Tokens.Add("powerCall=" + c);
            foreach (Type s in secondary.Where(s => s != p)) info.Tokens.Add("power2=" + s.Name);
        }
        info.Add("powerCount", referencedPowers.Count);
        foreach (string w in Words(info.Name)) info.Tokens.Add("nameWord=" + w);
        foreach (string varName in baseVars.Keys) foreach (string w in Words(varName)) info.Tokens.Add("word=" + w);

        // --- Derived values: totals and value per energy ------------------------------------------------
        double dmg = Get(info, "v.Damage") + Get(info, "v.CalculatedDamage") + Get(info, "v.OstyDamage");
        double hits = Math.Max(1, Get(info, "v.HitCount") + Get(info, "v.Repeat"));
        double totalDmg = dmg * hits;
        bool aoe = card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies;
        double energyDenominator = costsX ? 3 : unplayable ? 2 : Math.Max(cost, 0) + 1;
        info.Add("d.totalDamage", Math.Log(1 + totalDmg));
        if (aoe) info.Add("d.aoeDamage", Math.Log(1 + totalDmg));
        info.Add("d.damagePerEnergy", totalDmg / energyDenominator);
        info.Add("d.blockPerEnergy", (Get(info, "v.Block") + Get(info, "v.CalculatedBlock")) / energyDenominator);
        info.Add("d.drawPerEnergy", Get(info, "v.Cards") / energyDenominator);
        info.Add("d.energyNet", Get(info, "v.Energy") - (costsX || unplayable ? 0 : cost));
        info.Add("d.buffPerEnergy", Get(info, "p.buff") / energyDenominator);
        info.Add("d.debuffPerEnergy", Get(info, "p.debuff") / energyDenominator);

        info.Summary = Summarize(card, cost, costsX, unplayable, keywords, baseVars);
        return info;
    }

    private static double Get(CardInfo info, string key) => info.Num.TryGetValue(key, out double v) ? v : 0;

    private static Dictionary<string, decimal> ReadVars(CardModel card, CardInfo info, HashSet<Type> powers, string prefix)
    {
        var values = new Dictionary<string, decimal>();
        foreach (DynamicVar v in card.DynamicVars.Values)
        {
            values[v.Name] = v.BaseValue;
            string kind = VarKind(v, out Type? power);
            info.Tokens.Add("var=" + kind);
            if (power != null)
            {
                powers.Add(power);
                PowerModel? model = TryPower(power);
                string side = model?.Type.ToString() == "Debuff" ? "p.debuff" : "p.buff";
                info.Add(side, (double)v.BaseValue);
                continue;
            }
            if (kind is "Bool" or "String" or "IfUpgraded") continue;
            info.Add(prefix + kind, (double)v.BaseValue);
        }
        return values;
    }

    /// <summary>"Damage", "Block", "Cards", "Power", ... from the var's class (DamageVar -> Damage).</summary>
    private static string VarKind(DynamicVar v, out Type? power)
    {
        power = null;
        Type t = v.GetType();
        while (t.BaseType != null && t.BaseType != typeof(DynamicVar) && !t.Name.EndsWith("Var") && !t.Name.Contains("Var`"))
            t = t.BaseType;
        if (t.IsGenericType && t.GetGenericTypeDefinition().Name.StartsWith("PowerVar"))
        {
            power = t.GetGenericArguments()[0];
            return "Power";
        }
        string name = t.Name;
        int tick = name.IndexOf('`');
        if (tick >= 0) name = name[..tick];
        return name.EndsWith("Var") ? name[..^3] : name;
    }

    private static MethodInfo? FindDeclared(Type type, string name) =>
        type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .FirstOrDefault(m => m.Name == name);

    /// <summary>
    /// Collects the game commands a method calls. Follows async state machines, lambdas and local functions
    /// declared inside the same card class, so "await DamageCmd.Attack(...)" inside an async OnPlay is found.
    /// </summary>
    private static void ScanMethod(MethodBase method, HashSet<string> calls, HashSet<Type> powers, CardInfo info,
        HashSet<MethodBase> seen, int depth)
    {
        if (depth > 4 || !seen.Add(method)) return;
        if (method.GetCustomAttribute<AsyncStateMachineAttribute>() is { } sm)
        {
            MethodInfo? moveNext = sm.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (moveNext != null) ScanMethod(moveNext, calls, powers, info, seen, depth + 1);
            return;
        }
        IEnumerable<KeyValuePair<OpCode, object>> body;
        try { body = PatchProcessor.ReadMethodBody(method).ToList(); }
        catch (Exception) { info.Tokens.Add("il=error"); return; }

        Type owner = method.DeclaringType!;
        Type cardType = owner;
        while (cardType.DeclaringType != null) cardType = cardType.DeclaringType;

        foreach (KeyValuePair<OpCode, object> ins in body)
        {
            if (ins.Value is not MethodBase target) continue;
            Type? decl = target.DeclaringType;
            if (decl == null) continue;

            // Compiler-generated helpers of this card (lambdas, local functions, nested state machines).
            Type root = decl;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (root == cardType && decl != cardType || (decl == cardType && target.Name.Contains('<')))
            {
                ScanMethod(target, calls, powers, info, seen, depth + 1);
                continue;
            }

            Type[] genericArgs = target.IsGenericMethod ? target.GetGenericArguments() : Type.EmptyTypes;
            foreach (Type g in genericArgs)
            {
                if (typeof(PowerModel).IsAssignableFrom(g)) powers.Add(g);
                else if (typeof(CardModel).IsAssignableFrom(g) && g != cardType) info.Tokens.Add("makesCard=" + g.Name);
            }

            int tick = decl.Name.IndexOf('`');
            string declName = tick >= 0 ? decl.Name[..tick] : decl.Name;
            if (decl.Namespace != null && decl.Namespace.StartsWith(CommandsNamespace))
            {
                string key = declName + "." + target.Name;
                if (!IgnoredCalls.Contains(key)) calls.Add(key);
            }
            else if (typeof(CardModel).IsAssignableFrom(decl) && decl != cardType && target.IsStatic)
            {
                // e.g. Shiv.CreateInHand(...)
                info.Tokens.Add("makesCard=" + decl.Name);
            }
            else if (typeof(PowerModel).IsAssignableFrom(decl) && decl != typeof(PowerModel))
            {
                powers.Add(decl);
            }
        }
    }

    internal static PowerModel? TryPower(Type p)
    {
        try { return ModelDb.GetByIdOrNull<AbstractModel>(ModelDb.GetId(p)) as PowerModel; }
        catch (Exception) { return null; }
    }

    /// <summary>Game hooks a power overrides (AfterCardPlayed, ModifyDamageGiven, ...): what it reacts to.</summary>
    private static string[] PowerHooks(Type power)
    {
        if (PowerHookCache.TryGetValue(power, out string[]? cached)) return cached;
        return PowerHookCache[power] = PowerHookMethods(power).Select(m => m.Name).Distinct().ToArray();
    }

    internal static IEnumerable<MethodInfo> PowerHookMethods(Type power)
    {
        for (Type? t = power; t != null && t != typeof(PowerModel) && t != typeof(AbstractModel); t = t.BaseType)
        {
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!m.IsVirtual || m.GetBaseDefinition() == m) continue;
                if (m.GetBaseDefinition().DeclaringType != typeof(AbstractModel)) continue; // only the shared game hooks
                yield return m;
            }
        }
    }

    /// <summary>"StrengthPerVulnerable" -> Strength, Per, Vulnerable.</summary>
    private static IEnumerable<string> Words(string pascal)
    {
        int start = 0;
        for (int i = 1; i <= pascal.Length; i++)
        {
            bool boundary = i == pascal.Length || (char.IsUpper(pascal[i]) && (char.IsLower(pascal[i - 1])
                || (i + 1 < pascal.Length && char.IsLower(pascal[i + 1]))));
            if (!boundary) continue;
            string w = new string(pascal[start..i].Where(char.IsLetter).ToArray());
            if (w.Length > 1) yield return w;
            start = i;
        }
    }

    private static string Summarize(CardModel card, int cost, bool costsX, bool unplayable,
        IReadOnlyCollection<CardKeyword> keywords, Dictionary<string, decimal> vars)
    {
        string c = unplayable ? "-" : costsX ? "X" : cost.ToString();
        string kw = keywords.Count > 0 ? " [" + string.Join(",", keywords) + "]" : "";
        string v = vars.Count > 0 ? " " + string.Join(", ", vars.Select(kv => $"{kv.Key} {kv.Value:0.##}")) : "";
        return $"{c}E {card.Type} {card.Rarity}{kw}{v}";
    }
}
