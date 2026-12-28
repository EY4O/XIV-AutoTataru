using System;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using Lumina.Excel.Sheets;
using MarketPilot.Core.Shops;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Game;

/// <summary>Optional IPC only: does not install plugins or own their code.</summary>
public sealed class Travel(Plugin plugin)
{
    private bool ownsTravel;
    private bool ownsMovement;
    private bool interacted;
    private bool cityHopSent;
    private DateTimeOffset cityHopAt;
    private uint teleportTarget;
    private DateTimeOffset teleportAt;
    private uint teleportFrom;
    private int interactAttempts;
    private DateTimeOffset interactedAt;
    private DateTimeOffset stoppedAt;
    private ulong lastInteract;
    private DateTimeOffset started;
    public bool IsTravelling => ownsTravel;
    public string? CleanupError { get; private set; }
    public static uint CurrentWorld => Plugin.PlayerState.CurrentWorld.RowId;
    private static bool LifeBusy() => Plugin.PluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy").InvokeFunc();

    public void CheckAvailable()
    {
        bool busy;
        // A companion that is missing or disabled answers with an IPC error; say what to do instead (pre-launch audit).
        try
        {
            busy = LifeBusy();
            _ = Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").InvokeFunc();
        }
        catch (Exception ex) when (ex.GetType().Namespace == "Dalamud.Plugin.Ipc.Exceptions") // IpcNotReadyError and kin
        {
            throw new InvalidOperationException("World travel needs Lifestream and vnavmesh installed and enabled. " +
                "Settings > Plugins shows which one is missing.");
        }
        if (busy) throw new InvalidOperationException("Lifestream is already busy.");
    }

