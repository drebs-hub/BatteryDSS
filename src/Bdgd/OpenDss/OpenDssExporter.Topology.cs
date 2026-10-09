using System;
using System.Collections.Generic;
using System.Linq;

namespace Bdgd.OpenDss;

// Topology of the feeder: isolated elements, primary voltages of the MT nodes, empty transformers and the
// inputs of the BT phase repair (see OpenDssExporter.cs for the conversion flow).
public sealed partial class OpenDssExporter
{
    // ===================== Topology =====================

    // Inputs of BtPhaseRepair: the transformer secondaries, the BT lines (switches carry only their first
    // PhaseCount conductors, as written) and the BT loads.
    private static BtPhaseRepair BuildRepair(List<Trafo> trafos, HashSet<string> isolated, List<BdgdRow> ssdbt,
        List<BdgdRow> unsebt, List<BdgdRow> ramlig, IEnumerable<(BdgdRow Row, string Key)> loads)
    {
        var roots = new List<(string Bus, string Nodes)>();
        foreach (var t in trafos.Where(t => !isolated.Contains(t.Id)))
        {
            var secondary = BdgdCodes.NodesSecondary(t.Eq["LIG_FAS_S"]);
            if (secondary == null) continue;
            var tertiary = BdgdCodes.NodesTertiary(t.Eq["LIG_FAS_T"]);
            // The neutral (node 4) always exists at the secondary: every transformer gets its grounding reactor there
            roots.Add((t.Un.S("PAC_2"), (tertiary is null or "XX" ? secondary : $"{secondary}.{tertiary}") + ".4"));
        }

        var lines = new List<BtPhaseRepair.Line>();
        foreach (var (rows, prefix) in new[] { (ssdbt, "SBT"), (unsebt, "CBT"), (ramlig, "RBT") })
            foreach (var r in rows)
            {
                string name = $"{prefix}_{r.S("COD_ID")}";
                var nodes = BdgdCodes.Nodes(r["FAS_CON"]);
                if (nodes == null || isolated.Contains(name)) continue;
                int carried = prefix == "CBT" ? BdgdCodes.PhaseCount(r["FAS_CON"]) ?? 0 : nodes.Split('.').Length;
                lines.Add(new BtPhaseRepair.Line(name, r.S("PAC_1"), r.S("PAC_2"), nodes, carried));
            }

        var bt = new List<BtPhaseRepair.Load>();
        foreach (var (row, key) in loads)
        {
            string fasCon = row.S("FAS_CON");
            var nodes = BdgdCodes.Nodes(fasCon);
            var phases = BdgdCodes.LoadPhases(fasCon);
            if (nodes != null && phases != null)
                bt.Add(new BtPhaseRepair.Load(key, row.S("PAC"), nodes, phases, BdgdCodes.LoadConnection(fasCon)));
        }
        return BtPhaseRepair.Compute(roots, lines, bt);
    }

