using System.Collections.Generic;
using System.Linq;

namespace Bdgd.OpenDss;

// Fixes the conductors (phases and neutral) of the BT network where the BDGD registry is inconsistent: a service
// drop on phase C hanging from an AB segment, a consumer phase-to-neutral on a drop without neutral, a segment
// registered with the neutral only... In OpenDSS those conductors are left floating, with loads on them, and the
// power flow diverges or collapses to zero.
//
// 1. From the secondary of each transformer, finds which conductors reach each BT bus (BFS through the segments,
//    switches and drops, each carrying the conductors it has).
// 2. Least change to the network: each line keeps the conductors it has that reach it, a phase that does not reach
//    it is replaced by one that does, and it gains the neutral its downstream loads use (a line registered with the
//    neutral only gets the phases used below it). With consistent data nothing changes.
// 3. A load still on a conductor that does not reach its bus is moved to the conductors that do (the power and
//    the energy are kept; only the phase changes).
internal sealed class BtPhaseRepair
{
    public sealed record Line(string Name, string Bus1, string Bus2, string Nodes, int CarriedCount);
    public sealed record Load(string Key, string Bus, string Nodes, string Phases, string Conn);
    public sealed record LoadFix(string Nodes, string Phases, string Conn);

    // Lines and loads whose connection changes; the others stay as in the BDGD.
    public Dictionary<string, string> LineNodes { get; } = [];
    public Dictionary<string, LoadFix> Loads { get; } = [];
    public List<string> Unfixable { get; } = [];

    // roots: secondary bus of each transformer and the conductors it delivers.
    public static BtPhaseRepair Compute(IEnumerable<(string Bus, string Nodes)> roots, IReadOnlyList<Line> lines, IReadOnlyList<Load> loads)
    {
        var fix = new BtPhaseRepair();
        var adjacency = new Dictionary<string, List<(Line Line, string Other)>>();
        foreach (var l in lines)
        {
            Add(adjacency, l.Bus1, (l, l.Bus2));
            Add(adjacency, l.Bus2, (l, l.Bus1));
        }

        // BFS from all the transformers: tree edges oriented from the transformer to the consumers
        var avail = new Dictionary<string, HashSet<int>>();
        var order = new List<string>();
        var parent = new Dictionary<string, (Line Line, string From)>();
        var queue = new Queue<string>();
        foreach (var (bus, nodes) in roots)
        {
            if (!avail.TryGetValue(bus, out var set)) { avail[bus] = set = []; queue.Enqueue(bus); order.Add(bus); }
            set.UnionWith(Parse(nodes));
        }
        while (queue.Count > 0)
        {
            var u = queue.Dequeue();
            foreach (var (line, v) in adjacency.GetValueOrDefault(u) ?? [])
            {
                if (avail.ContainsKey(v)) continue;
                avail[v] = [];
                parent[v] = (line, u);
                order.Add(v);
                queue.Enqueue(v);
            }
        }

        // Conductors used by the loads at each bus and below it
        var need = new Dictionary<string, HashSet<int>>();
        foreach (var load in loads.Where(x => avail.ContainsKey(x.Bus)))
            (need.TryGetValue(load.Bus, out var s) ? s : need[load.Bus] = []).UnionWith(Parse(load.Nodes));
        for (int i = order.Count - 1; i >= 0; i--)
            if (parent.TryGetValue(order[i], out var p) && need.TryGetValue(order[i], out var below))
                (need.TryGetValue(p.From, out var s) ? s : need[p.From] = []).UnionWith(below);

        // Top-down: each tree line carries what it has and what is needed below, limited to what arrives upstream
        foreach (var v in order)
        {
            if (!parent.TryGetValue(v, out var p)) continue;
            var upstream = avail[p.From];
            var original = Parse(p.Line.Nodes).Take(p.Line.CarriedCount).ToHashSet();
            // Least change to the network: a line with phases only gains the neutral its loads use; a line with no
            // phase (registered with the neutral only) gets the phases used below it
            var below = (need.GetValueOrDefault(v) ?? []).Where(upstream.Contains).ToList();
            var carried = original.Where(upstream.Contains).ToHashSet();
            carried.UnionWith(original.Any(n => n is >= 1 and <= 3) ? below.Where(n => n > 3) : below);
            // A phase that does not arrive is replaced by one that does (the line keeps its number of phases)
            foreach (var missing in original.Where(n => n is >= 1 and <= 3 && !upstream.Contains(n)))
            {
                var spare = upstream.Where(n => n is >= 1 and <= 3 && !carried.Contains(n)).Order().FirstOrDefault();
                if (spare > 0) carried.Add(spare);
            }
            if (!carried.Any(n => n is >= 1 and <= 3))
            {
                avail[v] = original;   // nothing usable upstream: keep the BDGD connection
                continue;
            }
            avail[v] = carried;
            if (!carried.SetEquals(original)) fix.LineNodes[p.Line.Name] = Format(carried);
        }

        foreach (var load in loads)
        {
            if (!avail.TryGetValue(load.Bus, out var a)) continue;
            var nodes = Parse(load.Nodes);
            if (nodes.All(a.Contains)) continue;
            var moved = Move(load, nodes, a);
            if (moved is null) fix.Unfixable.Add(load.Key);
            else fix.Loads[load.Key] = moved;
        }
        return fix;
    }

    // Moves the load to the conductors available at its bus, keeping its kind when possible.
    private static LoadFix? Move(Load load, List<int> nodes, HashSet<int> available)
    {
        var phases = nodes.Where(n => n is >= 1 and <= 3).ToList();
        var free = available.Where(n => n is >= 1 and <= 3).Order().ToList();
        bool neutral = nodes.Contains(4) && load.Conn == "Wye";

        // Phases that arrive stay; the missing ones go to free phases not used yet
        var kept = phases.Where(available.Contains).ToList();
        var spare = new Queue<int>(free.Except(kept));
        while (kept.Count < phases.Count && spare.Count > 0) kept.Add(spare.Dequeue());

        if (neutral && available.Contains(4) && kept.Count == phases.Count)
            return new LoadFix(Format([.. kept, 4]), load.Phases, load.Conn);
        if (neutral && phases.Count == 1 && free.Count >= 2)
        {
            // Phase-to-neutral without neutral: between two phases (delta)
            var pair = kept.Concat(free.Except(kept)).Take(2).ToList();
            return new LoadFix(Format(pair), "1", "Delta");
        }
        if (!neutral && kept.Count == phases.Count)
            return new LoadFix(Format(kept.Concat(nodes.Where(n => n > 3 && available.Contains(n)))), load.Phases, load.Conn);
        if (!neutral && load.Phases == "3" && free.Count == 2)
            return new LoadFix(Format(free), "1", "Delta");   // three-phase load on a two-phase network
        if (free.Count >= 1 && available.Contains(4))
            return new LoadFix(Format([free[0], 4]), "1", "Wye");
        return null;
    }

    private static void Add(Dictionary<string, List<(Line, string)>> adjacency, string bus, (Line, string) edge)
    {
        if (bus.Length == 0) return;
        (adjacency.TryGetValue(bus, out var list) ? list : adjacency[bus] = []).Add(edge);
    }

    private static List<int> Parse(string nodes)
        => [.. nodes.Split('.', System.StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];

    // Phases in ascending order, then the neutral: "1.2.4"
    private static string Format(IEnumerable<int> nodes)
        => string.Join('.', nodes.Distinct().OrderBy(n => n > 3 ? 10 + n : n));
}
