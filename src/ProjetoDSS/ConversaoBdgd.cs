using System.IO.Compression;
using Bdgd;
using Bdgd.OpenDss;

namespace ProjetoDSS;

// Entrada pela BDGD: converte o alimentador pedido para .dss (Bdgd.OpenDss, porte do bdgd2opendss)
// e aponta o Config.CaminhoDss para o master do dia típico escolhido.
public static class ConversaoBdgd
{
    // Devolve false quando não há o que simular (só listou os alimentadores, ou houve erro)
    public static bool Executar()
    {
        string caminho = Config.CaminhoBdgd!;
        Console.WriteLine($"BDGD:     {caminho}");
        using var gdb = BdgdGdb.Open(CaminhoGdal(caminho));
        var opcoes = new OpenDssExportOptions
        {
            IncludeDistributedGeneration = Config.IncluirGdBdgd,
            RepairBtPhases = Config.AjustarFasesBt,
            MaxRegulatorTargetPu = Config.VregMaxPu,
            // GD existente: pico realista e fp 1; a unidade do POT_INST da UGMT (kW ou W) é detectada pela energia
            GdPeakFraction = Config.FracaoPicoGd,
            GdPowerFactor = 1,
            MtGdPowerInWatts = null,
        };
        // Automático: só os reguladores cadastrados acima do limite superior são limitados (veja Config.VregAutomatico)
        if (Config.VregAutomatico)
        {
            opcoes.MaxRegulatorTargetPu = Config.LimiteSuperiorPu - Config.FolgaVregAutomaticoPu;
            opcoes.RegulatorCapAbovePu = Config.LimiteSuperiorPu;
        }
        var exportador = new OpenDssExporter(gdb, opcoes, Console.WriteLine);

        var alimentadores = exportador.Feeders();
        if (Config.Alimentador is null || !alimentadores.Contains(Config.Alimentador))
        {
            if (Config.Alimentador is not null) Console.WriteLine($"\nAlimentador \"{Config.Alimentador}\" não existe nesta BDGD.");
            Console.WriteLine($"\nAlimentadores da BDGD ({alimentadores.Count}); escolha um com --alimentador <COD_ID>:");
            foreach (var a in alimentadores.Order()) Console.WriteLine($"  {a}");
            return false;
        }

        Console.WriteLine($"\n===== CONVERSÃO BDGD -> OpenDSS: alimentador {Config.Alimentador} =====");
        var inicio = DateTime.Now;
        var r = exportador.Export(Config.Alimentador, Path.Combine(Config.PastaSaida, "dss"));
        Config.CaminhoDss = r.MasterPath(Config.TipoDia, Config.Mes);
        Console.WriteLine($"Convertido em {(DateTime.Now - inicio).TotalSeconds:F1} s: {r.Loads} consumidores, " +
                          $"{r.Warnings.Count} aviso(s); arquivos em {r.Folder}");
        Console.WriteLine($"Dia típico: {Config.TipoDia} de {Config.Mes:00}/{r.Year} | GD existente da BDGD: " +
                          (Config.IncluirGdBdgd ? $"incluída, pico de {Config.FracaoPicoGd:P0} da potência instalada (--gd-pico)"
                                                : "não incluída (use --gd-bdgd)"));
        if (r.CappedRegulators > 0)
            Console.WriteLine($"Reguladores: {r.CappedRegulators} cadastrado(s) com alvo acima de " +
                              $"{opcoes.RegulatorCapAbovePu ?? opcoes.MaxRegulatorTargetPu:F2} pu; alvo limitado a {opcoes.MaxRegulatorTargetPu:F2} pu" +
                              (Config.VregAutomatico ? " (automático; --vreg-max nenhum mantém o cadastro)" : " (--vreg-max)"));
        return true;
    }

    // O .zip dos Dados Abertos da ANEEL é lido direto, sem extrair: o GDAL abre "/vsizip/<zip>/<pasta .gdb>"
    public static string CaminhoGdal(string caminho)
    {
        if (Directory.Exists(caminho)) return caminho;
        using var zip = ZipFile.OpenRead(caminho);
        string? pasta = zip.Entries.Select(e => e.FullName.Replace('\\', '/'))
            .Select(n => n.IndexOf(".gdb/", StringComparison.OrdinalIgnoreCase) is int i and >= 0 ? n[..(i + 4)] : null)
            .FirstOrDefault(n => n is not null);
        if (pasta is null) throw new InvalidDataException($"O .zip não contém uma pasta .gdb: {caminho}");
        return $"/vsizip/{caminho.Replace('\\', '/')}/{pasta}";
    }
}
