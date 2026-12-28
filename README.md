<h1 align="center">AutoTataru</h1>

<p align="center"><img src="https://xiv.eternalpose.io/assets/autotataru-icon.png" alt="AutoTataru icon" width="128" height="128"></p>

<p align="center"><strong>Market board automation — buy and sell. One-gil undercuts, handled with extreme prejudice</strong></p>

## Why AutoTataru

Let Tataru handle the gil. Undercut, reprice, restock and shop across worlds, all from your summoning bell.
AutoTataru is a Dalamud plugin for FINAL FANTASY XIV. It sells for your retainers, shops for your crafts, and
follows the price limits you set.

> **Status:** testing release (0.9). It works on any world and data centre of the global client. Buying
> currently needs the English game client; other client languages are not tested yet.

- **Stop reading the board by hand.** Each item is priced from recent sales, not just the cheapest listing.
- **Stop checking eight worlds for Yak Milk.** It scans your data centre, plans the route and does the
  shopping.
- **Stop overpaying.** Every run has a gil budget, and new entries get a price ceiling and a budget of their own.

## Selling: your retainers, repriced in one pass

Open the summoning bell and press **Sell All**. AutoTataru visits each retainer in turn, lists what your Sell
List says to sell, and reprices anything that has been undercut.

- **Prices from the board itself.** For each item it opens the game's own price comparison and reads the live
  listings and recent sales. Universalis history backs it up when the game shows too few sales.
- **Hard to fool.** It works from the median of recent sales. Asks far below that are treated as bait and
  ignored, and a price never goes further above the median than you allow.
- **Never below the floor.** Every item has a minimum it will never sell below. Leave it empty and each run
  works it out: 20% under what the item has been selling for, and never less than an NPC would pay you. Type
  your own for anything with a fixed lowest price. The undercut is yours too: a flat amount (one gil by default)
  or a percentage, globally or per item.
- **Your own listings are safe.** It won't undercut your other retainers, and it only reprices when the change
  is big enough and the listing has had time to sell.
- **Per-item control:** HQ, NQ or either; stack size; how many listings at once across all retainers; units
  to keep back; and a maximum price.
- **HQ and NQ priced separately.** An NQ item with no NQ sales takes its reference from HQ sales. HQ is never
  priced from NQ.
- **Works with AutoRetainer.** It can sell during AutoRetainer's retainer visits, or repeat Sell All on a timer.
- **Easy to add items.** Right-click an item in your inventory, or use the hover hotkey. Items it finds already
  listed on a retainer are added switched off, for you to review.

## Buying: a shopping list that shops for you

Paste a crafting list. AutoTataru works out what you already have, and buys only what you still need, at a
fair price, on whichever world sells it cheapest.

- **Imports from Teamcraft.** Paste a Teamcraft list, and AutoTataru picks out the raw materials. Each import
  becomes its own named group, which you can switch on or off, or re-import to update.
- **Counts what you already own:** bags, Armoury Chest, crystals and saddlebag, plus retainers as of your last visit.
- **Limits set for you.** Each entry's price ceiling comes from the median of recent sales on your data centre,
  plus a margin you choose. Its budget covers the units still wanted. Type your own values to override them.
- **Buy once, or keep in stock.** Buy a set amount, or pick a stock level and each run tops you back up.
- **Shop, then approve.** It asks Universalis where each entry is cheapest and shows the route, skipping
  worlds that don't save enough to be worth the trip. It says what finishing the whole list would cost and
  proposes a run budget with some headroom. Change the figure if you like; nothing moves until you approve
  it. The figure is for that one run: one stack that completes an order may go past it, once (you can turn that
  off), and teleport fees are not part of it.
- **Travels for you.** It leaves from a market city (teleporting there with the game's own teleport if
  needed), visits each world with Lifestream, walks to the board with vnavmesh, and can return you home.
- **Checks NPC vendors.** The Buy List shows which NPCs sell an item and where. If a reachable NPC charges
  less, the run won't pay more on the board unless you allow it.
- **Shops for tomestones, scrips and other currencies too.** Pick the exchange, approve what the list costs in
  each currency, and it teleports to the NPC, walks up and buys. This part is new and still being tested.
