using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MarketPilot.Core.Game;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Game;

/// <summary>One paced history visit owned by the surrounding retainer run. No transaction or retry.</summary>
public sealed unsafe class RetainerSaleHistory(Plugin plugin, ulong retainer, string name, Action runGuard)
{
    private readonly RetainerNavigation navigation = new(plugin);
    private ulong character;
    private uint world;
    private nint address;
    private ushort addonId;
    private DateTimeOffset openedAt, nextRead, stableAt;
    private RetainerHistoryRow[]? previous;
    private bool closeSent;
    private HashSet<NativeUi.Window> before = [];

    public RunStep[] Steps() =>
    [
        new($"Open sale history: {name}", Open, TimeSpan.FromSeconds(20)),
        new($"Read sale history: {name}", Capture, TimeSpan.FromSeconds(15)),
        new($"Close sale history: {name}", Close, TimeSpan.FromSeconds(15)),
        new($"Return from sale history: {name}", Returned, TimeSpan.FromSeconds(20)),
    ];

    private AtkUnitBase* Window() => Plugin.GameGui.GetAddonByName<AtkUnitBase>("RetainerHistory");

    private void Guard()
    {
        runGuard();
        if (plugin.Halt.IsHalted || plugin.CurrentCharacter?.ContentId != character || Plugin.PlayerState.CurrentWorld.RowId != world)
            throw new InvalidOperationException("History character/world changed or run stopped.");
        var manager = RetainerManager.Instance();
        var active = manager == null || !manager->IsReady ? null : manager->GetActiveRetainer();
        if (active == null || !active->Available || active->RetainerId != retainer || active->NameString != name)
            throw new InvalidOperationException("Active retainer changed during history capture.");
    }

    private StepResult Open()
    {
        runGuard();
        character = plugin.CurrentCharacter?.ContentId ?? 0;
        world = Plugin.PlayerState.CurrentWorld.RowId;
        if (character == 0 || world != Plugin.PlayerState.HomeWorld.RowId)
            throw new InvalidOperationException("Read retainer history on the home world only.");
        Guard();
        if (navigation.AdvanceTalk(name)) return StepResult.Wait;
        var addon = Window();
        if (addon != null && addon->IsVisible) throw new InvalidOperationException("Sale history was already open; inspect it before restarting.");
        if (!navigation.MenuReady(retainer)) return StepResult.Wait;
        before = NativeUi.Visible().ToHashSet();
        if (!navigation.SelectMenu(2382, retainer)) return StepResult.Wait;
        openedAt = DateTimeOffset.UtcNow;
        return StepResult.Done;
    }

    private AtkUnitBase* CheckedWindow()
    {
        var addon = Window();
        if (addon == null || !addon->IsVisible || !addon->IsReady) return null;
        if (addon->AtkValuesCount != 3 || addon->AtkValues == null ||
            (addon->AtkValues[0].Type & AtkValueType.TypeMask) != AtkValueType.UInt ||
            (addon->AtkValues[1].Type & AtkValueType.TypeMask) is not (AtkValueType.String or AtkValueType.ConstString) ||
            addon->AtkValues[1].String.ToString() != name || addon->AtkValues[0].UInt > 20)
            throw new InvalidDataException("RetainerHistory identity/layout changed; no history imported.");
        if (address != 0 && ((nint)addon != address || addon->Id != addonId))
            throw new InvalidOperationException("History window was replaced during capture.");
        if (NativeUi.Visible().Any(w => !before.Contains(w) && w.Address != (nint)addon))
            throw new InvalidOperationException("Another window opened during history capture; inspect it before restarting.");
        address = (nint)addon; addonId = addon->Id;
        return addon;
    }

    private StepResult Capture()
    {
        Guard();
        var now = DateTimeOffset.UtcNow;
        if (now - openedAt < TimeSpan.FromSeconds(2) || now < nextRead) return StepResult.Wait;
        nextRead = now.AddMilliseconds(500);
        var addon = CheckedWindow();
        if (addon == null) return StepResult.Wait;
        var stage = AtkStage.Instance();
        if (stage == null) return StepResult.Wait;
        // D-049: RetainerHistory uses the tail of the shared ItemSearch arrays, not rendered row order.
        var numbers = stage->GetNumberArrayData(NumberArrayType.ItemSearch);
        var strings = stage->GetStringArrayData(StringArrayType.ItemSearch);
        if (numbers == null || strings == null || numbers->Size != 1145 || strings->Size != 903 ||
            numbers->IntArray == null || strings->StringArray == null)
            throw new InvalidDataException("Sale-history backing array layout changed.");
        var count = (int)addon->AtkValues[0].UInt;
        if (numbers->IntArray[1003] != count) return StepResult.Wait;
        var values = new ReadOnlySpan<int>(numbers->IntArray + 1005, count * 7).ToArray();
        var text = new string[count * 5];
        for (var i = 0; i < text.Length; i++)
        {
            var ptr = strings->StringArray[803 + i].Value;
            var length = 0;
            if (ptr != null) while (length < 2048 && ptr[length] != 0) length++;
            if (length == 2048) throw new InvalidDataException("Sale-history string exceeds the verified bound.");
            text[i] = ptr == null ? "" : SeString.Parse(new ReadOnlySpan<byte>(ptr, length)).TextValue;
        }
        var rows = RetainerHistoryRows.Decode(count, values, text, now, id => plugin.Items.Get(id)?.Name);
        if (previous == null || !previous.SequenceEqual(rows)) { previous = rows; stableAt = now; return StepResult.Wait; }
        if (now - stableAt < TimeSpan.FromSeconds(1)) return StepResult.Wait;
        var added = plugin.Observations.History.ImportWindow(character, Worlds.HomeName,
            retainer, name, rows, now);
        plugin.Decisions.Record("Sale history", "Captured", $"{rows.Length} verified rows; {added} new window records. Buyer and actual sale time recorded; display only.", retainer: name);
        return StepResult.Done;
    }

    private StepResult Close()
    {
        Guard();
        var addon = Window();
        if (addon == null || !addon->IsVisible)
        {
            if (closeSent) return StepResult.Done;
            throw new InvalidOperationException("History disappeared before our close.");
        }
        if (closeSent) return StepResult.Wait;
        addon = CheckedWindow();
        if (addon == null || !plugin.Pacing.TryAcquire("Close retainer sale history")) return StepResult.Wait;
        closeSent = true;
        if (!addon->Close(true)) throw new InvalidOperationException("History close rejected; no retry.");
        return StepResult.Wait;
    }

    private StepResult Returned()
    {
        Guard();
        if (navigation.AdvanceTalk(name)) return StepResult.Wait;
        return navigation.MenuReady(retainer) ? StepResult.Done : StepResult.Wait;
    }
}
