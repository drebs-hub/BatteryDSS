namespace ProjetoDSS;

// Entrada pela REDE REPARADA do projeto BDGD (github.com/ortolanu/BDGD): o snapshot network.adjusted.bdgdnet, que é a
// rede da distribuidora com a conectividade consertada (chaves que ilhavam consumidores, ligações virtuais, circuitos
// trocados), e a BDGD de onde ele saiu. A conversão própria (ConversaoBdgd) usa o cadastro como está e, na Copel, perde
// alimentadores inteiros: o 876920010 sai com 0 consumidores (34 mil elementos desconectados); na rede reparada, 10.997.
//
// O alimentador é extraído e montado pelo código do projeto BDGD (Bdgd.Core, referenciado pelo .csproj quando o clone
// existe) e gravado em <saída>\dss; o master é o case_MM_DT.dss do mês e dia típico escolhidos.
public static class RedeBdgd
{
    // Snapshot procurado quando --rede não é informado: a pasta data baixada do projeto BDGD
    static readonly string PastaPadrao = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "data");
    const string NomeSnapshot = "network.adjusted.bdgdnet";

#if REDE_BDGD
    public const bool Disponivel = true;
#else
    public const bool Disponivel = false;
#endif

    // O snapshot dentro da pasta (até 3 níveis: data\data\snapshots) ou o próprio arquivo; null se não houver
    public static string? Achar(string? caminho = null)
    {
        caminho ??= PastaPadrao;
        if (File.Exists(caminho)) return caminho.EndsWith(".bdgdnet", StringComparison.OrdinalIgnoreCase) ? caminho : null;
        if (!Directory.Exists(caminho)) return null;
        var opcoes = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
        return Directory.EnumerateFiles(caminho, NomeSnapshot, opcoes).FirstOrDefault();
    }

#if REDE_BDGD
    // Devolve false quando não há o que simular (só listou os alimentadores)
    public static bool Executar(string caminhoGdal)
    {
        string snapshot = Config.RedeBdgd!;
        Console.WriteLine($"Rede:     {snapshot}");
        Console.WriteLine("          (rede reparada do projeto BDGD; --rede nenhuma usa a conversão própria)");
        var inicio = DateTime.Now;
        var (rede, _) = Bdgd.Core.Network.Services.NetworkSnapshot.Load(snapshot);
        var declarados = Bdgd.Core.Network.Services.NetworkAdjuster.ReadDeclared(
            Bdgd.Core.Network.Services.NetworkAdjuster.DeclaredPath(snapshot));
        using var gdb = Bdgd.Core.Gdal.Services.BdgdGdb.Open(caminhoGdal);
        var rastreio = new Bdgd.Core.Network.Services.CircuitTracer(rede).Trace();
        var extrator = new Bdgd.Core.Dss.Services.FeederExtractor(rede, rastreio, gdb, declarados);

        var alimentadores = extrator.Feeders().Select(f => f.Feeder).ToHashSet();
        if (Config.Alimentador is null || !alimentadores.Contains(Config.Alimentador))
        {
            if (Config.Alimentador is not null) Console.WriteLine($"\nAlimentador \"{Config.Alimentador}\" não existe nesta rede.");
            Console.WriteLine($"\nAlimentadores da rede ({alimentadores.Count}); escolha um com --alimentador <COD_ID>:");
            foreach (var a in alimentadores.Order()) Console.WriteLine($"  {a}");
            return false;
        }

        Console.WriteLine($"\n===== REDE REPARADA -> OpenDSS: alimentador {Config.Alimentador} =====");
        var dados = extrator.Extract(Config.Alimentador);
        // Reguladores: a BDGD não traz o alvo (o projeto BDGD usa o TEN_OPE); aqui vale a mesma regra da conversão
        // própria, alvo de 1,03 pu (a Copel cadastra TEN_REG 1,1), ou o --vreg-max
        double? alvoReguladores = Config.VregAutomatico ? Config.LimiteSuperiorPu - Config.FolgaVregAutomaticoPu : Config.VregMaxPu;
        var opcoes = new Bdgd.Core.Dss.Models.DssBuildOptions
        {
            HeadPu = Config.VFontePu, RegPu = alvoReguladores, PvCapFactor = Config.TetoGdRede,
        };
        var modelo = new Bdgd.Core.Dss.Services.DssModelBuilder(opcoes).Build(dados);
        // GD com energia medida acima do teto (leitura acumulada): o pico fica no POT_INST x --gd-teto
        int limitadas = modelo.Repairs.Where(r => r.Key.StartsWith("UGBT energy implies more", StringComparison.Ordinal)).Sum(r => r.Value);
        // A GD existente (UGBT pela energia medida e a curva do PVGIS) só entra com --gd-bdgd, como na conversão própria
        if (!Config.IncluirGdBdgd)
            foreach (var cargas in modelo.Loads.Values)
                cargas.RemoveAll(l => l.StartsWith("new generator.", StringComparison.OrdinalIgnoreCase));

        string pasta = Path.Combine(Config.PastaSaida, "dss");
        modelo.Write(pasta);
        Config.CaminhoDss = Path.Combine(pasta, $"case_{Config.Mes:00}_{Config.TipoDia}.dss");
        Console.WriteLine($"Montado em {(DateTime.Now - inicio).TotalSeconds:F1} s: {dados.Consumers.Count} consumidores, " +
                          $"{dados.Generators.Count} GD{(Config.IncluirGdBdgd ? "" : " (fora; use --gd-bdgd)")}, " +
                          $"{dados.NotReached.Count} elemento(s) não alcançados; arquivos em {pasta}");
        Console.WriteLine($"Dia típico: {Config.TipoDia} de {Config.Mes:00} | reguladores com alvo " +
                          (alvoReguladores is double alvo ? $"{alvo:F2} pu" : "do TEN_OPE") +
                          (Config.IncluirGdBdgd ? " | GD da BDGD pela energia medida (o --gd-pico não se aplica)" : ""));
        if (Config.IncluirGdBdgd && limitadas > 0)
            Console.WriteLine($"AVISO: {limitadas} GD com energia medida acima de {Config.TetoGdRede:0.##}x o POT_INST em algum mês " +
                              "(provável leitura acumulada): pico limitado a esse valor (--gd-teto)");
        return true;
    }
#else
    public static bool Executar(string caminhoGdal) =>
        throw new InvalidOperationException("Este ProjetoDSS foi compilado sem o projeto BDGD (clone em ..\\BDGD).");
#endif
}
