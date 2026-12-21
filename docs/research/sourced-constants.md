# Sourced constants and model assumptions

Official wiki: <https://wiki.albiononline.com>. Values below were checked on 2026-12-21 unless marked as an estimate, an assumption, or an explicit in-game validation item. Where a prior implementation used a different number, the sourced value wins and a regression test locks it. Values in the assumptions section are configurable and are not treated as verified facts.

## Island farming (source: [Crops](https://wiki.albiononline.com/wiki/Crops), [Island Farms](https://wiki.albiononline.com/wiki/Farming), [Plants](https://wiki.albiononline.com/wiki/Plants))

| Constant | Value | Source / note |
|---|---|---|
| Plants per farm plot | 9 | Crops wiki: "A Farm accommodates nine plants" |
| Crop grow time | 22 h, unchanged by Premium | Crops wiki |
| Produce per plant | 3 to 6, average 4.5 | Crops wiki harvest range; Premium doubles it |
| Premium crop yield | ×2 (toggle, default off) | Crops wiki; the prose says 2, kept configurable because the in-game display is unverified |
| Earthworm byproduct | 10% per planted seed, item `T1_WORM`, default price 400 silver | Egg/worm drop from crop harvests; price configurable (Europe market) |
| Focus per plant at spec 0 / 100 | 1000 / 125 | Crops wiki focus-efficiency endpoints; linear interpolation is an estimate |
| Seed return, expected count | `min(1,p) + max(0,p-1)` | Crops wiki percentage semantics |
| Watered seed return by tier (T1..T8) | 200%, 167%, 140%, 127%, 120%, 113%, 109%, 107% | Crops wiki seed table |
| Unwatered seed return by tier | 0%, 33%, 60%, 73%, 80%, 87%, 91%, 93% | Crops wiki seed table |
| Crop watered bonus | +200%, +134%, +80%, +53%, +40%, +27%, +18%, +13% | Watered minus base; applied to seed return only |
| Spec effect on produce | none | Spec reduces watering focus only |
| Regional crop bonus | +10%, Lymhurst or Brecilien | Crops/Plants wiki (Brecilien bonus is crops only, not herbs) |
| Herb bonuses | per-herb city list; some herbs have two cities | Crops/Plants wiki. Modelled as a list |
| Animal eggs/milk | 9 per 22 h cycle; +10% in matching city | Island Farms wiki |
| Animal butcher meat | 18 per animal | Island Farms wiki |
| Animal offspring | wiki TOTAL column, not base + daily | Island Farms wiki |
| Livestock growth | Every farm animal T3 to T8 grows in 44 h, 22 h with Premium. Products accrue at 9 per 22 h, so a full cycle yields 18 before city bonus | Island Farms wiki |
| Mount growth | Horses and oxen scale by tier: T3 44 h, T4 92 h, T5 140 h, T6 188 h, T7 236 h, T8 284 h; Premium halves each | Island Farms wiki |
| Pasture cycle | One grown animal; products, offspring and meat are priced and sold separately. T3 chicken hand check: 7,000 grown animal plus 1.4 times 5,000 offspring minus 5,000 chick minus 400 feed equals 8,600 gross, or 7,480 net at 8% tax, down from the old 52,560 | Island Farms wiki |
| Island city default | buy and sell both default to the island's city | Island accessibility |

## Crafting and cooking (source: [Crafting](https://wiki.albiononline.com/wiki/Crafting), [Crafting Focus](https://wiki.albiononline.com/wiki/Crafting_Focus), [Cooking](https://wiki.albiononline.com/wiki/Cooking), [Refining](https://wiki.albiononline.com/wiki/Refining))

| Constant | Value | Source / note |
|---|---|---|
| Station fee | item value × 0.1125 × fee per 100 nutrition / 100 × batch, rounded up once per order | Statistics Analysis `CraftingController.GetCraftingTax`: weapons and consumables use `itemQuantity × (foodValue / 44.44 / 100) × (itemValue × 5)` and `5 / 44.44 ≈ 0.1125`; T1/T2 exempt in code |
| Batch sizes | potions 5, food 10 | Cooking recipe metadata |
| Focus base: capes / bags | 370 / 340 | Crafting wiki |
| Focus efficiency cap | 40,000 gear/refining, 55,000 potions/food | Crafting wiki |
| Premium focus income | 10,000 focus per 24 h, 30,000 point cap | Crafting Focus wiki |
| RRR | `PB / (100 + PB)`; applies to refined materials and all returnable cooking inputs | Crafting wiki; `maxreturnamount = 0` honoured |
| Specialty city: food / potions | Caerleon / Brecilien (+15) | Cooking wiki |
| Refining +40 city mapping | planks Fort Sterling, cloth Lymhurst, stone Bridgewatch, leather Martlock, metal bar Thetford | Refining wiki; refined resources carry no city, so map the family to its raw city |
| Hideout bonus | general PL and specialized quality are separate | Crafting wiki |
| Setup fee | Additive on gross: ceil(price times 2.5%). For 100,000, tax is 4,000 and setup is 2,500, so net is 93,500. This supersedes the earlier multiplicative model | Marketplace wiki example |
| Fee rounding | ceil once per order | Market model |
| T8 healing/energy potion batches | batch 10 | Cooking recipe metadata |
| Missing `iv` for 44 cooking items | backfill from item values where available | ao-bin-dumps / journal dataset |

