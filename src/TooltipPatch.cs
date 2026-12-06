using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.HoverTips;

namespace StsTierOverlay;

/// <summary>
/// Adds the tier badge to relic tooltips, wherever the game shows them (your relic bar, chests, boss rewards,
/// the shop, events...), and adds a short deck-aware reason tip when hovering an offered card whose deck synergy
/// fired. If a game update changes this method, the patch is reported as FAIL in status.txt and everything else
/// keeps working.
/// </summary>
[HarmonyPatch(typeof(NHoverTipSet), "Init", typeof(Control), typeof(IEnumerable<IHoverTip>))]
internal static class TooltipPatch
{
    private static readonly AccessTools.FieldRef<NHoverTipSet, Control>? TextContainer =
        AccessTools.Field(typeof(NHoverTipSet), "_textHoverTipContainer") != null
            ? AccessTools.FieldRefAccess<NHoverTipSet, Control>("_textHoverTipContainer")
            : null;

    // Materialize the tips once, so the game and our postfix enumerate the exact same list.
    private static void Prefix(ref IEnumerable<IHoverTip> hoverTips)
    {
        if (hoverTips is not List<IHoverTip>) hoverTips = hoverTips.ToList();
    }

    private static void Postfix(NHoverTipSet __instance, Control owner, IEnumerable<IHoverTip> hoverTips)
    {
        try
        {
            Control? container = TextContainer?.Invoke(__instance);
            if (container == null) return;

            List<HoverTip> textTips = IHoverTip.RemoveDupes(hoverTips).OfType<HoverTip>().ToList();
            List<Control> controls = container.GetChildren().OfType<Control>().ToList();
            if (controls.Count >= textTips.Count && textTips.Count > 0)
            {
                List<Control> matched = controls.Skip(controls.Count - textTips.Count).ToList();
                for (int i = 0; i < textTips.Count; i++)
                {
                    if (textTips[i].CanonicalModel is not RelicModel relic) continue;
                    string? tier = TierOverlay.RelicTier(relic);
                    if (tier != null && !Badges.Has(matched[i])) Badges.AddAnchored(matched[i], tier, 30f, 10f);
                }
            }

            // Offered card hover: append short deck-aware reasons when present.
            NCard? card = owner as NCard ?? (owner as NCardHolder)?.CardNode;
            if (card != null && TierOverlay.GetCardDeckNote(card) is { } note && (note.Reasons.Count > 0 || note.AdjustedTier != note.BaseTier))
            {
                string header = note.AdjustedTier != note.BaseTier
                    ? $"Deck-aware: {note.BaseTier} -> {note.AdjustedTier}"
                    : $"Deck-aware: {note.BaseTier}";
                container.AddChild(Badges.BuildDeckReasonTip(header, Badges.ColorForTier(note.AdjustedTier), note.Reasons));
            }
        }
        catch (System.Exception e)
        {
            GD.PrintErr($"[StsTierOverlay] Tooltip badge: {e.Message}");
        }
    }
}
