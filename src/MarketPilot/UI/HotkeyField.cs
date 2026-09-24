using System;
using Dalamud.Bindings.ImGui;
using MarketPilot.Core.Config;
using MarketPilot.Game;

namespace MarketPilot.UI;

/// <summary>A hotkey shown with Set and Clear buttons; Set captures the next key combination. Shared by Settings and the welcome guide.</summary>
public sealed class HotkeyField(Plugin plugin)
{
    private string? capturingFor;

    public void Cancel()
    {
        if (capturingFor != null) plugin.Input.CancelCapture();
        capturingFor = null;
    }

    public void Draw(string label, Hotkey current, Action<Hotkey> set)
    {
        if (capturingFor == label && plugin.Input.IsCapturing)
        {
            ImGui.TextUnformatted("Press a key combo… (Esc cancels)");
            return;
        }
        if (capturingFor == label) capturingFor = null; // capture finished or cancelled

        ImGui.TextUnformatted(InputWatcher.Describe(current));
        ImGui.SameLine();
        if (ImGui.SmallButton($"Set##{label}"))
        {
            capturingFor = label;
            plugin.Input.BeginCapture(h =>
            {
                set(h);
                plugin.Decisions.Record("Settings", "Hotkey set", $"{label} = {InputWatcher.Describe(h)}");
                plugin.MarkDirty();
            });
        }
        ImGui.SameLine();
        if (ImGui.SmallButton($"Clear##{label}"))
        {
            set(new Hotkey());
            plugin.MarkDirty();
        }
    }
}
