#if DEBUG
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Game.Addon.Events;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace MarketPilot.Game;

/// <summary>
/// Record-only recorder for an NPC's currency shop (M20b, D-126), built as the market board probe was (D-056). It
/// sends nothing, clicks nothing and buys nothing: it listens while the player does one exchange by hand, so the
/// windows, their events and their values can be read from evidence and never guessed (D-030).
/// <para>
/// No window name is assumed. Every window that is set up after the recording starts is recorded, whatever it is
/// called. The lines go to a text file beside the plugin DLL. Temporary: removed before release, like the probes of
/// M16.
/// </para>
/// </summary>
public sealed unsafe class ShopProbe : IDisposable
{
    public const string FileName = "shop-probe.log";

    private static readonly AddonEvent[] Listened =
    [
        AddonEvent.PostSetup, AddonEvent.PreFinalize, AddonEvent.PostShow, AddonEvent.PreHide,
        AddonEvent.PreReceiveEvent, AddonEvent.PostRefresh, AddonEvent.PostRequestedUpdate,
    ];

    /// <summary>Hover and drag traffic says nothing about how an exchange is made, and would drown the file.</summary>
    private static readonly HashSet<AddonEventType> Ignored =
    [
        AddonEventType.MouseOver, AddonEventType.MouseOut, AddonEventType.MouseMove,
        AddonEventType.IconTextRollOver, AddonEventType.IconTextRollOut,
        AddonEventType.LinkMouseOver, AddonEventType.LinkMouseOut,
        AddonEventType.DragDropRollOver, AddonEventType.DragDropRollOut,
        AddonEventType.WindowRollOver, AddonEventType.WindowRollOut,
        AddonEventType.TimerTick, AddonEventType.TweenProgress,
    ];

    private static readonly HashSet<AddonEventType> ListEvents =
    [
        AddonEventType.ListItemRollOver, AddonEventType.ListItemRollOut, AddonEventType.ListItemClick,
        AddonEventType.ListItemDoubleClick, AddonEventType.ListItemHighlight, AddonEventType.ListItemSelect,
    ];

    private static readonly HashSet<AddonEventType> ListHover = [AddonEventType.ListItemRollOver, AddonEventType.ListItemRollOut];

    private const int RecordLimit = 2500;
    private const int ValueLimit = 4000;
    private const int NodeLineLimit = 700;
    private const int DumpsPerWindow = 12;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(600);

    private sealed class WindowState
    {
        public bool Dirty;
        public DateTimeOffset At;
        public int Dumps;
        public HashSet<string> Last = [];
    }

    private readonly Plugin plugin;
    private readonly List<AddonEvent> registered = [];
    private readonly List<string> buffer = [];
    private readonly HashSet<string> tracked = [];
    private readonly HashSet<string> seenBefore = [];
    private readonly Dictionary<string, string[]> lastValues = [];
    private readonly Dictionary<string, WindowState> windows = [];
    private readonly Dictionary<string, long> counters = [];
    private readonly List<(string Label, uint ItemId, bool Hq, bool Currency)> watched = [];
    private string path = "";
    private uint watchedItem;
    private bool currenciesWatched;
    private DateTimeOffset startedAt, nextFlush, nextCount;
    private int records;
    private string lastLine = "", lastTarget = "";
    private int repeats;
    private bool conditionHooked;

    public bool Running { get; private set; }

    public ShopProbe(Plugin plugin) => this.plugin = plugin;

    public void Dispose()
    {
        if (Running) Stop("Plugin unloaded");
        Unregister();
    }