    // Elements not connected to the feeder head (Utils.elem_isolados): both ends outside the component of PAC_INI.
    // Open switches count as connections here, as in the Python code.
    private static HashSet<string> IsolatedElements(string pacIni,
        List<BdgdRow> ssdmt, List<BdgdRow> ssdbt, List<BdgdRow> ramlig, List<BdgdRow> unsemt, List<BdgdRow> unsebt,
        List<Trafo> trafos, List<Regulator> regs, List<BdgdRow> pip, List<BdgdRow> ucbt, List<BdgdRow> ucmt,
        List<BdgdRow> ugbt, List<BdgdRow> ugmt, Action<string> warn)
    {
        var elements = new List<(string Name, string Pac1, string Pac2)>();
        elements.AddRange(ssdmt.Select(r => ("SMT_" + r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        elements.AddRange(ssdbt.Select(r => ("SBT_" + r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        elements.AddRange(ramlig.Select(r => ("RBT_" + r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        elements.AddRange(unsemt.Select(r => ("CMT_" + r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        elements.AddRange(unsebt.Select(r => ("CBT_" + r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        elements.AddRange(trafos.Select(t => (t.Id, t.Un.S("PAC_1"), t.Un.S("PAC_2"))));
        elements.AddRange(regs.Select(r => ("REG_" + r.Id, r.Un.S("PAC_1"), r.Un.S("PAC_2"))));
        elements.AddRange(pip.Select(r => ("BT_IP" + r.S("COD_ID"), r.S("PAC"), "")));
        elements.AddRange(ucbt.Select(r => ("BT_" + r.S("RAMAL"), r.S("PAC"), "")));
        elements.AddRange(ucmt.Select(r => ("MT_" + r.S("PN_CON"), r.S("PAC"), "")));
        elements.AddRange(ugbt.Select(r => (r.S("CEG_GD"), r.S("PAC"), "")));
        elements.AddRange(ugmt.Select(r => (r.S("CEG_GD"), r.S("PAC"), "")));

        var sets = new UnionFind();
        foreach (var (_, a, b) in elements)
        {
            if (a.Length > 0) sets.Add(a);
            if (b.Length > 0) sets.Add(b);
            if (a.Length > 0 && b.Length > 0) sets.Union(a, b);
        }
        if (!sets.Contains(pacIni))
        {
            warn($"PAC_INI {pacIni} is not connected to any element: isolated elements not checked");
            return [];
        }
        var root = sets.Find(pacIni);
        bool Connected(string pac) => pac.Length > 0 && sets.Contains(pac) && sets.Find(pac) == root;
        return [.. elements.Where(e => !Connected(e.Pac1) && !Connected(e.Pac2)).Select(e => e.Name)];
    }

    // Primary voltage (kV, line) of the MT nodes (Utils.seq_eletrica): BFS from PAC_INI through MT segments, closed
    // switches, transformers, regulators and MT consumers. The secondary of a transformer gets its TEN_LIN_SE.
    private static Dictionary<string, double> PrimaryVoltages(string pacIni, double kvBase, List<BdgdRow> ssdmt,
        List<BdgdRow> unsemt, List<Trafo> trafos, List<BdgdRow> unremt, List<BdgdRow> ucmt)
    {
        var adjacency = new Dictionary<string, List<string>>();
        void Edge(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0) return;
            (adjacency.TryGetValue(a, out var la) ? la : adjacency[a] = []).Add(b);
            (adjacency.TryGetValue(b, out var lb) ? lb : adjacency[b] = []).Add(a);
        }
        foreach (var r in ssdmt) Edge(r.S("PAC_1"), r.S("PAC_2"));
        foreach (var r in unsemt.Where(r => r.S("P_N_OPE") == "F")) Edge(r.S("PAC_1"), r.S("PAC_2"));
        foreach (var t in trafos) Edge(t.Un.S("PAC_1"), t.Un.S("PAC_2"));
        foreach (var r in unremt) Edge(r.S("PAC_1"), r.S("PAC_2"));
        _ = ucmt;   // MT consumers are leaves (PAC only): they take the voltage of their node

        var secondary = new Dictionary<string, double>();
        foreach (var t in trafos) secondary.TryAdd(t.Un.S("PAC_2"), t.Un.D("TEN_LIN_SE"));

        var kv = new Dictionary<string, double> { [pacIni] = kvBase };
        var queue = new Queue<string>([pacIni]);
        while (queue.Count > 0)
        {
            var u = queue.Dequeue();
            if (!adjacency.TryGetValue(u, out var next)) continue;
            foreach (var v in next)
            {
                if (kv.ContainsKey(v)) continue;
                kv[v] = secondary.TryGetValue(v, out var sec) ? sec : kv[u];
                queue.Enqueue(v);
            }
        }
        return kv;
    }

    // Transformers with no consumer or IP, or whose consumers have no energy (Utils.create_df_trafos_vazios).
    private static HashSet<string> EmptyTransformers(List<Trafo> trafos, List<BdgdRow> ucbt, List<BdgdRow> pip)
    {
        var energy = new Dictionary<string, double>();
        foreach (var r in ucbt.Concat(pip))
            energy[r.S("UNI_TR_MT")] = energy.GetValueOrDefault(r.S("UNI_TR_MT")) + TotalEnergy(r);
        return [.. trafos.Select(t => t.BaseId).Where(id => !energy.TryGetValue(id, out var e) || e == 0)];
    }

    private sealed class UnionFind
    {
        private readonly Dictionary<string, string> parent = [];

        public bool Contains(string x) => parent.ContainsKey(x);

        public void Add(string x) => parent.TryAdd(x, x);

        public string Find(string x)
        {
            while (parent[x] != x) x = parent[x] = parent[parent[x]];
            return x;
        }

        public void Union(string a, string b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[ra] = rb;
        }
    }
}
