using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Bdgd.OpenDss;

// OpenDSS text of each element (linecodes, lines, transformers, regulators, meters, loads, generators,
// bus coordinates), as written by bdgd2opendss except for the deviations listed in OpenDssExporter.cs.
public sealed partial class OpenDssExporter
{
    // ===================== Element strings =====================

    // SEGCON -> one linecode per number of conductors (1 to 4).
    private static IEnumerable<string> LineCodes(BdgdRow r)
    {
        double r1 = r.D("R1");
        if (BdgdCodes.Resistance(r["R_REGUL"] ?? "0") is double regulatory && regulatory > 0 && regulatory < r1) r1 = regulatory;
        for (int n = 1; n <= 4; n++)
            yield return $"New \"Linecode.{r.S("COD_ID")}_{n}\" nphases={n} basefreq=60 " +
                         $"r1={F(r1, 4)} x1={F(r.D("X1"), 4)} units=km normamps={F(r.D("CMAX"), 2)}";
        yield return "";
    }

    private string LineText(string layer, BdgdRow r, bool reversed, HashSet<string> thirdParty, HashSet<string> isolated,
        BtPhaseRepair? repair, Action<string> warn)
    {
        var (prefix, bt) = layer switch
        {
            "SSDMT" => ("SMT", false),
            "UNSEMT" => ("CMT", false),
            "SSDBT" => ("SBT", true),
            "UNSEBT" => ("CBT", true),
            _ => ("RBT", true),
        };
        string name = $"{prefix}_{r.S("COD_ID")}";
        if (isolated.Contains(name)) return "";

        string fasCon = r.S("FAS_CON");
        bool switchLine = layer.StartsWith("UNSE", StringComparison.Ordinal);
        int? phases = bt && !switchLine ? BdgdCodes.WireCount(fasCon) : BdgdCodes.PhaseCount(fasCon);
        string? nodes = BdgdCodes.Nodes(fasCon);
        if (phases is null or 0 || nodes == null)
        {
            warn($"Line.{name}: unknown FAS_CON '{fasCon}', left out");
            return $"! Line.{name} left out: unknown FAS_CON '{fasCon}'";
        }
        if (repair is not null)
        {
            if (repair.LineNodes.TryGetValue(name, out var fixedNodes))
            {
                nodes = fixedNodes;
                phases = nodes.Split('.').Length;
            }
            // AX/BX/CX: the Python table gives 3 wires for 2 nodes ("1.4"); OpenDSS would complete the third
            // conductor on node 3, a phantom phase left floating. The line carries the nodes it declares.
            else if (bt && !switchLine) phases = Math.Min(phases.Value, nodes.Split('.').Length);
        }

        string bus1 = r.S("PAC_1"), bus2 = r.S("PAC_2");
        if (reversed && prefix is "SMT" or "CMT") (bus1, bus2) = (bus2, bus1);
        string buses = $"bus1=\"{bus1}.{nodes}\" bus2=\"{bus2}.{nodes}\"";

        if (switchLine)
        {
            string text = $"New \"Line.{name}\" phases={phases} {buses} r1=0.001 r0=0.001 x1=0 x0=0 c1=0 c0=0 switch=T length=0.001";
            return r.S("P_N_OPE") == "A" ? $"!{text}\n! Chave MT em estado ABERTO" : text;
        }

        double length = r.D("COMP") / 1000;
        if (prefix == "RBT" && opt.LimitServiceDrop && length > 0.03) length = 0.03;
        string code = opt.NeutralizeThirdPartyNetworks
                      && ((prefix is "RBT" or "SBT" && thirdParty.Contains(r.S("UNI_TR_MT"))) || (prefix == "SMT" && r.S("POS") != "PD"))
            ? "r1=0.001 r0=0.001 x1=0 x0=0 c1=0 c0=0 switch=T"
            : $"linecode=\"{r.S("TIP_CND")}_{phases}\"";
        return $"New \"Line.{name}\" phases={phases} {buses} {code} length={F(length, 9)} units=km";
    }

