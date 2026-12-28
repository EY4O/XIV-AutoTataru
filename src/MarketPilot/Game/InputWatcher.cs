using System;
using System.Linq;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Plugin.Services;
using MarketPilot.Core.Config;
using MarketPilot.Core.Game;

namespace MarketPilot.Game;

/// <summary>
/// Polls hovered item and hotkeys once per frame (IFramework.Update). Hotkeys fire on the
/// press edge only, so holding a key does not repeat.
/// </summary>
public sealed class InputWatcher : IDisposable
{
    private static readonly TimeSpan HoverMemory = TimeSpan.FromSeconds(30);

    private static readonly VirtualKey[] NonCaptureKeys =
    [
        VirtualKey.CONTROL, VirtualKey.LCONTROL, VirtualKey.RCONTROL,
        VirtualKey.SHIFT, VirtualKey.LSHIFT, VirtualKey.RSHIFT,
        VirtualKey.MENU, VirtualKey.LMENU, VirtualKey.RMENU,
        VirtualKey.LBUTTON, VirtualKey.RBUTTON, VirtualKey.MBUTTON,
        VirtualKey.XBUTTON1, VirtualKey.XBUTTON2, VirtualKey.ESCAPE,
    ];

    private readonly IFramework framework;
    private readonly IGameGui gameGui;
    private readonly IKeyState keyState;
    private readonly Func<SellingSettings> settings;

    private bool addWasDown;
    private bool stopWasDown;
    private HoveredItemId? lastHovered;
    private DateTime lastHoveredAt;

    public InputWatcher(IFramework framework, IGameGui gameGui, IKeyState keyState, Func<SellingSettings> settings)
    {
        this.framework = framework;
        this.gameGui = gameGui;
        this.keyState = keyState;
        this.settings = settings;
        framework.Update += OnUpdate;
    }

    public event Action<HoveredItemId>? AddHoveredPressed;
    public event Action? StopPressed;

    /// <summary>Invoked with the captured hotkey while <see cref="BeginCapture"/> is active.</summary>
    private Action<Hotkey>? captureCallback;

    public bool IsCapturing => captureCallback != null;

    /// <summary>Current hover, or the last one seen within the past 30 s (so chat commands still work).</summary>
    public HoveredItemId? CurrentOrRecentHover()
    {
        var now = HoveredItemId.Decode(gameGui.HoveredItem);
        if (now != null) return now;
        return lastHovered != null && DateTime.UtcNow - lastHoveredAt <= HoverMemory ? lastHovered : null;
    }

    public void BeginCapture(Action<Hotkey> onCaptured) => captureCallback = onCaptured;

    public void CancelCapture() => captureCallback = null;

    public static string Describe(Hotkey hotkey)
    {
        if (!hotkey.IsBound) return "Unbound";
        var mods = (hotkey.Ctrl ? "Ctrl+" : "") + (hotkey.Shift ? "Shift+" : "") + (hotkey.Alt ? "Alt+" : "");
        return mods + ((VirtualKey)hotkey.KeyCode).ToString();
    }

    private void OnUpdate(IFramework _)
    {
        var hovered = HoveredItemId.Decode(gameGui.HoveredItem);
        if (hovered != null)
        {
            lastHovered = hovered;
            lastHoveredAt = DateTime.UtcNow;
        }

        var s = settings();
        if (Edge(IsStopDown(s), ref stopWasDown))
        {
            CancelCapture();
            addWasDown = IsDown(s.AddHoveredItemHotkey);
            StopPressed?.Invoke();
            return;
        }
        // A held stop binding must not become an add action or a captured binding.
        if (stopWasDown) return;
        if (captureCallback != null)
        {
            PollCapture();
            return;
        }

        if (Edge(IsDown(s.AddHoveredItemHotkey), ref addWasDown) && CurrentOrRecentHover() is { } item)
            AddHoveredPressed?.Invoke(item);
    }

    private static bool Edge(bool down, ref bool wasDown)
    {
        var pressed = down && !wasDown;
        wasDown = down;
        return pressed;
    }

    private bool IsDown(Hotkey hotkey) => Readable(hotkey) && hotkey.Pressed(keyState[hotkey.KeyCode],
        keyState[VirtualKey.CONTROL], keyState[VirtualKey.SHIFT], keyState[VirtualKey.MENU]);

    /// <summary>The stop also works while other modifier keys are held; the rule and its one exception are in Core (D-130).</summary>
    private bool IsStopDown(SellingSettings s) => Readable(s.EmergencyStopHotkey) && s.EmergencyStopHotkey.PressedLoosely(
        keyState[s.EmergencyStopHotkey.KeyCode], keyState[VirtualKey.CONTROL], keyState[VirtualKey.SHIFT],
        keyState[VirtualKey.MENU], s.AddHoveredItemHotkey);

    private bool Readable(Hotkey hotkey) => hotkey.IsBound && keyState.IsVirtualKeyValid(hotkey.KeyCode);

    private void PollCapture()
    {
        if (keyState[VirtualKey.ESCAPE])
        {
            captureCallback = null;
            return;
        }

        var key = keyState.GetValidVirtualKeys()
            .Where(k => !NonCaptureKeys.Contains(k))
            .FirstOrDefault(k => keyState[k]);
        if (key == VirtualKey.NO_KEY) return;

        var captured = new Hotkey
        {
            KeyCode = (int)key,
            Ctrl = keyState[VirtualKey.CONTROL],
            Shift = keyState[VirtualKey.SHIFT],
            Alt = keyState[VirtualKey.MENU],
        };
        var callback = captureCallback;
        captureCallback = null;
        // Treat the capturing press as already down so it doesn't fire the action immediately.
        addWasDown = stopWasDown = true;
        callback?.Invoke(captured);
    }

    public void Dispose() => framework.Update -= OnUpdate;
}
