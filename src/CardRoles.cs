using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace StsTierOverlay;

/// <summary>
/// What a card brings to a deck ("gives": Poison, orbs, exhaust, Shivs, Strength...) and what it gets better with
/// ("wants": a payoff that reads Poison, a power that reacts to exhausted cards...). Keys are plain strings such as
/// "pow:PoisonPower", "orb", "exhaust", "card:Shiv", "tag:Ki". Used by <see cref="DeckSynergy"/>.
/// </summary>
internal sealed class CardRole
{
    public string Name = "";
    public string Type = "";
    public string Rarity = "";
    public int Cost = -1;           // canonical energy cost (0..5), or -1 for unplayable/X
    public bool AoeDamage;
    public bool Attack;
    public readonly Dictionary<string, double> Gives = new();
    public readonly Dictionary<string, double> Wants = new();       // payoffs: L1-normalised to 1 when not empty
    public readonly Dictionary<string, double> SoftWants = new();   // generic scaling (attacks like Strength, block likes Dexterity)

    public override string ToString()
    {
        static string Fmt(Dictionary<string, double> d) =>
            string.Join(" ", d.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value:0.##}"));
        return $"gives [{Fmt(Gives)}] wants [{Fmt(Wants)}] soft [{Fmt(SoftWants)}]";
    }
}

/// <summary>
/// Reads <see cref="CardRole"/>s from the game's own card classes, the same way <see cref="CardFeatures"/> reads
/// features: the IL of the card's effect and overrides (lambdas included), the powers it applies and the game hooks
/// those powers react to, and the hover tips the card shows. Works on canonical cards, so it runs the same inside the
/// game and in tools/TierModel. Not thread-safe; the mod only calls it on the main thread.
/// </summary>
internal static class CardRoles
{
    private const string CommandsNamespace = "MegaCrit.Sts2.Core.Commands";

    // Hooks (on the card itself or on a buff it applies) and the resource they turn into value.
    private static readonly Dictionary<string, string> HookWants = new()
    {
        ["AfterCardExhausted"] = "exhaust",
        ["AfterCardDiscarded"] = "discard",
        ["AfterCardDrawn"] = "draw",
        ["AfterCardDrawnEarly"] = "draw",
        ["AfterHandEmptied"] = "draw",
        ["AfterOrbChanneled"] = "orb",
        ["AfterOrbEvoked"] = "orb",
        ["ModifyOrbValue"] = "orb",
        ["ModifyOrbPassiveTriggerCounts"] = "orb",
        ["AfterBlockGained"] = "block",
        ["BeforeBlockGained"] = "block",
        ["ModifyBlockAdditive"] = "block",
        ["ModifyBlockMultiplicative"] = "block",
        ["AfterBlockBroken"] = "block",
        ["AfterStarsSpent"] = "stars",
        ["AfterStarsGained"] = "stars",
        ["AfterSummon"] = "summon",
        ["ModifySummonAmount"] = "summon",
        ["AfterOstyRevived"] = "summon",
        ["AfterForge"] = "forge",
        ["AfterCardGeneratedForCombat"] = "gen",
        ["AfterAttack"] = "attack",
        ["AfterDamageGiven"] = "attack",
        ["ModifyAttackHitCount"] = "attack",
        ["ModifyPowerAmountGivenAdditive"] = "debuff",
        ["ModifyPowerAmountGivenMultiplicative"] = "debuff",
        ["AfterEnergySpent"] = "energy",
        ["AfterShuffle"] = "draw",
    };

    // Commands and the resource they create.
    private static readonly Dictionary<string, string> CallGives = new()
    {
        ["OrbCmd.Channel"] = "orb",
        ["OrbCmd.AddSlots"] = "orb",
        ["CardCmd.Exhaust"] = "exhaust",
        ["CardCmd.Discard"] = "discard",
        ["CardCmd.DiscardAndDraw"] = "discard",
        ["CardPileCmd.Draw"] = "draw",
        ["CreatureCmd.GainBlock"] = "block",
        ["PlayerCmd.GainStars"] = "stars",
        ["PlayerCmd.GainEnergy"] = "energy",
        ["OstyCmd.Summon"] = "summon",
        ["ForgeCmd.Forge"] = "forge",
        ["CardPileCmd.AddGeneratedCardToCombat"] = "gen",
        ["CardPileCmd.AddGeneratedCardsToCombat"] = "gen",
        ["CardPileCmd.AddToCombatAndPreview"] = "gen",
    };