    // Transformer.adapting_string_variables + full_string.
    private string TransformerText(Trafo t, double kvBase, bool empty, List<(string Bus, string From)> mrtCoords, Action<string> warn)
    {
        var un = t.Un;
        var eq = t.Eq;
        string comment = empty ? "!" : "";
        string phases = BdgdCodes.LoadPhases(un["FAS_CON_P"]) ?? "?";
        double kva = BdgdCodes.Kva(eq["POT_NOM"]) ?? double.NaN;
        string n1 = BdgdCodes.NodesPrimary(eq["LIG_FAS_P"]) ?? "?";
        string n2 = BdgdCodes.NodesSecondary(eq["LIG_FAS_S"]) ?? "?";
        string n3 = BdgdCodes.NodesTertiary(eq["LIG_FAS_T"]) ?? "?";
        string connP = BdgdCodes.Connection(eq["LIG_FAS_P"]) ?? "?";
        string connS = BdgdCodes.Connection(eq["LIG_FAS_S"]) ?? "?";
        string connT = BdgdCodes.Connection(eq["LIG_FAS_T"]) ?? "?";
        int windings = BdgdCodes.WindingCount(un["TIP_TRAFO"]) ?? 2;
        double kv1Value = BdgdCodes.Kv(eq["TEN_PRI"]) ?? kvBase;
        double kv2 = un.D("TEN_LIN_SE");
        string bus1 = un.S("PAC_1"), bus2 = un.S("PAC_2"), id = t.Id;
        if (phases == "?" || double.IsNaN(kva) || kva == 0 || n1 == "?" || n2 == "?" || double.IsNaN(kv2))
        {
            warn($"Transformer.TRF_{id}: incomplete data (FAS_CON_P, POT_NOM, LIG_FAS_P/S or TEN_LIN_SE), left out");
            return $"! Transformer.TRF_{id} left out: incomplete data";
        }

        // Primary/secondary voltages as declared by ProgGeoPerdas
        string kv1, kv2Text = N(kv2);
        if (connP == "Wye" && (phases == "1" || n1.Contains('4')))
        {
            if (kv2 > 1)
            {
                kv1 = F(kv1Value / Sqrt3, 13);
                if (connS == "Wye") kv2Text = F(kv2 / Sqrt3, 13);
            }
            else kv1 = F(kvBase / Sqrt3, 13);
        }
        else if (kv2 < 1) kv1 = N(kvBase);
        else
        {
            kv1 = N(kv1Value);
            if (connS == "Wye") kv2Text = F(kv2 / Sqrt3, 13);
        }

        bool threeWire = n3.Contains('4') || n2 == "1.2.4";   // center-tapped secondary
        n1 = GroundedMtNeutral(n1);
        string kvs, buses, kvas, conns, mrt = "";
        if (un.D("MRT") == 1)   // single-wire earth return: the primary goes through a 15 kΩ/km line to the ground
        {
            string mrtBus = $"MRT_{bus1}TRF_{id}";
            mrtCoords.Add((mrtBus, bus1));
            if (threeWire)
            {
                kvs = $"{kv1} {N(kv2 / 2)} {N(kv2 / 2)}";
                kvas = $"{N(kva)} {N(kva)} {N(kva)}";
                buses = $"\"{mrtBus}.{n1}\" \"{bus2}.{n2}\" \"{bus2}.{n3}\" ";
                conns = $"{connP} {connS} {connT}";
            }
            else
            {
                kvs = $"{kv1} {kv2Text}";
                buses = $"\"{mrtBus}.{n1}\" \"{bus2}.{n2}\"";
                kvas = $"{N(kva)} {N(kva)}";
                conns = $"{connP} {connS}";
            }
            var lc = new StringBuilder();
            for (int n = 1; n <= 4; n++)
                lc.Append($"{comment}New \"Linecode.LC_MRT_TRF_{id}_{n}\" nphases={n} basefreq=60 r1=15000 x1=0 units=km normamps=0\n");
            lc.Append($"{comment}New \"Line.Resist_MRT_TRF_{id}\" phases=1 bus1=\"{bus1}.{n1}\" bus2=\"{mrtBus}.{n1}\" " +
                      $"linecode=\"LC_MRT_TRF_{id}_1\" length=0.001 units=km");
            mrt = "\n" + lc;
        }
        else if (un.S("TIP_TRAFO") == "T")
        {
            kvs = $"{kv1} {kv2Text}";
            buses = $"\"{bus1}.{n1}\" \"{bus2}.{n2}\"";
            kvas = $"{N(kva)} {N(kva)}";
            conns = $"{connP} {connS}";
        }
        else if (threeWire)
        {
            kvs = $"{kv1} {N(kv2 / 2)} {N(kv2 / 2)}";
            kvas = $"{N(kva)} {N(kva)} {N(kva)}";
            buses = n3 is "4.1" or "4.2" or "4.3"
                ? $"\"{bus1}.{n1}\" \"{bus2}.{n2}\" \"{bus2}.{n3}\" "
                : $"\"{bus1}.{n1}\" \"{bus2}.{n2}\" \"{bus2}\" ";
            conns = $"{connP} {connS} {connT}";
            windings = 3;
        }
        else
        {
            kvs = $"{kv1} {kv2Text}";
            buses = $"\"{bus1}.{n1}\" \"{bus2}.{n2}\"";
            kvas = $"{N(kva)} {N(kva)}";
            conns = $"{connP} {connS}";
        }

        string taps = "";
        if (opt.UseTransformerTaps)
        {
            string tap = N(un.D("TAP"));
            taps = windings > 2 ? $"taps=[1.0 {tap} {tap}] " : $"taps=[1.0 {tap}] ";
        }

        // Third-party transformers (POS != PD) have no losses in the ANEEL methodology
        double total = un.D0("PER_TOT"), noLoad = un.D0("PER_FER");
        if (un.S("POS") != "PD") total = noLoad = 0;
        string losses = $"%loadloss={F((total - noLoad) / (10 * kva), 6)} %noloadloss={F(noLoad / (10 * kva), 6)}";
        return $"{comment}New \"Transformer.TRF_{id}\" phases={phases} windings={windings} buses=[{buses}] conns=[{conns}] " +
               $"kvs=[{kvs}] {taps} kvas=[{kvas}] {losses}\n" +
               $"{comment}New \"Reactor.TRF_{id}_R\" phases=1 bus1={bus2}.4 R=15 X=0 basefreq=60{mrt}\n";
    }