    public StepResult ChangeWorld(uint id)
    {
        var target = Worlds.DataCentreWorlds().FirstOrDefault(w => w.RowId == id);
        if (target.RowId == 0) throw new InvalidOperationException("Only public worlds of the data centre you are on can be visited.");
        if (!ownsTravel)
        {
            if (CurrentWorld == id) return StepResult.Done;
            if (LifeBusy()) throw new InvalidOperationException("Lifestream is already busy.");
            var name = target.Name.ExtractText();
            if (!Plugin.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC").InvokeFunc(name))
                throw new InvalidOperationException("Lifestream cannot visit " + name);
            if (!plugin.Pacing.TryAcquire("Start world travel: " + name)) return StepResult.Wait;
            ownsTravel = true; started = DateTimeOffset.UtcNow;
            Plugin.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").InvokeAction(name);
            return StepResult.Wait;
        }
        if (LifeBusy() || CurrentWorld != id || DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(3)) return StepResult.Wait;
        ownsTravel = false;
        RememberArrival();
        return StepResult.Done;
    }

    public unsafe StepResult OpenNearbyBoard(BuyingGame buying, bool allowMovement)
    {
        if (buying.Ready)
        {
            Remember(); StopMovement();
            interacted = false; interactAttempts = 0; cityHopSent = false; pathIdleSince = null; npcApproaches = 0;
            return StepResult.Done;
        }
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return StepResult.Wait;
        // The whole table rather than EventObjects, which did not contain the board the user was standing at
        // (D-068). DataId is only an obsolete alias for BaseId, so the ids were never the problem.
        var board = Plugin.ObjectTable.Where(o => o.IsTargetable && BoardIds.Contains(o.BaseId))
            .OrderBy(o => Vector3.DistanceSquared(player.Position, o.Position)).FirstOrDefault();
        if (board == null)
        {
            // Arriving on another world drops you at the aetheryte, out of range of the board's object. Walk to where
            // a board stood in this territory before, then look again (D-077).
            if (allowMovement && plugin.Configuration.BoardSpots.TryGetValue(Plugin.ClientState.TerritoryType, out var spot))
            {
                var target = new Vector3(spot.X, spot.Y, spot.Z);
                if (Vector3.Distance(player.Position, target) > 8)
                    return WalkToBoard(player.Position, target, "the market board's usual spot");
            }
            // A board in another zone (New versus Old Gridania, say) cannot be walked to: vnavmesh paths within a
            // zone, so this needs aethernet travel and is not something the run can do for itself yet (D-078).
            var elsewhere = plugin.Configuration.BoardSpots.Count > 0 &&
                !plugin.Configuration.BoardSpots.ContainsKey(Plugin.ClientState.TerritoryType);
            // The game's own teleport first (D-082): no plugin needed to reach a city whose board we know.
            if (allowMovement && Teleport("No market board in this zone.") is { } waiting) return waiting;

            // The user's own Lifestream command, for anywhere the teleport cannot reach. Optional: empty does nothing.
            var command = plugin.Settings.Buying.ArrivalCommand.Trim();
            if (allowMovement && command.Length > 0)
            {
                if (!cityHopSent)
                {
                    if (LifeBusy()) return StepResult.Wait;
                    if (!plugin.Pacing.TryAcquire("Lifestream: " + command)) return StepResult.Wait;
                    cityHopSent = true;
                    cityHopAt = DateTimeOffset.UtcNow;
                    Plugin.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").InvokeAction(command);
                    plugin.Decisions.Record("Buy", "Travelling to the market city",
                        $"No market board in this zone; asking Lifestream for \"{command}\". This teleports, at the usual fee.");
                    return StepResult.Wait;
                }
                // Give the teleport time to land: the step's own deadline bounds a failed one.
                if (LifeBusy() || DateTimeOffset.UtcNow - cityHopAt < TimeSpan.FromSeconds(6)) return StepResult.Wait;
            }
            // The details are for the log file; the player gets one thing to do (D-135).
            Plugin.Log.Information($"[Travel] No market board in reach in territory {Plugin.ClientState.TerritoryType}; boards known in " +
                $"[{string.Join(", ", plugin.Configuration.BoardSpots.Keys)}]. Nearest objects: {Nearby(player)}");
            throw new InvalidOperationException(plugin.Configuration.BoardSpots.Count == 0
                ? "I don't know where any market board is yet. Open one in any city once, then start again."
                : elsewhere
                    ? "There is no market board that I know in this zone. Open this city's market board once, or go to a city where " +
                      "you have opened one, then start again."
                    : "I can't see a market board near you. Open one yourself, then start again.");
        }
        if (Vector3.Distance(player.Position, board.Position) > 3)
        {
            if (!allowMovement) throw new InvalidOperationException("Open the market board first. Only a route that travels walks to it.");
            return WalkToBoard(player.Position, board.Position, "the market board");
        }
        pathIdleSince = null; npcApproaches = 0;
        if (ownsMovement) { StopMovement(); stoppedAt = DateTimeOffset.UtcNow; }
        // The game ignores an interact sent while the character is still settling from pathfinding.
        if (DateTimeOffset.UtcNow - stoppedAt < TimeSpan.FromMilliseconds(750)) return StepResult.Wait;
        // One interact is not enough: a main-city board ignored the first (D-069). Retry on the shared pacing, log
        // what the game returned, and give up with the geometry rather than waiting out the step deadline in silence.
        if (!interacted || DateTimeOffset.UtcNow - interactedAt > TimeSpan.FromSeconds(3))
        {
            var target = TargetSystem.Instance();
            if (target == null || board.Address == IntPtr.Zero) throw new InvalidOperationException("Market board unavailable.");
            var distance = Vector3.Distance(player.Position, board.Position);
            if (interactAttempts >= 5)
                throw new InvalidOperationException($"The market board did not open after {interactAttempts} attempts: " +
                    $"{board.Name.TextValue} base={board.BaseId} at {distance:F1}y, hitbox {board.HitboxRadius:F1}, " +
                    $"in view range {target->IsObjectInViewRange((GameObject*)board.Address)}, last result {lastInteract}. " +
                    "Open it by hand and restart.");
            if (!plugin.Pacing.TryAcquire("Open market board")) return StepResult.Wait;
            interacted = true;
            interactedAt = DateTimeOffset.UtcNow;
            interactAttempts++;
            // Each retry uses a different documented entry point, so the log always says which one a board accepted.
            var obj = (GameObject*)board.Address;
            var how = interactAttempts switch
            {
                1 => "interact without the line-of-sight check",
                2 => "target, then interact without the line-of-sight check",
                3 => "interact with the line-of-sight check",
                _ => "open object interaction",
            };
            switch (interactAttempts)
            {
                // D-071: a main-city board refused the line-of-sight variant three times, then opened at once without
                // it. City boards stand behind counters, and the client's own check is stricter than IsObjectInViewRange.
                case 1: lastInteract = target->InteractWithObject(obj, false); break;
                case 2: target->Target = obj; lastInteract = target->InteractWithObject(obj, false); break;
                case 3: lastInteract = target->InteractWithObject(obj, true); break;
                default: target->OpenObjectInteraction(obj); lastInteract = 0; break;
            }
            plugin.Decisions.Record("Buy", "Board interact", $"Attempt {interactAttempts} ({how}): result {lastInteract}; " +
                $"{board.Name.TextValue} base={board.BaseId} at {distance:F1}y, hitbox {board.HitboxRadius:F1}, " +
                $"in view range {target->IsObjectInViewRange(obj)}.");
        }
        return StepResult.Wait;
    }

    /// <summary>
    /// Walks to a board. A path that ends short of it is started again, to where the board really stands, up to three
    /// times, as for an NPC; before D-130 the run waited out the whole two-minute step instead.
    /// </summary>
    private StepResult WalkToBoard(Vector3 from, Vector3 target, string what)
    {
        if (!ownsMovement) return Approach(target, what);
        if (PathBusy()) { pathIdleSince = null; return StepResult.Wait; }
        pathIdleSince ??= DateTimeOffset.UtcNow;
        if (DateTimeOffset.UtcNow - pathIdleSince < TimeSpan.FromMilliseconds(1500)) return StepResult.Wait;
        if (++npcApproaches > 3)
            throw new InvalidOperationException($"The path to {what} ended {Vector3.Distance(from, target):F1} yalms away. " +
                "Open the market board yourself, then start again.");
        StopMovement(); pathIdleSince = null;
        return StepResult.Wait;
    }

    /// <summary>Market board EObjName rows in the installed game data, not another plugin's list.</summary>
    private static readonly uint[] BoardIds = [2000073, 2000402, 2000440, 2000442, 2010285];

    /// <summary>
    /// What the object table actually holds near the player, so "no board nearby" is diagnosable from the log rather
    /// than guessed at. Names and ids only; nothing is targeted or interacted with.
    /// </summary>
    private static string Nearby(Dalamud.Game.ClientState.Objects.Types.IGameObject player)
    {
        var rows = Plugin.ObjectTable
            .Select(o => (Object: o, Distance: Vector3.Distance(player.Position, o.Position)))
            .Where(row => row.Distance <= 30)
            .OrderBy(row => row.Distance).Take(8)
            .Select(row => $"{row.Object.Name.TextValue} kind={row.Object.ObjectKind} base={row.Object.BaseId} " +
                $"targetable={row.Object.IsTargetable} {row.Distance:F1}y");
        var text = string.Join("; ", rows);
        return text.Length == 0 ? "none within 30 yalms." : text + ".";
    }

    /// <summary>
    /// Limsa Lominsa Lower Decks in the installed TerritoryType sheet (its aetheryte, row 8, is looked up at run time).
    /// The user's preferred market city: when a teleport is needed, it goes here first if its board is known (D-087).
    /// </summary>
    private const uint PreferredCity = 129;

    /// <summary>This zone has a main aetheryte and a board we have opened, so a world visit from it lands next to one.</summary>
    private bool IsMarketCity(uint territory) => plugin.Configuration.BoardSpots.ContainsKey(territory) &&
        Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>().Any(a => a.IsAetheryte && a.Territory.RowId == territory);

    /// <summary>
    /// Before a world visit. A visit lands in the city it leaves from, so leaving from Ul'dah with no board known there
    /// cost a teleport on arrival (D-087). Teleport to a market city first, Limsa preferred, while still at home.
    /// When no such city can be reached, travel from here as before and let the arrival handle it.
    /// </summary>
    public StepResult ReachMarketCity()
    {
        if (teleportTarget == 0 && IsMarketCity(Plugin.ClientState.TerritoryType)) return StepResult.Done;
        if (Teleport($"World visits land in the city they leave from, and no board is known in territory " +
                     $"{Plugin.ClientState.TerritoryType}.") is { } waiting) return waiting;
        plugin.Decisions.Record("Buy", "Travelling from here",
            "No attuned city with a known market board to teleport to first; the arrival will look for one instead.");
        return StepResult.Done;
    }

    /// <summary>
    /// Teleports to the aetheryte of a city whose market board we already know, using the game's own Telepo — the same
    /// call the teleport menu makes (D-082). Returns null when this cannot help, so the caller can try its fallbacks.
    /// Destinations come from the game's Aetheryte sheet matched to a learned board, never from a hardcoded list;
    /// Limsa is only preferred among them (D-087).
    /// </summary>
    private unsafe StepResult? Teleport(string reason)
    {
        var telepo = Telepo.Instance();
        var targets = plugin.Configuration.BoardSpots.Keys;
        if (telepo == null || targets.Count == 0) return null;
        if (teleportTarget != 0)
        {
            // In flight until the zone actually changes: a cast plus a loading screen takes well over the few seconds
            // the condition flags take to settle, and re-sending a real teleport in between fired it three times
            // in one stop (D-083).
            var elapsed = DateTimeOffset.UtcNow - teleportAt;
            var inFlight = Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.Casting] ||
                telepo->ActiveTeleportRequest;
            if (Plugin.ClientState.TerritoryType == teleportFrom)
            {
                // Still casting or loading: leave it alone. Otherwise the cast was interrupted — moving cancels it —
                // and after a grace period it is worth one more try rather than waiting out the step (D-084).
                if (inFlight || elapsed < TimeSpan.FromSeconds(12)) return StepResult.Wait;
                teleportTarget = 0;
                plugin.Decisions.Record("Buy", "Teleport did not start",
                    $"Still in territory {teleportFrom} after {elapsed.TotalSeconds:N0}s and nothing is casting; " +
                    "the teleport was interrupted, so it will be sent again.");
                return StepResult.Wait;
            }
            if (inFlight) return StepResult.Wait;
            teleportTarget = 0;
            return StepResult.Wait; // Look for the board again now that we have landed.
        }
        if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.Casting]) return StepResult.Wait;

        var aetherytes = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>();
        var destinations = targets
            .Select(territory => aetherytes.FirstOrDefault(a => a.IsAetheryte && a.Territory.RowId == territory))
            .Where(a => a.RowId != 0).ToDictionary(a => a.RowId);
        if (destinations.Count == 0) return null;

        telepo->UpdateAetheryteList();
        var list = telepo->TeleportList;
        TeleportInfo? choice = null;
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            // Limsa first, as the user asked; then free destinations and favourites, then the cheapest.
            if (!destinations.ContainsKey(entry.AetheryteId)) continue;
            if (choice is not { } best || Rank(entry) < Rank(best)) choice = entry;
        }
        if (choice is not { } target) return null; // Not attuned there: let a fallback try.

        if (!plugin.Pacing.TryAcquire("Teleport to the market city")) return StepResult.Wait;
        teleportTarget = target.AetheryteId;
        teleportFrom = Plugin.ClientState.TerritoryType;
        teleportAt = DateTimeOffset.UtcNow;
        if (!telepo->Teleport(target.AetheryteId, target.SubIndex))
        {
            teleportTarget = 0;
            return null;
        }
        plugin.Decisions.Record("Buy", "Teleporting to the market city",
            $"{reason} Teleporting to {destinations[target.AetheryteId].PlaceName.Value.Name.ExtractText()} " +
            $"(aetheryte {target.AetheryteId}) for " +
            (target.IsFreeAetheryte ? "free" : $"{target.GilCost:N0} gil") + ", using the game's own teleport.");
        return StepResult.Wait;

        long Rank(TeleportInfo entry) => destinations[entry.AetheryteId].Territory.RowId == PreferredCity ? -3
            : entry.IsFreeAetheryte ? -2 : entry.IsFavourite ? -1 : entry.GilCost;
    }

    /// <summary>
    /// How good a teleport to this zone is, ranked like the market teleports: free first, then favourites, then by fee.
    /// Null when the zone has no main aetheryte or the player is not attuned to it.
    /// </summary>
    public static unsafe long? TeleportRank(uint territory)
    {
        var aetheryte = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
            .FirstOrDefault(a => a.IsAetheryte && a.Territory.RowId == territory);
        var telepo = Telepo.Instance();
        if (aetheryte.RowId == 0 || telepo == null) return null;
        telepo->UpdateAetheryteList();
        var list = telepo->TeleportList;
        for (var i = 0; i < list.Count; i++)
            if (list[i].AetheryteId == aetheryte.RowId)
                return list[i].IsFreeAetheryte ? -2 : list[i].IsFavourite ? -1 : list[i].GilCost;
        return null;
    }

    /// <summary>Limsa Lominsa Lower Decks, the city the user prefers when a teleport is needed (D-087).</summary>
    public static uint Preferred => PreferredCity;

    /// <summary>
    /// Walks to this zone's aetheryte before world travel (D-083). Standing at the board instead leaves Lifestream to
    /// teleport to its own city first, which costs a hop out and a hop back at every stop.
    /// </summary>
    public StepResult ReachAetheryte(float within = 12)
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return StepResult.Wait;
        var aetheryte = Plugin.ObjectTable
            .Where(o => o.ObjectKind == ObjectKind.Aetheryte)
            .OrderBy(o => Vector3.DistanceSquared(player.Position, o.Position)).FirstOrDefault();
        // Not loaded, or already there: travelling from here is the caller's problem, not something to walk for.
        if (aetheryte == null) { StopMovement(); return StepResult.Done; }
        if (Vector3.Distance(player.Position, aetheryte.Position) <= within) { StopMovement(); return StepResult.Done; }
        return Approach(aetheryte.Position, "the aetheryte");
    }

    // ---- Reaching a place in another zone (M20c stop 2, D-129) ----

    private static bool IpcError(Exception ex) => ex.GetType().Namespace == "Dalamud.Plugin.Ipc.Exceptions";

    /// <summary>
    /// The aethernet shard or aetheryte Lifestream says the character stands at, or 0: none, or Lifestream is not
    /// there. From Lifestream's public IPC source (GetActiveAetheryte), as the world-travel calls are (D-019).
    /// </summary>
    private static uint ActiveAetheryte()
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<uint>("Lifestream.GetActiveAetheryte").InvokeFunc(); }
        catch (Exception ex) when (IpcError(ex)) { return 0; }
    }

    /// <summary>Lifestream answers, so the aethernet can be asked for. Without it a run teleports and walks.</summary>
    public static bool AethernetAvailable()
    {
        try { _ = Plugin.PluginInterface.GetIpcSubscriber<uint>("Lifestream.GetActiveAetheryte").InvokeFunc(); return true; }
        catch (Exception ex) when (IpcError(ex)) { return false; }
    }

    /// <summary>The gil the game asks for a teleport to this main aetheryte now, or null when the player cannot teleport there.</summary>
    public static unsafe uint? TeleportCost(uint aetheryteId)
    {
        var telepo = Telepo.Instance();
        if (telepo == null) return null;
        telepo->UpdateAetheryteList();
        var list = telepo->TeleportList;
        for (var i = 0; i < list.Count; i++)
            if (list[i].AetheryteId == aetheryteId) return list[i].IsFreeAetheryte ? 0 : list[i].GilCost;
        return null;
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    /// <summary>Yalms past the shard's own distance within which the character is "already there" and just walks.</summary>
    private const float NearEnough = 60;

    private bool aethernetSent, aethernetTried;
    private DateTimeOffset aethernetAt;
    private DateTimeOffset? aetheryteSince;
    private int teleportTries;

    /// <summary>
    /// Brings the character near a place in another zone: the game's own teleport to a main aetheryte (D-082), then,
    /// when the route has one, the aethernet to a shard through Lifestream's public IPC, AethernetTeleportById. Done
    /// means "in the zone and near enough to walk"; the walk itself is <see cref="OpenNpc"/>.
    /// </summary>
    /// <param name="route">From <see cref="PlaceRoutes.Choose"/>, or null when the place is only reachable on foot from here.</param>
    public unsafe StepResult ReachPlace(PlaceRoute? route, uint territory, Vector3 spot, string what)
    {
        var now = DateTimeOffset.UtcNow;
        var here = (uint)Plugin.ClientState.TerritoryType;
        if (teleportTarget != 0)
        {
            // In flight until the zone really changes, exactly as for a market city (D-083, D-084).
            var telepo = Telepo.Instance();
            var inFlight = Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.Casting] ||
                (telepo != null && telepo->ActiveTeleportRequest);
            if (here == teleportFrom)
            {
                if (inFlight || now - teleportAt < TimeSpan.FromSeconds(12)) return StepResult.Wait;
                teleportTarget = 0;
                plugin.Decisions.Record("Currency run", "Teleport did not start", $"Still in territory {teleportFrom} after " +
                    $"{(now - teleportAt).TotalSeconds:N0}s and nothing is casting; the teleport was interrupted, so it is sent again.");
                return StepResult.Wait;
            }
            if (inFlight) return StepResult.Wait;
            teleportTarget = 0;
            return StepResult.Wait;
        }
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null || Plugin.Condition[ConditionFlag.BetweenAreas]) return StepResult.Wait;
        if (aethernetSent)
        {
            if (LifeBusy() || now - aethernetAt < TimeSpan.FromSeconds(3)) return StepResult.Wait;
            aethernetSent = false; aethernetTried = true; ownsTravel = false;
            plugin.Decisions.Record("Currency run", "Aethernet done", $"Lifestream finished. I am in territory {here}, " +
                $"{Flat(player.Position, spot):N0} yalms from {what}.");
        }
        if (here == territory && (route?.Shard == null || aethernetTried || Flat(player.Position, spot) <= route.WalkFrom + NearEnough))
        {
            aethernetTried = false; aetheryteSince = null; teleportTries = 0;
            return StepResult.Done;
        }
        if (route == null) throw new InvalidOperationException($"I know no way to {what} from here. Go there yourself and start again.");
        if (aethernetTried)
            throw new InvalidOperationException($"The aethernet did not bring me to {route.Shard!.Name}. Go to {what} yourself and start again.");

        var inAethernet = route.Shard != null && (here == route.Teleport.Territory || here == route.Shard.Territory);
        if (inAethernet && ActiveAetheryte() != 0)
        {
            if (LifeBusy()) return StepResult.Wait;
            if (!plugin.Pacing.TryAcquire("Aethernet to " + route.Shard!.Name)) return StepResult.Wait;
            var accepted = Plugin.PluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportById").InvokeFunc(route.Shard.Id);
            if (!accepted)
            {
                if (here != territory)
                    throw new InvalidOperationException($"Lifestream refused the aethernet to {route.Shard.Name}. Go to {what} yourself and start again.");
                aethernetTried = true;
                plugin.Decisions.Record("Currency run", "Walking instead", $"Lifestream refused the aethernet to {route.Shard.Name}; I walk from here.");
                return StepResult.Wait;
            }
            aethernetSent = true; aethernetAt = now; ownsTravel = true;
            plugin.Decisions.Record("Currency run", "Aethernet", $"Asked Lifestream for the aethernet to {route.Shard.Name} " +
                $"(aetheryte row {route.Shard.Id}), about {route.WalkFrom:N0} yalms from {what}.");
            return StepResult.Wait;
        }
        if (here != route.Teleport.Territory && here != territory)
        {
            if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.Casting]) return StepResult.Wait;
            var telepo = Telepo.Instance();
            if (telepo == null) throw new InvalidOperationException("The game's teleport is unavailable.");
            telepo->UpdateAetheryteList();
            var list = telepo->TeleportList;
            TeleportInfo? entry = null;
            for (var i = 0; i < list.Count; i++) if (list[i].AetheryteId == route.Teleport.Id) { entry = list[i]; break; }
            if (entry is not { } target)
                throw new InvalidOperationException($"You cannot teleport to {route.Teleport.Name}. Attune to it, or go to {what} yourself.");
            if (teleportTries >= 3) throw new InvalidOperationException($"The teleport to {route.Teleport.Name} did not start after 3 attempts.");
            if (!plugin.Pacing.TryAcquire("Teleport to " + route.Teleport.Name)) return StepResult.Wait;
            teleportTarget = target.AetheryteId; teleportFrom = here; teleportAt = now; teleportTries++;
            if (!telepo->Teleport(target.AetheryteId, target.SubIndex))
            {
                teleportTarget = 0;
                throw new InvalidOperationException($"The game refused the teleport to {route.Teleport.Name}.");
            }
            plugin.Decisions.Record("Currency run", "Teleporting", $"To {route.Teleport.Name} (aetheryte {target.AetheryteId}) for " +
                (target.IsFreeAetheryte ? "free" : $"{target.GilCost:N0} gil") + ", using the game's own teleport, on the way to " + what + ".");
            return StepResult.Wait;
        }
        // In the right aethernet, but Lifestream sees no aetheryte in reach: walk to the nearest one and ask again.
        if (inAethernet)
        {
            var walked = ReachAetheryte(4);
            if (walked != StepResult.Done) return walked;
            aetheryteSince ??= now;
            if (now - aetheryteSince < TimeSpan.FromSeconds(5)) return StepResult.Wait;
            if (here != territory)
                throw new InvalidOperationException($"Lifestream sees no aetheryte here, so I cannot take the aethernet to {route.Shard!.Name}. " +
                    $"Go to {what} yourself and start again.");
            aethernetTried = true;
            plugin.Decisions.Record("Currency run", "Walking instead", $"Lifestream sees no aetheryte in reach, so I walk to {what} from here.");
            return StepResult.Wait;
        }
        throw new InvalidOperationException($"I am in territory {here} and know no way to {what} from here. Go there yourself and start again.");
    }

    /// <summary>Yalms. An NPC answers from about this far; a path that ends at a counter may stop a little short of it.</summary>
    private const float NpcReach = 4, NpcReachAfterPath = 7;
    private DateTimeOffset? pathIdleSince;
    private int npcApproaches;

    /// <summary>
    /// Walks to an NPC of this zone and interacts with it until <paramref name="opened"/> says its window is up (M20c,
    /// D-128). The NPC is found by its base id in the object table, which is the id the recordings showed for the
    /// target (D-127); <paramref name="spot"/> is where it stands, for when it is too far away to be loaded.
    /// </summary>
    public unsafe StepResult OpenNpc(uint npcId, string name, Vector3? spot, Func<bool> opened)
    {
        if (opened())
        {
            StopMovement();
            interacted = false; interactAttempts = 0; pathIdleSince = null; npcApproaches = 0;
            return StepResult.Done;
        }
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) return StepResult.Wait;
        var instead = $"Or stand beside {name} yourself, then start again.";
        var npc = Plugin.ObjectTable.Where(o => o.ObjectKind == ObjectKind.EventNpc && o.BaseId == npcId && o.IsTargetable)
            .OrderBy(o => Vector3.DistanceSquared(player.Position, o.Position)).FirstOrDefault();
        var now = DateTimeOffset.UtcNow;
        if (npc == null)
        {
            if (spot is { } known && Vector3.Distance(player.Position, known) > 8)
            {
                if (!ownsMovement) return Approach(known, name + "'s usual spot", instead);
                // The NPC is too far away to be loaded: walk to where it stands. A path that ends early is started again.
                if (PathBusy()) { pathIdleSince = null; return StepResult.Wait; }
                pathIdleSince ??= now;
                if (now - pathIdleSince < TimeSpan.FromMilliseconds(1500)) return StepResult.Wait;
                if (++npcApproaches > 3)
                    throw new InvalidOperationException($"The path to {name} ended {Vector3.Distance(player.Position, known):F0} yalms " +
                        "from where the NPC stands. Go to the NPC yourself and start again.");
                StopMovement(); pathIdleSince = null;
                return StepResult.Wait;
            }
            Plugin.Log.Information($"[Travel] {name} is not near in territory {Plugin.ClientState.TerritoryType}. Nearest objects: {Nearby(player)}");
            throw new InvalidOperationException(spot == null
                ? $"I don't know where {name} stands yet. Walk near the NPC once, then start again."
                : $"I can't see {name} near you. Go to the NPC yourself, then start again.");
        }
        var distance = Vector3.Distance(player.Position, npc.Position);
        if (distance > NpcReach)
        {
            if (!ownsMovement) return Approach(npc.Position, name, instead);
            // A path can end short of an NPC that stands behind a counter. When vnavmesh has been idle for a moment,
            // interact from where the path ended, if that is near enough.
            if (PathBusy()) { pathIdleSince = null; return StepResult.Wait; }
            pathIdleSince ??= now;
            if (now - pathIdleSince < TimeSpan.FromMilliseconds(1500)) return StepResult.Wait;
            if (distance > NpcReachAfterPath)
            {
                // The first path went to where the game data puts the NPC. Walk again, to where it really stands.
                if (++npcApproaches > 3)
                    throw new InvalidOperationException($"The path to {name} ended {distance:F1} yalms away. " +
                        "Stand beside the NPC and start again.");
                StopMovement(); pathIdleSince = null;
                return StepResult.Wait;
            }
        }
        if (ownsMovement) { StopMovement(); stoppedAt = now; pathIdleSince = null; }
        // The game ignores an interact sent while the character is still settling from pathfinding.
        if (now - stoppedAt < TimeSpan.FromMilliseconds(750)) return StepResult.Wait;
        if (!interacted || now - interactedAt > TimeSpan.FromSeconds(3))
        {
            var target = TargetSystem.Instance();
            if (target == null || npc.Address == IntPtr.Zero) throw new InvalidOperationException($"{name} is unavailable.");
            if (interactAttempts >= 4)
                throw new InvalidOperationException($"{name} did not open a window after {interactAttempts} attempts " +
                    $"(base={npc.BaseId}, {distance:F1}y away, last result {lastInteract}). Talk to the NPC by hand and start again.");
            if (!plugin.Pacing.TryAcquire("Talk to " + name)) return StepResult.Wait;
            interacted = true;
            interactedAt = now;
            interactAttempts++;
            // The same documented entry points as for a market board (D-069, D-071), in the same order.
            var obj = (GameObject*)npc.Address;
            var how = interactAttempts switch
            {
                1 => "interact without the line-of-sight check",
                2 => "target, then interact without the line-of-sight check",
                3 => "interact with the line-of-sight check",
                _ => "open object interaction",
            };
            switch (interactAttempts)
            {
                case 1: lastInteract = target->InteractWithObject(obj, false); break;
                case 2: target->Target = obj; lastInteract = target->InteractWithObject(obj, false); break;
                case 3: lastInteract = target->InteractWithObject(obj, true); break;
                default: target->OpenObjectInteraction(obj); lastInteract = 0; break;
            }
            plugin.Decisions.Record("Currency run", "NPC interact", $"Attempt {interactAttempts} ({how}): result {lastInteract}; " +
                $"{npc.Name.TextValue} base={npc.BaseId} at {distance:F1}y.");
        }
        return StepResult.Wait;
    }

    private static bool PathBusy() =>
        Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning").InvokeFunc() ||
        Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress").InvokeFunc();

    /// <summary>Walks to a position with vnavmesh, once, and waits for it to arrive.</summary>
    private StepResult Approach(Vector3 target, string what,
        string instead = "Or walk there and open the market board yourself, then start again.")
    {
        if (ownsMovement) return StepResult.Wait;
        bool ready;
        // Buy here walks too now (D-124) and does not check the companions first: say what is missing, not an IPC error.
        try { ready = Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").InvokeFunc(); }
        catch (Exception ex) when (ex.GetType().Namespace == "Dalamud.Plugin.Ipc.Exceptions")
        {
            throw new InvalidOperationException($"Walking to {what} needs vnavmesh installed and enabled. " + instead);
        }
        if (!ready) return StepResult.Wait;
        if (Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning").InvokeFunc() ||
            Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress").InvokeFunc())
            throw new InvalidOperationException("vnavmesh is already busy.");
        if (!plugin.Pacing.TryAcquire("Start movement to " + what)) return StepResult.Wait;
        ownsMovement = true;
        if (!Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo")
            .InvokeFunc(target, false, 2.5f)) throw new InvalidOperationException("No route to " + what + ".");
        return StepResult.Wait;
    }

    /// <summary>Notes where a world visit put us, since Lifestream chooses the city, not the run (D-080).</summary>
    private void RememberArrival()
    {
        var territory = Plugin.ClientState.TerritoryType;
        if (territory == 0 || plugin.Configuration.ArrivalTerritory == territory) return;
        plugin.Configuration.ArrivalTerritory = territory;
        plugin.MarkDirty();
        plugin.Decisions.Record("Buy", "Arrival zone learned",
            $"World visits land in territory {territory}. A board must be known there for a route to reach one; " +
            (plugin.Configuration.BoardSpots.ContainsKey(territory) ? "one already is." : "none is yet."));
    }

    /// <summary>
    /// A board the player opened by hand, outside any run (M18e, D-123): its position is learned the same way, so a
    /// route can travel without a first buy at a board. Only a board within reach counts, since the window is open
    /// because the player is standing at one. Reads the object table; nothing is targeted or interacted with.
    /// </summary>
    public void RememberOpenedBoard() => Remember(OpenedByHandReach);

    /// <summary>Yalms. A board farther away than this is not taken to be the one the player opened.</summary>
    private const float OpenedByHandReach = 10;

    /// <summary>Records where the board we just opened stands, so the same city on another world can be reached.</summary>
    private void Remember(float? within = null)
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        var territory = Plugin.ClientState.TerritoryType;
        if (player == null || territory == 0) return;
        var board = Plugin.ObjectTable.Where(o => BoardIds.Contains(o.BaseId))
            .OrderBy(o => Vector3.DistanceSquared(player.Position, o.Position)).FirstOrDefault();
        if (board == null) return;
        if (within is { } reach && Vector3.Distance(player.Position, board.Position) > reach) return;
        var spots = plugin.Configuration.BoardSpots;
        if (spots.TryGetValue(territory, out var known) &&
            Vector3.Distance(new(known.X, known.Y, known.Z), board.Position) < 5) return;
        spots[territory] = new() { X = board.Position.X, Y = board.Position.Y, Z = board.Position.Z, SeenAt = DateTimeOffset.UtcNow };
        plugin.MarkDirty();
        plugin.Decisions.Record("Buy", "Board location learned",
            $"A market board in territory {territory} stands at {board.Position.X:F0}, {board.Position.Z:F0}; " +
            "the same city on another world can now be walked to.");
    }

    private void StopMovement()
    {
        if (!ownsMovement) return;
        // Cancel our pending path computation before stopping movement, so it cannot restart later.
        var error = Cleanup.Attempt(
            () => Plugin.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Nav.PathfindCancelAll").InvokeAction(),
            () => Plugin.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction());
        if (error != null) throw error;
        ownsMovement = false;
    }
    public void Stop()
    {
        CleanupError = null;
        try { StopMovement(); }
        catch (Exception ex) { CleanupError = "Movement stop unresolved: " + ex.Message; Plugin.Log.Warning(CleanupError); }
        if (ownsTravel)
        {
            try { Plugin.PluginInterface.GetIpcSubscriber<object>("Lifestream.Abort").InvokeAction(); ownsTravel = false; }
            catch (Exception ex) { CleanupError = "Travel stop unresolved: " + ex.Message; Plugin.Log.Warning(CleanupError); }
        }
        interacted = false;
        interactAttempts = 0;
        cityHopSent = false;
        teleportTarget = 0;
        pathIdleSince = null;
        npcApproaches = 0;
        aethernetSent = false; aethernetTried = false; aetheryteSince = null; teleportTries = 0;
    }
}
