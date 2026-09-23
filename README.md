<h1 align="center">AutoTataru</h1>

<p align="center"><img src="https://ey4o.github.io/XIV-Plugins/assets/autotataru-icon.png" alt="AutoTataru icon" width="128" height="128"></p>

<p align="center"><strong>Market board automation — buy and sell. One-gil undercuts, handled with extreme prejudice</strong></p>

<p align="center">Let Tataru handle the gil. Undercut, reprice, restock and shop across worlds, all from your summoning bell. AutoTataru is a market board plugin that sells for your retainers and shops for your crafts, and it follows the price limits you set.</p>

> **Status:** In testing. There is no public build or installable download yet.

## Why AutoTataru

- **Stop reading the board by hand.** AutoTataru prices each item from recent sales, not just the cheapest listing.
- **Stop checking eight worlds for Yak Milk.** It scans your data center, plans the route and does the shopping.
- **Stop overpaying.** Every purchase has a price ceiling, a budget and a spend cap.

## Selling: your retainers, repriced in one pass

Open the summoning bell and press **Sell All**. AutoTataru visits each retainer, prices every listing and reprices anything that has been undercut.

- **Prices from real sales.** It uses the median of recent sales from Universalis, so one listing at 1 gil or at 9,999,999 gil can't move your price.
- **You set the lowest price.** Each item gets a minimum it will never sell below. You choose the undercut, either a flat amount or a percentage.
- **HQ and NQ priced separately.** It knows the difference, even when one of them has little sales history.
- **Works with AutoRetainer.** If AutoRetainer already runs your ventures, AutoTataru can reprice during the same retainer visit.
- **Add items from the right-click menu.** Right-click an item in your inventory to add it to the sell list.

## Buying: a shopping list that shops for you

Paste a crafting list. AutoTataru works out what you already have and buys only what you still need, at a fair price, on whichever world sells it cheapest.

- **Imports from Teamcraft.** Paste a Teamcraft list and AutoTataru picks out the raw materials. Each import becomes its own named group that you can switch on or off.
- **Buys across your data center.** It scans every world, shows you the route, and after you approve it, travels and buys. Travel uses Lifestream and vnavmesh.
- **Counts what you already own.** Bags, crystals, saddlebag and retainers all count, so it won't buy materials you already have.
- **Limits set for you.** AutoTataru suggests a price ceiling and budget from market history. You can type your own values to override them.
- **Checks NPC vendors.** If a vendor sells the item for less, the run won't pay more for it on the board.
- **Keep in stock.** Pick a quantity for the materials you always use, and each run tops you back up to that amount.

## You're always in control

- **One-click STOP.** The run halts immediately, from the header or with `/taru stop`.
- **Stops by itself when something looks wrong.** If a game window shows something it didn't expect, it halts instead of guessing.
- **Logs every decision.** Each sale and purchase records what it did and why: the median it used, the undercut it applied and the floor it respected.
- **Imports start switched off.** Items imported from Teamcraft can't be bought until they have limits.

## Installation after the first release

AutoTataru will be distributed through [Looneth's Dalamud repository](https://github.com/EY4O/XIV-Plugins). After a public build is announced:

1. Open Dalamud settings with `/xlsettings` in game.
2. Under **Experimental → Custom Plugin Repositories**, add this URL and save:

   ```text
   https://ey4o.github.io/XIV-Plugins/repo.json
   ```

3. Open `/xlplugins` and install AutoTataru from the plugin installer.

The feed is currently empty while AutoTataru is being tested. Adding it now will not provide an early build.

## Follow the project

- [AutoTataru plugin page](https://ey4o.github.io/XIV-Plugins/plugins/autotataru/) for status and feature information.
- [Looneth's plugin directory](https://ey4o.github.io/XIV-Plugins/) for repository instructions and future plugins.

Release notes and downloads will be added here when a public build is ready.

## Use and redistribution

AutoTataru is not licensed for reuse or redistribution at this stage. Please do not sell or redistribute AutoTataru or its project materials without permission from Looneth. Usage terms for a public build will be published with that release.
