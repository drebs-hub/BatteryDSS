using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Bdgd.OpenDss;

// Result of the conversion of one feeder: one master per day type (DU/SA/DO) and month.
// CappedRegulators: regulator units whose target was capped by MaxRegulatorTargetPu
public sealed record FeederExport(string Feeder, string Folder, int Year, int Loads, IReadOnlyList<string> Warnings,
                                 int CappedRegulators = 0)
{
    public string MasterPath(string dayType = "DU", int month = 1) => Path.Combine(Folder, MasterName(dayType, month));

    public static string MasterName(string dayType, int month) => $"Master_{dayType}{month:00}.dss";
}

// Converts a feeder (CTMT) of the BDGD into OpenDSS files, with the ANEEL technical-loss methodology
// (ProgGeoPerdas). Port of bdgd2opendss by Paulo Radatz et al. (https://github.com/PauloRadatz/bdgd2opendss,
// MIT license, Copyright (c) 2024 Paulo Radatz), model/*.py and core/Utils.py; the element strings are the same.
// Deviations from the Python code, all for elements that would break or silently corrupt the OpenDSS model:
//  - loads, generators and lines with unknown codes (FAS_CON, missing load curve, voltage not found) are written
//    commented out with the reason, instead of "kw = nan" / "Invalid case";
//  - isolated service drops (RAMLIG) are removed like the other isolated elements (the Python list used "RML"
//    for them and never matched); isolated consumers with a repeated RAMAL name are also removed;
//  - the primary voltage of each MT node propagates from its parent node in the BFS from the feeder head
//    (the Python version carried the last MT/MT secondary voltage seen to every later node);
//  - an energy meter on a regulator gets the lettered name of the regulator unit (REG_xxxA), which exists;
//  - loads phase-to-neutral under a center-tapped transformer get half the line voltage whatever the TIP_TRAFO (the
//    Python code only did it for "MT"; Copel registers these units as "M", and the loads at 0.5 pu of their kV
//    oscillated across vminpu and the power flow did not converge);
//  - a regulator unit registered with different connections on each side (Copel: primary A-N, secondary A-B) uses
//    the connection of the regulated side on both windings (as written, it collapses the feeder voltage);
//  - R_REGUL only lowers r1 when it maps to a positive resistance (a "0" would zero the conductor);
//  - phase-to-neutral MT connections (transformer primary, MT load or GD on AN/BN/CN) use the ground (node 0) as the
//    neutral: the MT segments have no neutral conductor, so node 4 would float and the element would never be
//    energized (the Python table already does this for ABN/BCN/CAN, "1.2.0"); in the Mux Energia sample this left
//    a transformer dead and the power flow diverging;
//  - BT phase repair (OpenDssExportOptions.RepairBtPhases, on by default): segments, switches and drops carry the
//    conductors their loads need and that reach them, and loads on a conductor that does not reach their bus are
//    moved to one that does (see BtPhaseRepair). With consistent data nothing changes. With it, a BT line also
//    never has more phases than declared nodes (AX/BX/CX drops: 3 wires for "1.4" put a phantom conductor on node 3).
//    The existing BT GD gets the same treatment as the loads: a generator on a conductor that does not reach its
//    bus leaves a floating node, and the power flow diverges as soon as the sun rises (Copel 823620382);
//  - optional existing-GD adjustments, off by default (OpenDssExportOptions.GdPeakFraction, GdPowerFactor,
//    MtGdPowerInWatts): the peak share of POT_INST, the pf, and UGMT POT_INST in W (Copel), detected from the energy;
//  - file names are simple (CircuitoMT.dss, CargasBT_DU01.dss, Master_DU01.dss...) in <output>/<feeder>/;
//  - the technical-loss tables (TabelaPT), private BDGD (shapefiles) and ABNT transformer losses are not ported.
public sealed partial class OpenDssExporter(BdgdGdb gdb, OpenDssExportOptions? options = null, Action<string>? log = null)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly double Sqrt3 = Math.Sqrt(3);
    private static readonly string[] Months = [.. Enumerable.Range(1, 12).Select(m => m.ToString("00", CultureInfo.InvariantCulture))];
    private static readonly string[] Energy = [.. Months.Select(m => $"ENE_{m}")];

    private readonly OpenDssExportOptions opt = options ?? new OpenDssExportOptions();

    // Tables shared by all the feeders, read once.
    private List<BdgdRow>? segcon, eqtrmt, eqre;
    private bool? ugmtInWatts;
    private List<Curve>? curves;
    private (string Code, int Year, string Month)? baseInfo;

    // Feeders (CTMT.COD_ID) of the BDGD.
    public IReadOnlyList<string> Feeders()
        => [.. BdgdTable.Read(gdb, "CTMT", ["COD_ID"], null, _ => { }).Select(r => r.S("COD_ID")).Where(s => s.Length > 0)];

    public FeederExport Export(string feeder, string outputRoot)
    {
        var warnings = new List<string>();
        void Warn(string message)
        {
            warnings.Add(message);
            log?.Invoke($"  warning: {message}");
        }

        var (distributor, year, month) = baseInfo ??= ReadBase();
        var yearCode = $"{year}{month}{distributor}";
        var days = DayTypes.ForYear(year);
        // Tables shared by all the feeders (read on the first export)
        segcon ??= BdgdTable.Read(gdb, "SEGCON", ["COD_ID", "R1", "X1", "CMAX", "R_REGUL"], null, Warn);
        eqtrmt ??= BdgdTable.Read(gdb, "EQTRMT",
            ["COD_ID", "POT_NOM", "TEN_PRI", "TEN_SEC", "TEN_TER", "LIG_FAS_P", "LIG_FAS_S", "LIG_FAS_T", "UNI_TR_MT"], null, Warn);
        eqre ??= BdgdTable.Read(gdb, "EQRE",
            ["LIG_FAS_P", "LIG_FAS_S", "POT_NOM", "PER_FER", "PER_TOT", "XHL", "TEN_REG", "UN_RE", "REL_TP"], null, Warn);
        curves ??= ReadCurves(Warn);

        var ctmt = BdgdTable.Read(gdb, "CTMT", ["COD_ID", "TEN_NOM", "TEN_OPE", "PAC_INI", "SUB"], BdgdTable.Where("COD_ID", feeder), Warn)
            .FirstOrDefault() ?? throw new ArgumentException($"Feeder {feeder} not found in CTMT.");
        double kvBase = BdgdCodes.Kv(ctmt["TEN_NOM"])
            ?? throw new InvalidOperationException($"CTMT {feeder}: unknown TEN_NOM '{ctmt["TEN_NOM"]}'.");
        string pacIni = ctmt.S("PAC_INI");

        // Tables of this feeder: only the columns used
        var where = BdgdTable.Where("CTMT", feeder);
        List<BdgdRow> Table(string layer, params string[] columns) => BdgdTable.Read(gdb, layer, columns, where, Warn);
        string[] WithEnergy(params string[] columns) => [.. columns, .. Energy];

        var ssdmt = Table("SSDMT", "COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_CND", "COMP", "CTMT", "POS");
        var unsemt = Table("UNSEMT", "COD_ID", "FAS_CON", "PAC_1", "PAC_2", "P_N_OPE", "CTMT");
        var ssdbt = Table("SSDBT", "COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_CND", "COMP", "UNI_TR_MT", "CTMT", "POS");
        var unsebt = Table("UNSEBT", "COD_ID", "FAS_CON", "PAC_1", "PAC_2", "UNI_TR_MT", "CTMT");
        var ramlig = Table("RAMLIG", "COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_CND", "COMP", "UNI_TR_MT", "CTMT", "POS");
        var untrmt = Table("UNTRMT", "SIT_ATIV", "COD_ID", "PAC_1", "PAC_2", "PAC_3", "TAP", "PER_FER", "PER_TOT", "CTMT",
                           "TIP_TRAFO", "MRT", "FAS_CON_P", "FAS_CON_S", "FAS_CON_T", "TEN_LIN_SE", "BANC", "POS");
        var unremt = Table("UNREMT", "COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_REGU", "CTMT", "BANC", "SIT_ATIV");
        var ucbt = Table("UCBT_tab", WithEnergy("COD_ID", "PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "UNI_TR_MT", "CTMT", "RAMAL", "DAT_CON"));
        var ucmt = Table("UCMT_tab", WithEnergy("PN_CON", "COD_ID", "PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "CTMT"));
        var pip = Table("PIP", WithEnergy("PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "UNI_TR_MT", "CTMT", "COD_ID"));
        var ugbt = Table("UGBT_tab", "CTMT", "CEG_GD", "PAC", "UNI_TR_MT", "POT_INST", "FAS_CON", "TEN_CON", "SIT_ATIV");
        var ugmt = Table("UGMT_tab", "CTMT", "CEG_GD", "PAC", "POT_INST", "FAS_CON", "TEN_CON", "SIT_ATIV");

        var trafos = Units(eqtrmt, "UNI_TR_MT", untrmt, (eq, un) => new Trafo(eq, un));
        var regs = Units(eqre, "UN_RE", unremt, (eq, un) => new Regulator(eq, un));

        // Branches used for the order of the PACs and the energy meters (closed switches only)
        var branches = new List<(string Elem, string Id, string Pac1, string Pac2)>();
        branches.AddRange(ssdmt.Select(r => ("SEGMMT", r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        branches.AddRange(ssdbt.Select(r => ("SEGMBT", r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        branches.AddRange(ramlig.Select(r => ("RML", r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        branches.AddRange(unsemt.Where(r => r.S("P_N_OPE") == "F").Select(r => ("CHVMT", r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        branches.AddRange(unsebt.Select(r => ("CHVBT", r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));
        branches.AddRange(trafos.Select(t => ("TRAFO", t.Id, t.Un.S("PAC_1"), t.Un.S("PAC_2"))));
        branches.AddRange(unremt.Select(r => ("REGUL", r.S("COD_ID"), r.S("PAC_1"), r.S("PAC_2"))));

        // The distributor may list the PACs from the load side: then MT segments and switches are reversed
        bool reversed = !branches.Any(b => b.Pac1 == pacIni);
        if (reversed) Warn("PAC_INI is not the PAC_1 of any branch: MT segments and switches written with the PACs reversed");

        var isolated = IsolatedElements(pacIni, ssdmt, ssdbt, ramlig, unsemt, unsebt, trafos, regs, pip, ucbt, ucmt, ugbt, ugmt, Warn);
        if (isolated.Count > 0) Warn($"{isolated.Count} element(s) not connected to the feeder head were left out");
        var primaryKv = PrimaryVoltages(pacIni, kvBase, ssdmt, unsemt, trafos, unremt, ucmt);

        // Secondary voltages per transformer (UNTRMT.COD_ID): line and the phase voltage for single-phase loads
        var lineKv = new Dictionary<string, double>();
        var phaseKv = new Dictionary<string, double>();
        var trafoKva = new Dictionary<string, double>();
        var inactive = new HashSet<string>();
        var thirdParty = new HashSet<string>();
        foreach (var t in trafos)
        {
            double kv2 = t.Un.D("TEN_LIN_SE");
            lineKv[t.BaseId] = kv2;
            string tip = t.Un.S("TIP_TRAFO");
            // Center-tapped secondary (same test as TransformerText): phase-to-neutral = half the line voltage,
            // whatever the TIP_TRAFO (Copel registers 254/127 V units as "M", Python only halved "MT")
            string tertiary = BdgdCodes.NodesTertiary(t.Eq["LIG_FAS_T"]) ?? "";
            bool centerTap = tertiary.Contains('4') || BdgdCodes.NodesSecondary(t.Eq["LIG_FAS_S"]) == "1.2.4";
            phaseKv[t.BaseId] = centerTap || (tertiary != "XX" && tip == "MT") ? kv2 / 2
                : tip is "M" or "B" ? kv2 : kv2 / Sqrt3;
            trafoKva[t.BaseId] = BdgdCodes.Kva(t.Eq["POT_NOM"]) ?? double.NaN;
            if (t.Un.S("SIT_ATIV") == "DS") inactive.Add(t.BaseId);
            if (t.Un.S("POS") != "PD") thirdParty.Add(t.BaseId);
        }

        // Consumers (two OpenDSS loads each). Isolated: the original or the deduplicated name is in the isolated list.
        bool IsIsolated(string entity, string original, string name) =>
            isolated.Contains(entity + original) || isolated.Contains(entity + name);
        var loadsBt = Consumers(ucbt, "COD_ID", "RAMAL", ["PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "UNI_TR_MT", "CTMT", "RAMAL", "DAT_CON"])
            .Select(c => (c.Row, c.Name, Entity: "BT_", Isolated: IsIsolated("BT_", c.Row.S("RAMAL"), c.Name)))
            .Concat(pip.Select(r => (Row: r, Name: r.S("COD_ID"), Entity: "BT_IP", Isolated: isolated.Contains("BT_IP" + r.S("COD_ID")))))
            .ToList();
        var loadsMt = Consumers(ucmt, "COD_ID", "PN_CON", ["PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "CTMT", "PN_CON"])
            .Select(c => (c.Row, c.Name, Entity: "MT_", Isolated: IsIsolated("MT_", c.Row.S("PN_CON"), c.Name)))
            .ToList();

        // Conductors of the BT network made consistent with what each transformer delivers (see BtPhaseRepair)
        BtPhaseRepair? repair = null;
        if (opt.RepairBtPhases)
        {
            var btLoads = loadsBt.Where(l => !l.Isolated).Select(l => (l.Row, l.Entity + l.Name))
                .Concat(ugbt.Where(r => !isolated.Contains(r.S("CEG_GD"))).Select(r => (r, GdKey(r.S("CEG_GD")))));
            repair = BuildRepair(trafos, isolated, ssdbt, unsebt, ramlig, btLoads);
            if (repair.LineNodes.Count + repair.Loads.Count > 0)
                Warn($"BT conductors fixed (BDGD phases inconsistent with the network): {repair.LineNodes.Count} line(s), " +
                     $"{repair.Loads.Count} load(s)/generator(s) moved to an available phase");
            foreach (var key in repair.Unfixable) Warn($"{key}: no conductor reaches its bus, kept as in the BDGD");
        }

        var folder = Path.Combine(outputRoot, feeder);
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder, "*.dss")) File.Delete(old);
        var files = new List<string>();
        void Write(string name, IEnumerable<string> lines)
        {
            File.WriteAllLines(Path.Combine(folder, name + ".dss"), lines);
            files.Add(name + ".dss");
        }

        // ---- Circuit, conductors, transformers, lines, regulators, meters, curves ----
        double pu = ctmt.D("TEN_OPE");
        if (double.IsNaN(pu)) pu = 1.0;
        if (opt.LimitUpperVoltage) pu = Math.Min(pu, 1.05);
        Write("CircuitoMT", [$"New \"Circuit.{feeder}\" basekv={N(kvBase)} pu={N(pu)} bus1=\"{pacIni}\" r1=0 x1=0.0001"]);
        Write("CodCondutor", segcon.SelectMany(LineCodes));

        var mrtCoords = new List<(string Bus, string From)>();
        var emptyTrafos = opt.CommentEmptyTransformers && ucbt.Count > 0 ? EmptyTransformers(trafos, ucbt, pip) : [];
        if (trafos.Count > 0)
            Write("TransformadorMTMTMTBT", trafos.Where(t => !isolated.Contains(t.Id))
                .Select(t => TransformerText(t, kvBase, emptyTrafos.Contains(t.BaseId), mrtCoords, Warn)));

        foreach (var (layer, rows, file) in new[] { ("SSDMT", ssdmt, "SegmentosMT"), ("UNSEMT", unsemt, "ChavesMT"),
                                                    ("SSDBT", ssdbt, "SegmentosBT"), ("UNSEBT", unsebt, "ChavesBT"),
                                                    ("RAMLIG", ramlig, "RamaisBT") })
            if (rows.Count > 0)
                Write(file, rows.Select(r => LineText(layer, r, reversed, thirdParty, isolated, repair, Warn)).Where(s => s.Length > 0));

        int capped = 0;
        if (regs.Count > 0)
        {
            // TEN_REG is the target of the regulated side; some distributors register values that keep the MT above
            // the PRODIST limit (1.05) with no GD at all (Copel: 1.1). MaxRegulatorTargetPu caps only those
            // registered above RegulatorCapAbovePu. Only the units connected to the feeder count: the isolated ones
            // are left out of the model.
            var units = regs.Where(r => !isolated.Contains("REG_" + r.Id)).ToList();
            double? cap = opt.MaxRegulatorTargetPu;
            double above = opt.RegulatorCapAbovePu ?? cap ?? 1.05;
            var high = units.Select(r => r.Eq.D("TEN_REG")).Where(v => v > above).ToList();
            if (cap is not null) capped = high.Count;
            if (high.Count > 0)
                Warn(cap is double c
                    ? $"{high.Count} regulator unit(s) with target above {N(above)} pu (TEN_REG up to {N(high.Max())}) capped at {N(c)} pu"
                    : $"{high.Count} regulator unit(s) with target above 1.05 pu (TEN_REG up to {N(high.Max())}): the MT is above the PRODIST " +
                      "limit even without GD; cap it with MaxRegulatorTargetPu (ProjetoDSS: --vreg-max)");
            Write("ReguladorMT", units.Select(r => RegulatorText(r, reversed, primaryKv, cap, above, Warn)));
        }

        var meters = branches.Where(b => b.Pac1 == pacIni || b.Pac2 == pacIni)
            .Select(b => MeterText(b.Elem, b.Id, yearCode, kvBase, regs))
            .Where(s => s.Length > 0).ToList();
        if (meters.Count == 0) Warn("no branch leaves PAC_INI: no energy meter written");
        Write("Medidores", meters);
        Write("CurvaCarga", curves.Select(c =>
            $"New \"Loadshape.{c.Id}_{c.DayType}\" 24 1 mult=({string.Join(", ", c.Mult.Select(m => N(Math.Round(m, 9))))})"));

        // ---- Loads: two halves (model 2 + model 3 by default) per consumer, per day type and month ----
        var curveIndex = curves.GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.GroupBy(c => c.DayType).ToDictionary(x => x.Key, x => x.First()));
        int written = 0;
        foreach (var dayType in DayTypes.All)
            for (int m = 1; m <= 12; m++)
            {
                var loadWarnings = new HashSet<string>();
                string Load((BdgdRow Row, string Name, string Entity, bool Isolated) l) =>
                    LoadText(l.Row, l.Name, l.Entity, l.Isolated, dayType, m, days, curveIndex,
                             lineKv, phaseKv, trafoKva, primaryKv, repair, loadWarnings);
                if (loadsBt.Count > 0) Write($"CargasBT_{dayType}{m:00}", loadsBt.Select(Load).Where(s => s.Length > 0));
                if (loadsMt.Count > 0) Write($"CargasMT_{dayType}{m:00}", loadsMt.Select(Load).Where(s => s.Length > 0));
                if (dayType == "DU" && m == 1)
                {
                    foreach (var w in loadWarnings) Warn(w);
                    written = loadsBt.Concat(loadsMt).Count(l => !l.Isolated && TotalEnergy(l.Row) != 0);
                }
            }

        // ---- Existing distributed generation (written always; in the masters only when requested) ----
        // Existing GD: share of POT_INST at the peak, pf, and UGMT POT_INST in W in some distributors (see the options)
        double peak = opt.GdPeakFraction ?? 1, pf = opt.GdPowerFactor ?? 0.92;
        bool mtWatts = ugmt.Count > 0 && (opt.MtGdPowerInWatts ?? UgmtInWatts(Warn));
        if (mtWatts) Warn($"UGMT POT_INST read in W (divided by 1000): {ugmt.Count} MT generator(s)");
        string Gd(BdgdRow r, bool mt) =>
            GeneratorText(r, mt, kvBase, isolated, inactive, lineKv, phaseKv, repair, peak * (mt && mtWatts ? 0.001 : 1), pf);
        if (ugbt.Count > 0) Write("GD_BT", PvCurves(false).Concat(ugbt.Select(r => Gd(r, false))).Where(s => s.Length > 0));
        if (ugmt.Count > 0) Write("GD_MT", PvCurves(true).Concat(ugmt.Select(r => Gd(r, true))).Where(s => s.Length > 0));

        bool coords = opt.WriteBusCoords && WriteBusCoords(folder, feeder, mrtCoords);

        // ---- Masters ----
        var voltageBases = lineKv.Values.Where(v => v >= 0.22).Append(kvBase).Distinct().Order().Select(N);
        var fixedFiles = files.Where(f => !f.StartsWith("Cargas", StringComparison.Ordinal)
                                          && !f.StartsWith("GD_", StringComparison.Ordinal)).ToList();
        foreach (var dayType in DayTypes.All)
            for (int m = 1; m <= 12; m++)
            {
                var master = new StringBuilder("clear\n");
                foreach (var f in fixedFiles) master.Append($"Redirect \"{f}\"\n");
                foreach (var f in new[] { $"CargasBT_{dayType}{m:00}.dss", $"CargasMT_{dayType}{m:00}.dss" }.Where(files.Contains))
                    master.Append($"Redirect \"{f}\"\n");
                if (opt.IncludeDistributedGeneration)
                    foreach (var f in new[] { "GD_BT.dss", "GD_MT.dss" }.Where(files.Contains))
                        master.Append($"Redirect \"{f}\"\n");
                master.Append($"Set mode = daily\nSet Voltagebases = [{string.Join(" ", voltageBases)}]\nCalc Voltagebases\n");
                master.Append("Set tolerance = 0.0001\nSet maxcontroliter = 10\n");
                if (coords) master.Append("buscoords buscoords.csv\n");
                File.WriteAllText(Path.Combine(folder, FeederExport.MasterName(dayType, m)), master.ToString());
            }

        log?.Invoke($"  {feeder}: {ssdmt.Count} MT segments, {ssdbt.Count} BT segments, {ramlig.Count} service drops, " +
                    $"{trafos.Count} transformers, {regs.Count} regulator units, {written} consumers, {ugbt.Count + ugmt.Count} GD");
        return new FeederExport(feeder, folder, year, written, warnings, capped);
    }

    // ===================== Tables =====================

    private (string Code, int Year, string Month) ReadBase()
    {
        var row = BdgdTable.Read(gdb, "BASE", ["DIST", "DAT_EXT"], null, _ => { }).FirstOrDefault()
            ?? throw new InvalidOperationException("Layer BASE is empty.");
        var parts = row.S("DAT_EXT").Split('/');   // dd/mm/yyyy
        if (parts.Length != 3 || !int.TryParse(parts[2], out int year))
            throw new InvalidOperationException($"BASE.DAT_EXT in an unknown format: '{row.S("DAT_EXT")}'");
        return (row.S("DIST"), year, parts[1]);
    }

    private sealed record Curve(string Id, string DayType, double[] Hourly, double Sum, double Max)
    {
        // Hourly means normalized by the maximum (Converter.process_loadshape2)
        public double[] Mult => Max == 0 ? new double[24] : [.. Hourly.Select(h => h / Max)];
    }

    // CRVCRG: 96 quarter-hour points -> 24 hourly means.
    private List<Curve> ReadCurves(Action<string> warn)
    {
        string[] pot = [.. Enumerable.Range(1, 96).Select(i => $"POT_{i:00}")];
        var rows = BdgdTable.Read(gdb, "CRVCRG", [.. new[] { "COD_ID", "TIP_DIA", "GRU_TEN" }, .. pot], null, warn);
        return [.. rows.Select(r =>
        {
            var hourly = new double[24];
            for (int h = 0; h < 24; h++)
                hourly[h] = (r.D0(pot[4 * h]) + r.D0(pot[(4 * h) + 1]) + r.D0(pot[(4 * h) + 2]) + r.D0(pot[(4 * h) + 3])) / 4;
            return new Curve(r.S("COD_ID"), r.S("TIP_DIA"), hourly, hourly.Sum(), hourly.Max());
        })];
    }

    // Equipment (EQTRMT/EQRE) joined to its unit (UNTRMT/UNREMT) of the feeder, in the order of the equipment table.
    // Banks get a letter per unit (A, B, C...), like ProgGeoPerdas; groups of more than 6, or a "bank" with a single
    // unit, are dropped (Utils.adapt_regulators_names).
    private static List<T> Units<T>(List<BdgdRow> equipment, string key, List<BdgdRow> units, Func<BdgdRow, BdgdRow, T> make)
        where T : Unit
    {
        var byId = units.ToLookup(u => u.S("COD_ID"));
        var joined = equipment.SelectMany(eq => byId[eq.S(key)].Select(un => make(eq, un))).ToList();
        var result = new List<T>();
        foreach (var group in joined.GroupBy(u => u.BaseId))
        {
            var list = group.ToList();
            if (list.Count > 6 || (list[0].Un.D("BANC") == 1 && list.Count == 1)) continue;
            for (int i = 0; i < list.Count; i++) list[i].Id = list[i].BaseId + (char)('A' + i);
        }
        result.AddRange(joined.Where(u => u.Id.Length > 0));
        return result;
    }

    private abstract class Unit(BdgdRow eq, BdgdRow un, string baseId)
    {
        public BdgdRow Eq { get; } = eq;
        public BdgdRow Un { get; } = un;
        public string BaseId { get; } = baseId;
        public string Id { get; set; } = "";
    }

    private sealed class Trafo(BdgdRow eq, BdgdRow un) : Unit(eq, un, un.S("COD_ID"));

    private sealed class Regulator(BdgdRow eq, BdgdRow un) : Unit(eq, un, eq.S("UN_RE"));

    // Consumers grouped by COD_ID (sorted, like pandas groupby): the last non-blank value of each field and the
    // sum of the energies. The name (RAMAL or PN_CON) gets _1, _2... when repeated (public BDGD has no real ID).
    private static List<(BdgdRow Row, string Name)> Consumers(List<BdgdRow> rows, string key, string nameColumn, string[] fields)
    {
        var merged = new List<(BdgdRow Row, string Name)>();
        var columns = fields.Concat(Energy).ToArray();
        var index = columns.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
        foreach (var g in rows.Where(r => r[key] != null).GroupBy(r => r.S(key)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var values = new string?[columns.Length];
            for (int i = 0; i < fields.Length; i++)
                values[i] = g.Select(r => r[fields[i]]).LastOrDefault(v => v != null);
            for (int m = 0; m < 12; m++)
                values[fields.Length + m] = g.Sum(r => r.D0(Energy[m])).ToString("R", Inv);
            var row = new BdgdRow(index, values);
            merged.Add((row, row.S(nameColumn)));
        }

        foreach (var dup in merged.GroupBy(c => c.Name).Where(g => g.Count() > 1 && g.Key.Length > 0).ToList())
        {
            int n = 1;
            for (int i = 0; i < merged.Count; i++)
                if (merged[i].Name == dup.Key) merged[i] = (merged[i].Row, $"{dup.Key}_{n++}");
        }
        return merged;
    }

    private static double TotalEnergy(BdgdRow r) => Energy.Sum(r.D0);

    // Whether UGMT POT_INST is in W, from the whole layer (once): median of annual energy (kWh) over POT_INST below 50
    private bool UgmtInWatts(Action<string> warn)
    {
        if (ugmtInWatts is bool known) return known;
        var ratios = BdgdTable.Read(gdb, "UGMT_tab", ["POT_INST", .. Energy], null, warn)
            .Select(r => (Pot: r.D0("POT_INST"), Energy: TotalEnergy(r)))
            .Where(x => x.Pot > 0 && x.Energy > 0).Select(x => x.Energy / x.Pot).Order().ToList();
        ugmtInWatts = ratios.Count > 0 && ratios[ratios.Count / 2] < 50;
        return ugmtInWatts.Value;
    }

    // MT segments carry no neutral: a phase-to-neutral MT connection ("3.4") closes through the ground ("3.0").
    private static string GroundedMtNeutral(string nodes) => nodes.Replace('4', '0');

    // Numbers always with '.', whatever the culture of the machine.
    private static string N(double v) => v.ToString("R", Inv);

    private static string F(double v, int decimals) => v.ToString("F" + decimals, Inv);
}