- **Buys through the game's own board.** It searches, checks that the listing is still exactly what it
  planned, and confirms only a purchase that states the expected item, quantity and price.

## You're always in control

- **Nothing runs until you turn it on.** Selling and buying both start switched off.
- **One-click STOP.** A run halts at once, from any AutoTataru window, with a hotkey, or with `/taru stop`.
- **Stops by itself when something looks wrong.** If a game window shows something unexpected, it halts
  rather than guessing.
- **Spend caps:** a maximum per run, plus a price ceiling and a budget per item. The run budget always applies; if
  you choose your own limits for an item, a limit left empty means none for that item.
- **Never "no limit" by accident.** New and imported entries get automatic limits. An item with too few
  recent sales gets none, so it isn't bought until you set a limit yourself (or an NPC's price caps it).
- **Tells you where a run stopped.** After a halt it lists what was already bought, and warns you about any purchase
  it could not verify.
- **Logs every decision.** The Decision Log records what was done and why: the median it used, the undercut
  it applied, and the limit that stopped a purchase.
- **Paced like a person.** Every action waits a minimum interval, which you can set.

## See everything at a glance

- **Retainers:** each retainer's gil, market slots and listings, and how every listing compares with the
  cheapest competitor.
- **Sale History:** your sales, from sale notices and each retainer's own sale list, with totals per item.
  You choose how many days to keep.
- **Inventory, Sell List and Buy List** tabs, and a **welcome guide** in Tataru's own words with a
  getting-started checklist and pricing presets.
- **Your look:** a dark theme with a gil gold accent that marks each screen's main button, red for STOP, and
  coloured status labels. Pick another accent, or switch back to Dalamud's own styling, in Settings.

## Installation

1. In game, open Dalamud settings with `/xlsettings`.
2. Under **Experimental → Custom Plugin Repositories**, add this URL and save:

   ```text
   https://xiv.eternalpose.io/repo.json
   ```

3. Open `/xlplugins`, then find and install **AutoTataru**. The welcome guide opens the first time you log in.

**Required for buying on other worlds:** [Lifestream](https://github.com/NightmareXIV/Lifestream) and
[vnavmesh](https://github.com/awgil/ffxiv_navmesh). Selling, and buying on the world you're on, need neither.
[AutoRetainer](https://github.com/PunishXIV/AutoRetainer) is optional. If one is missing, **Settings > Plugins > Get it**
opens the right Dalamud windows for installing it.

## Commands

| Command | What it does |
| --- | --- |
| `/taru` | Open the main window |
| `/taru config` | Open settings |
| `/taru welcome` | Open the welcome guide |
| `/taru sell` | Sell on the retainer whose market is open |
| `/taru sellall` | Sell All across your retainers |
| `/taru shop` | Scan prices and show the route and its budget for your approval |
| `/taru buy` | Buy the Buy List now on this world, with your saved run budget. It walks to the market board if it is not open |
| `/taru add` | Add the item you last hovered to the Sell List |
| `/taru price <itemId> [hq]` | Price suggestion for a Sell List entry |
| `/taru stop` | Halt everything immediately |
| `/taru resume` | Clear a halt |

## Reporting a problem

Open an issue on this repository. Include what you expected and what happened. Attach the lines around the
problem from `/xllog`, or copy them from the **Decision Log** tab, which says why each step was taken.

## Please read before using

Third-party tools are against the FINAL FANTASY XIV Terms of Service. Automating the market board carries a
real risk to your account, and you use AutoTataru at your own risk. AutoTataru is not affiliated with or
endorsed by Square Enix.

AutoTataru was written from scratch. Market data comes from [Universalis](https://universalis.app). World
travel, movement and retainer turns are requested from Lifestream, vnavmesh and AutoRetainer through their
public IPC; none of their code is included. The way retainer dialogue is advanced follows the approach used in
[ECommons](https://github.com/NightmareXIV/ECommons) (MIT), reimplemented here.

## Licence

Copyright (C) 2026 Looneth

This program is free software: you can redistribute it and/or modify it under the terms of the GNU Affero
General Public License as published by the Free Software Foundation, either version 3 of the License, or (at
your option) any later version. It is distributed in the hope that it will be useful, but WITHOUT ANY
WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
[LICENSE](LICENSE) file for details.