    // Commands that only make sense with a resource already there.
    private static readonly Dictionary<string, string> CallWants = new()
    {
        ["OrbCmd.EvokeLast"] = "orb",
        ["OrbCmd.EvokeNext"] = "orb",
        ["OrbCmd.Passive"] = "orb",
        ["PlayerCmd.LoseStars"] = "stars",
    };

    // Values a card reads directly (Body Slam: damage equal to your Block).
    private static readonly Dictionary<string, string> PropertyWants = new()
    {
        ["Creature.get_Block"] = "block",
        ["PlayerCombatState.get_Stars"] = "stars",
    };

    private static readonly Dictionary<Type, CardRole> Cache = new();
    private static readonly Dictionary<Type, CardRole> RelicCache = new();

    private sealed class Scan
    {
        public readonly HashSet<string> Gives = new();
        public readonly HashSet<string> Reads = new();      // read by the card's logic: strong "wants"
        public readonly HashSet<string> Mentions = new();   // hover tips: "wants" unless it also gives it
        public readonly HashSet<Type> AppliedPowers = new();
        public readonly HashSet<MethodBase> Seen = new();
    }

    public static CardRole Get(CardModel card)
    {
        Type type = card.GetType();
        if (Cache.TryGetValue(type, out CardRole? cached)) return cached;
        CardRole role;
        try { role = Build(card.IsMutable ? card.CanonicalInstance : card); }
        catch (Exception) { role = new CardRole { Name = type.Name }; }
        return Cache[type] = role;
    }

    /// <summary>
    /// Reads what a relic gives and reacts to (e.g. Poison, orbs, exhaust, Shivs, energy) using the same IL and hook
    /// scanner used for cards. Cached per relic class.
    /// </summary>
    public static CardRole GetRelic(RelicModel relic)
    {
        Type type = relic.GetType();
        if (RelicCache.TryGetValue(type, out CardRole? cached)) return cached;
        CardRole role;
        try { role = BuildRelic(relic.IsMutable ? relic.CanonicalInstance : relic); }
        catch (Exception) { role = new CardRole { Name = type.Name, Type = "Relic" }; }
        return RelicCache[type] = role;
    }

    private static CardRole BuildRelic(RelicModel relic)
    {
        Type relicType = relic.GetType();
        var role = new CardRole { Name = relicType.Name, Type = "Relic", Rarity = relic.Rarity.ToString() };
        var scan = new Scan();

        foreach (MethodInfo m in relicType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            bool tips = m.Name == "get_ExtraHoverTips";
            ScanMethod(m, relicType, scan, mentionOnly: tips, depth: 0);
            if (m.IsVirtual && m.GetBaseDefinition() != m)
            {
                if (HookWants.TryGetValue(m.Name, out string? w)) scan.Reads.Add(w);
                if (m.Name == "ModifyMaxEnergy") scan.Gives.Add("energy");
            }
        }

        foreach (var v in relic.DynamicVars.Values)
        {
            for (Type? t = v.GetType(); t != null; t = t.BaseType)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition().Name.StartsWith("PowerVar"))
                {
                    scan.AppliedPowers.Add(t.GetGenericArguments()[0]);
                    break;
                }
            }
        }

        var visitedPowers = new HashSet<Type>();
        var queue = new Queue<Type>(scan.AppliedPowers);
        while (queue.Count > 0)
        {
            Type p = queue.Dequeue();
            if (!visitedPowers.Add(p)) continue;
            scan.Gives.Add("pow:" + p.Name);
            PowerModel? model = CardFeatures.TryPower(p);
            if (model == null || model.Type.ToString() != "Buff") continue;
            foreach (MethodInfo hook in CardFeatures.PowerHookMethods(p))
            {
                if (HookWants.TryGetValue(hook.Name, out string? w)) scan.Reads.Add(w);
                ScanMethod(hook, p, scan, mentionOnly: false, depth: 0);
            }
            foreach (Type q in scan.AppliedPowers.ToList()) if (!visitedPowers.Contains(q)) queue.Enqueue(q);
        }

