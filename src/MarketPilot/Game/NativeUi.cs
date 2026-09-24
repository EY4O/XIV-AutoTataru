using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace MarketPilot.Game;

internal static unsafe class NativeUi
{
    internal readonly record struct Window(ushort Id, string Name, nint Address);

    internal static List<Window> Visible()
    {
        var stage = AtkStage.Instance();
        if (stage == null || stage->RaptureAtkUnitManager == null) throw new InvalidOperationException("UI stage is unavailable.");
        var units = &stage->RaptureAtkUnitManager->AtkUnitManager.AllLoadedUnitsList;
        if (units->Count > units->Entries.Length) throw new InvalidOperationException("Unexpected addon list size.");
        var result = new List<Window>();
        for (var i = 0; i < units->Count; i++)
        {
            var unit = units->Entries[i].Value;
            if (unit != null && unit->IsVisible) result.Add(new(unit->Id, unit->NameString, (nint)unit));
        }
        return result;
    }

    /// <summary>
    /// Dispatches a button's own registered ButtonClick event, never an invented callback index. Returns false
    /// when the button is unavailable or pacing blocks; <paramref name="beforeClick"/> runs only when it fires.
    /// </summary>
    public static bool Click(Plugin plugin, AtkComponentButton* button, string action, Action? beforeClick = null)
    {
        if (button == null || !button->IsEnabled || button->OwnerNode == null) return false;
        var node = &button->OwnerNode->AtkResNode;
        var evt = node->AtkEventManager.Event;
        for (var n = 0; evt != null && n < 64; n++, evt = evt->NextEvent)
        {
            if (evt->State.EventType != AtkEventType.ButtonClick || evt->Listener == null) continue;
            if (!plugin.Pacing.TryAcquire(action)) return false;
            var copy = *evt;
            var data = new AtkEventData();
            beforeClick?.Invoke();
            evt->Listener->ReceiveEvent(AtkEventType.ButtonClick, checked((int)evt->Param), &copy, &data);
            return true;
        }
        throw new InvalidOperationException("Expected button click event is unavailable: " + action);
    }
}
