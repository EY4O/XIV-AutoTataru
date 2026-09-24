using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace MarketPilot.Game;

public sealed unsafe class RetainerNavigation(Plugin plugin)
{
    private bool bellInteractionSent;
    private bool listCloseSent;
    private string? talkClicked;
    private string? talkReported;
    public bool ListReady => Ready(Plugin.GameGui.GetAddonByName<AddonRetainerList>("RetainerList"));
    private static bool Ready(AddonRetainerList* addon) => addon != null && addon->IsReady && addon->IsVisible;

    public bool MenusClosed
    {
        get
        {
            var list = Plugin.GameGui.GetAddonByName<AddonRetainerList>("RetainerList");
            var menu = Plugin.GameGui.GetAddonByName<AddonSelectString>("SelectString");
            var agent = AgentRetainer.Instance();
            return (list == null || !list->IsVisible) && (menu == null || !menu->IsVisible) &&
                (agent == null || !agent->IsAgentActive()) && !Plugin.Condition[ConditionFlag.OccupiedSummoningBell] &&
                !Plugin.Condition[ConditionFlag.OccupiedInQuestEvent];
        }
    }

    public void ResetHandoff() { bellInteractionSent = false; listCloseSent = false; }

    public bool OpenNearbyBell()
    {
        if (ListReady) return true;
        if (bellInteractionSent) return false;
        if (!MenusClosed || new BuyingGame(plugin).Ready) throw new InvalidOperationException("Unexpected UI at AutoRetainer handoff.");
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return false;
        // Summoning-bell IDs verified from the installed EObjName sheet.
        var bell = Plugin.ObjectTable.EventObjects.Where(o => o.ObjectKind == ObjectKind.EventObj && o.IsTargetable &&
            o.BaseId is 2000072 or 2000401 or 2000403 or 2000439 or 2000441 or 2000661 or
                2001271 or 2001358 or 2006565 or 2010284 or 2014985 or 2015131)
            .OrderBy(o => Vector3.DistanceSquared(player.Position, o.Position)).FirstOrDefault();
        if (bell == null || Vector3.Distance(player.Position, bell.Position) > 4.0f)
            throw new InvalidOperationException("No summoning bell within interaction range at handoff.");
        var target = TargetSystem.Instance();
        if (target == null || bell.Address == IntPtr.Zero) throw new InvalidOperationException("Summoning bell unavailable.");
        if (!plugin.Pacing.TryAcquire("Open summoning bell")) return false;
        bellInteractionSent = true; // Never replay an uncertain interaction.
        target->InteractWithObject((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)bell.Address, true);
        return false;
    }

    public bool RestoreHandoff(bool originallyOpen)
    {
        if (originallyOpen) return ListReady;
        if (MenusClosed) return true;
        if (!listCloseSent && ListReady)
        {
            if (!plugin.Pacing.TryAcquire("Close retainer list")) return false;
            listCloseSent = true;
            if (!Plugin.GameGui.GetAddonByName<AddonRetainerList>("RetainerList")->Close(true))
                throw new InvalidOperationException("Could not close the retainer list.");
        }
        return false;
    }