    /// <param name="item">An item id or an exact item name to watch, or empty. Its count and the currencies of its
    /// exchanges are recorded when they change, so the file shows when a purchase lands.</param>
    public void Start(string item)
    {
        try
        {
            if (Running) { Stop("Stopped by command"); return; }
            if (plugin.RunActive) throw new InvalidOperationException("Stop other runs first: their own actions would be recorded too.");
            if (plugin.CurrentCharacter == null) throw new InvalidOperationException("Log in first.");

            var folder = Plugin.PluginInterface.AssemblyLocation.DirectoryName
                ?? throw new InvalidOperationException("The plugin folder is unknown; the recording has no place to go.");
            path = Path.Combine(folder, FileName);
            startedAt = DateTimeOffset.UtcNow; nextFlush = default; nextCount = default;
            records = 0; lastLine = ""; lastTarget = ""; repeats = 0;
            buffer.Clear(); tracked.Clear(); seenBefore.Clear(); lastValues.Clear(); windows.Clear(); counters.Clear(); watched.Clear();
            watchedItem = 0; currenciesWatched = false;

            var header = new List<string>
            {
                $"AutoTataru shop probe, started {startedAt:yyyy-MM-dd HH:mm:ss} UTC. Record only: nothing is sent, clicked or bought.",
                $"Client language {Plugin.ClientState.ClientLanguage}; territory {Plugin.ClientState.TerritoryType}.",
                "Windows visible at the start (not recorded): " + string.Join(", ", NativeUi.Visible().Select(w => w.Name).Distinct().Order()),
                "Conditions at the start: " + string.Join(", ", Plugin.Condition.AsReadOnlySet().Order()),
            };
            Watch(item, header);
            header.AddRange(plugin.CurrencyRuns.Describe());
            // The first write is the test that the file can be written: a failure refuses the start.
            File.WriteAllLines(path, header, Encoding.UTF8);

            Running = true;
            foreach (var type in Listened)
            {
                Plugin.AddonLifecycle.RegisterListener(type, OnAddonEvent);
                registered.Add(type);
            }
            Plugin.Condition.ConditionChange += OnCondition;
            plugin.Decisions.Added += OnDecision;
            conditionHooked = true;

            plugin.Decisions.Record("Shop probe", "Recording", "Record only: no clicks, selections or purchases are sent. " +
                $"Every window that opens is recorded for up to {Window.TotalMinutes:N0} minutes or {RecordLimit:N0} events. File: {path}");
            Plugin.ChatGui.Print($"Shop probe recording for up to {Window.TotalMinutes:N0} minutes. It sends nothing and buys nothing. " +
                "Talk to the NPC and do the exchange by hand, then run /taru probeshop again to stop.", "AutoTataru", null);
        }
        catch (Exception ex)
        {
            Running = false; Unregister();
            plugin.Decisions.Record("Shop probe", "Not started", ex.Message);
            Plugin.ChatGui.PrintError(ex.Message, "AutoTataru", null);
        }
    }

    private void Watch(string item, List<string> header)
    {
        var wanted = item.Trim();
        if (wanted.Length == 0) { header.Add("Watched item: none."); return; }
        var found = uint.TryParse(wanted, out var id) ? plugin.Items.Get(id) : plugin.Items.FindExact(wanted);
        if (found == null) throw new InvalidOperationException($"No item is named \"{wanted}\". Usage: /taru probeshop [item id or exact item name]");
        header.Add($"Watched item: {found.Name} (item {found.Id}).");
        watched.Add(($"{found.Name} NQ", found.Id, false, false));
        watched.Add(($"{found.Name} HQ", found.Id, true, false));
        watchedItem = found.Id;
        foreach (var entry in watched) counters[entry.Label] = Count(entry.ItemId, entry.Hq, entry.Currency);
        header.Add("Counts at the start: " + string.Join("; ", watched.Select(w => $"{w.Label} {counters[w.Label]:N0}")));
        // Asking for the index starts the background read of the currency-shop data when nothing has yet.
        _ = plugin.CurrencyShops.Index;
        WatchCurrencies();
        if (!currenciesWatched) header.Add("  The currency-shop data is still loading; the currencies are watched as soon as it is ready.");
    }

    private void WatchCurrencies()
    {
        if (currenciesWatched || watchedItem == 0 || !plugin.CurrencyShops.Ready) return;
        currenciesWatched = true;
        foreach (var line in plugin.CurrencyShops.Describe(watchedItem)) buffer.Add("  " + line);
        foreach (var currency in plugin.CurrencyShops.OffersFor(watchedItem).SelectMany(o => o.Costs ?? []).Select(c => c.ItemId).Distinct())
        {
            var label = plugin.CurrencyShops.CurrencyName(currency);
            if (counters.ContainsKey(label)) continue;
            watched.Add((label, currency, false, true));
            counters[label] = Count(currency, false, true);
            buffer.Add($"  Watching {label}: {counters[label]:N0}");
        }
    }