    private static string RegulatorText(Regulator r, bool reversed, Dictionary<string, double> primaryKv, double? maxTarget,
        double capAbove, Action<string> warn)
    {
        var eq = r.Eq;
        var un = r.Un;
        string bus1 = un.S("PAC_1"), bus2 = un.S("PAC_2"), id = r.Id;
        double kv1 = primaryKv.GetValueOrDefault(bus1, double.NaN);
        string n1 = BdgdCodes.Nodes(eq["LIG_FAS_P"]) ?? "?", n2 = BdgdCodes.Nodes(eq["LIG_FAS_S"]) ?? "?";
        string connP = BdgdCodes.Connection(eq["LIG_FAS_P"]) ?? "?", connS = BdgdCodes.Connection(eq["LIG_FAS_S"]) ?? "?";
        int phases = BdgdCodes.PhaseCount(eq["LIG_FAS_P"]) ?? 0;
        double kva = BdgdCodes.Kva(eq["POT_NOM"]) ?? double.NaN;
        if (double.IsNaN(kv1) || phases == 0 || n1 == "?" || n2 == "?" || double.IsNaN(kva) || kva == 0)
        {
            warn($"Transformer.REG_{id}: incomplete data or not connected to the feeder head, left out");
            return $"! Transformer.REG_{id} left out: incomplete data";
        }

        // Mixed registry (Copel: LIG_FAS_P = AN, LIG_FAS_S = AB in closed-delta banks): a unit rated for the phase
        // voltage on one side and placed across two phases on the other collapses the feeder. The unit uses the
        // connection of the regulated side (secondary) on both windings.
        if (connP != connS && connS is "Wye" or "Delta")
        {
            (n1, connP) = (n2, connS);
            phases = BdgdCodes.PhaseCount(eq["LIG_FAS_S"]) ?? phases;
        }

        string kvs = connP == "Wye" ? $"{F(kv1 / Sqrt3, 3)} {F(kv1 / Sqrt3, 3)}" : $"{N(kv1)} {N(kv1)}";
        double ptRatio = n2 is "1.2" or "2.3" or "3.1" or "1.2.3" ? kv1 * 10 : kv1 * 10 / Sqrt3;
        string buses = reversed ? $"\"{bus2}.{n2}\" \"{bus1}.{n1}\"" : $"\"{bus1}.{n1}\" \"{bus2}.{n2}\"";
        double total = eq.D0("PER_TOT"), noLoad = eq.D0("PER_FER");
        double registered = eq.D("TEN_REG");
        double target = maxTarget is double cap && registered > capAbove ? Math.Min(registered, cap) : registered;
        string losses = $"%loadloss={N((total - noLoad) / (10 * kva))} %noloadloss={N(noLoad / (10 * kva))}";
        var text = $"New \"Transformer.REG_{id}\" phases={phases} windings=2 buses=[{buses}] conns=[{connP} {connS} ] " +
                   $"kvs=[{kvs}] kvas=[{N(kva)} {N(kva)}] xhl={N(eq.D("XHL"))} {losses}\n" +
                   $"New \"Regcontrol.REG_{id}\" transformer=\"REG_{id}\" winding=2 vreg={N(target * 100)} band=2 " +
                   $"ptratio={N(ptRatio)} \n";
        if (connP != "Delta")
            text += $"New \"Reactor.TRF_{id}_P\" phases=1 bus1=\"{bus1}.4\" R=15 X=0 basefreq=60 \n" +
                    $"New \"Reactor.TRF_{id}_S\" phases=1 bus1=\"{bus2}.4\" R=15 X=0 basefreq=60";
        return text;
    }