## Trading and channels

Every module resolves its sales tax through TaxResolver.RateFor. The account rate is authoritative and is clamped into the legal 4% to 8% band. Premium caps the resolved rate at 4% instead of adding a separate discount. A missing or zero rate falls back to the standard 8%. An explicit override in the Black Market scanner bypasses the resolver.

| Constant | Value | Source / note |
|---|---|---|
| Sales tax | 8% standard, 4% with Premium. The account rate is authoritative, clamped into the 4% to 8% band and capped at 4% under Premium | Albion Online market rules; TaxResolver.RateFor |
| Setup fee | 2.5% on each posted leg, buy or sell (wiki: "Create a Buy Order | 2.5%"); each leg rounds up once on its own gross | Market rules |
| Buy instant (fill ask) | lowest standing sell order | Order book model |
| Buy order (post bid) | highest standing buy order | Order book model |
| Sell instant (fill bid) | highest standing buy order | Order book model |
| Sell order (post ask) | lowest standing sell order | Order book model |
| Default gesture | Instant on both sides | User requirement |
| Black Market bids | Capped at floor(normal times 2) when read in PriceCleaner.BlackMarket, MarketStore and BlackMarketScanner, not the 1.4x CityAsk cap | Validation item: BM tax uses the resolved account rate, capped at 4% under Premium, versus the 0% claim |
| Below-floor asks | An ask below 0.5 times the normal is returned as missing (value 0) with a suspicious diagnostic, so no calculator prices an item as nearly free | Price cleaning model |
| Daily bonus | default 0 (featured items only), explicit 10/20 override | Activities window; 9:1 probability note |
| Exclude `.4` items | documented, quality `.4` supported | Market metadata |

## Assumptions pending verification

These values are configurable in code and are not confirmed by an official source. They are recorded here so a reader can tell an assumption from a sourced constant.

| Constant | Value used | Why it is an assumption |
|---|---|---|
| Royal-city production base | 18 | Used as the `PB` base and replaced by the hideout bonus; no official value found |
| Focus contribution | 59 | Added to `PB` when focus is on; not published as a fixed bonus |
| Crystal focus multiplier | 252.15 | Used by `CraftingCalculator.FocusMultiplier` for `_CRYSTAL` items; item-specific and unsourced |
| `QualityValue` spec shift | up to 0.25 at 10,000 spec points | Linear shift toward higher qualities; the rate is a model choice |
| Flip maximum price age | 2 h | Default in `FlipModels.MaxPriceAge`; no official freshness rule |
| AODP rate limits | 100 requests/min and 300 requests/5 min, URL cap 4096 | Known only from AODP client-side JavaScript; no official API documentation |
| Excellent quality chance | 1% in code, 1.1% on the wiki | Code uses 0.01; the Crafting wiki lists 1.1%. Kept configurable until checked in game |

## Journals and labourers (source: [Journals](https://wiki.albiononline.com/wiki/Journals), [Labourers](https://wiki.albiononline.com/wiki/Labourers))

| Constant | Value | Source / note |
|---|---|---|
| Full-journal sale | taxed at the resolved rate, capped at 4% under Premium, plus 2.5% when posted | Market rules; TaxResolver.RateFor |
| Empty journal cost | min(market price, NPC price) | Journals wiki |
| Labourer yield | `min(150%, 100% + 0.5% × (happiness − 100 × journalTier))` | Labourers wiki |
| Happiness | 100 × labourer tier + beds + tables + trophies | ao-bin-dumps furniture attributes |
| Job cycle | one job per 22 h, max ≈ 1.09 journals/day | Labourers wiki |
| Returned resources | T2 38 … T8 4.2, multiplied by yield | Labourers wiki |
| House capacity | T2 1, T3 to T4 2, T5 to T8 3; guild hall 7/10/15 | Labourers wiki |
| Fame per resource | T2 1.5, T3 7.5 | Labourers wiki |
| Silver upkeep | removed/relabelled. No source | Prior model invented 100 silver |

## Transport

| Constant | Value | Source / note |
|---|---|---|
| Item weight | `@weight` kg from item metadata, not 1 | ao-bin-dumps |
| Carry weight | base 50 kg + bag + mount; T3 to T8 Ox 1503 to 3200, Mammoth 22521 | Mount metadata; a user-entered 400 is labelled as such |
| Exit price | `BuyPriceMax` when filling a buy order, `SellPriceMin` when posting | Same as FlipScanner |
| Tax | account rate clamped into the 4% to 8% band and capped at 4% with Premium; no free-form 0 | Market rules; TaxResolver.RateFor |
| RequiredWeight | quantity × weightPerUnit | Model |

## In-game validation list (AGENTS.md keeps the authoritative copy)

- Black Market sales tax (4/8% vs 0%) and the BM normal/cap.
- Station fee per batch and focus per batch (potions/food).
- T3 food exemption from the station fee.
- Refining +40 on the station display.
- Potion batch 10 and earthworm drop rate.
- Premium island doubling and Brecilien crop bonus.
- Daily bonus reset at 10:00 UTC and the nine-days-in-ten (9:1) frequency of the 10% day; the 20% day is an explicit override.

Uncertain values stay as documented configurable assumptions; they are never silently substituted into profit figures.
