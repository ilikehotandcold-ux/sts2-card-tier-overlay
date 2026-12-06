# Card & Relic Tier Overlay for Slay the Spire 2

> 🤖 **Made with [Claude Code](https://claude.com/claude-code) using Claude Opus 5.5 (high effort)**: code, installer, docs and everything else.

A **Slay the Spire 2** mod that shows the tier from the Mobalytics [card](https://mobalytics.gg/slay-the-spire-2/tier-lists/cards) and [relic](https://mobalytics.gg/slay-the-spire-2/tier-lists/relics) tier lists (**S / A / B / C / D**) as a small badge on everything you are offered:

- **Cards:** card rewards after a fight, "choose a card" screens (including event card choices), and the merchant. Also your deck, draw/discard pile views, upgrade/remove/transform choices, the card inspect screen and card previews in tooltips.
- **Relics:** treasure chests, "choose a relic" screens (boss relics), relic rewards after elites, Neow and the other Ancients' relic options, the merchant, and **every relic tooltip** (hover a relic anywhere, including your relic bar).

The badge sits on the top-right corner, so the energy cost stays visible. It's a dark disc with a colored ring and letter:

| Tier | Color  |
|------|--------|
| S    | red    |
| A    | orange |
| B    | yellow |
| C    | green  |
| D    | blue   |
| ~B   | grey ring: **estimated** tier, the card has no Mobalytics rating yet |
| ▲A / ▼C | small chip under the disc on offer screens: **deck-adjusted** tier when your current deck shifts the card up or down |

Ships with 424 card tiers (Ironclad, Silent, Regent, Necrobinder, Defect, multiplayer) and 166 relic tiers.

Mobalytics doesn't rate everything: colorless and event cards, a new character such as the Fool, cards added by game updates. Those cards get an **estimated tier**, shown with a `~` and a grey ring (`~A`), worked out from the card's own game data by a model trained on the rated cards (see [Estimated tiers](#estimated-tiers)). It is a rough guide: on cards it has not seen it gets the exact tier about 1 time in 3 and is within one tier about 2 times in 3. A real Mobalytics tier always replaces the estimate as soon as the tier list has one. To turn estimates off, create an empty `no_estimates.txt` in `mods\StsTierOverlay\`.

Starter, token, status and curse cards get no estimate. When something with no tier at all is **offered** to you (for example an unrated relic), it gets a grey **?** badge, so you know the mod is working and there is simply no rating. While **browsing** (deck, piles, tooltips), those get no badge, so Strikes and Defends stay clean. Cards in your hand during combat never get a badge.

## Install

1. Download `StsTierOverlay-vX.Y.Z.zip` from [Releases](https://github.com/ilikehotandcold-ux/sts2-card-tier-overlay/releases/latest) and extract the whole zip.
2. Close the game and double-click **`Install.bat`**.
   - It looks for the game in your Steam libraries.
   - If it can't find it, it asks you to drag in the folder that contains `SlayTheSpire2.exe`.
   - It also finds the game if you extract the zip inside or next to the game folder.
3. Start the game as usual: Steam, `SlayTheSpire2.exe` or your own `.bat`. If it asks whether to load mods, say yes.

To remove it: **`Uninstall.bat`**, or disable it in the game's *Mods* menu.

Manual install: copy the `StsTierOverlay` folder from the zip into `Slay the Spire 2\mods\`.

## How it works

It is a regular mod for the game's built-in mod loader (`mods/<id>/mod_manifest.json` + DLL). It does not matter how the game is launched: `SlayTheSpire2.exe` loads it itself.

- **Finding cards and relics:** every card node (`NCard`) and relic node (`NRelic`) that enters the scene is checked. If one of its parents has a type name containing one of the `_screens` patterns from `data/tiers.json`, it gets a badge: `cards` and `relics` are offer screens (unrated → "?"), `cardsBrowse` are screens where you look at cards you have (rated only). When a screen reuses a card node for another card (scrolling the deck, paging the inspect screen), the badge is refreshed. Relic rewards and Ancient/event options are recognised by their button types. Badges are removed when the node leaves the screen; the game recycles nodes, so badges never reach your hand.
- **Tooltips:** a Harmony postfix on the game's tooltip builder (`NHoverTipSet.Init`) adds the badge to every relic tooltip.
- **Matching names:** the game's class name (`PommelStrike`, `ChosenCheese`) is compared with the Mobalytics name (`pommel-strike`, `the-chosen-cheese`), ignoring case, dashes and a leading "the". Works with the game in any language.
- **Estimates:** for an unrated card, the mod reads the card's data from the game (the same way as the [training tool](#estimated-tiers)) and applies the model in `data/tier-model.json`. Once the game has loaded its cards, it works out every estimate a few milliseconds per frame, so badges appear instantly later and `status.txt` lists them all.

### Built to survive game updates

| If after an update… | What happens | How to fix it |
|---|---|---|
| Mobalytics changes a tier list | nothing breaks | maintainer runs the monthly update; players get it at next start |
| new cards are added | they get an estimated tier (`~B`) until the tier list includes them | same as above |
| new relics are added | they get a "?" until the tier list includes them | same as above |
| the game changes how cards are coded | estimates may get worse, or a card gets "?" instead | maintainer retrains the model (`tools/tier-model.ps1`); distributed automatically |
| the game renames a screen | that screen shows no badges | change `_screens` in `data/tiers.json`; it is distributed automatically, no rebuild |
| the save system changes | the profile patch fails and the game falls back to its normal behaviour (`modded` profile) | rebuild |

- No hooks into specific screen methods. The only Harmony patches are the tooltip one and the profile ones, each applied separately: if one fails it is logged in `status.txt` and everything else keeps working.
- Tier data is fetched from this repo at every game start (see below), so most fixes are a data change, not a new release.
- Game methods whose signature changes between versions are called by name (e.g. `CardModel.UpgradeInternal`, which gained a parameter in v0.114.0), so one DLL works on old and new game versions. Tested on v0.113.0 and v0.114.0.
- It writes a health report to `mods\StsTierOverlay\status.txt`: where the data came from, which components are OK or failed, which tier list names do not exist in your game version, and the estimated tier of every unrated card.

### Your progress

When mods are loaded, the game switches to a separate, empty `modded/` profile (no timeline, no unlocks). This mod declares `"affects_gameplay": false` and, **only if every loaded mod does the same**, keeps your normal profile. If you load any mod that changes gameplay, the original behaviour is kept.

## How tier updates reach players

```
 Mobalytics pages ──(maintainer, ~1x/month)──▶ data/tiers.json on GitHub ──(automatic)──▶ every player's game
```

**Players do nothing.** Every time the game starts, the mod downloads [`data/tiers.json`](data/tiers.json) and [`data/tier-model.json`](data/tier-model.json) from this repo (`raw.githubusercontent.com`, 8 s timeout) and uses each if its `_updated` date is at least as new as the copy it already has. Offline, it keeps using the last saved copy, or the data built into the DLL. A model made for a different version of the mod's card reader (`featureVersion`) is ignored.

**The maintainer updates the repo by hand.** Mobalytics is behind Cloudflare bot protection, so it cannot be read by a bot, a GitHub Action or a scheduled script. Someone has to open the pages in a normal browser. It takes a couple of minutes, roughly once a month.

## Updating the tier lists (maintainer)

A [GitHub Action](.github/workflows/monthly-reminder.yml) opens a **"Monthly check: Mobalytics tier list"** issue on the 1st of each month, so you get a notification. It never contacts Mobalytics. You can also run it by hand from the *Actions* tab.

1. **Open** the [card tier list](https://mobalytics.gg/slay-the-spire-2/tier-lists/cards) and wait for it to load.
2. **Extract.** Run [`tools/extract-tiers.js`](tools/extract-tiers.js) on the page, either way:
   - **Bookmark (recommended):** once, create a bookmark whose URL is the contents of [`tools/bookmarklet.txt`](tools/bookmarklet.txt). Then just click it on the page.
   - **Console:** press F12, open *Console*, paste the whole file and press Enter.

   It saves `sts2-cards-YYYY-MM-DD.json` to your Downloads folder.
3. **Repeat on the [relic tier list](https://mobalytics.gg/slay-the-spire-2/tier-lists/relics).** Same bookmark; it saves `sts2-relics-YYYY-MM-DD.json`. You can skip a page you know didn't change.
4. **Publish.** In the repo folder, run:

   ```powershell
   .\tools\publish-tiers.ps1
   ```

   It takes the newest `sts2-cards*.json` and `sts2-relics*.json` from Downloads, checks them, and shows what changed:

   ```
   CARDS from sts2-cards-2026-12-01.json: 424 -> 425
     Added (1):
       + new-card  [Ironclad/A]
     Moved (1):
       ~ offering  Ironclad/S -> Ironclad/B

   RELICS from sts2-relics-2026-12-01.json: 166 -> 166
     No changes.
   ```

   Confirm with `y` and it writes `data/tiers.json` (keeping the repo's `_screens`), retrains the estimate model on the new tiers (`data/tier-model.json`, needs the game installed, about two minutes), commits both and pushes. If nothing changed, it says so and does nothing. Options: `-Path <files>`, `-Yes` (no prompt), `-NoPush`, `-GameDir <folder>`, `-SkipModel` (tiers only; the old model keeps working).
5. **Close the reminder issue.** Every player gets the new tiers the next time they start the game.

No new release or reinstall is needed for tier changes. A new release is only needed when the mod's code changes.

### `data/tiers.json` format

```json
{
  "_updated": "2026-11-11",
  "_sources": { "cards": "https://mobalytics.gg/…/cards", "relics": "https://mobalytics.gg/…/relics" },
  "_screens": {
    "cards":       ["CardReward", "ChooseACard", "ChooseABundle", "SimpleCardSelect", "Merchant"],
    "cardsBrowse": ["DeckView", "CardPileScreen", "InspectCard", "CardGridSelection", "…", "HoverTipSet"],
    "relics":      ["TreasureRoomRelic", "ChooseARelic", "Merchant"]
  },
  "cards":  { "Ironclad": { "S": ["offering", "dominate"], "A": ["feed"] } },
  "relics": { "S": ["pocketwatch"], "A": ["kunai"] }
}
```

- Names are Mobalytics slugs (lowercase, dashes). Inside `cards` and `relics`, any grouping works: every list under an `S`/`A`/`B`/`C`/`D` key is read.
- `_screens` lists type-name fragments of the screens that show badges: `cards`/`relics` for offers, `cardsBrowse` for screens where you look at your own cards. A pattern also matches screens derived from a matching class (e.g. `CardGridSelection` covers every card grid selection screen). If a game update renames a screen, fix it here; no rebuild is needed.
- To use your own tiers on one PC only, edit `mods\StsTierOverlay\tiers.txt` there and create an empty `no_update.txt` in the same folder so GitHub does not overwrite it.

## Building

Requirements: .NET SDK 8 or newer and the game installed. The .NET 9 SDK is not needed: the mod is compiled against the runtime assemblies that ship with the game.

```powershell
.\build.ps1                                   # finds the game via Steam or asks for it
.\build.ps1 -GameDir "C:\Games\Slay the Spire 2"
```

It produces `out/StsTierOverlay-vX.Y.Z.zip`, ready to share, and refreshes `tools/bookmarklet.txt`. To publish a code release: `gh release create vX.Y.Z out/StsTierOverlay-vX.Y.Z.zip`.

Layout:

```
src/        mod code: TierOverlay.cs (startup, sync, watcher, estimates), TierData.cs, Badges.cs,
            TooltipPatch.cs, ProfilePatches.cs
            CardFeatures.cs + TierEstimator.cs: card reader and model, shared with tools/TierModel
            CardRoles.cs + DeckSynergy.cs: per-card synergy roles and deck-aware adjustment, shared with tools/TierModel
data/       tiers.json: card + relic tier lists and screen patterns (what the mod downloads)
            tier-model.json: estimate model, generated by tools/tier-model.ps1 (also downloaded)
installer/  Install.bat, Uninstall.bat, install.ps1, README.txt (zip contents)
tools/      extract-tiers.js + bookmarklet.txt: read the Mobalytics pages
            publish-tiers.ps1: diff, commit and push new tier lists (and retrain the model)
            TierModel/ + tier-model.ps1: trains and tests the estimate model (see below)
.github/    monthly reminder workflow
```

## Estimated tiers

The mod estimates tiers for cards Mobalytics has not rated (colorless and event cards, new cards, a new character such as the Fool) from the game's own card data. The model is trained offline by `tools/TierModel` and shipped as `data/tier-model.json`:

```powershell
.\tools\tier-model.ps1                                   # finds the game via Steam or asks for it
.\tools\tier-model.ps1 -GameDir "C:\Games\Slay the Spire 2"
```

It takes about two minutes (the game can stay open) and writes:

- `data/tier-model.json`: the model the mod uses (feature names, scaling, weights, thresholds, tier cut points). Commit and push it to send it to every player; `publish-tiers.ps1` does this for you.
- `out/tier-model/report.md`: accuracy of every model tried, confusion matrix, biggest misses, what a linear model learned, and the estimated tier of every unrated card that can be offered, with the most similar rated cards next to it.
- `out/tier-model/predictions.csv`, `features.csv`: the same estimates, and every card's features, for spreadsheets.

How it works:

- **Cards:** the tool loads `sts2.dll` from the game folder and registers the game's models outside the game, the way the game's own tests do. Then it reads each card: cost, type, rarity, target, keywords and tags, its values (damage, block, draw, energy, powers), and what the upgrade changes. It also reads which game commands the card's effect calls and which powers it applies. For each power it reads the game hooks the power reacts to and the commands those hooks call. This card reader (`src/CardFeatures.cs`) is the same code the mod runs in the game. For comparison only, the tool also tries the English description from the game's data pack (`SlayTheSpire2.pck`).
- **Learning:** training uses the rated cards in `data/tiers.json`, without starter cards. It compares ridge regression, ordinal logistic regression and nearest neighbours, with and without description words, against two baselines: always the most common tier, and the average tier for the card's rarity. Predicted scores are turned into tiers so the predicted S/A/B/C/D mix matches the training mix. The model shipped to the mod is the best one the mod can run (ridge or ordinal, no description words).
- **Tests:** "random" is 10-fold cross-validation repeated 3 times, like a new card for a character that already has ratings. "New character" trains on every character but one and predicts the one left out, like the Fool.
- **Check:** after writing `data/tier-model.json`, the tool loads it back with the mod's own code (`src/TierEstimator.cs`) and checks that every card gets the same tier as the trained model. It fails if any card differs.

Results (game v0.114.0, tiers of 2026-11-11, 424 rated cards; the same on v0.113.0, whose rated cards are identical):

| Model | Random: exact | ±1 tier | Avg tiers off | New character: exact | ±1 tier | Avg tiers off |
|---|---|---|---|---|---|---|
| Always the most common tier (C) | 29 % | 54 % | 1.42 | 29 % | 55 % | 1.41 |
| Ordinal regression, no text (used by the mod) | 31 % | 67 % | 1.16 | 34 % | 71 % | 1.08 |
| Ridge regression, with text | 32 % | 68 % | 1.16 | 34 % | 69 % | 1.10 |

The model separates good cards from bad ones better than chance: 68 % of the cards it puts in S are really S or A, against 46 % of all rated cards. It is far from reliable on a single card, though. Most big misses are engine and build-around cards whose value depends on the deck (Reaper Form, Well-Laid Plans, Noxious Fumes, Defragment, Battle Trance) or strong-looking rares that the tier list puts low (Mangle, Tank, One-Two Punch). Description words do not help a model this small: 424 examples are too few to learn their meaning. A new character is predicted about as well as a known one, so the Fool's cards should land in the same accuracy range. That is why the badge is marked as an estimate.

## Deck-aware tiers

On offer screens during a run (card rewards, shops, "choose a card"), the mod adjusts each offered card's tier for your current deck, relics, energy curve and act. The main disc always keeps the base Mobalytics (or estimated) tier; when the adjusted letter differs, a small chip appears under it (`▲A` or `▼C`) in the adjusted tier's color. Hovering an offered card also adds a short tooltip box explaining *why* it shifted (e.g. `+ deck has Poison (4 + SneckoSkull)`, `+ deck has no area damage`). On card reward screens, if your deck is already large and every offered card scores poorly, a subtle `Skip?` pill appears on the skip button.

To turn deck-aware tiers off, create an empty `no_deck_aware.txt` in `mods\StsTierOverlay\`.

### How it works

- **Card & relic roles (`src/CardRoles.cs`):** reads each card's and relic's IL, applied powers (and the game hooks those powers react to), commands, hover tips, keywords and tags to find what it *gives* (e.g. Poison, orbs, exhaust, Shivs, Vulnerable, stars, energy) and what it *wants* (payoffs that read or react to those resources). Results are cached per class (~1 ms per card) and warmed a few milliseconds per frame once a run starts, so offer screens never stall.
- **Deck synergy (`src/DeckSynergy.cs`):** compares the offered card against your current deck and relics, measured relative to an "average deck" for your character (starter deck + starter relics + 10 average pool cards):
  - **Payoff:** rises when your deck and relics supply more of what the card wants than average, and drops when support is missing (penalties ramp in gradually after the first few floors so early build-arounds are not punished too hard).
  - **Enabler:** rises when the card supplies a non-generic synergy resource that payoffs in your deck or relics want, weighted by how scarce it is.
  - **Area damage (AoE):** rises when your deck has no AoE yet.
  - **Deck balance & energy curve:** nudges block/attack cards when your deck is short on either, and penalises high-cost cards (while boosting 0-cost and energy cards) when your deck's average cost is already heavy for your max energy.
  - **Act pacing:** favours immediate attack damage early in Act 1, and defense, draw and powers in later acts.
- The total shift is clamped to ±1.5 tiers and added to the base tier (or continuous estimate score) before rounding.

### Check against real picks

`tools/TierModel` includes two commands for inspecting roles and validating the adjustment against real `.run` history files:

```powershell
dotnet build tools/TierModel -c Release -p:GameDir="C:\path\to\Slay the Spire 2"
dotnet tools/TierModel/bin/Release/net8.0/TierModel.dll "C:\path\to\Slay the Spire 2" --roles --out out/tier-model
dotnet tools/TierModel/bin/Release/net8.0/TierModel.dll "C:\path\to\Slay the Spire 2" --history "$env:APPDATA\SlayTheSpire2\steam" --out out/tier-model
```

- `--roles` writes `out/tier-model/roles.md` with every card's extracted `gives`, `wants` and `soft` keys.
- `--history <dir>` replays standard `.run` files (deck, relics and act), compares the tier list alone against the tier list + deck adjustment on card rewards with one pick taken, checks the skip hint on skipped rewards, fits weights with 5-fold cross-validation, and writes `out/tier-model/deck-check.md`.

Results on 81 runs (1,539 card rewards taken; 1,757 total including skips; shops excluded):

| Score | Top pick | Log loss | Top pick (cross-validated) | Log loss (cross-validated) |
|---|---|---|---|---|
| Random pick | 33.1 % | 1.106 | | |
| Tier list only | 41.2 % | 1.090 | | |
| Tier list + deck (default weights) | 43.7 % | 1.082 | | |
| Tier list + deck (fitted weights) | 43.3 % | 1.079 | 43.7 % | 1.080 |

On winning runs only (532 picks): tier list alone 46.1 % top pick / 1.052 log loss; with deck adjustment **50.0 % / 1.032**.
Skip hint: base skip rate 12.4 % (218/1,757); when the hint fires (37 rewards), the player actually skipped 21.6 % of the time.

## Credits

- Made with [Claude Code](https://claude.com/claude-code) using **Claude Opus 5.5 (high effort)**.
- Tier lists: [Mobalytics](https://mobalytics.gg/slay-the-spire-2/tier-lists/cards). This project is not affiliated with Mobalytics or Mega Crit.
- Code under the [MIT](LICENSE) license.