        foreach (string g in scan.Gives) role.Gives[g] = 1;
        var wants = new HashSet<string>(scan.Reads);
        foreach (string m in scan.Mentions) if (!role.Gives.ContainsKey(m)) wants.Add(m);
        wants.Remove("pow:StrengthPower");
        foreach (string w in wants) role.Wants[w] = 1.0 / wants.Count;
        return role;
    }

    private static CardRole Build(CardModel card)
    {
        Type cardType = card.GetType();
        int rawCost = card.EnergyCost.Canonical;
        bool unplayable = card.CanonicalKeywords.Contains(CardKeyword.Unplayable) || card.EnergyCost.CostsX || rawCost < 0;
        var role = new CardRole
        {
            Name = cardType.Name,
            Type = card.Type.ToString(),
            Rarity = card.Rarity.ToString(),
            Cost = unplayable ? -1 : Math.Min(rawCost, 5),
            Attack = card.Type == CardType.Attack,
        };
        var scan = new Scan();

        // The card's own methods: effect, overrides (vars, hover tips, hooks while in hand...).
        foreach (MethodInfo m in cardType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            bool tips = m.Name == "get_ExtraHoverTips";
            ScanMethod(m, cardType, scan, mentionOnly: tips, depth: 0);
            if (m.IsVirtual && m.GetBaseDefinition() != m && HookWants.TryGetValue(m.Name, out string? w)) scan.Reads.Add(w);
        }

        // Dynamic vars: PowerVar<PoisonPower> means the card applies Poison.
        foreach (var v in card.DynamicVars.Values)
        {
            for (Type? t = v.GetType(); t != null; t = t.BaseType)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition().Name.StartsWith("PowerVar"))
                {
                    Type p = t.GetGenericArguments()[0];
                    scan.AppliedPowers.Add(p);
                    break;
                }
            }
        }

        // Buffs it applies: what they do each time their hooks fire, and what they react to.
        var visitedPowers = new HashSet<Type>();
        var queue = new Queue<Type>(scan.AppliedPowers);
        while (queue.Count > 0)
        {
            Type p = queue.Dequeue();
            if (!visitedPowers.Add(p)) continue;
            scan.Gives.Add("pow:" + p.Name);
            PowerModel? model = CardFeatures.TryPower(p);
            if (model == null || model.Type.ToString() != "Buff") continue;   // debuffs live on enemies

            int before = scan.AppliedPowers.Count;
            foreach (MethodInfo hook in CardFeatures.PowerHookMethods(p))
            {
                if (HookWants.TryGetValue(hook.Name, out string? w)) scan.Reads.Add(w);
                ScanMethod(hook, p, scan, mentionOnly: false, depth: 0);
            }
            MethodInfo? tips = p.GetMethod("get_ExtraHoverTips", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (tips != null && tips.DeclaringType == p) ScanMethod(tips, p, scan, mentionOnly: true, depth: 0);
            scan.Reads.Remove("pow:" + p.Name);
            scan.Mentions.Remove("pow:" + p.Name);
            foreach (Type q in scan.AppliedPowers.ToList()) if (!visitedPowers.Contains(q)) queue.Enqueue(q);
        }

        // --- gives --------------------------------------------------------------------------------------
        foreach (string g in scan.Gives) role.Gives[g] = 1;
        // Own keywords: Exhaust feeds "whenever a card is Exhausted"; Retain, Ethereal, Sly... feed their payoffs.
        foreach (CardKeyword k in card.CanonicalKeywords)
        {
            if (k == CardKeyword.Exhaust) Add(role.Gives, "exhaust", 0.5);
            else if (k != CardKeyword.Unplayable) role.Gives[KeywordKey(k.ToString())] = 1;
        }
        foreach (CardTag t in card.Tags) role.Gives["tag:" + t] = 1;
        decimal hits = 1;
        if (card.DynamicVars.TryGetValue("HitCount", out var hc)) hits = Math.Max(1, hc.BaseValue);
        if (card.DynamicVars.TryGetValue("Repeat", out var rp)) hits = Math.Max(hits, rp.BaseValue);
        bool damage = card.DynamicVars.Values.Any(v => v.GetType().Name.Contains("Damage"));
        if (role.Attack) role.Gives["attack"] = Math.Min(4, (double)hits);
        else role.Gives["type:" + role.Type] = 1;
        if (card.DynamicVars.Values.Any(v => v.GetType().Name.Contains("Block"))) role.Gives["block"] = 1;
        role.AoeDamage = damage && card.TargetType == TargetType.AllEnemies;
        if (role.Gives.Keys.Any(k => k.StartsWith("pow:") && IsDebuff(k))) role.Gives["debuff"] = 1;

        // --- wants --------------------------------------------------------------------------------------
        var wants = new HashSet<string>(scan.Reads);
        foreach (string m in scan.Mentions) if (!role.Gives.ContainsKey(m)) wants.Add(m);
        wants.Remove("pow:" + "StrengthPower"); // handled below as a soft want, with Dexterity and Focus
        foreach (string w in wants) role.Wants[w] = 1.0 / wants.Count;

        if (role.Attack) role.SoftWants["pow:StrengthPower"] = Math.Min(1.0, 0.35 * (double)hits);
        if (role.Gives.ContainsKey("block")) role.SoftWants["pow:DexterityPower"] = 0.35;
        if (role.Gives.ContainsKey("orb")) role.SoftWants["pow:FocusPower"] = 0.5;
        if (card.CanonicalStarCost > 0) role.SoftWants["stars"] = 0.5;
        return role;
    }

    private static bool IsDebuff(string powKey)
    {
        // Looked up lazily through the game: "pow:VulnerablePower" -> PowerModel.Type.
        Type? t = typeof(PowerModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.Powers." + powKey[4..]);
        return t != null && CardFeatures.TryPower(t)?.Type.ToString() == "Debuff";
    }

    private static void Add(Dictionary<string, double> d, string k, double v) => d[k] = d.TryGetValue(k, out double o) ? o + v : v;

    /// <summary>
    /// Walks a method's IL (following async state machines, lambdas and local functions of the same class) and
    /// records what it gives, reads and mentions.
    /// </summary>
    private static void ScanMethod(MethodBase method, Type ownerRoot, Scan scan, bool mentionOnly, int depth)
    {
        if (depth > 5 || !scan.Seen.Add(method)) return;
        if (method.GetCustomAttribute<AsyncStateMachineAttribute>() is { } sm)
        {
            MethodInfo? moveNext = sm.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (moveNext != null) ScanMethod(moveNext, ownerRoot, scan, mentionOnly, depth + 1);
            return;
        }
        List<KeyValuePair<OpCode, object>> body;
        try { body = PatchProcessor.ReadMethodBody(method).ToList(); }
        catch (Exception) { return; }

        var ints = new List<int>(); // integer constants pushed since the last call: enum arguments
        foreach (KeyValuePair<OpCode, object> ins in body)
        {
            if (IntConstant(ins) is int n) { ints.Add(n); continue; }

            if ((ins.Key == OpCodes.Isinst || ins.Key == OpCodes.Castclass || ins.Key == OpCodes.Ldtoken) && ins.Value is Type tt)
            {
                if (typeof(PowerModel).IsAssignableFrom(tt) && tt != ownerRoot && !tt.IsAbstract) scan.Reads.Add("pow:" + tt.Name);
                else if (typeof(CardModel).IsAssignableFrom(tt) && tt != ownerRoot && !tt.IsAbstract) scan.Reads.Add("card:" + tt.Name);
                continue;
            }
            if (ins.Value is not MethodBase target || target.DeclaringType is not Type decl) continue;
            if (decl == typeof(Array) && target.Name == "Empty") continue; // params arrays: keep the enum arguments

            // Compiler-generated helpers of the same class (lambdas, local functions, nested state machines).
            Type root = decl;
            while (root.DeclaringType != null) root = root.DeclaringType;
            if (root == ownerRoot && (decl != ownerRoot || target.Name.Contains('<')))
            {
                ScanMethod(target, ownerRoot, scan, mentionOnly, depth + 1);
                ints.Clear();
                continue;
            }

            int tick = decl.Name.IndexOf('`');
            string declName = tick >= 0 ? decl.Name[..tick] : decl.Name;
            string call = declName + "." + target.Name;
            Type[] generic = target.IsGenericMethod ? target.GetGenericArguments() : Type.EmptyTypes;

            if (declName == "HoverTipFactory")
            {
                foreach (Type g in generic) Mention(scan, g, ownerRoot);
                if (target.Name == "FromKeyword" && ints.Count > 0) scan.Mentions.Add(KeywordKey(EnumName(typeof(CardKeyword), ints[^1])));
                else if (target.Name == "Static" && ints.Count > 0) AddStatic(scan, ints[0]);
                else if (target.Name == "FromForge") scan.Mentions.Add("forge");
                ints.Clear();
                continue;
            }

            bool command = decl.Namespace != null && decl.Namespace.StartsWith(CommandsNamespace);
            if (!mentionOnly)
            {
                foreach (Type g in generic)
                {
                    if (g.IsAbstract) continue;
                    if (typeof(PowerModel).IsAssignableFrom(g))
                    {
                        if (command && declName == "PowerCmd" && target.Name == "Apply") scan.AppliedPowers.Add(g);
                        else if (g != ownerRoot) scan.Reads.Add("pow:" + g.Name);
                    }
                    else if (typeof(CardModel).IsAssignableFrom(g) && g != ownerRoot)
                    {
                        if (command || target.Name.StartsWith("Create")) { scan.Gives.Add("card:" + g.Name); scan.Gives.Add("gen"); }
                        else scan.Reads.Add("card:" + g.Name);
                    }
                    else if (g.Name.EndsWith("Orb") && command && declName == "OrbCmd") scan.Gives.Add("orb");
                }
                if (command)
                {
                    if (CallGives.TryGetValue(call, out string? give)) scan.Gives.Add(give);
                    if (CallWants.TryGetValue(call, out string? want)) scan.Reads.Add(want);
                    if (call == "CardCmd.ApplyKeyword" && ints.Count > 0) scan.Gives.Add(KeywordKey(EnumName(typeof(CardKeyword), ints[^1])));
                }
                else if (PropertyWants.TryGetValue(call, out string? read))
                {
                    scan.Reads.Add(read);
                }
                else if (typeof(CardModel).IsAssignableFrom(decl) && decl != ownerRoot && target.IsStatic && decl != typeof(CardModel))
                {
                    scan.Gives.Add("card:" + decl.Name); // e.g. Shiv.CreateInHand(...)
                    scan.Gives.Add("gen");
                }
                else if (declName == "MelodyCmd")
                {
                    if (target.Name.StartsWith("Played") && target.Name.EndsWith("ThisTurn") && target.Name.Length > "PlayedThisTurn".Length)
                        scan.Reads.Add("tag:" + target.Name["Played".Length..^"ThisTurn".Length]);
                    else if (ints.Count > 0 && target.Name is "PlayedThisTurn" or "IsFirstPlayThisTurn")
                        scan.Reads.Add("tag:" + EnumName(typeof(CardTag), ints[^1]));
                    else if (target.Name == "MelodiesThisTurn") scan.Reads.Add("melody");
                }
                else if (target.Name == "Contains" && ints.Count > 0 && decl.IsGenericType && decl.GetGenericArguments().Contains(typeof(CardTag)))
                {
                    scan.Reads.Add("tag:" + EnumName(typeof(CardTag), ints[^1]));
                }
                else if (typeof(PowerModel).IsAssignableFrom(decl) && decl != typeof(PowerModel) && decl != ownerRoot && !decl.IsAbstract)
                {
                    scan.Reads.Add("pow:" + decl.Name);
                }
            }
            ints.Clear();
        }
    }

    /// <summary>"Exhaust" is the same resource whether a card exhausts itself or others.</summary>
    internal static string KeywordKey(string keyword) => keyword == "Exhaust" ? "exhaust" : "kw:" + keyword;

    private static void Mention(Scan scan, Type g, Type ownerRoot)
    {
        if (g == ownerRoot) return;
        if (g.IsAbstract) return;
        if (typeof(PowerModel).IsAssignableFrom(g)) scan.Mentions.Add("pow:" + g.Name);
        else if (typeof(CardModel).IsAssignableFrom(g)) scan.Mentions.Add("card:" + g.Name);
        else if (g.Name.EndsWith("Orb")) scan.Mentions.Add("orb");
    }

    private static void AddStatic(Scan scan, int value)
    {
        string name = EnumName(StaticTipType, value);
        switch (name)
        {
            case "Channeling": case "Evoke": scan.Mentions.Add("orb"); break;
            case "KiMelody": scan.Mentions.Add("tag:Ki"); break;
            case "ChoMelody": scan.Mentions.Add("tag:Cho"); break;
            case "WahMelody": scan.Mentions.Add("tag:Wah"); break;
            case "SummonDynamic": case "SummonStatic": scan.Mentions.Add("summon"); break;
            case "Block": scan.Mentions.Add("block"); break;
        }
    }

    private static readonly Type? StaticTipType =
        typeof(CardModel).Assembly.GetTypes().FirstOrDefault(t => t.IsEnum && t.Name == "StaticHoverTip");

    private static string EnumName(Type? enumType, int value) =>
        enumType != null && Enum.GetName(enumType, value) is string s ? s : value.ToString();

    private static int? IntConstant(KeyValuePair<OpCode, object> ins)
    {
        OpCode op = ins.Key;
        if (op == OpCodes.Ldc_I4_M1) return -1;
        if (op == OpCodes.Ldc_I4_0) return 0;
        if (op == OpCodes.Ldc_I4_1) return 1;
        if (op == OpCodes.Ldc_I4_2) return 2;
        if (op == OpCodes.Ldc_I4_3) return 3;
        if (op == OpCodes.Ldc_I4_4) return 4;
        if (op == OpCodes.Ldc_I4_5) return 5;
        if (op == OpCodes.Ldc_I4_6) return 6;
        if (op == OpCodes.Ldc_I4_7) return 7;
        if (op == OpCodes.Ldc_I4_8) return 8;
        if (op == OpCodes.Ldc_I4_S) return Convert.ToInt32(ins.Value);
        if (op == OpCodes.Ldc_I4) return Convert.ToInt32(ins.Value);
        return null;
    }
}