    // EnergyMeters.name_em / elem_em (barramento): one meter on each branch leaving PAC_INI.
    private static string MeterText(string elem, string id, string yearCode, double kvBase, List<Regulator> regs)
    {
        string prefix = kvBase <= 1 ? "B--" : kvBase <= 25 ? "A4-" : "A3a";
        string? element = elem switch
        {
            "SEGMMT" => $"Line.SMT_{id}",
            "SEGMBT" => $"Line.SBT_{id}",
            "RML" => $"Line.RBT_{id}",
            "CHVMT" => $"Line.CMT_{id}",
            "CHVBT" => $"Line.CBT_{id}",
            "TRAFO" => $"Transformer.TRF_{id}",
            _ => regs.FirstOrDefault(r => r.Un.S("COD_ID") == id) is { } reg ? $"Transformer.REG_{reg.Id}" : null,
        };
        return element == null ? "" : $"New \"Energymeter.Bus{prefix}_{yearCode}_{elem}_{id}\" element=\"{element}\" terminal=1";
    }

    // Load.calculate_kw + full_string: the monthly energy becomes the kW of a typical day of the type, so that the
    // month's energy is matched with the class curve: kW = E_month * share_of_the_day_type / (days * 24 * load_factor).
    private string LoadText(BdgdRow r, string name, string entity, bool isolated, string dayType, int month, DayTypes days,
        Dictionary<string, Dictionary<string, Curve>> curves, Dictionary<string, double> lineKv, Dictionary<string, double> phaseKv,
        Dictionary<string, double> trafoKva, Dictionary<string, double> primaryKv, BtPhaseRepair? repair, HashSet<string> warnings)
    {
        if (isolated || TotalEnergy(r) == 0) return "";
        string loadName = $"Load.{entity}{name}";
        string daily = r.S("TIP_CC");

        double kw = double.NaN;
        if (curves.TryGetValue(daily, out var byType) && byType.TryGetValue(dayType, out var curve))
        {
            double total = byType.Values.Sum(c => c.Sum * days.Count(c.DayType, month));
            double share = curve.Sum * days.Count(dayType, month) / total;
            double loadFactor = curve.Sum / 24 / curve.Max;
            kw = r.D0(Energy[month - 1]) * share / (days.Count(dayType, month) * 24 * loadFactor);
        }

        string fasCon = r.S("FAS_CON");
        string? phases = BdgdCodes.LoadPhases(fasCon);
        string conn = BdgdCodes.LoadConnection(fasCon);
        string? nodes = BdgdCodes.Nodes(fasCon);
        if (repair is not null && repair.Loads.TryGetValue(entity + name, out var moved))
            (nodes, phases, conn) = (moved.Nodes, moved.Phases, moved.Conn);
        bool mt = entity == "MT_";
        string trafo = r.S("UNI_TR_MT");
        double kv = mt ? primaryKv.GetValueOrDefault(r.S("PAC"), double.NaN)
            : phases == "1" && conn == "Wye" ? phaseKv.GetValueOrDefault(trafo, double.NaN)
            : lineKv.GetValueOrDefault(trafo, double.NaN);

        string? problem = phases == null || nodes == null ? $"unknown FAS_CON '{fasCon}'"
            : double.IsNaN(kw) || double.IsInfinity(kw) ? $"no load curve '{daily}' for {dayType}"
            : double.IsNaN(kv) ? mt ? "MT node not connected to the feeder head" : $"transformer '{trafo}' not found"
            : null;
        if (problem != null)
        {
            warnings.Add($"{loadName}: {problem}, left out");
            return $"! {loadName} left out: {problem}";
        }

        string flag = "";
        if (!mt && opt.LimitBtLoadPower && trafoKva.TryGetValue(trafo, out var kvaTrafo) && kw > kvaTrafo * 0.92)
        {
            kw = kvaTrafo * 0.92;
            flag = "! Carga limitada";
        }

        double half = Math.Truncate(kw * 1e6) / 1e6 / 2;   // truncated like ProgGeoPerdas, then split in two halves
        var (model1, model2) = opt.LoadModel switch
        {
            2 => (1, 1),
            3 => (3, 3),
            _ => (2, 3),
        };
        double vmin = mt ? (opt.AdjustMtLoadVMin ? 0.93 : opt.LoadVMinPu) : (opt.AdjustBtLoadVMin ? 0.92 : opt.LoadVMinPu);
        if (mt && conn == "Wye") nodes = GroundedMtNeutral(nodes!);   // not null: checked in "problem"
        string common = $"bus1=\"{r.S("PAC")}.{nodes}\" phases={phases} conn={conn}";
        string tail = $"kv={F(kv, 9)} kw={N(half)} pf=0.92 status=variable vmaxpu=1.5 vminpu={N(vmin)} daily=\"{daily}_{dayType}\" {flag}";
        return $"New \"{loadName}_M1\" {common} model={model1} {tail}\nNew \"{loadName}_M2\" {common} model={model2} {tail}";
    }

