using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Rewards;

namespace StsTierOverlay;

/// <summary>
/// Shows the Mobalytics tier (S/A/B/C/D) as a small badge on cards and relics you are offered:
/// card rewards, "choose a card", treasure chests, "choose a relic", relic rewards, Ancient (Neow) options and the
/// merchant; plus your deck, card inspect screens and relic tooltips.
///
/// Built to survive game updates:
///  * No hooks into specific screen methods. Every card/relic node that enters the scene tree is checked, and it
///    gets a badge when one of its ancestors' type names contains a "screen pattern" (e.g. "CardReward").
///  * Screen patterns and tiers live in data/tiers.json, downloaded from GitHub at every start, so a renamed
///    screen or a new tier list is fixed for everyone by editing that file in the repo.
///  * The only Harmony patches (keeping the normal save profile) are applied one by one and may fail safely.
///  * A health report (status.txt) is written next to the DLL.
/// Cards Mobalytics has not rated yet get an estimated tier ("~B", grey ring) from a model trained on the rated
/// cards (see <see cref="TierEstimator"/>); it also syncs from GitHub. A real tier always wins.
/// </summary>
[ModInitializer(nameof(Init))]
public static class TierOverlay
{
    public const string Version = "1.7.0";
    private const string RemoteDir = "https://raw.githubusercontent.com/ilikehotandcold-ux/sts2-card-tier-overlay/main/data/";
    private const string RemoteUrl = RemoteDir + "tiers.json";
    private const string ModelUrl = RemoteDir + "tier-model.json";
    private const string LocalFile = "tiers.txt";        // .txt: the game reads every *.json in a mod folder as a manifest
    private const string ModelFile = "tier-model.txt";
    private const string NoUpdateFile = "no_update.txt";
    private const string NoEstimatesFile = "no_estimates.txt";
    private const string NoDeckAwareFile = "no_deck_aware.txt";
    private const string StatusFile = "status.txt";
    private const string WatchMeta = "moba_tier_watch";

    private static volatile TierData _data = new();
    private static volatile TierEstimator? _model;        // null: estimates off or no usable model
    private static bool _estimatesOn;
    private static bool _deckAwareOn;
    private static string? _deckAwareError;
    private static readonly object SaveLock = new();
    private static readonly List<string> Report = new();
    private static string? _modDir;

    public static void Init()
    {
        _modDir = Path.GetDirectoryName(typeof(TierOverlay).Assembly.Location);

        try { _data = LoadLocal(); }
        catch (Exception e) { GD.PrintErr($"[StsTierOverlay] Could not load tiers: {e}"); }
        _estimatesOn = _modDir == null || !File.Exists(Path.Combine(_modDir, NoEstimatesFile));
        _deckAwareOn = _modDir == null || !File.Exists(Path.Combine(_modDir, NoDeckAwareFile));
        if (_estimatesOn)
        {
            try { _model = LoadModel(); }
            catch (Exception e) { GD.PrintErr($"[StsTierOverlay] Could not load the tier model: {e.Message}"); }
        }
        GD.Print($"[StsTierOverlay] v{Version}: {_data.Cards.Count} cards, {_data.Relics.Count} relics from {_data.Source}" +
                 (_model != null ? $"; estimates from {_model.Source} model ({_model.Updated})" : "; no estimates") +
                 (_deckAwareOn ? "; deck-aware tiers on." : "; deck-aware tiers off."));

        ApplyPatches();

        try
        {
            var tree = (SceneTree)Engine.GetMainLoop();
            tree.NodeAdded += OnNodeAdded;
            Report.Add("OK   watcher (SceneTree.NodeAdded)");
            if (_estimatesOn || _deckAwareOn)
            {
                tree.ProcessFrame += OnProcessFrame;
                if (_estimatesOn) Report.Add("OK   estimates (SceneTree.ProcessFrame)");
                if (_deckAwareOn) Report.Add("OK   deck-aware tiers (SceneTree.ProcessFrame)");
            }
        }
        catch (Exception e)
        {
            Report.Add($"FAIL watcher: {e.Message}");
            GD.PrintErr($"[StsTierOverlay] Watcher failed: {e}");
        }

        WriteStatus();
        _ = Task.Run(UpdateFromGitHub);
    }

