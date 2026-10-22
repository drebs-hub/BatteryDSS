using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Bdgd.OpenDss;

using Xunit;

namespace Bdgd.Tests;

// Tiny synthetic BDGD: S -(MT)- A -(MT)- B -[T1 75 kVA, 13.8/0.38 kV]- BT1 -(BT)- BT2 -(drop)- UC1, plus an MT
// segment detached from the feeder. The expected strings follow bdgd2opendss.
public sealed class OpenDssExporterTests : IDisposable
{
    private readonly string output = Path.Combine(Path.GetTempPath(), "bdgd_export_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
    }

    private static Dictionary<string, string> Row(params (string Key, string Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value);

    // Flat class curve: every quarter-hour at 1 (load factor 1)
    private static Dictionary<string, string> FlatCurve(string dayType)
    {
        var row = Row(("COD_ID", "RES"), ("TIP_DIA", dayType), ("GRU_TEN", "BT"));
        for (int i = 1; i <= 96; i++) row[$"POT_{i:00}"] = "1";
        return row;
    }

    private static Dictionary<string, string> Consumer(string codId, string ramal, string janEnergy)
    {
        var row = Row(("COD_ID", codId), ("PAC", "UC1"), ("FAS_CON", "AN"), ("TEN_FORN", "10"), ("TIP_CC", "RES"),
                      ("UNI_TR_MT", "T1"), ("CTMT", "F1"), ("RAMAL", ramal), ("DAT_CON", "01/01/2000"));
        for (int m = 1; m <= 12; m++) row[$"ENE_{m:00}"] = m == 1 ? janEnergy : "0";
        return row;
    }

    private static TestGdb Bdgd() => new TestGdb()
        .Table("BASE", Row(("DIST", "999"), ("DAT_EXT", "31/12/2023")))
        .Table("CTMT", Row(("COD_ID", "F1"), ("TEN_NOM", "49"), ("TEN_OPE", "1.02"), ("PAC_INI", "S"), ("SUB", "SE")))
        .Table("SEGCON", Row(("COD_ID", "C1"), ("R1", "0.5"), ("X1", "0.4"), ("CMAX", "200"), ("R_REGUL", "AL4AWG")))
        .Table("CRVCRG", FlatCurve("DU"), FlatCurve("SA"), FlatCurve("DO"))
        .Table("SSDMT",
            Row(("COD_ID", "M1"), ("FAS_CON", "ABC"), ("PAC_1", "S"), ("PAC_2", "A"), ("TIP_CND", "C1"), ("COMP", "1000"), ("CTMT", "F1"), ("POS", "PD")),
            Row(("COD_ID", "M2"), ("FAS_CON", "ABC"), ("PAC_1", "A"), ("PAC_2", "B"), ("TIP_CND", "C1"), ("COMP", "500"), ("CTMT", "F1"), ("POS", "PD")),
            Row(("COD_ID", "MX"), ("FAS_CON", "ABC"), ("PAC_1", "X1"), ("PAC_2", "X2"), ("TIP_CND", "C1"), ("COMP", "10"), ("CTMT", "F1"), ("POS", "PD")))
        .Table("UNTRMT", Row(("COD_ID", "T1"), ("PAC_1", "B"), ("PAC_2", "BT1"), ("PAC_3", "0"), ("TAP", "1"), ("PER_FER", "100"),
            ("PER_TOT", "500"), ("CTMT", "F1"), ("TIP_TRAFO", "T"), ("MRT", "0"), ("FAS_CON_P", "ABC"), ("FAS_CON_S", "ABCN"),
            ("FAS_CON_T", "0"), ("TEN_LIN_SE", "0.38"), ("BANC", "0"), ("POS", "PD"), ("SIT_ATIV", "AT")))
        .Table("EQTRMT", Row(("COD_ID", "E1"), ("POT_NOM", "16"), ("TEN_PRI", "49"), ("TEN_SEC", "15"), ("TEN_TER", "0"),
            ("LIG_FAS_P", "ABC"), ("LIG_FAS_S", "ABCN"), ("LIG_FAS_T", "0"), ("UNI_TR_MT", "T1")))
        .Table("SSDBT", Row(("COD_ID", "B1"), ("FAS_CON", "ABCN"), ("PAC_1", "BT1"), ("PAC_2", "BT2"), ("TIP_CND", "C1"),
            ("COMP", "50"), ("UNI_TR_MT", "T1"), ("CTMT", "F1"), ("POS", "PD")))
        .Table("RAMLIG", Row(("COD_ID", "R1"), ("FAS_CON", "AN"), ("PAC_1", "BT2"), ("PAC_2", "UC1"), ("TIP_CND", "C1"),
            ("COMP", "20"), ("UNI_TR_MT", "T1"), ("CTMT", "F1"), ("POS", "PD")))
        // h1 comes in two records (summed); h2 has the same RAMAL (public BDGD): names R1_1 and R1_2
        .Table("UCBT_tab", Consumer("h1", "R1", "372"), Consumer("h1", "R1", "372"), Consumer("h2", "R1", "372"));

    private (FeederExport Result, Func<string, string> File) Export(TestGdb? bdgd = null, OpenDssExportOptions? options = null)
    {
        using var gdb = (bdgd ?? Bdgd()).Open();
        var result = new OpenDssExporter(gdb, options).Export("F1", output);
        return (result, name => System.IO.File.ReadAllText(Path.Combine(result.Folder, name)));
    }

    [Fact]
    public void Circuit_linecodes_and_transformer()
    {
        var (_, file) = Export();
        Assert.Contains("New \"Circuit.F1\" basekv=13.8 pu=1.02 bus1=\"S\" r1=0 x1=0.0001", file("CircuitoMT.dss"));
        Assert.Contains("New \"Linecode.C1_4\" nphases=4 basefreq=60 r1=0.5000 x1=0.4000 units=km normamps=200.00", file("CodCondutor.dss"));
        Assert.Contains("New \"Transformer.TRF_T1A\" phases=3 windings=2 buses=[\"B.1.2.3\" \"BT1.1.2.3.4\"] conns=[Delta Wye] " +
                        "kvs=[13.8 0.38]  kvas=[75 75] %loadloss=0.533333 %noloadloss=0.133333", file("TransformadorMTMTMTBT.dss"));
        Assert.Contains("New \"Reactor.TRF_T1A_R\" phases=1 bus1=BT1.4 R=15 X=0 basefreq=60", file("TransformadorMTMTMTBT.dss"));
    }

    [Fact]
    public void Lines_skip_isolated_elements()
    {
        var (_, file) = Export();
        var mt = file("SegmentosMT.dss");
        Assert.Contains("New \"Line.SMT_M1\" phases=3 bus1=\"S.1.2.3\" bus2=\"A.1.2.3\" linecode=\"C1_3\" length=1.000000000 units=km", mt);
        Assert.DoesNotContain("SMT_MX", mt);
        Assert.Contains("New \"Line.SBT_B1\" phases=4 bus1=\"BT1.1.2.3.4\" bus2=\"BT2.1.2.3.4\" linecode=\"C1_4\" length=0.050000000", file("SegmentosBT.dss"));
        Assert.Contains("New \"Line.RBT_R1\" phases=2 bus1=\"BT2.1.4\" bus2=\"UC1.1.4\" linecode=\"C1_2\" length=0.020000000", file("RamaisBT.dss"));
        Assert.Contains("New \"Energymeter.BusA4-_202312999_SEGMMT_M1\" element=\"Line.SMT_M1\" terminal=1", file("Medidores.dss"));
    }

    [Fact]
    public void Load_kw_matches_the_monthly_energy()
    {
        var (result, file) = Export();
        // Flat curve: kW = E / (31 days * 24 h) -> 744 kWh = 1 kW, split in two halves of 0.5 kW
        var loads = file("CargasBT_DU01.dss");
        Assert.Contains("New \"Load.BT_R1_1_M1\" bus1=\"UC1.1.4\" phases=1 conn=Wye model=2 kv=0.219393102 kw=0.5 pf=0.92", loads);
        Assert.Contains("New \"Load.BT_R1_1_M2\" bus1=\"UC1.1.4\" phases=1 conn=Wye model=3 kv=0.219393102 kw=0.5", loads);
        Assert.Contains("New \"Load.BT_R1_2_M1\" bus1=\"UC1.1.4\" phases=1 conn=Wye model=2 kv=0.219393102 kw=0.25", loads);
        Assert.Contains("daily=\"RES_DU\"", loads);
        Assert.Equal(2, result.Loads);
        // Only consumers with no energy in the whole year are left out: in February they are there with 0 kW
        Assert.Contains("New \"Load.BT_R1_1_M1\" bus1=\"UC1.1.4\" phases=1 conn=Wye model=2 kv=0.219393102 kw=0 pf=0.92", file("CargasBT_DU02.dss"));
    }

    [Fact]
    public void Masters_per_day_type_and_month()
    {
        var (result, file) = Export();
        Assert.Equal(2023, result.Year);
        var master = file("Master_SA07.dss");
        Assert.Contains("Redirect \"CargasBT_SA07.dss\"", master);
        Assert.Contains("Set Voltagebases = [0.38 13.8]", master);
        Assert.DoesNotContain("GD_", master);
        Assert.Equal(36, Directory.GetFiles(result.Folder, "Master_*.dss").Length);
        Assert.Contains(result.Warnings, w => w.Contains("not connected", StringComparison.Ordinal));
    }

    // GD registered on phase B at UC1, whose drop only carries phase A: with the BT repair it goes to phase A like a
    // load would (on node 2 it would float and the power flow would diverge as soon as the sun rises)
    [Fact]
    public void Existing_gd_follows_the_bt_phase_repair()
    {
        TestGdb WithGd() => Bdgd().Table("UGBT_tab", Row(("CTMT", "F1"), ("CEG_GD", "GD1"), ("PAC", "UC1"), ("UNI_TR_MT", "T1"),
            ("POT_INST", "5"), ("FAS_CON", "BN"), ("TEN_CON", "10"), ("SIT_ATIV", "AT")));
        var (result, file) = Export(WithGd());
        Assert.Contains("New \"generator.GD1\" phases=1 bus1=UC1.1.4 ", file("GD_BT.dss"));
        Assert.Contains(result.Warnings, w => w.Contains("generator(s) moved", StringComparison.Ordinal));

        var (_, original) = Export(WithGd(), new OpenDssExportOptions { RepairBtPhases = false });
        Assert.Contains("New \"generator.GD1\" phases=1 bus1=UC1.2.4 ", original("GD_BT.dss"));
    }

    // UGMT whose POT_INST is in W (50,000 = 50 kW: 300 kWh a year over 50,000 is far below any real capacity factor in kW)
    // plus a UGBT; GdPeakFraction scales both, GdPowerFactor sets the pf. The defaults keep bdgd2opendss (POT_INST, pf 0.92).
    private static TestGdb WithMtAndBtGd()
    {
        var mt = Row(("CTMT", "F1"), ("CEG_GD", "GDM"), ("PAC", "A"), ("POT_INST", "50000"), ("FAS_CON", "ABC"), ("TEN_CON", "49"),
                     ("SIT_ATIV", "AT"));
        for (int m = 1; m <= 12; m++) mt[$"ENE_{m:00}"] = m == 1 ? "300" : "0";
        return Bdgd()
            .Table("UGMT_tab", mt)
            .Table("UGBT_tab", Row(("CTMT", "F1"), ("CEG_GD", "GDB"), ("PAC", "UC1"), ("UNI_TR_MT", "T1"), ("POT_INST", "10"),
                                   ("FAS_CON", "AN"), ("TEN_CON", "10"), ("SIT_ATIV", "AT")));
    }

    [Fact]
    public void Existing_gd_peak_fraction_power_factor_and_mt_watts()
    {
        var (result, file) = Export(WithMtAndBtGd(), new OpenDssExportOptions { GdPeakFraction = 0.5, GdPowerFactor = 1, MtGdPowerInWatts = null });
        Assert.Contains("pf=1 kw=25 daily=default_pv_daily_mt", file("GD_MT.dss"));     // 50,000 W -> 50 kW, x 0.5
        Assert.Contains("pf=1 kw=5 daily=default_pv_daily_bt", file("GD_BT.dss"));      // UGBT is in kW: 10 x 0.5
        Assert.Contains(result.Warnings, w => w.Contains("UGMT POT_INST read in W", StringComparison.Ordinal));

        var (_, padrao) = Export(WithMtAndBtGd());
        Assert.Contains("pf=0.92 kw=50000 daily=default_pv_daily_mt", padrao("GD_MT.dss"));
        Assert.Contains("pf=0.92 kw=10 daily=default_pv_daily_bt", padrao("GD_BT.dss"));
    }
}