    private static IEnumerable<string> PvCurves(bool mt)
    {
        const string Solar = "[0 0 0 0 0 0 0.1 0.2 0.3 0.5 0.8 0.9 1.0 1.0 0.99 0.9 0.7 0.4 0.1 0 0 0 0 0]";
        yield return $"New \"LoadShape.default_pv_daily_{(mt ? "mt" : "bt")}\" npts=24 interval=1 mult={Solar}";
        if (mt) yield return $"New \"LoadShape.default_daily\" npts=24 interval=1 mult={Solar}";
    }

    // PVsystem.full_string: the existing GD as a Generator following a standard solar curve. Only the location is
    // reliable (the BDGD has no generation profile).
    private static string GdKey(string ceg) => "Generator." + ceg;

    private static string GeneratorText(BdgdRow r, bool mt, double kvBase, HashSet<string> isolated, HashSet<string> inactive,
        Dictionary<string, double> lineKv, Dictionary<string, double> phaseKv, BtPhaseRepair? repair, double kwPerPotInst, double pf)
    {
        string name = r.S("CEG_GD");
        if (isolated.Contains(name)) return "";
        string fasCon = r.S("FAS_CON");
        string? phases = mt ? BdgdCodes.PhaseCount(fasCon)?.ToString(CultureInfo.InvariantCulture) : BdgdCodes.LoadPhases(fasCon);
        string conn = BdgdCodes.LoadConnection(fasCon);
        string? nodes = BdgdCodes.Nodes(fasCon);
        double declared = BdgdCodes.Kv(r["TEN_CON"]) ?? double.NaN;
        if (phases == null || nodes == null || double.IsNaN(declared))
            return $"! generator.{name} left out: unknown FAS_CON or TEN_CON";
        if (!mt && repair is not null && repair.Loads.TryGetValue(GdKey(name), out var moved))
            (nodes, phases, conn) = (moved.Nodes, moved.Phases, moved.Conn);

        double kv;
        string daily;
        string trafo = r.S("UNI_TR_MT");
        if (declared < 1)
        {
            if (inactive.Contains(trafo) || !lineKv.ContainsKey(trafo)) return "";
            kv = phases == "1" && conn == "Wye" ? phaseKv[trafo] : lineKv[trafo];
            daily = "default_pv_daily_bt";
        }
        else
        {
            kv = kvBase;
            daily = "default_pv_daily_mt";
            if (conn == "Wye") nodes = GroundedMtNeutral(nodes);
        }
        return $"New \"generator.{name}\" phases={phases} bus1={r.S("PAC")}.{nodes} basefreq=60 conn={conn} " +
               $"kv={N(kv)} pf={N(pf)} kw={N(r.D0("POT_INST") * kwPerPotInst)} daily={daily} \n";
    }

    // buscoords.csv (BusCoords.get_buscoords): ends of the MT and BT segments and consumer points, in the BDGD CRS.
    private bool WriteBusCoords(string folder, string feeder, List<(string Bus, string From)> mrt)
    {
        var where = BdgdTable.Where("CTMT", feeder);
        var coords = new Dictionary<string, (double X, double Y)>();
        foreach (var (layer, segments) in new[] { ("SSDMT", true), ("SSDBT", true), ("UCBT_tab", false), ("UCMT_tab", false) })
            foreach (var (pac, x, y) in BdgdTable.Coordinates(gdb, layer, where, segments))
                coords.TryAdd(pac, (x, y));
        if (coords.Count == 0) return false;
        foreach (var (bus, from) in mrt)
            if (coords.TryGetValue(from, out var c)) coords.TryAdd(bus, c);

        var csv = new StringBuilder("PAC,long,lat\n");
        foreach (var (pac, (x, y)) in coords) csv.Append($"{pac},{N(x)},{N(y)}\n");
        File.WriteAllText(Path.Combine(folder, "buscoords.csv"), csv.ToString());
        return true;
    }
}
