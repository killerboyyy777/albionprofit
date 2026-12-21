# Sourced constants and model assumptions

Official wiki: <https://wiki.albiononline.com>. Values below were checked on 2026-12-21 unless marked as an estimate or an explicit in-game validation item. Where a prior implementation used a different number, the sourced value wins and a regression test locks it.

## Island farming (source: [Crops](https://wiki.albiononline.com/wiki/Crops), [Island Farms](https://wiki.albiononline.com/wiki/Farming), [Plants](https://wiki.albiononline.com/wiki/Plants))

| Constant | Value | Source / note |
|---|---|---|
| Plants per farm plot | 9 | Crops wiki: "A Farm accommodates nine plants" |
| Crop grow time | 22 h, unchanged by Premium | Crops wiki |
| Produce per plant | 3–6, average 4.5 | Crops wiki harvest range; Premium doubles it |
| Premium crop yield | ×2 (toggle, default off) | Crops wiki; the prose says 2, kept configurable because the in-game display is unverified |
| Earthworm byproduct | 10% per planted seed, item `T1_WORM`, default price 400 silver | Egg/worm drop from crop harvests; price configurable (Europe market) |
| Focus per plant at spec 0 / 100 | 1000 / 125 | Crops wiki focus-efficiency endpoints; linear interpolation is an **estimate** |
| Seed return, expected count | `min(1,p) + max(0,p-1)` | Crops wiki percentage semantics |
| Watered seed return by tier (T1..T8) | 200%, 167%, 140%, 127%, 120%, 113%, 109%, 107% | Crops wiki seed table |
| Unwatered seed return by tier | 0%, 33%, 60%, 73%, 80%, 87%, 91%, 93% | Crops wiki seed table |
| Crop watered bonus | +200%, +134%, +80%, +53%, +40%, +27%, +18%, +13% | Watered minus base; applied to seed return only |
| Spec effect on produce | none | Spec reduces watering focus only |
| Regional crop bonus | +10%, Lymhurst or Brecilien | Crops/Plants wiki (Brecilien bonus is crops only, not herbs) |
| Herb bonuses | per-herb city list; some herbs have two cities | Crops/Plants wiki — modelled as a list |
| Animal eggs/milk | 9 per 22 h cycle; +10% in matching city | Island Farms wiki |
| Animal butcher meat | 18 per animal | Island Farms wiki |
| Animal offspring | wiki TOTAL column, not base + daily | Island Farms wiki |
| Animal growth with Premium | 44 h → 22 h; pasture cycles/day ×2 | Island Farms wiki |
| Island city default | buy and sell both default to the island's city | Island accessibility |

## Crafting and cooking (source: [Crafting](https://wiki.albiononline.com/wiki/Crafting), [Cooking](https://wiki.albiononline.com/wiki/Cooking), [Refining](https://wiki.albiononline.com/wiki/Refining))

| Constant | Value | Source / note |
|---|---|---|
| Station fee | item value × 0.1125 × items crafted, rounded once | Crafting wiki; T1/T2 exempt |
| Batch sizes | potions 5, food 10 | Cooking recipe metadata |
| Focus base: capes / bags | 370 / 340 | Crafting wiki |
| Focus efficiency cap | 40,000 gear/refining, 55,000 potions/food | Crafting wiki |
| RRR | `PB / (100 + PB)`; applies to refined materials **and all returnable cooking inputs** | Crafting wiki; `maxreturnamount = 0` honoured |
| Specialty city: food / potions | Caerleon / Brecilien (+15) | Cooking wiki |
| Refining +40 city mapping | planks Fort Sterling, cloth Lymhurst, stone Bridgewatch, leather Martlock, metal bar Thetford | Refining wiki; refined resources carry no city, so map the family to its raw city |
| Hideout bonus | general PL and specialized quality are separate | Crafting wiki |
| Setup fee | price × (1 − tax) × (1 − setup) | Market model |
| Fee rounding | ceil once per order | Market model |
| T8 healing/energy potion batches | batch 10 | Cooking recipe metadata |
| Missing `iv` for 44 cooking items | backfill from item values where available | ao-bin-dumps / journal dataset |

## Trading and channels

| Constant | Value | Source / note |
|---|---|---|
| Sales tax | 8% without Premium, 4% with Premium | Albion Online market rules |
| Setup fee | 2.5%, posted sell orders only | Market rules |
| Buy instant (fill ask) | lowest standing sell order | Order book model |
| Buy order (post bid) | highest standing buy order | Order book model |
| Sell instant (fill bid) | highest standing buy order | Order book model |
| Sell order (post ask) | lowest standing sell order | Order book model |
| Default gesture | Instant on both sides | User requirement |
| Black Market normal | BM-specific/wider cap instead of the global 1.4× | Validation item: BM tax 4/8% vs the 0% claim |
| Daily bonus | default 0 (featured items only), explicit 10/20 override | Activities window; 9:1 probability note |
| Exclude `.4` items | documented, quality `.4` supported | Market metadata |

## Journals and labourers (source: [Journals](https://wiki.albiononline.com/wiki/Journals), [Labourers](https://wiki.albiononline.com/wiki/Labourers))

| Constant | Value | Source / note |
|---|---|---|
| Full-journal sale | taxed 8%/4% + 2.5% when posted | Market rules |
| Empty journal cost | min(market price, NPC price) | Journals wiki |
| Labourer yield | `min(150%, 100% + 0.5% × (happiness − 100 × journalTier))` | Labourers wiki |
| Happiness | 100 × labourer tier + beds + tables + trophies | ao-bin-dumps furniture attributes |
| Job cycle | one job per 22 h, max ≈ 1.09 journals/day | Labourers wiki |
| Returned resources | T2 38 … T8 4.2, multiplied by yield | Labourers wiki |
| House capacity | T2 1, T3–T4 2, T5–T8 3; guild hall 7/10/15 | Labourers wiki |
| Fame per resource | T2 1.5, T3 7.5 | Labourers wiki |
| Silver upkeep | removed/relabelled — no source | Prior model invented 100 silver |

## Transport

| Constant | Value | Source / note |
|---|---|---|
| Item weight | `@weight` kg from item metadata, not 1 | ao-bin-dumps |
| Carry weight | base 50 kg + bag + mount; T3–T8 Ox 1503–3200, Mammoth 22521 | Mount metadata; a user-entered 400 is labelled as such |
| Exit price | `BuyPriceMax` when filling a buy order, `SellPriceMin` when posting | Same as FlipScanner |
| Tax | 8% / 4% with Premium; no free-form 0 | Market rules |
| RequiredWeight | quantity × weightPerUnit | Model |

## In-game validation list (AGENTS.md keeps the authoritative copy)

- Black Market sales tax (4/8% vs 0%) and the BM normal/cap.
- Station fee per batch and focus per batch (potions/food).
- T3 food exemption from the station fee.
- Refining +40 on the station display.
- Potion batch 10 and earthworm drop rate.
- Premium island doubling and Brecilien crop bonus.

Uncertain values stay as documented configurable assumptions; they are never silently substituted into profit figures.
