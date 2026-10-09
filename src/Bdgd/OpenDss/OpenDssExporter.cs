using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Bdgd.OpenDss;

// Result of the conversion of one feeder: one master per day type (DU/SA/DO) and month.
public sealed record FeederExport(string Feeder, string Folder, int Year, int Loads, IReadOnlyList<string> Warnings)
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
//  - R_REGUL only lowers r1 when it maps to a positive resistance (a "0" would zero the conductor);
//  - phase-to-neutral MT connections (transformer primary, MT load or GD on AN/BN/CN) use the ground (node 0) as the
//    neutral: the MT segments have no neutral conductor, so node 4 would float and the element would never be
//    energized (the Python table already does this for ABN/BCN/CAN, "1.2.0"); in the Mux Energia sample this left
//    a transformer dead and the power flow diverging;
//  - file names are simple (CircuitoMT.dss, CargasBT_DU01.dss, Master_DU01.dss...) in <output>/<feeder>/;
//  - the technical-loss tables (TabelaPT), private BDGD (shapefiles) and ABNT transformer losses are not ported.
public sealed class OpenDssExporter(BdgdGdb gdb, OpenDssExportOptions? options = null, Action<string>? log = null)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly double Sqrt3 = Math.Sqrt(3);
    private static readonly string[] Months = [.. Enumerable.Range(1, 12).Select(m => m.ToString("00", CultureInfo.InvariantCulture))];
    private static readonly string[] Energy = [.. Months.Select(m => $"ENE_{m}")];

    private readonly OpenDssExportOptions opt = options ?? new OpenDssExportOptions();

    // Tables shared by all the feeders, read once.
    private List<BdgdRow>? segcon, eqtrmt, eqre;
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
        segcon ??= BdgdTable.Read(gdb, "SEGCON", ["COD_ID", "R1", "X1", "CMAX", "R_REGUL"], null, Warn);
        eqtrmt ??= BdgdTable.Read(gdb, "EQTRMT", ["COD_ID", "POT_NOM", "TEN_PRI", "TEN_SEC", "TEN_TER", "LIG_FAS_P", "LIG_FAS_S", "LIG_FAS_T", "UNI_TR_MT"], null, Warn);
        eqre ??= BdgdTable.Read(gdb, "EQRE", ["LIG_FAS_P", "LIG_FAS_S", "POT_NOM", "PER_FER", "PER_TOT", "XHL", "TEN_REG", "UN_RE", "REL_TP"], null, Warn);
        curves ??= ReadCurves(Warn);

        var ctmt = BdgdTable.Read(gdb, "CTMT", ["COD_ID", "TEN_NOM", "TEN_OPE", "PAC_INI", "SUB"], BdgdTable.Where("COD_ID", feeder), Warn)
            .FirstOrDefault() ?? throw new ArgumentException($"Feeder {feeder} not found in CTMT.");
        double kvBase = BdgdCodes.Kv(ctmt["TEN_NOM"]) ?? throw new InvalidOperationException($"CTMT {feeder}: unknown TEN_NOM '{ctmt["TEN_NOM"]}'.");
        string pacIni = ctmt.S("PAC_INI");

        var where = BdgdTable.Where("CTMT", feeder);
        string[] ene = Energy;
        var ssdmt = BdgdTable.Read(gdb, "SSDMT", ["COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_CND", "COMP", "CTMT", "POS"], where, Warn);
        var unsemt = BdgdTable.Read(gdb, "UNSEMT", ["COD_ID", "FAS_CON", "PAC_1", "PAC_2", "P_N_OPE", "CTMT"], where, Warn);
        var ssdbt = BdgdTable.Read(gdb, "SSDBT", ["COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_CND", "COMP", "UNI_TR_MT", "CTMT", "POS"], where, Warn);
        var unsebt = BdgdTable.Read(gdb, "UNSEBT", ["COD_ID", "FAS_CON", "PAC_1", "PAC_2", "UNI_TR_MT", "CTMT"], where, Warn);
        var ramlig = BdgdTable.Read(gdb, "RAMLIG", ["COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_CND", "COMP", "UNI_TR_MT", "CTMT", "POS"], where, Warn);
        var untrmt = BdgdTable.Read(gdb, "UNTRMT", ["SIT_ATIV", "COD_ID", "PAC_1", "PAC_2", "PAC_3", "TAP", "PER_FER", "PER_TOT", "CTMT", "TIP_TRAFO", "MRT", "FAS_CON_P", "FAS_CON_S", "FAS_CON_T", "TEN_LIN_SE", "BANC", "POS"], where, Warn);
        var unremt = BdgdTable.Read(gdb, "UNREMT", ["COD_ID", "FAS_CON", "PAC_1", "PAC_2", "TIP_REGU", "CTMT", "BANC", "SIT_ATIV"], where, Warn);
        var ucbt = BdgdTable.Read(gdb, "UCBT_tab", [.. new[] { "COD_ID", "PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "UNI_TR_MT", "CTMT", "RAMAL", "DAT_CON" }, .. ene], where, Warn);
        var ucmt = BdgdTable.Read(gdb, "UCMT_tab", [.. new[] { "PN_CON", "COD_ID", "PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "CTMT" }, .. ene], where, Warn);
        var pip = BdgdTable.Read(gdb, "PIP", [.. new[] { "PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "UNI_TR_MT", "CTMT", "COD_ID" }, .. ene], where, Warn);
        var ugbt = BdgdTable.Read(gdb, "UGBT_tab", ["CTMT", "CEG_GD", "PAC", "UNI_TR_MT", "POT_INST", "FAS_CON", "TEN_CON", "SIT_ATIV"], where, Warn);
        var ugmt = BdgdTable.Read(gdb, "UGMT_tab", ["CTMT", "CEG_GD", "PAC", "POT_INST", "FAS_CON", "TEN_CON", "SIT_ATIV"], where, Warn);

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
            phaseKv[t.BaseId] = BdgdCodes.NodesTertiary(t.Eq["LIG_FAS_T"]) != "XX" && tip == "MT" ? kv2 / 2
                : tip is "M" or "B" ? kv2 : kv2 / Sqrt3;
            trafoKva[t.BaseId] = BdgdCodes.Kva(t.Eq["POT_NOM"]) ?? double.NaN;
            if (t.Un.S("SIT_ATIV") == "DS") inactive.Add(t.BaseId);
            if (t.Un.S("POS") != "PD") thirdParty.Add(t.BaseId);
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
            if (rows.Count > 0) Write(file, rows.Select(r => LineText(layer, r, reversed, thirdParty, isolated, Warn)).Where(s => s.Length > 0));

        if (regs.Count > 0)
            Write("ReguladorMT", regs.Where(r => !isolated.Contains("REG_" + r.Id)).Select(r => RegulatorText(r, reversed, primaryKv, Warn)));

        var meters = branches.Where(b => b.Pac1 == pacIni || b.Pac2 == pacIni).Select(b => MeterText(b.Elem, b.Id, yearCode, kvBase, regs))
            .Where(s => s.Length > 0).ToList();
        if (meters.Count == 0) Warn("no branch leaves PAC_INI: no energy meter written");
        Write("Medidores", meters);
        Write("CurvaCarga", curves.Select(c => $"New \"Loadshape.{c.Id}_{c.DayType}\" 24 1 mult=({string.Join(", ", c.Mult.Select(m => N(Math.Round(m, 9))))})"));

        // ---- Loads: two halves (model 2 + model 3 by default) per consumer, per day type and month ----
        var curveIndex = curves.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.GroupBy(c => c.DayType).ToDictionary(x => x.Key, x => x.First()));
        var loadsBt = Consumers(ucbt, "COD_ID", "RAMAL", ["PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "UNI_TR_MT", "CTMT", "RAMAL", "DAT_CON"])
            .Select(c => (Row: c.Row, Name: c.Name, Entity: "BT_", Isolated: isolated.Contains("BT_" + c.Row.S("RAMAL")) || isolated.Contains("BT_" + c.Name)))
            .Concat(pip.Select(r => (Row: r, Name: r.S("COD_ID"), Entity: "BT_IP", Isolated: isolated.Contains("BT_IP" + r.S("COD_ID")))))
            .ToList();
        var loadsMt = Consumers(ucmt, "COD_ID", "PN_CON", ["PAC", "FAS_CON", "TEN_FORN", "TIP_CC", "CTMT", "PN_CON"])
            .Select(c => (Row: c.Row, Name: c.Name, Entity: "MT_", Isolated: isolated.Contains("MT_" + c.Row.S("PN_CON")) || isolated.Contains("MT_" + c.Name)))
            .ToList();
        int written = 0;
        foreach (var dayType in DayTypes.All)
            for (int m = 1; m <= 12; m++)
            {
                var loadWarnings = new HashSet<string>();
                if (loadsBt.Count > 0)
                    Write($"CargasBT_{dayType}{m:00}", loadsBt.Select(l => LoadText(l.Row, l.Name, l.Entity, l.Isolated, dayType, m, days, curveIndex,
                        lineKv, phaseKv, trafoKva, primaryKv, loadWarnings)).Where(s => s.Length > 0));
                if (loadsMt.Count > 0)
                    Write($"CargasMT_{dayType}{m:00}", loadsMt.Select(l => LoadText(l.Row, l.Name, l.Entity, l.Isolated, dayType, m, days, curveIndex,
                        lineKv, phaseKv, trafoKva, primaryKv, loadWarnings)).Where(s => s.Length > 0));
                if (dayType == "DU" && m == 1)
                {
                    foreach (var w in loadWarnings) Warn(w);
                    written = loadsBt.Concat(loadsMt).Count(l => !l.Isolated && TotalEnergy(l.Row) != 0);
                }
            }

        // ---- Existing distributed generation (written always; in the masters only when requested) ----
        if (ugbt.Count > 0)
            Write("GD_BT", PvCurves(false).Concat(ugbt.Select(r => GeneratorText(r, false, kvBase, isolated, inactive, lineKv, phaseKv))).Where(s => s.Length > 0));
        if (ugmt.Count > 0)
            Write("GD_MT", PvCurves(true).Concat(ugmt.Select(r => GeneratorText(r, true, kvBase, isolated, inactive, lineKv, phaseKv))).Where(s => s.Length > 0));

        bool coords = opt.WriteBusCoords && WriteBusCoords(folder, feeder, mrtCoords);

        // ---- Masters ----
        var voltageBases = lineKv.Values.Where(v => v >= 0.22).Append(kvBase).Distinct().Order().Select(N);
        var fixedFiles = files.Where(f => !f.StartsWith("Cargas", StringComparison.Ordinal) && !f.StartsWith("GD_", StringComparison.Ordinal)).ToList();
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
        return new FeederExport(feeder, folder, year, written, warnings);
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

    // ===================== Topology =====================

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

    // ===================== Element strings =====================

    // SEGCON -> one linecode per number of conductors (1 to 4).
    private static IEnumerable<string> LineCodes(BdgdRow r)
    {
        double r1 = r.D("R1");
        if (BdgdCodes.Resistance(r["R_REGUL"] ?? "0") is double regulatory && regulatory > 0 && regulatory < r1) r1 = regulatory;
        for (int n = 1; n <= 4; n++)
            yield return $"New \"Linecode.{r.S("COD_ID")}_{n}\" nphases={n} basefreq=60 r1={F(r1, 4)} x1={F(r.D("X1"), 4)} units=km normamps={F(r.D("CMAX"), 2)}";
        yield return "";
    }

    private string LineText(string layer, BdgdRow r, bool reversed, HashSet<string> thirdParty, HashSet<string> isolated, Action<string> warn)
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
            lc.Append($"{comment}New \"Line.Resist_MRT_TRF_{id}\" phases=1 bus1=\"{bus1}.{n1}\" bus2=\"{mrtBus}.{n1}\" linecode=\"LC_MRT_TRF_{id}_1\" length=0.001 units=km");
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
        return $"{comment}New \"Transformer.TRF_{id}\" phases={phases} windings={windings} buses=[{buses}] conns=[{conns}] kvs=[{kvs}] {taps} " +
               $"kvas=[{kvas}] %loadloss={F((total - noLoad) / (10 * kva), 6)} %noloadloss={F(noLoad / (10 * kva), 6)}\n" +
               $"{comment}New \"Reactor.TRF_{id}_R\" phases=1 bus1={bus2}.4 R=15 X=0 basefreq=60{mrt}\n";
    }

    private static string RegulatorText(Regulator r, bool reversed, Dictionary<string, double> primaryKv, Action<string> warn)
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

        string kvs = connP == "Wye" ? $"{F(kv1 / Sqrt3, 3)} {F(kv1 / Sqrt3, 3)}" : $"{N(kv1)} {N(kv1)}";
        double ptRatio = n2 is "1.2" or "2.3" or "3.1" or "1.2.3" ? kv1 * 10 : kv1 * 10 / Sqrt3;
        string buses = reversed ? $"\"{bus2}.{n2}\" \"{bus1}.{n1}\"" : $"\"{bus1}.{n1}\" \"{bus2}.{n2}\"";
        double total = eq.D0("PER_TOT"), noLoad = eq.D0("PER_FER");
        var text = $"New \"Transformer.REG_{id}\" phases={phases} windings=2 buses=[{buses}] conns=[{connP} {connS} ] kvs=[{kvs}] " +
                   $"kvas=[{N(kva)} {N(kva)}] xhl={N(eq.D("XHL"))} %loadloss={N((total - noLoad) / (10 * kva))} %noloadloss={N(noLoad / (10 * kva))}\n" +
                   $"New \"Regcontrol.REG_{id}\" transformer=\"REG_{id}\" winding=2 vreg={N(eq.D("TEN_REG") * 100)} band=2 ptratio={N(ptRatio)} \n";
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
        Dictionary<string, double> trafoKva, Dictionary<string, double> primaryKv, HashSet<string> warnings)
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
    private static string GeneratorText(BdgdRow r, bool mt, double kvBase, HashSet<string> isolated, HashSet<string> inactive,
        Dictionary<string, double> lineKv, Dictionary<string, double> phaseKv)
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
        return $"New \"generator.{name}\" phases={phases} bus1={r.S("PAC")}.{nodes} basefreq=60 conn={conn} kv={N(kv)} pf=0.92 kw={N(r.D0("POT_INST"))} daily={daily} \n";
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

    // MT segments carry no neutral: a phase-to-neutral MT connection ("3.4") closes through the ground ("3.0").
    private static string GroundedMtNeutral(string nodes) => nodes.Replace('4', '0');

    // Numbers always with '.', whatever the culture of the machine.
    private static string N(double v) => v.ToString("R", Inv);

    private static string F(double v, int decimals) => v.ToString("F" + decimals, Inv);
}