    // ---------------------------------------------------------------- data

    private static TierData LoadLocal()
    {
        string? path = _modDir == null ? null : Path.Combine(_modDir, LocalFile);
        if (path != null && File.Exists(path))
        {
            try { return TierData.Parse(File.ReadAllText(path), LocalFile); }
            catch (Exception e) { GD.PrintErr($"[StsTierOverlay] {LocalFile} is invalid, using built-in data: {e.Message}"); }
        }
        using Stream s = typeof(TierOverlay).Assembly.GetManifestResourceStream("tiers.txt")!;
        using var r = new StreamReader(s);
        return TierData.Parse(r.ReadToEnd(), "built-in");
    }

    /// <summary>The newer of the built-in model and the one last downloaded from GitHub.</summary>
    private static TierEstimator? LoadModel()
    {
        TierEstimator? model = null;
        using (Stream? s = typeof(TierOverlay).Assembly.GetManifestResourceStream(ModelFile))
        {
            if (s != null)
            {
                using var r = new StreamReader(s);
                model = TierEstimator.Parse(r.ReadToEnd(), "built-in");
            }
        }
        string? path = _modDir == null ? null : Path.Combine(_modDir, ModelFile);
        if (path != null && File.Exists(path))
        {
            try
            {
                TierEstimator local = TierEstimator.Parse(File.ReadAllText(path), ModelFile);
                if (model == null || string.CompareOrdinal(local.Updated, model.Updated) >= 0) model = local;
            }
            catch (Exception e) { GD.Print($"[StsTierOverlay] {ModelFile} ignored: {e.Message}"); }
        }
        return model;
    }

    private static async Task UpdateFromGitHub()
    {
        if (_modDir == null || File.Exists(Path.Combine(_modDir, NoUpdateFile))) return;
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("StsTierOverlay/" + Version);
        bool changed = false;
        try
        {
            string json = await http.GetStringAsync(RemoteUrl).ConfigureAwait(false);
            TierData fresh = TierData.Parse(json, "GitHub");
            if (fresh.Cards.Count + fresh.Relics.Count >= 50) // refuse obviously broken data
            {
                lock (SaveLock)
                {
                    // Newest data wins, so a broken or older remote file never replaces newer local data.
                    if (string.CompareOrdinal(fresh.Updated, _data.Updated) >= 0)
                    {
                        SaveIfChanged(LocalFile, json);
                        _data = fresh;
                        changed = true;
                    }
                }
                if (changed) GD.Print($"[StsTierOverlay] Tiers synced from GitHub ({fresh.Updated}): {fresh.Cards.Count} cards, {fresh.Relics.Count} relics.");
            }
        }
        catch (Exception e)
        {
            GD.Print($"[StsTierOverlay] GitHub sync skipped ({e.GetType().Name}); using {_data.Source}.");
        }

        if (_estimatesOn)
        {
            try
            {
                string json = await http.GetStringAsync(ModelUrl).ConfigureAwait(false);
                // Throws for a model made for another feature version, so the current one stays.
                TierEstimator fresh = TierEstimator.Parse(json, "GitHub");
                bool newer;
                lock (SaveLock)
                {
                    TierEstimator? current = _model;
                    newer = current == null || string.CompareOrdinal(fresh.Updated, current.Updated) >= 0;
                    if (newer)
                    {
                        SaveIfChanged(ModelFile, json);
                        _model = fresh;
                    }
                }
                if (newer) GD.Print($"[StsTierOverlay] Tier model synced from GitHub ({fresh.Updated}).");
                changed |= newer;
            }
            catch (Exception e)
            {
                GD.Print($"[StsTierOverlay] Tier model sync skipped ({e.GetType().Name}); using {_model?.Source ?? "none"}.");
            }
        }
        if (changed) WriteStatus();
    }