    private long Count(uint itemId, bool hq, bool currency)
    {
        if (currency) return plugin.CurrencyShops.Held(itemId);
        var inventory = InventoryManager.Instance();
        return inventory == null ? -1 : inventory->GetInventoryItemCount(itemId, hq, false, false, 0);
    }

    private void Unregister()
    {
        foreach (var type in registered) Plugin.AddonLifecycle.UnregisterListener(type, OnAddonEvent);
        registered.Clear();
        if (conditionHooked) { Plugin.Condition.ConditionChange -= OnCondition; plugin.Decisions.Added -= OnDecision; }
        conditionHooked = false;
    }

    public void Update()
    {
        if (!Running) return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (records >= RecordLimit) { Stop("Event limit reached"); return; }
            if (now - startedAt > Window) { Stop("Time limit reached"); return; }
            // A currency run is recorded on purpose (M20c): the file then shows what the run did. Other runs stop it.
            if (plugin.RunActive && !plugin.CurrencyRuns.Running) { Stop("A run started"); return; }

            if (now >= nextCount)
            {
                nextCount = now.AddMilliseconds(100);
                WatchCurrencies();
                foreach (var entry in watched)
                {
                    var count = Count(entry.ItemId, entry.Hq, entry.Currency);
                    if (counters[entry.Label] == count) continue;
                    Record($"COUNT {entry.Label}: {counters[entry.Label]:N0} -> {count:N0}");
                    counters[entry.Label] = count;
                }
                var target = Target();
                if (target != lastTarget) { lastTarget = target; Record("TARGET " + target); }
            }

            foreach (var (name, state) in windows.ToArray())
            {
                if (!state.Dirty || now - state.At < Settle) continue;
                state.Dirty = false;
                if (state.Dumps >= DumpsPerWindow) continue;
                var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(name);
                if (addon == null || !addon->IsVisible) continue;
                var lines = Nodes(addon);
                var fresh = lines.Where(l => !state.Last.Contains(l)).ToList();
                if (fresh.Count == 0) continue;
                state.Dumps++;
                Record(state.Dumps == 1
                    ? $"NODES {name}: {lines.Count} lines"
                    : $"NODES {name}: {fresh.Count} of {lines.Count} lines changed (dump {state.Dumps})");
                foreach (var line in fresh) buffer.Add("          " + line);
                state.Last = lines.ToHashSet();
            }

            if (now >= nextFlush) { nextFlush = now.AddMilliseconds(500); FlushFile(); }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    public void Stop(string reason)
    {
        if (!Running) return;
        Running = false;
        Unregister();
        FlushRepeats();
        buffer.Add($"Stopped: {reason}. {records:N0} events over {(DateTimeOffset.UtcNow - startedAt).TotalSeconds:N0}s.");
        try { FlushFile(); }
        catch (Exception ex) { plugin.Decisions.Record("Shop probe", "File error", ex.Message); }
        plugin.Decisions.Record("Shop probe", "Complete", $"{reason}. {records:N0} events recorded. File: {path}");
        Plugin.ChatGui.Print($"Shop probe stopped ({reason}). {records:N0} events are in {path}", "AutoTataru", null);
    }

    /// <summary>A recorder must never disturb the game: note the error once and stop, never throw into the game.</summary>
    private void Fail(Exception ex)
    {
        Running = false; Unregister();
        buffer.Add($"Stopped on error: {ex.GetType().Name}: {ex.Message}");
        try { FlushFile(); } catch { /* The Decision Log line below still tells the player. */ }
        plugin.Decisions.Record("Shop probe", "Stopped on error", ex.Message);
    }

    private void FlushFile()
    {
        if (buffer.Count == 0) return;
        File.AppendAllLines(path, buffer, Encoding.UTF8);
        buffer.Clear();
    }

    private void Record(string line)
    {
        if (line == lastLine) { repeats++; return; }
        FlushRepeats();
        lastLine = line;
        records++;
        buffer.Add($"{(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds,8:F0}ms {line}");
    }

    private void FlushRepeats()
    {
        if (repeats > 0) buffer.Add($"           (previous line {repeats} more time(s))");
        repeats = 0;
    }

    private void OnCondition(ConditionFlag flag, bool value)
    {
        if (!Running) return;
        try { Record($"CONDITION {flag} ({(int)flag}) = {value}"); }
        catch (Exception ex) { Fail(ex); }
    }

    /// <summary>
    /// What the plugin itself decided while the recording ran (the first recorded run, 2026-11-28, could not be told
    /// from the player's own clicks without it). The recorder's own entries are left out.
    /// </summary>
    private void OnDecision(MarketPilot.Core.Logging.DecisionEntry entry)
    {
        if (!Running || entry.Action == "Shop probe") return;
        try { Record($"LOG {entry.Action} | {entry.Decision} | {entry.Reason}{(entry.Item is { Length: > 0 } item ? " | " + item : "")}"); }
        catch (Exception ex) { Fail(ex); }
    }

    private static string Target()
    {
        var system = TargetSystem.Instance();
        var target = system == null ? null : system->Target;
        return target == null ? "none" : $"{Quote(target->NameString)} kind={target->ObjectKind} base={target->BaseId}";
    }

    private void OnAddonEvent(AddonEvent type, AddonArgs args)
    {
        if (!Running) return;
        try
        {
            var name = args.AddonName;
            var addon = (AtkUnitBase*)args.Addon.Address;
            if (addon == null || string.IsNullOrEmpty(name)) return;
            switch (type)
            {
                case AddonEvent.PostSetup:
                    tracked.Add(name);
                    Record($"SETUP {name} id={addon->Id} host={addon->HostId} parent={addon->ParentId} values={addon->AtkValuesCount}");
                    Values(name, addon, true);
                    Touch(name);
                    break;
                case AddonEvent.PreFinalize:
                    if (!tracked.Contains(name)) break;
                    Record($"FINALIZE {name}");
                    lastValues.Remove(name);
                    windows.Remove(name);
                    break;
                case AddonEvent.PostShow:
                    if (tracked.Contains(name)) Record($"SHOW {name}");
                    // Named once. A new window shows before its setup; a window loaded before the recording never sets up.
                    else if (seenBefore.Add(name)) Record($"SHOW {name} (no setup seen yet: recorded only if a SETUP line follows)");
                    break;
                case AddonEvent.PreHide:
                    if (tracked.Contains(name)) Record($"HIDE {name}");
                    break;
                case AddonEvent.PreReceiveEvent:
                    if (tracked.Contains(name) && args is AddonReceiveEventArgs receive && !Ignored.Contains(receive.AtkEventType))
                    {
                        Record($"EVENT {name} {receive.AtkEventType} ({(int)receive.AtkEventType}) param={receive.EventParam}{Detail(addon, receive)}");
                        if (!ListHover.Contains(receive.AtkEventType)) Touch(name);
                    }
                    break;
                case AddonEvent.PostRefresh:
                    if (!tracked.Contains(name)) break;
                    Record($"REFRESH {name} values={addon->AtkValuesCount}");
                    Values(name, addon, false);
                    Touch(name);
                    break;
                case AddonEvent.PostRequestedUpdate:
                    if (!tracked.Contains(name)) break;
                    Record($"UPDATE {name}");
                    Touch(name);
                    break;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    /// <summary>The node list of a window is written once it has been quiet for a moment, not in the middle of a change.</summary>
    private void Touch(string name)
    {
        if (!windows.TryGetValue(name, out var state)) windows[name] = state = new();
        state.Dirty = true;
        state.At = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// What an event carried: its own parameter and state, the node it came from (found by address among the window's
    /// own nodes; the game's pointer is never followed), the row for a list event, and the raw event data.
    /// </summary>
    private static string Detail(AtkUnitBase* addon, AddonReceiveEventArgs receive)
    {
        var text = new StringBuilder();
        if (receive.AtkEvent != nint.Zero)
        {
            var evt = (AtkEvent*)receive.AtkEvent;
            text.Append($" evtParam={evt->Param} evtType={evt->State.EventType} flags={evt->State.StateFlags}");
            var all = Paths(addon);
            if (evt->Node != null) text.Append($" node={(all.TryGetValue((nint)evt->Node, out var node) ? node : "not in this window")}");
            if (evt->Target != null) text.Append($" target={(all.TryGetValue((nint)evt->Target, out var target) ? target : "not a node of this window")}");
        }
        if (receive.AtkEventData == nint.Zero) return text.ToString();
        if (ListEvents.Contains(receive.AtkEventType))
        {
            var data = &((AtkEventData*)receive.AtkEventData)->ListItemData;
            text.Append($" row={data->SelectedIndex} hovered={data->HoveredItemIndex3} button={data->MouseButtonId}");
        }
        text.Append(" data=").Append(Convert.ToHexString(new ReadOnlySpan<byte>((void*)receive.AtkEventData, sizeof(AtkEventData))));
        return text.ToString();
    }

    /// <summary>Node address to node path, for the window's own nodes and the nodes of its components.</summary>
    private static Dictionary<nint, string> Paths(AtkUnitBase* addon)
    {
        var result = new Dictionary<nint, string>();
        Walk(&addon->UldManager, "", 0);
        return result;

        void Walk(AtkUldManager* manager, string path, int depth)
        {
            if (depth > 8 || manager->NodeListCount > 4096 || manager->NodeList == null) return;
            for (var i = 0; i < manager->NodeListCount && result.Count < 8192; i++)
            {
                var node = manager->NodeList[i];
                if (node == null || !result.TryAdd((nint)node, $"{path}/{node->NodeId}")) continue;
                var component = node->GetAsAtkComponentNode();
                if (component != null && component->Component != null)
                    Walk(&component->Component->UldManager, $"{path}/{node->NodeId}", depth + 1);
            }
        }
    }

    /// <summary>The window's values: all of them after setup, only what changed after a refresh.</summary>
    private void Values(string name, AtkUnitBase* addon, bool all)
    {
        var total = (int)addon->AtkValuesCount;
        var count = addon->AtkValues == null ? 0 : Math.Min(total, ValueLimit);
        var now = new string[count];
        for (var i = 0; i < count; i++) now[i] = Format(&addon->AtkValues[i]);
        lastValues.TryGetValue(name, out var old);
        lastValues[name] = now;

        var parts = new List<string>();
        for (var i = 0; i < count; i++)
        {
            if (all || old == null) { if (now[i] != "-") parts.Add($"[{i}]{now[i]}"); }
            else if (i >= old.Length || old[i] != now[i]) parts.Add($"[{i}]{now[i]}");
        }
        var label = all || old == null ? "values" : "changed";
        if (total > count) parts.Add($"(first {count} of {total})");
        if (old != null && !all && old.Length > count) parts.Add($"(was {old.Length} values)");
        if (parts.Count == 0) { buffer.Add($"          {label}: none"); return; }
        var line = new StringBuilder();
        foreach (var part in parts)
        {
            if (line.Length > 0 && line.Length + part.Length > 170) { buffer.Add($"          {label}: {line}"); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(part);
        }
        if (line.Length > 0) buffer.Add($"          {label}: {line}");
    }

    private static string Format(AtkValue* value)
    {
        var type = value->Type & AtkValueType.TypeMask;
        return type switch
        {
            AtkValueType.Null or AtkValueType.Undefined => "-",
            AtkValueType.Bool => "b:" + (value->Bool ? "1" : "0"),
            AtkValueType.Int => "i:" + value->Int,
            AtkValueType.UInt => "u:" + value->UInt,
            AtkValueType.Int64 => "i64:" + value->Int64,
            AtkValueType.UInt64 => "u64:" + value->UInt64,
            AtkValueType.Float => "f:" + value->Float.ToString("R", CultureInfo.InvariantCulture),
            AtkValueType.String or AtkValueType.ConstString or AtkValueType.ManagedString => "s:" + Quote(value->String.ToString(), 240),
            AtkValueType.WideString => "w:" + Quote(Marshal.PtrToStringUni((nint)value->WideString) ?? "", 240),
            AtkValueType.Vector => $"vector[{value->GetVectorSize()}]",
            // Pointers and unknown types are named, never followed.
            _ => $"type{(int)value->Type}",
        };
    }

    /// <summary>
    /// Every node of a window: id path, type, visibility, text, the component it is, and the events registered on it.
    /// After the first two rows of each kind in a list, a row is one line with its texts, so a long shop list stays readable.
    /// </summary>
    private static List<string> Nodes(AtkUnitBase* addon)
    {
        var lines = new List<string>();
        var visited = new HashSet<nint>();
        var capped = false;
        Walk(&addon->UldManager, "", 0);
        return lines;

        void Walk(AtkUldManager* manager, string path, int depth)
        {
            if (depth > 8 || manager->NodeListCount > 4096 || (manager->NodeListCount > 0 && manager->NodeList == null))
            {
                lines.Add($"{path}: unexpected node layout, not read");
                return;
            }
            var renderers = new Dictionary<ushort, int>();
            for (var i = 0; i < manager->NodeListCount; i++)
            {
                if (lines.Count >= NodeLineLimit)
                {
                    if (!capped) lines.Add("(node line limit reached; the rest is not written)");
                    capped = true;
                    return;
                }
                var node = manager->NodeList[i];
                if (node == null || !visited.Add((nint)node)) continue;
                var here = $"{path}/{node->NodeId}";
                var line = new StringBuilder($"{here} type={(ushort)node->Type} vis={(node->IsVisible() ? 1 : 0)}");
                var text = node->GetAsAtkTextNode();
                if (text != null) line.Append(" text=").Append(Quote(text->NodeText.ToString()));
                var events = new List<string>();
                var evt = node->AtkEventManager.Event;
                for (var n = 0; evt != null && n < 12; n++, evt = evt->NextEvent) events.Add($"{evt->State.EventType}:{evt->Param}");
                if (events.Count > 0) line.Append(" events=").Append(string.Join(",", events));

                var component = node->GetAsAtkComponentNode();
                if (component == null || component->Component == null) { lines.Add(line.ToString()); continue; }
                var kind = component->Component->GetComponentType();
                line.Append($" comp={kind}");
                var list = node->GetAsAtkComponentList();
                if (list != null) line.Append($" rows={list->GetItemCount()} length={list->ListLength} selected={list->SelectedItemIndex}");
                var button = node->GetAsAtkComponentButton();
                if (button != null) line.Append($" enabled={(button->IsEnabled ? 1 : 0)}");
                var numeric = node->GetAsAtkComponentNumericInput();
                if (numeric != null) line.Append($" value={numeric->Value} min={numeric->Data.Min} max={numeric->Data.Max} add={numeric->Data.Add}");
                if (kind == ComponentType.ListItemRenderer)
                {
                    line.Append($" logicalRow={((AtkComponentListItemRenderer*)component->Component)->ListItemIndex}");
                    var seen = renderers.GetValueOrDefault((ushort)node->Type) + 1;
                    renderers[(ushort)node->Type] = seen;
                    if (seen > 2)
                    {
                        var texts = new List<string>();
                        Texts(&component->Component->UldManager, texts, 0);
                        line.Append(" texts=[").Append(string.Join(" | ", texts)).Append(']');
                        lines.Add(line.ToString());
                        continue;
                    }
                }
                lines.Add(line.ToString());
                Walk(&component->Component->UldManager, here, depth + 1);
            }
        }

        void Texts(AtkUldManager* manager, List<string> texts, int depth)
        {
            if (depth > 6 || manager->NodeListCount > 4096 || manager->NodeList == null) return;
            for (var i = 0; i < manager->NodeListCount && texts.Count < 12; i++)
            {
                var node = manager->NodeList[i];
                if (node == null || !visited.Add((nint)node)) continue;
                var text = node->GetAsAtkTextNode();
                if (text != null && node->IsVisible())
                {
                    var value = text->NodeText.ToString();
                    if (value.Length > 0) texts.Add(Quote(value));
                }
                var component = node->GetAsAtkComponentNode();
                if (component != null && component->Component != null) Texts(&component->Component->UldManager, texts, depth + 1);
            }
        }
    }

    private static string Quote(string text, int limit = 60) =>
        "\"" + (text.Length > limit ? text[..limit] + "…" : text).Replace("\"", "'").Replace("\r", " ").Replace("\n", " ") + "\"";
}
#endif
