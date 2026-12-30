using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Meitou.SquadAutonomy;

sealed partial class AutonomySystem
{
    sealed class Route(CharacterId actor, Vector3 origin, long tick)
    {
        public readonly CharacterId Actor = actor;
        public readonly Vector3 Origin = origin;
        public readonly HashSet<CharacterId> Tried = [];
        public CharacterId Merchant = CharacterId.None;
        public long Deadline = tick + 1800;
        public long Retry;
        public bool Returning;
        public bool Collected, Opening;
        public int LastCount = -1;
    }

    // Use the same command as the dialogue trade effect after walking into talking range.
    static readonly Type? TradeEffect = typeof(OpenTrade).Assembly.GetType("Meitou.Simulation.Trading.OpenTradeNow");
    Route? _route;

    void CheckArrival(World world)
    {
        if (_route is not { Returning: false } route || route.Merchant.IsNone) return;
        var settings = SquadAutonomyMod.Settings;
        if (world.Players.Seats.Count != 1 || !settings.TradeRunner || !settings.AutoSell ||
            string.IsNullOrWhiteSpace(settings.SellList) || string.IsNullOrWhiteSpace(settings.RunnerSquad))
        {
            _route = null;
            return;
        }
        if (route.Opening)
        {
            // Complete each stack as soon as the engine publishes it, before the worker resumes its job.
            if (world.Tick % 30 != 0 && world.Systems.OfType<TradeSystem>().FirstOrDefault() is { } trading &&
                trading.PublishTrade() is { } view && view.Customer == route.Actor && view.Trader == route.Merchant)
                RunTradeRoute(world, trading, settings);
            return;
        }
        if (!world.Characters.TryResolveNext(route.Actor, out int a) || !world.Characters.TryResolveNext(route.Merchant, out int b)) return;
        var table = world.Characters;
        if (Vector3.DistanceSquared(table.Next[a].Position, table.Next[b].Position) > 20 * 20 ||
            table.Cold(a) is not { IsPlayer: true, InCombat: false, IsImprisoned: false } actor ||
            world.Squads.Find(actor.SquadId) is not { Autonomous: true } party || party.AutonomyOwner != modId || !Manageable(party) ||
            party.Leader != route.Actor || !party.Name.Equals(settings.RunnerSquad.Trim(), StringComparison.OrdinalIgnoreCase) ||
            table.Cold(b) is not { IsPlayer: false, InCombat: false, IsImprisoned: false } npc || npc.Faction == party.Faction ||
            AggroSystem.IsEnemy(population.Relations, party.Faction, npc.Faction) ||
            world.Systems.OfType<TradeSystem>().FirstOrDefault()?.PublishTrade() != null ||
            TradeEffect == null || Activator.CreateInstance(TradeEffect, route.Actor, route.Merchant) is not SimCommand open) return;
        route.Opening = true;
        route.Retry = world.Tick + 90;
        enqueue(open with { Tick = world.Tick + 1 });
    }

    long _nextRun;
    readonly Dictionary<string, bool> _merchantTypes = [];

