using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Network.Structures;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Game;

public sealed unsafe class BuyingGame : IDisposable
{
    private readonly Plugin plugin;
    private bool closeSent;

    // InfoProxyItemSearch.WaitingForListings is unreliable in both directions (D-053, same cause as D-031): it stays
    // set after an unrelated search such as a selling comparison, and can clear before rows arrive. Dalamud's own
    // OfferingsReceived event for the item we asked for is the corroboration we trust instead.
    private readonly ConcurrentQueue<(uint Item, DateTimeOffset At, int Rows)> offerings = new();
    private uint requestedItem;
    private DateTimeOffset requestedAt;
    private DateTimeOffset? answeredAt;
    private int answeredRows;
    private int stableCount = -1;
    private DateTimeOffset stableSince;
    private bool fallbackNoted;

    public BuyingGame(Plugin plugin)
    {
        this.plugin = plugin;
        Plugin.MarketBoard.OfferingsReceived += OnOfferings;
        // Read-only: notes the game's own answer to a purchase and passes it on untouched (D-131). Dalamud hooks the
        // functions beside this one the same way. Without it a refused purchase halts the run, as it always has.
        try
        {
            purchaseAnswer = Plugin.Interop.HookFromAddress<InfoProxyItemSearch.Delegates.ProcessPurchaseResponse>(
                (nint)InfoProxyItemSearch.MemberFunctionPointers.ProcessPurchaseResponse, OnPurchaseAnswer);
            purchaseAnswer.Enable();
        }
        catch (Exception ex)
        {
            purchaseAnswer?.Dispose(); purchaseAnswer = null;
            Plugin.Log.Warning($"[Buy] The game's purchase answers cannot be read, so a refused purchase will halt a run: {ex.Message}");
        }
    }

    public void Dispose()
    {
        Plugin.MarketBoard.OfferingsReceived -= OnOfferings;
        purchaseAnswer?.Dispose();
    }

    private readonly Hook<InfoProxyItemSearch.Delegates.ProcessPurchaseResponse>? purchaseAnswer;
    private readonly ConcurrentQueue<(uint Item, uint Error, DateTimeOffset At)> answers = new();
    private (uint Item, uint Error, DateTimeOffset At)? lastAnswer;

    /// <summary>Copies two numbers and nothing else; the game's own handling always runs.</summary>
    private void OnPurchaseAnswer(InfoProxyItemSearch* proxy, uint itemId, uint errorMessageId)
    {
        if (answers.Count < 64) answers.Enqueue((itemId, errorMessageId, DateTimeOffset.UtcNow));
        purchaseAnswer!.Original(proxy, itemId, errorMessageId);
    }

    /// <summary>
    /// The game's error answer to a purchase of this item since then, or null. The answer names the item, with the
    /// game's usual 1,000,000 added for HQ; any other item, or no error number, proves nothing. Every answer is logged,
    /// so an in-game check can show what the game really sends.
    /// </summary>
    public (uint Error, DateTimeOffset At)? RefusalSince(uint item, DateTimeOffset since)
    {
        while (answers.TryDequeue(out var answer))
        {
            lastAnswer = answer;
            Plugin.Log.Information($"[Buy] Purchase answer: item {answer.Item}, message {answer.Error}.");
        }
        return lastAnswer is { Error: not 0 } last && last.At >= since && last.Item % 1_000_000 == item ? (last.Error, last.At) : null;
    }

    /// <summary>
    /// Dalamud's parsed mannequin flag per listing (D-097). The native <c>MarketBoardListing.IsMannequin</c> is wrong for
    /// many ordinary rows (16:17 comparison: 43 of 100 flagged where Dalamud flagged none), and trusting it hid about
    /// half of every board from buying. Kept across searches because a repeat search is answered from the client's
    /// cache without a new event (D-064); listing ids are unique, so an old answer stays true.
    /// </summary>
    private readonly ConcurrentDictionary<ulong, bool> mannequin = new();