    public (ulong Id, string Name)[] Roster(bool requireList = true)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady || requireList && !ListReady) throw new InvalidOperationException("Open the summoning bell's retainer list first.");
        var result = new List<(ulong, string)>();
        for (uint i = 0; i < manager->GetRetainerCount(); i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0 || string.IsNullOrWhiteSpace(retainer->NameString))
                throw new InvalidOperationException("Retainer roster not ready.");
            if (!retainer->Available)
            {
                plugin.Decisions.Record("Retainers", "Skipped", "Retainer is unavailable (for example, inactive subscription).", retainer: retainer->NameString);
                continue;
            }
            result.Add((retainer->RetainerId, retainer->NameString));
        }
        if (result.Count is < 1 or > 10) throw new InvalidOperationException("Unexpected retainer count.");
        return result.ToArray();
    }

    /// <summary>
    /// Null when every listed retainer has a session snapshot that matches its live listing count and has at
    /// least <paramref name="marginMinutes"/> of validity left (so it cannot expire mid-run); otherwise the first reason it doesn't.
    /// </summary>
    public string? StaleSnapshot((ulong Id, string Name)[] roster, int marginMinutes = 15)
    {
        var settings = plugin.Settings.Selling;
        if (settings.SnapshotReuseMinutes == 0) return "snapshot reuse is off";
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady) return "retainer data not ready";
        var limit = settings.SnapshotMaxAge - TimeSpan.FromMinutes(marginMinutes);
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, name) in roster)
        {
            var live = -1;
            foreach (var own in manager->Retainers) if (own.RetainerId == id) live = own.MarketItemCount;
            var snapshot = plugin.Observations.Retainers.FirstOrDefault(r => r.RetainerId == id);
            if (snapshot == null) return $"{name} not observed this session";
            if (now - snapshot.CapturedAt > limit) return $"{name} observed {(now - snapshot.CapturedAt).TotalMinutes:0} min ago";
            if (!snapshot.Matches(live)) return $"{name} listing count changed (observed {snapshot.Listings.Length}, native now {live})";
        }
        return null;
    }

    public bool Select(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName<AddonRetainerList>("RetainerList");
        if (!Ready(addon)) throw new InvalidOperationException("Retainer list closed.");
        AtkComponentList* found = null; var index = -1;
        if (addon->UldManager.NodeList == null || addon->UldManager.NodeListCount > 1000)
            throw new InvalidOperationException("Unexpected retainer list layout.");
        for (var n = 0; n < addon->UldManager.NodeListCount; n++)
        {
            var node = addon->UldManager.NodeList[n];
            if (node == null) continue;
            var list = node->GetAsAtkComponentList();
            if (list == null || list->GetItemCount() > 12) continue;
            for (var i = 0; i < list->GetItemCount(); i++)
            {
                var label = list->GetItemLabel(i).ToString();
                if (!string.Equals(label, name, StringComparison.Ordinal)) continue;
                if (found != null) throw new InvalidOperationException("Ambiguous retainer list row.");
                found = list; index = i;
            }
        }
        if (found == null || found->GetItemDisabledState(index)) throw new InvalidOperationException($"Cannot identify selectable row for {name}.");
        if (!plugin.Pacing.TryAcquire("Select retainer: " + name)) return false;
        found->DispatchItemEvent(index, AtkEventType.ListItemClick);
        return true;
    }

    /// <summary>The expected retainer is active and its menu (SelectString) is visible and ready.</summary>
    public bool MenuReady(ulong expectedRetainer)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || manager->GetActiveRetainer() == null || manager->GetActiveRetainer()->RetainerId != expectedRetainer) return false;
        var addon = Plugin.GameGui.GetAddonByName<AddonSelectString>("SelectString");
        return addon != null && addon->IsReady && addon->IsVisible;
    }

    public bool SelectMenu(uint rowId, ulong expectedRetainer)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || manager->GetActiveRetainer() == null || manager->GetActiveRetainer()->RetainerId != expectedRetainer)
            return false;
        if (!manager->GetActiveRetainer()->Available)
            throw new InvalidOperationException("Active retainer is no longer available.");
        var addon = Plugin.GameGui.GetAddonByName<AddonSelectString>("SelectString");
        if (addon == null || !addon->IsReady || !addon->IsVisible) return false;
        var label = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRow(rowId).Text.ExtractText();
        if (string.IsNullOrWhiteSpace(label)) throw new InvalidOperationException("Missing retainer menu text.");
        var menu = &addon->PopupMenu;
        if (menu->List == null || menu->EntryNames == null || menu->EntryCount is < 1 or > 32)
            throw new InvalidOperationException("Unexpected retainer menu layout.");
        for (var i = 0; i < menu->EntryCount; i++)
            if (menu->EntryNames[i].ToString().EndsWith(label, StringComparison.Ordinal) && !menu->List->GetItemDisabledState(i))
            {
                if (!plugin.Pacing.TryAcquire("Retainer menu: " + label)) return false;
                menu->List->DispatchItemEvent(i, AtkEventType.ListItemClick); return true;
            }
        return false;
    }

    /// <summary>
    /// Advances the expected retainer's greeting/farewell text, once per displayed line. Returns true while
    /// that dialogue is visible so callers wait. Another speaker halts.
    /// </summary>
    public bool AdvanceTalk(string retainerName)
    {
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>("Talk");
        if (addon == null || !addon->IsVisible) { talkClicked = null; return false; }
        if (!addon->IsReady) return true;
        var texts = new List<string>();
        var nodes = addon->UldManager.NodeList;
        if (nodes == null || addon->UldManager.NodeListCount > 1000) throw new InvalidOperationException("Unexpected retainer dialogue layout.");
        for (var n = 0; n < addon->UldManager.NodeListCount; n++)
        {
            var textNode = nodes[n] == null ? null : nodes[n]->GetAsAtkTextNode();
            if (textNode != null && nodes[n]->IsVisible()) texts.Add(textNode->NodeText.ToString().Trim());
        }
        var line = string.Join("", texts);
        if (talkReported != line)
        {
            talkReported = line;
            plugin.Decisions.Record("Retainers", "Retainer dialogue open",
                $"Short texts: [{string.Join(" | ", texts.Where(t => t.Length is > 0 and <= 40))}].", retainer: retainerName);
        }
        if (!texts.Contains(retainerName, StringComparer.Ordinal))
            throw new InvalidOperationException($"Unexpected dialogue during retainer navigation (expected speaker {retainerName}).");
        if (talkClicked == line) return true; // One click per line; the step deadline bounds a stuck line.
        var stage = AtkStage.Instance();
        if (stage == null) throw new InvalidOperationException("UI stage unavailable.");
        if (!plugin.Pacing.TryAcquire("Advance retainer dialogue")) return true;
        talkClicked = line;
        // Live 18:43 log: Talk registers no MouseClick node event. A plain click on the window is sent as
        // down/click/up to the addon itself, per ECommons' MIT Talk helper (D-030). Flags 132 = Pooled|Unk3.
        var evt = new AtkEvent { Listener = (AtkEventListener*)addon, Target = &stage->AtkEventTarget };
        evt.State.StateFlags = (AtkEventStateFlags)132;
        var data = new AtkEventData();
        addon->ReceiveEvent(AtkEventType.MouseDown, 0, &evt, &data);
        addon->ReceiveEvent(AtkEventType.MouseClick, 0, &evt, &data);
        addon->ReceiveEvent(AtkEventType.MouseUp, 0, &evt, &data);
        return true;
    }

    public bool CloseMarket(ulong expectedRetainer, ref bool closeSent)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || manager->GetActiveRetainer() == null || manager->GetActiveRetainer()->RetainerId != expectedRetainer)
            throw new InvalidOperationException("Active retainer changed while closing the market.");
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>("RetainerSellList");
        var visible = addon != null && addon->IsVisible;
        if (closeSent) return !visible; // Observe closure; never replay an uncertain close.
        if (!visible) throw new InvalidOperationException("Retainer selling window closed unexpectedly.");
        if (!addon->IsReady) return false;
        var agent = AgentRetainer.Instance();
        if (agent == null || !agent->IsAgentActive()) throw new InvalidOperationException("Retainer market closed unexpectedly.");
        if (!plugin.Pacing.TryAcquire("Close retainer market")) return false;
        closeSent = true;
        // HandleClose belongs to InventoryContextEvent; it does not close this selling window.
        if (!addon->Close(true)) throw new InvalidOperationException("Retainer selling window close was not accepted.");
        return false;
    }
}