    bool ProductMatches(string record, string name, string key) =>
        record == key || name.Equals(key, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(data.Find(record)?.BaseName, key, StringComparison.OrdinalIgnoreCase);

    bool Merchant(Squad squad)
    {
        if (!_merchantTypes.TryGetValue(squad.TemplateId, out bool ok))
            _merchantTypes[squad.TemplateId] = ok = data.Find(squad.TemplateId) is { Type: Meitou.Data.Fcs.FcsRecordType.SquadTemplate } r
                && SquadTemplate.From(r).HasShop;
        return ok;
    }

    bool RunTradeRoute(World world, TradeSystem trading, AutonomySettings settings)
    {
        if (TradeEffect == null || !settings.TradeRunner || !settings.AutoSell || string.IsNullOrWhiteSpace(settings.RunnerSquad)
            || string.IsNullOrWhiteSpace(settings.SellList) || world.Tick < _nextRun) return false;
        var active = trading.PublishTrade(world, world.Players.Seats[0]);
        var groups = world.Squads.All.Where(s => s.Faction == world.Player.Faction && Manageable(s)
            && !s.Dead && s.Name.Equals(settings.RunnerSquad.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        var table = world.Characters;
        if (groups.Length != 1 || !groups[0].Autonomous || groups[0].AutonomyOwner != modId ||
            !table.TryResolveNext(groups[0].Leader, out int slot) || table.Cold(slot) is not { IsPlayer: true, Inventory: { } bag } cold
            || !table.Next[slot].Alive || cold.InCombat || cold.IsImprisoned || cold.Medical is { Incapacitated: true } or { Dead: true })
        {
            _route = null;
            return false;
        }

        var party = groups[0];
        var actor = party.Leader;
        if (_route?.Actor != actor) _route = null;
        if (active != null && (active.Customer != actor || _route?.Merchant != active.Trader)) return false;
        var at = table.Next[slot].Position;
        if (_route == null && (cold.OrderQueue.Count > 0 || _members?.GetValueOrDefault(actor).OffWork == true)) return false;
        var route = _route ??= new Route(actor, at, world.Tick);
        const StringSplitOptions split = StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries;
        var sell = settings.SellList.Split(';', split);
        var keep = settings.ShoppingList.Split(';', split);
        bool Wanted(string record, string name) => sell.Any(k => ProductMatches(record, name, k)) && !keep.Any(k => ProductMatches(record, name, k));
        int count = bag.Items.Where(x => x.Section is "main" or "backpack_content" && x.StolenFrom < 0 && x.Contents == null && !x.LockedOn && Wanted(x.Record, x.Name)).Sum(x => x.Quantity);
        void Finish()
        {
            _route = null;
            _nextRun = world.Tick + 300;
        }
        void Return()
        {
            route.Returning = true;
            route.Deadline = world.Tick + 5400;
            enqueue(new MoveOrder([actor], route.Origin) { Tick = world.Tick + 1 });
        }
        if (route.Returning)
        {
            if (Vector3.Distance(at, route.Origin) < 15 || world.Tick >= route.Deadline) Finish();
            return true;
        }
        if (active != null)
        {
            if (count != route.LastCount) route.Deadline = world.Tick + 150;
            route.LastCount = count;
            if (count > 0 && world.Tick < route.Deadline && table.TryResolveNext(active.Trader, out int vendor) &&
                Vector3.DistanceSquared(at, table.Next[vendor].Position) <= 35 * 35 && ShopOrder(world, active, party) is SellItem sale)
                enqueue(sale with { Quantity = sale.Item.Quantity });
            else
            {
                enqueue(new CloseTrade() { Tick = world.Tick + 1 });
                route.Merchant = CharacterId.None;
                if (count == 0) Return();
                else route.LastCount = -1;
            }
            return true;
        }
        if (!route.Merchant.IsNone)
        {
            if (!route.Opening && cold.OrderQueue.Count != 0) route.Retry = world.Tick + 90;
            if (world.Tick < route.Deadline && world.Tick < route.Retry) return true;
            route.Merchant = CharacterId.None;
        }
        if (count == 0 && !route.Collected && route.Tried.Count == 0 && world.Tick < route.Deadline)
        {
            foreach (var m in world.Machines.All.Where(m => Vector3.DistanceSquared(m.Position, route.Origin) <= 500 * 500
                && world.Buildings.Find(m.Site) is { Complete: true, Destroyed: false } site && site.Owner == party.Faction)
                .OrderBy(m => Vector3.DistanceSquared(m.Position, at)))
            {
                int index = m.Storage?.Items.FindIndex(x => x.StolenFrom < 0 && x.Contents == null && !x.LockedOn && Wanted(x.Record, x.Name)) ?? -1;
                if (index < 0 && !(m.Output is { Count: > 0 } output && Wanted(output.Recipe.Item, data.Find(output.Recipe.Item)?.Name ?? ""))) continue;
                if (Vector3.Distance(at, m.Position) > 25)
                {
                    if (cold.OrderQueue.Count == 0 && world.Tick >= route.Retry)
                    {
                        enqueue(new MoveOrder([actor], m.Position) { Tick = world.Tick + 1 });
                        route.Retry = world.Tick + 150;
                    }
                    return true;
                }
                enqueue(new TakeFromMachine(actor, m.Site, index < 0 ? -2 : -1, Math.Max(0, index), 10) { Tick = world.Tick + 1 });
                route.Collected = true;
                return true;
            }
        }
        if (count > 0)
        {
            float best = Math.Clamp(settings.RunnerRange, 100, 20000);
            foreach (var s in world.Squads.All)
            {
                if (s.Dead || s.Faction < 0 || s.Money <= 0 && s.Shop != null || s.Faction == party.Faction || route.Tried.Contains(s.Leader) ||
                    !table.TryResolveNext(s.Leader, out int other) || !table.Next[other].Alive ||
                    table.Cold(other) is not { IsPlayer: false, InCombat: false, IsImprisoned: false, FormerVendor: false } npc ||
                    npc.Medical is { Incapacitated: true } or { Dead: true } ||
                    AggroSystem.IsEnemy(population.Relations, party.Faction, s.Faction)) continue;
                float distance = Vector3.Distance(route.Origin, table.Next[other].Position);
                if (distance > best || !Merchant(s)) continue;
                route.Merchant = s.Leader;
                best = distance;
            }
            if (!route.Merchant.IsNone)
            {
                route.Tried.Add(route.Merchant);
                route.Retry = world.Tick + 90;
                route.Deadline = world.Tick + 5400;
                route.Opening = false;
                if (table.TryResolveNext(route.Merchant, out int destination))
                    enqueue(new MoveOrder([actor], table.Next[destination].Position) { Tick = world.Tick + 1 });
                return true;
            }
        }
        if (route.Tried.Count != 0 || Vector3.Distance(at, route.Origin) > 15) Return();
        else Finish();
        return true;
    }
}