    /// <summary>Event thread: copy scalars only, never retain event objects.</summary>
    private void OnOfferings(IMarketBoardCurrentOfferings response)
    {
        var item = 0u;
        var rows = 0;
        foreach (var row in response.ItemListings)
        {
            item = row.ItemId; rows++;
            mannequin[row.ListingId] = row.OnMannequin;
        }
        if (rows > 0) offerings.Enqueue((item, DateTimeOffset.UtcNow, rows));
    }

    /// <summary>Dalamud's flag when it has seen the listing; otherwise the native one, which can only over-exclude.</summary>
    private bool OnMannequin(MarketBoardListing row) =>
        mannequin.TryGetValue(row.ListingId, out var flagged) ? flagged : row.IsMannequin;

    private void Drain()
    {
        while (offerings.TryDequeue(out var page))
        {
            if (page.Item != requestedItem || page.At < requestedAt) continue;
            answeredAt = page.At;
            answeredRows += page.Rows; // Listings arrive in pages; the native list fills as they land.
        }
    }

    public void ResetClose() => closeSent = false;
    public bool Ready => AgentItemSearch.Instance() != null && AgentItemSearch.Instance()->IsAgentActive() &&
        AgentItemSearch.Instance()->IsAddonReady();
    private InfoProxyItemSearch* Proxy()
    {
        if (!Ready || InfoProxyItemSearch.Instance() == null) throw new InvalidOperationException("Open the market board before buying.");
        return InfoProxyItemSearch.Instance();
    }
    public uint Gil => InventoryManager.Instance() == null ? 0 : InventoryManager.Instance()->GetGil();
    public uint FreeSlots => InventoryManager.Instance() == null ? 0 : InventoryManager.Instance()->GetEmptySlotsInBag();
    public bool InventoryBusy()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return true;
        foreach (var operation in manager->PendingOperations) if (!operation.IsEmpty) return true;
        return false;
    }
    public uint Count(uint id, bool hq)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) throw new InvalidOperationException("Inventory unavailable.");
        uint total = 0;
        foreach (var type in new[] { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 })
        {
            var bag = manager->GetInventoryContainer(type);
            if (bag == null || !bag->IsLoaded || bag->Size != 35) throw new InvalidOperationException("Main bags not loaded.");
            for (var slot = 0; slot < bag->Size; slot++)
            {
                var item = bag->GetInventorySlot(slot);
                if (item != null && item->GetBaseItemId() == id && ((item->GetFlags() & InventoryItem.ItemFlags.HighQuality) != 0) == hq)
                    total = checked(total + item->GetQuantity());
            }
        }
        // Bought crystals land in the crystal container, so a crystal purchase is verified there (D-089).
        var crystals = manager->GetInventoryContainer(InventoryType.Crystals);
        if (crystals == null || !crystals->IsLoaded) throw new InvalidOperationException("Crystals not loaded.");
        for (var slot = 0; slot < crystals->Size; slot++)
        {
            var item = crystals->GetInventorySlot(slot);
            if (item != null && item->GetBaseItemId() == id && ((item->GetFlags() & InventoryItem.ItemFlags.HighQuality) != 0) == hq)
                total = checked(total + item->GetQuantity());
        }
        // Gear may go to the Armoury Chest instead of the bags, by the game's own setting: without this a bought piece
        // was never seen to arrive and the run halted (D-130). Equipped gear is not stock and is left out.
        if (plugin.Items.Get(id) is { IsGear: true })
            foreach (var type in Armoury)
            {
                var chest = manager->GetInventoryContainer(type);
                if (chest == null || !chest->IsLoaded) throw new InvalidOperationException("Armoury Chest not loaded.");
                for (var slot = 0; slot < chest->Size; slot++)
                {
                    var item = chest->GetInventorySlot(slot);
                    if (item != null && item->GetBaseItemId() == id && ((item->GetFlags() & InventoryItem.ItemFlags.HighQuality) != 0) == hq)
                        total = checked(total + item->GetQuantity());
                }
            }
        return total;
    }

    /// <summary>The Armoury Chest's tabs. Waist gear is left out: the game no longer has it, so its tab may not load.</summary>
    internal static readonly InventoryType[] Armoury =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody,
        InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings, InventoryType.ArmorySoulCrystal,
    ];
    // Visible search (D-059). Every step below was observed in the 17:02 probe or is a named ClientStructs member:
    // AddonItemSearch.SearchTextInput/RunSearch/ResultsList, AgentItemSearch.ListingPageItemIds, and
    // AtkComponentList.DispatchItemEvent with the ListItemClick the game itself sends. Nothing is invented.
    private int searchStage;
    private DateTimeOffset stageAt;
    private uint searchedRow;
    private bool retriedSearch;

    private static AddonItemSearch* Board()
    {
        var addon = (AddonItemSearch*)Plugin.GameGui.GetAddonByName<AtkUnitBase>("ItemSearch");
        if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
            throw new InvalidOperationException("The market board window is not open.");
        return addon;
    }

    public void ResetSearch() { searchStage = 0; purchaseStage = 0; ShowedNothing = null; }

    /// <summary>Set when the last search ended without the board showing the item: why, for the skip line.</summary>
    public string? ShowedNothing { get; private set; }

    /// <summary>
    /// Types the item name into the board's own search box, runs the search, then clicks the matching result row,
    /// exactly as a player would. The click is what asks the server for listings, so no request is sent behind it.
    /// </summary>
    public StepResult Search(uint id, string name)
    {
        var proxy = Proxy();
        var addon = Board();
        var agent = AgentItemSearch.Instance();
        if (agent == null) throw new InvalidOperationException("Market board agent unavailable.");
        switch (searchStage)
        {
            case 0:
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("No item name to search for.");
                if (addon->SearchTextInput == null) throw new InvalidOperationException("Market board search box unavailable.");
                // D-120: listings left open on another item keep the agent's selection, and a click on that same row
                // index is ignored (Palm Syrup 09-23 18:42, Garden Beet 09-24 03:52). Close them first, as a player would;
                // the same item re-searched after a purchase is left open, which has always answered.
                var stale = Plugin.GameGui.GetAddonByName<AtkUnitBase>("ItemSearchResult");
                if (stale != null && stale->IsVisible && proxy->SearchItemId != id)
                {
                    if (!stale->IsReady || !plugin.Pacing.TryAcquire("Close the previous item's listings")) return StepResult.Wait;
                    stale->Close(true);
                    plugin.Decisions.Record("Buy", "Closed listings", $"The listing window still showed item " +
                        $"{proxy->SearchItemId}; closed it before searching for {name}, so the result click is not ignored.");
                    return StepResult.Wait; // Observe it gone on a later tick.
                }
                if (!plugin.Pacing.TryAcquire("Type item name in the market board search")) return StepResult.Wait;
                offerings.Clear(); answeredAt = null; answeredRows = 0; ShowedNothing = null; flagsNoted = false;
                if (mannequin.Count > 20_000) mannequin.Clear(); // bounded; a long session's old listings are long gone
                stableCount = -1; fallbackNoted = false;
                requestedItem = id; requestedAt = DateTimeOffset.UtcNow;
                addon->SearchTextInput->SetText(name);
                addon->RunSearch();
                searchStage = 1; stageAt = DateTimeOffset.UtcNow; retriedSearch = false; reclicked = false;
                plugin.Decisions.Record("Buy", "Searching", $"Typed {name} into the board's search box and ran the search.");
                return StepResult.Wait;
            case 1:
                if (agent->IsPartialSearching || !agent->ListingPageLoaded) return Settling("search results");
                var ids = agent->ListingPageItemIds;
                for (var row = 0; row < ids.Length && row < agent->ListingPageItemCount; row++)
                {
                    if (ids[row] != id) continue;
                    searchedRow = (uint)row;
                    searchStage = 2; stageAt = DateTimeOffset.UtcNow;
                    return StepResult.Wait;
                }
                // A category filter left on the board hides the item: run the search once more without filters.
                if (!retriedSearch && DateTimeOffset.UtcNow - stageAt > TimeSpan.FromSeconds(4))
                {
                    if (!plugin.Pacing.TryAcquire("Search the market board again without filters")) return StepResult.Wait;
                    retriedSearch = true; stageAt = DateTimeOffset.UtcNow;
                    addon->RunSearch(true);
                    plugin.Decisions.Record("Buy", "Note", $"{name} was not in the filtered results; searched again ignoring the board's filters.");
                    return StepResult.Wait;
                }
                return Settling($"{name} in the board's own results");
            case 2:
                if (addon->ResultsList == null) throw new InvalidOperationException("Market board result list unavailable.");
                if (!plugin.Pacing.TryAcquire($"Select {name} in the market board results")) return StepResult.Wait;
                // D-103: the same state on every click, answered or not, so a log can show what differs when one is not.
                Plugin.Log.Information($"[Search] Clicking {name} ({id}): {ResultState(agent, addon)}; board item " +
                    $"{proxy->SearchItemId}, listing window {(SellingGame.Visible("ItemSearchResult") ? "open" : "closed")}.");
                // Scroll the row into view first: the list renders a window of rows, and the player sees the move.
                addon->ResultsList->CenterScrollOnItem((short)searchedRow);
                addon->ResultsList->DispatchItemEvent((int)searchedRow, AtkEventType.ListItemClick);
                requestedAt = DateTimeOffset.UtcNow;
                searchStage = 3; stageAt = DateTimeOffset.UtcNow;
                return StepResult.Wait;
            default:
                if (proxy->SearchItemId == id)
                {
                    Plugin.Log.Information($"[Search] {name} ({id}) opened {(DateTimeOffset.UtcNow - stageAt).TotalMilliseconds:N0} ms " +
                        $"after the click{(reclicked ? " (second click)" : "")}: {ResultState(agent, addon)}.");
                    searchStage = 0; ShowedNothing = null;
                    return StepResult.Done;
                }
                var waited = DateTimeOffset.UtcNow - stageAt;
                // Sideritis Cookie, clicked on five boards, never opened, yet Universalis listed it on those worlds
                // (D-100): the click went unanswered, not the market. One more click, with the list's state logged.
                if (!reclicked && waited > TimeSpan.FromSeconds(4))
                {
                    if (addon->ResultsList == null) throw new InvalidOperationException("Market board result list unavailable.");
                    if (!plugin.Pacing.TryAcquire($"Select {name} in the market board results again")) return StepResult.Wait;
                    reclicked = true;
                    plugin.Decisions.Record("Buy", "Note", $"{name} did not open 4s after clicking its result; clicking once " +
                        $"more. {ResultState(agent, addon)}");
                    addon->ResultsList->CenterScrollOnItem((short)searchedRow);
                    addon->ResultsList->DispatchItemEvent((int)searchedRow, AtkEventType.ListItemClick);
                    return StepResult.Wait;
                }
                if (waited < ResultTimeout + TimeSpan.FromSeconds(4)) return StepResult.Wait;
                // Nothing was bought and nothing is half-done, so skip the item with the evidence rather than fail the run.
                searchStage = 0;
                ShowedNothing = $"the board never opened it after two clicks on its result (board item {proxy->SearchItemId}, " +
                    $"{proxy->ListingCount} rows, listing window {(SellingGame.Visible("ItemSearchResult") ? "open" : "closed")}; " +
                    $"{ResultState(agent, addon)})";
                return StepResult.Done;
        }

        StepResult Settling(string what) => DateTimeOffset.UtcNow - stageAt < ResultTimeout ? StepResult.Wait
            : throw new InvalidOperationException($"Timed out waiting for {what}.");
    }

    private bool reclicked;

    /// <summary>What the results list and agent held when a click went unanswered: the evidence D-100 is waiting for.</summary>
    private string ResultState(AgentItemSearch* agent, AddonItemSearch* addon)
    {
        var ids = agent->ListingPageItemIds;
        var first = new List<uint>();
        for (var i = 0; i < ids.Length && i < agent->ListingPageItemCount && i < 8; i++) first.Add(ids[i]);
        var shown = string.Join(",", first);
        var list = addon->ResultsList;
        return $"clicked row {searchedRow} of {agent->ListingPageItemCount} on this page ({agent->ItemCount} results; ids [{shown}]); " +
               $"list rows {(list == null ? -1 : list->ListLength)}, list selected {(list == null ? -1 : list->SelectedItemIndex)}, " +
               $"agent selected {agent->ResultSelectedIndex} (item {agent->ResultItemId})";
    }

    /// <summary>
    /// Null until this item's results have settled: every page Dalamud reported is in the native list and nothing new
    /// has arrived for a moment. After <see cref="ResultTimeout"/> the native list is used as it stands, which is what
    /// the purchase step re-verifies row by row anyway.
    /// </summary>
    public BuyListing[]? Listings(uint id)
    {
        var proxy = Proxy();
        if (proxy->SearchItemId != id) throw new InvalidOperationException("Market search changed during the run.");
        Drain();
        if (proxy->ListingCount > proxy->Listings.Length) throw new InvalidOperationException("Unexpected listing count.");
        var now = DateTimeOffset.UtcNow;
        var count = (int)proxy->ListingCount;
        if (count != stableCount) { stableCount = count; stableSince = now; }
        // The list can still hold the previous search's rows even after SearchItemId changes (D-067: a selling
        // comparison left Caramel Popcorn rows in place). Nothing counts as settled until every row is this item.
        var mine = count > 0;
        for (var i = 0; mine && i < count; i++) mine = proxy->Listings[i].ItemId == id;
        // Every row must also carry Dalamud's mannequin flag before a choice is made (D-099): 17:28 live, the first
        // Cactuar read went ahead with 35 of 100 rows unseen, judged by the native flag that hides ordinary listings.
        // A cached repeat search sends no event, but its rows were seen the first time, so this still settles.
        var seen = mine;
        for (var i = 0; seen && i < count; i++) seen = mannequin.ContainsKey(proxy->Listings[i].ListingId);
        // Dalamud pages are the strongest evidence, but the client answers a repeat search from its own cache and
        // sends none: a native row set for this item that stops changing is just as settled (D-064).
        var settled = seen && ((answeredAt is { } arrived && answeredRows >= count && now - arrived >= TimeSpan.FromMilliseconds(300))
            || now - stableSince >= TimeSpan.FromMilliseconds(500));
        if (!settled && now - requestedAt < ResultTimeout) return null;
        var rows = new List<BuyListing>();
        int native = 0, dalamud = 0, unknown = 0;
        for (var i = 0; i < proxy->ListingCount; i++)
        {
            var listing = proxy->Listings[i];
            // Only reachable once the wait above has timed out: the board never showed this item's rows.
            if (listing.ItemId != id)
                throw new InvalidOperationException($"The board still lists item {listing.ItemId} after searching for {id}; " +
                    "close the board and retry.");
            if (listing.IsMannequin) native++;
            if (!mannequin.TryGetValue(listing.ListingId, out var flagged)) unknown++;
            else if (flagged) dalamud++;
            rows.Add(Read(listing));
        }
        if (!flagsNoted && native != dalamud)
        {
            flagsNoted = true; // once per search, like the fallback note
            plugin.Decisions.Record("Buy", "Note", $"The game flags {native} of {rows.Count} rows as mannequin sales, " +
                $"Dalamud {dalamud}; using Dalamud's" + (unknown > 0 ? $" ({unknown} rows it has not seen use the game's flag)." : "."));
        }
        if (!settled && !fallbackNoted)
        {
            fallbackNoted = true; // Once per search: this is polled every tick while a purchase is in progress.
            plugin.Decisions.Record("Buy", "Note", $"Nothing settled within {ResultTimeout.TotalSeconds:N0}s; " +
                $"using the {rows.Count} native rows for item {id} as they stand.");
        }
        return rows.ToArray();
    }

    private static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(8);
    private bool flagsNoted;

    private BuyListing Read(MarketBoardListing row) => new(row.ListingId, row.RetainerId, row.ItemId,
        row.IsHqItem, row.Quantity, row.UnitPrice, row.TotalTax, OnMannequin(row) || row.IsSellingAsSet);

    private int purchaseStage;

    /// <summary>A listing's row has been clicked and its question is not answered yet.</summary>
    public bool RowClicked => purchaseStage == 1;
    private DateTimeOffset purchaseAt;

    /// <summary>
    /// Buys through the board's own UI (D-059): click the listing row, then confirm the game's own dialog after
    /// checking that it names this purchase. True once the confirmation was clicked; the caller verifies the result.
    /// </summary>
    public bool Purchase(BuyListing expected, string itemName, Action beforeSubmit)
    {
        var proxy = Proxy();
        // The exact-row match is the real guard: every field of the listing must still be identical.
        if (proxy->SearchItemId != expected.ItemId || InventoryBusy())
            throw new InvalidOperationException("Game state changed before purchase.");
        if (proxy->ListingCount > proxy->Listings.Length) throw new InvalidOperationException("Unexpected listing count.");
        if (purchaseStage == 0)
        {
            var results = (AddonItemSearchResult*)Plugin.GameGui.GetAddonByName<AtkUnitBase>("ItemSearchResult");
            if (results == null || !results->AtkUnitBase.IsVisible || !results->AtkUnitBase.IsReady) return false;
            if (results->Results == null) throw new InvalidOperationException("Market listing list unavailable.");
            for (var i = 0; i < proxy->ListingCount; i++)
            {
                // Every field must still match, except the mannequin flag, whose source can firm up between reads.
                if (Read(proxy->Listings[i]) with { Mannequin = expected.Mannequin } != expected) continue;
                if (!plugin.Pacing.TryAcquire("Select the market listing")) return false;
                results->Results->CenterScrollOnItem((short)i);
                results->Results->DispatchItemEvent(i, AtkEventType.ListItemClick);
                purchaseStage = 1; purchaseAt = DateTimeOffset.UtcNow;
                return false;
            }
            throw new InvalidOperationException("Listing changed before purchase.");
        }

        var dialog = Plugin.GameGui.GetAddonByName<AtkUnitBase>("SelectYesno");
        if (dialog == null || !dialog->IsVisible || !dialog->IsReady || dialog->AtkValuesCount < 2)
            return DateTimeOffset.UtcNow - purchaseAt < ResultTimeout ? false
                : throw new InvalidOperationException("The purchase confirmation never appeared; inspect the board before restarting.");

        // The dialog states what is being bought. Confirm nothing that does not match this purchase.
        var shown = dialog->AtkValues[0].String.ToString();
        var question = Sanitize(shown);
        var affirmative = dialog->AtkValues[1].String.ToString();
        // Quantity, item and the tax-inclusive total the purchase was planned and budgeted against, read as whole numbers
        // whatever the Windows region settings (M16).
        if ((PurchaseConfirmation.Problem(question, expected.Quantity, expected.Total, itemName) ??
             PurchaseConfirmation.QualityProblem(shown, expected.Hq)) is { } problem)
            throw new InvalidOperationException($"{problem}: \"{question}\". Nothing was confirmed.");
        if (string.IsNullOrWhiteSpace(affirmative)) throw new InvalidOperationException("The confirmation has no labelled button.");

        var button = Affirmative(dialog, affirmative);
        if (button == null)
            throw new InvalidOperationException($"No \"{affirmative}\" button on the confirmation; nothing was clicked. " +
                $"Buttons found: {Buttons(dialog)}.");
        if (!NativeUi.Click(plugin, button, $"Confirm purchase: {question}", beforeSubmit)) return false;
        purchaseStage = 0;
        return true;
    }

    /// <summary>
    /// The dialog's own affirmative button, found by its label rather than a guessed node id or event param. A visible,
    /// enabled button wins; SelectYesno carries hidden buttons from its other layouts.
    /// </summary>
    internal static AtkComponentButton* Affirmative(AtkUnitBase* dialog, string label)
    {
        AtkComponentButton* fallback = null;
        foreach (var (buttonAddress, nodeAddress) in ButtonList(dialog))
        {
            var button = (AtkComponentButton*)buttonAddress;
            var node = (AtkResNode*)nodeAddress;
            if (!string.Equals(Label(button), label, StringComparison.OrdinalIgnoreCase)) continue;
            if (node->IsVisible() && button->IsEnabled) return button;
            if (fallback == null) fallback = button;
        }
        return fallback;
    }

    /// <summary>
    /// Every button in the dialog, including ones nested inside other components: the 17:14 run found none when only
    /// the top level was walked. Same traversal as the history probe — GetAsAtkComponentNode, bounded and visit-checked.
    /// </summary>
    private static List<(nint Button, nint Node)> ButtonList(AtkUnitBase* dialog)
    {
        var found = new List<(nint, nint)>();
        var visited = new HashSet<nint>();
        Walk(&dialog->UldManager, 0);
        return found;

        void Walk(AtkUldManager* manager, int depth)
        {
            if (depth > 8 || manager->NodeListCount > 512 || manager->NodeListCount > 0 && manager->NodeList == null) return;
            for (var i = 0; i < manager->NodeListCount; i++)
            {
                var node = manager->NodeList[i];
                if (node == null || !visited.Add((nint)node) || visited.Count > 512) continue;
                var component = node->GetAsAtkComponentNode();
                if (component == null || component->Component == null) continue;
                if (component->Component->GetComponentType() == ComponentType.Button)
                    found.Add(((nint)component->Component, (nint)node));
                Walk(&component->Component->UldManager, depth + 1);
            }
        }
    }

    /// <summary>A button's visible label: its own text node, else the first text node inside its component.</summary>
    private static string Label(AtkComponentButton* button)
    {
        if (button->ButtonTextNode != null)
        {
            var own = Sanitize(button->ButtonTextNode->NodeText.ToString()).Trim();
            if (own.Length > 0) return own;
        }
        var nodes = button->UldManager.NodeList;
        for (var i = 0; i < button->UldManager.NodeListCount && i < 64; i++)
        {
            var node = nodes[i];
            var text = node == null ? null : node->GetAsAtkTextNode();
            if (text == null) continue;
            var label = Sanitize(text->NodeText.ToString()).Trim();
            if (label.Length > 0) return label;
        }
        return "";
    }

    /// <summary>Diagnostic for a confirmation whose button we could not identify.</summary>
    internal static string Buttons(AtkUnitBase* dialog)
    {
        var parts = new List<string>();
        foreach (var (buttonAddress, nodeAddress) in ButtonList(dialog))
        {
            var button = (AtkComponentButton*)buttonAddress;
            var node = (AtkResNode*)nodeAddress;
            parts.Add($"#{node->NodeId} \"{Label(button)}\" visible={node->IsVisible()} enabled={button->IsEnabled}");
        }
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary>Drops the payload bytes that wrap item links in dialog text, leaving what the player reads.</summary>
    internal static string Sanitize(string text) =>
        new(text.Where(c => !char.IsControl(c) && c < 0xE000).ToArray());
    public bool Close()
    {
        // The listings window is its own addon: close it first, then the board, so nothing is left open (D-063).
        var results = Plugin.GameGui.GetAddonByName<AtkUnitBase>("ItemSearchResult");
        if (results != null && results->IsVisible && results->IsReady)
        {
            if (!plugin.Pacing.TryAcquire("Close the market listings window")) return false;
            results->Close(true);
            return false; // Observe it gone on a later tick.
        }
        var agent = AgentItemSearch.Instance();
        if (agent == null || !agent->IsAgentActive()) { closeSent = false; return true; }
        if (closeSent) return false;
        if (!agent->IsAddonReady() || !plugin.Pacing.TryAcquire("Close market board")) return false;
        closeSent = true;
        agent->Hide();
        return false; // Observe the agent closed on a later tick before travelling.
    }
}
