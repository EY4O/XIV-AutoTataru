using System;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;

namespace MarketPilot.Game;

/// <summary>Adds actions for the clicked inventory item, independent of the hover cache.</summary>
public sealed class InventoryContextMenu : IDisposable
{
    private readonly IContextMenu contextMenu;
    private readonly Plugin plugin;
    private readonly PriceCommand pricing;
    private bool disposed;

    public InventoryContextMenu(IContextMenu contextMenu, Plugin plugin, PriceCommand pricing)
    {
        this.contextMenu = contextMenu;
        this.plugin = plugin;
        this.pricing = pricing;
        contextMenu.OnMenuOpened += OnMenuOpened;
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
        if (disposed || args.MenuType != ContextMenuType.Inventory ||
            args.Target is not MenuTargetInventory { TargetItem: { } item } || item.IsEmpty || item.IsCollectable)
            return;

        // Copy values now: inventory pointers and the hovered item may change before the click.
        var itemId = item.BaseItemId;
        var hq = item.IsHq;
        if (plugin.Items.Get(itemId) is not { IsMarketable: true }) return;

        args.AddMenuItem(new MenuItem
        {
            Name = "AutoTataru: Scan prices",
            PrefixChar = 'M',
            OnClicked = _ => { if (!disposed) pricing.Start(itemId, hq, scan: true); },
        });
        args.AddMenuItem(new MenuItem
        {
            Name = "AutoTataru: Add to sell list",
            PrefixChar = 'M',
            OnClicked = _ =>
            {
                if (!disposed)
                    plugin.AddItem(itemId, hq, plugin.Configuration.HoverAddsToCharacterList, "Inventory context menu");
            },
        });
    }

    public void Dispose()
    {
        disposed = true;
        contextMenu.OnMenuOpened -= OnMenuOpened;
    }
}