    private static void SaveIfChanged(string file, string text)
    {
        string path = Path.Combine(_modDir!, file);
        string? old = File.Exists(path) ? File.ReadAllText(path) : null;
        if (old != text) File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    // ---------------------------------------------------------------- estimates

    private static readonly Queue<(string pool, CardModel card)> EstimateQueue = new();
    private static readonly List<(string pool, string name, string tier)> EstimateWork = new();
    private static TierEstimator? _plannedModel;
    private static TierData? _plannedData;
    private static bool _estimatesDone;
    private static volatile List<(string pool, string name, string tier)>? _estimateList; // for status.txt
    private static string? _estimateError;

    /// <summary>
    /// Once the game has loaded its cards, works out the estimate of every unrated card, a few milliseconds per
    /// frame, so badges appear instantly later and status.txt can list them. Starts over when the tiers or the model
    /// change (GitHub sync). Runs on the main thread, like everything else that touches cards.
    /// </summary>
    private static void PrepareEstimates()
    {
        TierEstimator? model = _model;
        TierData data = _data;
        if (model == null) return;
        try
        {
            if (!ReferenceEquals(model, _plannedModel) || !ReferenceEquals(data, _plannedData))
            {
                if (!ModelDb.All.Any()) return; // the game has not loaded its cards yet
                _plannedModel = model;
                _plannedData = data;
                _estimatesDone = false;
                EstimateQueue.Clear();
                EstimateWork.Clear();
                var seen = new HashSet<Type>();
                foreach (CardPoolModel pool in ModelDb.AllCardPools)
                {
                    string poolName = pool.GetType().Name.Replace("CardPool", "");
                    foreach (CardModel card in pool.AllCards)
                    {
                        if (seen.Add(card.GetType()) && TierData.Lookup(data.Cards, card.GetType().Name) == null)
                            EstimateQueue.Enqueue((poolName, card));
                    }
                }
            }
            if (_estimatesDone) return;

            long start = Stopwatch.GetTimestamp();
            while (EstimateQueue.Count > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 3)
            {
                (string pool, CardModel card) = EstimateQueue.Dequeue();
                if (model.Estimate(card) is string tier) EstimateWork.Add((pool, card.GetType().Name, tier));
            }
            if (EstimateQueue.Count > 0) return;
        }
        catch (Exception e)
        {
            // Never retry every frame: report it once in status.txt.
            _plannedModel = model;
            _plannedData = data;
            EstimateQueue.Clear();
            _estimateError = $"{e.GetType().Name}: {e.Message}";
            GD.PrintErr($"[StsTierOverlay] Estimates failed: {e}");
        }
        _estimatesDone = true;
        _estimateList = EstimateWork.ToList();
        WriteStatus();
    }

    private static void OnProcessFrame()
    {
        if (_estimatesOn) PrepareEstimates();
        if (_deckAwareOn && _deckAwareError == null) PrepareDeckSynergy();
    }

    private static void PrepareDeckSynergy()
    {
        try { DeckAwareHook.PrepareStep(); }
        catch (Exception e)
        {
            _deckAwareError = $"{e.GetType().Name}: {e.Message}";
            GD.PrintErr($"[StsTierOverlay] Deck-aware warmup failed: {e}");
            WriteStatus();
        }
    }

    // ---------------------------------------------------------------- watcher

    private static void OnNodeAdded(Node node)
    {
        switch (node)
        {
            case NCard card:
                // Grids and inspect screens reuse card nodes and swap their model (e.g. scrolling the deck, paging
                // through cards). The game clears ModelChanged when a card goes back to its pool, so subscribe again
                // every time the card enters the tree (removing first so we never subscribe twice).
                Action<CardModel?> onChange = CardHandlers.GetValue(card, c =>
                    _ => Callable.From(() => Safe(() => EvaluateCard(c, refresh: true))).CallDeferred());
                card.ModelChanged -= onChange;
                card.ModelChanged += onChange;
                // Parent chain and Model are complete by the next idle step.
                Callable.From(() => Safe(() => EvaluateCard(card, refresh: false))).CallDeferred();
                break;
            case NRelic relic:
                if (!relic.HasMeta(WatchMeta))
                {
                    // Some holders (treasure chest) create the node first and set the relic later.
                    relic.SetMeta(WatchMeta, true);
                    relic.ModelChanged += (_, _) => Callable.From(() => Safe(() => EvaluateRelic(relic, refresh: true))).CallDeferred();
                }
                Callable.From(() => Safe(() => EvaluateRelic(relic, refresh: false))).CallDeferred();
                break;
            default:
                if (node is not Control control) break;
                string typeName = node.GetType().Name;
                if (typeName.Contains("RewardButton"))
                    Callable.From(() => Safe(() => RewardButtonHook.Evaluate(control))).CallDeferred();
                else if (typeName.Contains("EventOptionButton"))
                    Callable.From(() => Safe(() => EventOptionHook.Evaluate(control))).CallDeferred();
                break;
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NCard, Action<CardModel?>> CardHandlers = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NCard, DeckCardNote> CardNotes = new();

    internal sealed record DeckCardNote(string BaseTier, string AdjustedTier, double AdjustedScore, List<string> Reasons);

    internal static DeckCardNote? GetCardDeckNote(NCard card) =>
        CardNotes.TryGetValue(card, out DeckCardNote? note) ? note : null;

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception e) { GD.PrintErr($"[StsTierOverlay] {e.GetType().Name}: {e.Message}"); }
    }

    private static void EvaluateCard(NCard card, bool refresh)
    {
        if (!GodotObject.IsInstanceValid(card) || !card.IsInsideTree()) return;
        if (refresh) Badges.Remove(card);
        else if (Badges.Has(card)) return;

        TierData data = _data;
        if (card.Model == null) return;
        // Offers (rewards, shop): every card gets a badge. Unrated cards get an estimate, or "?" if there is none.
        // Browsing (deck, piles, inspect, tooltips): only rated and estimated cards, so Strikes and Defends stay clean.
        bool offer = InScreen(card, data.CardScreens);
        if (!offer && !InScreen(card, data.CardBrowseScreens)) return;
        string? tier = TierData.Lookup(data.Cards, card.Model.GetType().Name);
        bool estimated = false;
        double? baseScore = tier != null ? TierIndex(tier) : null;
        if (tier == null && _model is TierEstimator model)
        {
            if (model.EstimateWithScore(card.Model) is (string estTier, double estScore))
            {
                tier = estTier;
                baseScore = estScore;
                estimated = true;
            }
        }
        tier ??= offer ? "?" : null;
        if (tier == null) return;

        string? adjusted = null;
        CardNotes.Remove(card);
        if (offer && _deckAwareOn && _deckAwareError == null && baseScore is double score)
        {
            try
            {
                DeckCardNote? note = DeckAwareHook.Evaluate(card.Model, score, tier);
                if (note != null)
                {
                    if (note.AdjustedTier != tier) adjusted = note.AdjustedTier;
                    CardNotes.AddOrUpdate(card, note);
                    CheckRewardSkipHint(card);
                }
            }
            catch (Exception e) { GD.PrintErr($"[StsTierOverlay] Deck-aware eval failed: {e.GetType().Name}: {e.Message}"); }
        }
        Badges.AddToCard(card, tier, estimated, adjusted);
    }

    private static void CheckRewardSkipHint(NCard card)
    {
        // Only on card reward screens, once every card in the row has been evaluated.
        Node? screen = null;
        for (Node? n = card.GetParent(); n != null; n = n.GetParent())
        {
            if (n.GetType().Name.Contains("CardRewardSelection", StringComparison.OrdinalIgnoreCase)) { screen = n; break; }
        }
        if (screen == null) return;
        Callable.From(() => Safe(() => EvaluateSkipHint(screen))).CallDeferred();
    }

    private static void EvaluateSkipHint(Node screen)
    {
        if (!GodotObject.IsInstanceValid(screen) || !screen.IsInsideTree()) return;
        Control? cardRow = screen.GetNodeOrNull<Control>("UI/CardRow");
        Control? alternatives = screen.GetNodeOrNull<Control>("UI/RewardAlternatives");
        if (cardRow == null || alternatives == null) return;

        var scores = new List<double>();
        int totalCards = 0;
        foreach (Node holder in cardRow.GetChildren())
        {
            NCard? c = holder.GetChildren().OfType<NCard>().FirstOrDefault();
            if (c == null) continue;
            totalCards++;
            if (CardNotes.TryGetValue(c, out DeckCardNote? note)) scores.Add(note.AdjustedScore);
        }
        if (totalCards < 2 || scores.Count < totalCards) return;

        if (!DeckAwareHook.ShouldSkip(scores)) return;
        Control? skipBtn = alternatives.GetChildren().OfType<Control>().FirstOrDefault(b => b.Visible);
        if (skipBtn != null) Badges.AddSkipHint(skipBtn);
    }

    private static double? TierIndex(string tier) => tier switch
    {
        "D" => 0,
        "C" => 1,
        "B" => 2,
        "A" => 3,
        "S" => 4,
        _ => null,
    };

    private static void EvaluateRelic(NRelic relic, bool refresh)
    {
        if (!GodotObject.IsInstanceValid(relic) || !relic.IsInsideTree()) return;
        if (refresh) Badges.Remove(relic);
        else if (Badges.Has(relic)) return;

        RelicModel model;
        try { model = relic.Model; }
        catch (InvalidOperationException) { return; } // relic not assigned yet; ModelChanged will call us again

        TierData data = _data;
        if (!InScreen(relic, data.RelicScreens)) return;
        Badges.AddToRelic(relic, RelicTier(model) ?? "?");
    }

    internal static string? RelicTier(RelicModel model) => TierData.Lookup(_data.Relics, model.GetType().Name);

    /// <summary>
    /// True if an ancestor's type, or one of that type's game base classes, has a name containing a pattern.
    /// Matching base classes means a pattern like "CardGridSelection" also covers every screen derived from it,
    /// including ones added by future game updates.
    /// </summary>
    private static bool InScreen(Node node, string[] patterns)
    {
        for (Node? n = node.GetParent(); n != null; n = n.GetParent())
        {
            for (Type? t = n.GetType(); t != null && t.Assembly != GodotAssembly; t = t.BaseType)
            {
                foreach (string p in patterns)
                {
                    if (t.Name.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }
        return false;
    }

    private static readonly System.Reflection.Assembly GodotAssembly = typeof(Node).Assembly;

    // ---------------------------------------------------------------- patches & report

    private static void ApplyPatches()
    {
        var harmony = new Harmony("StsTierOverlay");
        foreach (Type type in typeof(TierOverlay).Assembly.GetTypes())
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0) continue;
            try
            {
                harmony.CreateClassProcessor(type).Patch();
                Report.Add($"OK   {type.Name}");
            }
            catch (Exception e)
            {
                Report.Add($"FAIL {type.Name}: {e.Message}");
                GD.PrintErr($"[StsTierOverlay] Patch {type.Name} skipped (game version changed?): {e.Message}");
            }
        }
    }

    private static void WriteStatus()
    {
        if (_modDir == null) return;
        try
        {
            TierData data = _data;
            Type[] types = typeof(CardModel).Assembly.GetTypes().Where(t => !t.IsAbstract).ToArray();
            string[] gameCards = types.Where(t => typeof(CardModel).IsAssignableFrom(t)).Select(t => t.Name).ToArray();
            string[] gameRelics = types.Where(t => typeof(RelicModel).IsAssignableFrom(t)).Select(t => t.Name).ToArray();
            List<string> unknownCards = TierData.Unknown(data.CardNames, gameCards);
            List<string> unknownRelics = TierData.Unknown(data.RelicNames, gameRelics);

            var sb = new StringBuilder();
            sb.AppendLine($"Card & Relic Tier Overlay v{Version} - {DateTime.Now:yyyy-MM-dd HH:mm}");
            sb.AppendLine($"Data: {data.Source} (updated {data.Updated})");
            sb.AppendLine($"Cards:  {data.Cards.Count} with a tier, {gameCards.Length} in the game.");
            sb.AppendLine($"        Offer screens: {string.Join(", ", data.CardScreens)}");
            sb.AppendLine($"        Browse screens: {string.Join(", ", data.CardBrowseScreens)}");
            sb.AppendLine($"Relics: {data.Relics.Count} with a tier, {gameRelics.Length} in the game.");
            sb.AppendLine($"        Offer screens: {string.Join(", ", data.RelicScreens)} + reward list, event options, tooltips");
            AppendEstimateSummary(sb);
            AppendDeckAwareSummary(sb);
            sb.AppendLine();
            sb.AppendLine("Components:");
            foreach (string line in Report) sb.AppendLine("  " + line);
            sb.AppendLine();
            sb.AppendLine($"Tier list names that do not exist in this game version:");
            sb.AppendLine($"  cards ({unknownCards.Count}):  " + (unknownCards.Count == 0 ? "(none)" : string.Join(", ", unknownCards)));
            sb.AppendLine($"  relics ({unknownRelics.Count}): " + (unknownRelics.Count == 0 ? "(none)" : string.Join(", ", unknownRelics)));
            AppendEstimateList(sb);
            File.WriteAllText(Path.Combine(_modDir, StatusFile), sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception e)
        {
            GD.PrintErr($"[StsTierOverlay] Could not write {StatusFile}: {e.Message}");
        }
    }

    private static void AppendEstimateSummary(StringBuilder sb)
    {
        TierEstimator? model = _model;
        if (!_estimatesOn) { sb.AppendLine($"Estimates: off ({NoEstimatesFile} found)."); return; }
        if (model == null) { sb.AppendLine("Estimates: off (no usable tier model)."); return; }
        sb.AppendLine($"Estimates: unrated cards show an estimated tier (\"~B\", grey ring). Create {NoEstimatesFile} to turn them off.");
        sb.AppendLine($"        Model: {model.Model}, {model.Source} (updated {model.Updated}), trained on {model.TrainedOn} rated cards " +
                      $"(tiers of {model.TiersUpdated}).");
        sb.AppendLine($"        Accuracy on cards it had not seen: {model.Exact:P0} exact, {model.Within1:P0} within one tier " +
                      $"(whole new character: {model.NewCharacterExact:P0} / {model.NewCharacterWithin1:P0}).");
    }

    private static void AppendDeckAwareSummary(StringBuilder sb)
    {
        if (!_deckAwareOn) { sb.AppendLine($"Deck-aware: off ({NoDeckAwareFile} found)."); return; }
        if (_deckAwareError != null) { sb.AppendLine($"Deck-aware: FAIL {_deckAwareError}"); return; }
        sb.AppendLine($"Deck-aware: on (offer screens show an adjusted tier chip when your deck shifts a card's tier). Create {NoDeckAwareFile} to turn it off.");
    }

    private static void AppendEstimateList(StringBuilder sb)
    {
        if (_model == null) return;
        List<(string pool, string name, string tier)>? list = _estimateList;
        sb.AppendLine();
        if (_estimateError != null) { sb.AppendLine($"Estimated tiers: FAIL {_estimateError}"); return; }
        if (list == null) { sb.AppendLine("Estimated tiers: not ready yet (computed once the game has loaded its cards)."); return; }
        sb.AppendLine($"Estimated tiers ({list.Count} unrated cards that can be offered):");
        foreach (var pool in list.GroupBy(e => e.pool).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            string tiers = string.Join("; ", "SABCD".Select(t => (t, names: pool.Where(e => e.tier == t.ToString()).Select(e => e.name).OrderBy(n => n, StringComparer.Ordinal).ToList()))
                .Where(x => x.names.Count > 0).Select(x => $"{x.t}: {string.Join(", ", x.names)}"));
            sb.AppendLine($"  {pool.Key} ({pool.Count()}): {tiers}");
        }
    }
}

/// <summary>
/// Relic entries in the post-combat reward list. Kept in its own class so that, if a game update renames these
/// types, only this feature stops working (the type load error is caught by the caller).
/// </summary>
internal static class RewardButtonHook
{
    private static readonly AccessTools.FieldRef<NRewardButton, Control>? IconContainer =
        AccessTools.Field(typeof(NRewardButton), "_iconContainer") != null
            ? AccessTools.FieldRefAccess<NRewardButton, Control>("_iconContainer")
            : null;

    internal static void Evaluate(Control node)
    {
        if (node is not NRewardButton button || !GodotObject.IsInstanceValid(button) || !button.IsInsideTree()) return;
        if (Badges.Has(button) || button.Reward is not RelicReward reward || reward.Relic == null) return;
        string tier = TierOverlay.RelicTier(reward.Relic) ?? "?";
        Control? icon = IconContainer?.Invoke(button);
        Badges.AddToRewardButton(button, icon, tier);
    }
}

/// <summary>
/// Event options that grant a relic, e.g. Neow and the other Ancients at the start of each act. Their tooltip
/// leaves the relic itself out, so the badge goes on the option's relic icon. Own class for the same reason as
/// <see cref="RewardButtonHook"/>.
/// </summary>
internal static class EventOptionHook
{
    internal static void Evaluate(Control node)
    {
        if (node is not MegaCrit.Sts2.Core.Nodes.Events.NEventOptionButton button) return;
        if (!GodotObject.IsInstanceValid(button) || !button.IsInsideTree() || button.Option?.Relic == null) return;
        string? tier = TierOverlay.RelicTier(button.Option.Relic);
        if (tier == null) return;
        if (button.GetNodeOrNull<TextureRect>("%RelicIcon") is TextureRect icon && icon.Visible)
        {
            if (!Badges.Has(icon)) Badges.AddAnchored(icon, tier, 30f, -10f);
        }
        else if (!Badges.Has(button))
        {
            Badges.AddAnchored(button, tier, 30f, 6f);
        }
    }
}

/// <summary>
/// Reads the current run's player, deck and floor for <see cref="DeckSynergy"/>. Kept in its own class so that, if a
/// game update renames run or player types, only deck-aware tiers stop working.
/// </summary>
internal static class DeckAwareHook
{
    private static readonly string[] Letters = { "D", "C", "B", "A", "S" };

    private static readonly AccessTools.FieldRef<CardModel, MegaCrit.Sts2.Core.Entities.Players.Player?>? CardOwner =
        AccessTools.Field(typeof(CardModel), "_owner") != null
            ? AccessTools.FieldRefAccess<CardModel, MegaCrit.Sts2.Core.Entities.Players.Player?>("_owner")
            : null;

    private static MegaCrit.Sts2.Core.Entities.Players.Player? TryGetPlayer(CardModel? card)
    {
        var rm = MegaCrit.Sts2.Core.Runs.RunManager.Instance;
        if (rm == null || !rm.IsInProgress) return null;

        MegaCrit.Sts2.Core.Entities.Players.Player? player = null;
        if (card != null && CardOwner != null) player = CardOwner(card);
        if (player == null && rm.DebugOnlyGetState() is { } state)
            player = MegaCrit.Sts2.Core.Context.LocalContext.GetMe(state);
        if (player?.Character == null || player.Deck?.Cards == null || player.RunState == null) return null;
        return player;
    }

    internal static void PrepareStep()
    {
        var player = TryGetPlayer(null);
        if (player != null && !DeckSynergy.IsPrepared(player.Character))
            DeckSynergy.PrepareStep(player.Character, budgetMs: 3);
    }

    internal static TierOverlay.DeckCardNote? Evaluate(CardModel card, double baseScore, string baseTier)
    {
        var player = TryGetPlayer(card);
        if (player == null) return null;
        DeckSynergy.Result res = DeckSynergy.Evaluate(card, player.Deck.Cards, player.RunState.TotalFloor, player.Character,
            relics: player.Relics, actIndex: player.RunState.CurrentActIndex, maxEnergy: player.MaxEnergy);
        double adjustedScore = baseScore + res.Delta;
        int idx = Math.Clamp((int)Math.Round(adjustedScore, MidpointRounding.AwayFromZero), 0, 4);
        return new TierOverlay.DeckCardNote(baseTier, Letters[idx], adjustedScore, res.Reasons);
    }

    internal static bool ShouldSkip(IReadOnlyList<double> adjustedScores)
    {
        var player = TryGetPlayer(null);
        if (player == null) return false;
        return DeckSynergy.ShouldSkip(adjustedScores, player.Deck.Cards.Count, player.RunState.TotalFloor);
    }
}
