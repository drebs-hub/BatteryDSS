using ProjetoDSS;

if (!Config.CarregarArgumentos(args)) return 1;

// BDGD: converte o alimentador para .dss antes de tudo
if (Config.CaminhoBdgd is not null)
{
    try
    {
        bool pronto = Config.RedeBdgd is null ? ConversaoBdgd.Executar() : RedeBdgd.Executar(ConversaoBdgd.CaminhoGdal(Config.CaminhoBdgd));
        if (!pronto) return 1;
    }
    catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or ApplicationException)
    {
        Console.WriteLine($"\nErro ao converter a BDGD: {e.Message}");
        return 1;
    }
    Console.WriteLine();
}

Console.WriteLine($"Circuito: {Config.CaminhoDss}");
Console.WriteLine($"Saída:    {Config.PastaSaida}");
Console.WriteLine(Config.VminUsuario
    ? $"Limites:  {Config.LimiteInferiorPu:F3} a {Config.LimiteSuperiorPu:F3} pu"
    : $"Limites:  {Config.LimiteInferiorPu:F2} (MT) / {Config.LimiteInferiorBtPu:F2} (BT) a {Config.LimiteSuperiorPu:F2} pu (PRODIST)");
Console.WriteLine($"Folga:    {Config.ToleranciaPioraPu:F4} pu (barras que já violam sem GD)");
if (Config.VFontePu is double vFonte) Console.WriteLine($"Fonte:    {vFonte:F3} pu (--vfonte, no lugar da do circuito)");
Console.WriteLine($"Threads:  {Config.Threads} simulações em paralelo");
if (Config.CasoReal) Console.WriteLine("Modo:     caso real (baterias para as violações que já existem, sem GD adicionada)");

var sim = new Simulador();
var motores = new Motores(sim, Config.Threads);   // simulações em paralelo (varredura, busca binária, triagem, baterias)
try
{
    var problemas = sim.Diagnosticar();
    if (problemas.Count > 0)
    {
        Console.WriteLine("\nO circuito não pode ser analisado:");
        problemas.ForEach(p => Console.WriteLine($"  - {p}"));
        return 1;
    }

    Config.BarrasIgnoradas = Config.BarrasIgnoradasUsuario ?? sim.DetectarBarrasReferencia();
    Console.WriteLine("Barras fora do critério de violação: " +
                      (Config.BarrasIgnoradas.Length > 0 ? string.Join(", ", Config.BarrasIgnoradas) : "nenhuma") +
                      (Config.BarrasIgnoradasUsuario is null ? " (detecção automática; ajuste com --ignorar)" : ""));

    return Executar();
}
catch (ArgumentException e)
{
    Console.WriteLine($"\nErro: {e.Message}");
    return 1;
}
catch (NaoConvergiuException e)
{
    Console.WriteLine($"\nO fluxo de potência não convergiu: {e.Message}");
    return 1;
}
catch (Exception e) when (e.GetType().Namespace == "dss_sharp")
{
    // Erros de sintaxe/objeto do .dss chegam como exceção do dss_sharp
    Console.WriteLine($"\nErro do OpenDSS: {e.Message}");
    return 1;
}

int Executar()
{
    Relatorios.LimparSaida();

    // ---------- ETAPA 1: CASO BASE (SEM GD) ----------
    var casoBase = sim.SimularDia(0);

    // Barras que já estão acima do limite, ou a menos de 'folga' dele, SEM GD: qualquer ruído de tap
    // já contaria como "quebra", então o limite delas passa a ser a tensão do caso base + folga
    double limiteFolga = Config.LimiteSuperiorPu - Config.ToleranciaPioraPu;
    var noLimite = casoBase.VMaxBarra.Where(p => !Config.BarrasIgnoradas.Contains(p.Key) && p.Value > limiteFolga)
                                     .OrderByDescending(p => p.Value).ToList();
    bool recalcular = false;
    if (noLimite.Count > 0)
    {
        Console.WriteLine($"\nAVISO: sem nenhuma GD, há {noLimite.Count} barra(s) acima de {Config.LimiteSuperiorPu:F3} pu " +
                          $"ou a menos de {Config.ToleranciaPioraPu} pu dele:");
        var reguladas = sim.BarrasReguladas();
        var ignoradas = Config.BarrasIgnoradas.ToList();

        int listadas = 0;
        foreach (var (barra, v) in noLimite)
        {
            // Saída de regulador ACIMA do limite: a tensão é definida pelo ajuste do regulador (vreg, R, X),
            // não pela GD, e nenhuma bateria muda isso -> fica fora do critério (se o usuário não fixou --ignorar)
            string texto;
            bool saidaDeRegulador = v > Config.LimiteSuperiorPu && Config.BarrasIgnoradasUsuario is null
                                    && reguladas.ContainsKey(barra);
            if (saidaDeRegulador)
            {
                ignoradas.Add(barra);
                texto = $"  {barra}: {v:F4} pu  -> saída do regulador {reguladas[barra]}; fica fora do critério " +
                        "(revise o ajuste dele no .dss)";
            }
            else if (Config.CasoReal)
            {
                // Caso real: a sobretensão que já existe é o problema a resolver (nada é relaxado)
                if (v <= Config.LimiteSuperiorPu) continue;
                texto = $"  {barra}: {v:F4} pu  -> sobretensão do caso real: as baterias precisam resolvê-la";
            }
            else
            {
                Config.LimiteSuperiorBase[barra] = v + Config.ToleranciaPioraPu;
                texto = $"  {barra}: {v:F4} pu  -> limite desta barra passa a ser {v + Config.ToleranciaPioraPu:F4} pu " +
                        "(a GD não pode piorar)";
            }
            if (listadas++ < Config.MaxListadas) Console.WriteLine(texto);
        }
        AvisarRestantes(noLimite.Count);
        Config.BarrasIgnoradas = ignoradas.ToArray();
        recalcular = true;
    }

    // Subtensão CRÍTICA (PRODIST) já sem GD: pede obra na rede, não bateria. Essas barras saem do que a
    // otimização precisa resolver: o limite delas passa a ser a tensão do caso base - folga (não pode piorar).
    var criticas = casoBase.VMinBarra
        .Where(p => !Config.BarrasIgnoradas.Contains(p.Key) && p.Value > 0 && p.Value < Config.LimiteCriticoPu(p.Key))
        .OrderBy(p => p.Value).ToList();
    if (criticas.Count > 0)
    {
        if (Config.ResolverSubtensaoCritica)
            Console.WriteLine($"\nAVISO: sem nenhuma GD, {criticas.Count} barra(s) em subtensão crítica " +
                              $"(mínima {criticas[0].Value:F4} pu em {criticas[0].Key}); " +
                              "a otimização vai tentar resolvê-las (--resolver-subtensao-critica)");
        else
        {
            Console.WriteLine($"\nAVISO: sem nenhuma GD, {criticas.Count} barra(s) em subtensão CRÍTICA " +
                              "(PRODIST: < 0,87 pu na BT, < 0,90 pu na MT).");
            Console.WriteLine("  Isso pede obra na rede, não bateria: essas barras só não podem piorar " +
                              "(use --resolver-subtensao-critica para tentar resolver).");
            foreach (var (barra, v) in criticas.Take(Config.MaxListadas))
                Console.WriteLine($"  {barra}: {v:F4} pu  -> limite inferior desta barra passa a ser " +
                                  $"{v - Config.ToleranciaPioraPu:F4} pu");
            AvisarRestantes(criticas.Count);
            foreach (var (barra, v) in criticas)
                Config.LimiteInferiorBase[barra] = v - Config.ToleranciaPioraPu;
            recalcular = true;
        }
    }
    if (recalcular) casoBase = sim.SimularDia(0);   // recalcula o excesso com os novos limites
    Relatorios.Imprimir(Config.CasoReal ? "CASO REAL (sem GD adicionada)" : "CASO BASE (sem GD)", casoBase);

    // ---------- CASO REAL: baterias para as violações que já existem, sem a varredura de GD ----------
    if (Config.CasoReal)
    {
        if (casoBase.ExcessoSup <= 0 && casoBase.ExcessoInf <= 0)
        {
            Console.WriteLine("\nO caso real não tem violação a resolver" +
                              (criticas.Count > 0 && !Config.ResolverSubtensaoCritica
                                  ? " (a subtensão crítica fica de fora; use --resolver-subtensao-critica)." : "."));
            return 0;
        }
        return AlocarBaterias(casoBase, casoBase, 0);
    }

    // ---------- ETAPA 2a: AUMENTAR A GD ATÉ VIOLAR O LIMITE (varredura grossa) ----------
    Console.WriteLine("\n===== VARREDURA DE PENETRAÇÃO DE GD =====");
    var (ultimoOk, violacao, passos) = motores.Varrer(casoBase);
    List<ResultadoDia> varredura = [casoBase, .. passos];

    if (violacao is null)
    {
        Console.WriteLine($"\nNenhuma violação até {Config.FatorMaximo:F0}x o kW das cargas: o circuito comporta toda a GD testada.");
        return 0;
    }

    // ---------- ETAPA 2b: REFINAR O PONTO DE QUEBRA (busca binária) ----------
    Console.WriteLine($"\n===== REFINAMENTO DO PONTO DE QUEBRA (tolerância de fator {Config.ToleranciaFator}) =====");
    var (hostingCapacity, quebra, testados) = motores.RefinarPontoDeQuebra(ultimoOk, violacao);
    varredura.AddRange(testados);

    Relatorios.Imprimir("ÚLTIMO PONTO SEM VIOLAÇÃO (hosting capacity)", hostingCapacity);
    Relatorios.Imprimir("PONTO DE QUEBRA (primeira violação)", quebra);

    // ---------- COMPARAÇÃO ANTES x DEPOIS DA GD ----------
    Relatorios.CompararResumo("COMPARAÇÃO DO SISTEMA: ANTES x DEPOIS DA GD", "comparacao_resumo.csv",
        ("Sem GD", casoBase), ("Hosting cap.", hostingCapacity), ("Com violação", quebra));
    Relatorios.CompararHoras("PERFIL HORÁRIO: SEM GD x PONTO DE QUEBRA", "comparacao_horaria.csv",
        ("Sem GD", casoBase), ("Ponto de quebra", quebra));
    Relatorios.CompararBarras(casoBase, hostingCapacity, quebra);
    Relatorios.ExportarVarredura(varredura);

    // Perfil de tensão x distância na hora crítica, sem GD e no ponto de quebra
    int passoCritico = quebra.PassoVMax;
    var perfilSem = PerfilNoPasso("Sem GD", 0, null, passoCritico);
    var perfilQuebra = PerfilNoPasso($"Com GD ({quebra.KwGd:F0} kWp)", quebra.Fator, null, passoCritico);

    // O circuito está no ponto de quebra, na hora crítica: relatórios nativos do OpenDSS desse estado
    sim.ExportarRelatoriosOpenDss(Config.PastaSaida);
    Relatorios.ExportarPerfil("perfil_tensao.csv", perfilSem, perfilQuebra);
    GraficoPerfil.Gerar(Path.Combine(Config.PastaSaida, "perfil_tensao.html"),
        $"Hora crítica {Config.Relogio(passoCritico)} · ponto de quebra com {quebra.KwGd:N0} kWp de GD (fator {quebra.Fator:F4})",
        [perfilSem, perfilQuebra]);

    // ---------- ETAPA 3: BATERIAS ----------
    double fatorEtapa3 = quebra.Fator * Config.MultiplicadorGdEtapa3;
    var cenario = Config.MultiplicadorGdEtapa3 == 1.0 ? quebra : sim.SimularDia(fatorEtapa3);
    Relatorios.Imprimir($"ETAPA 3 — CENÁRIO PARA ALOCAÇÃO DE BATERIAS ({Config.MultiplicadorGdEtapa3:F2} x ponto de quebra)", cenario);
    return AlocarBaterias(casoBase, cenario, fatorEtapa3);
}

// Escolhe as baterias para o cenário (o da etapa 3, com GD, ou no caso real o próprio caso base) e exporta
// as comparações e os perfis de tensão
int AlocarBaterias(ResultadoDia casoBase, ResultadoDia cenario, double fatorEtapa3)
{
    bool casoReal = Config.CasoReal;
    string nomeCenario = casoReal ? "Caso real" : "Com GD";
    sim.Despacho = Despacho.APartirDe(cenario);
    var d = sim.Despacho;
    Console.WriteLine($"Despacho (passos de {Config.ResolucaoMin} min): carga prioritária [{Despacho.Faixas(d.PassosCarga)}] " +
                      $"| carga extra [{Despacho.Faixas(d.PassosCargaExtra)}] " +
                      $"| descarga prioritária [{Despacho.Faixas(d.PassosDescarga)}] " +
                      $"| descarga extra [{Despacho.Faixas(d.PassosDescargaExtra)}]");

    var otimizador = new OtimizadorBaterias(motores, sim, fatorEtapa3);
    if (otimizador.Candidatas.Count == 0)
    {
        Console.WriteLine("\nO circuito não tem barras trifásicas (fora as de referência) para instalar baterias.");
        return 1;
    }

    // Pré-diagnóstico: os casos que já dariam errado (violação espalhada pela rede) não passam pela otimização
    if (Config.UsarPreDiagnostico || Config.SoPreDiagnostico)
    {
        bool seguir = PreDiagnostico.Avaliar(sim, cenario, fatorEtapa3, otimizador.Candidatas.Count);
        if (!seguir && !Config.SoPreDiagnostico) seguir = PerguntarSeOtimiza();
        if (Config.SoPreDiagnostico || !seguir)
        {
            Console.WriteLine($"\nSaídas exportadas em {Config.PastaSaida}: pre_diagnostico.csv, elementos_problematicos.csv");
            return 0;
        }
    }

    // Objetivo: resolver sobretensão E subtensão com o menor custo (e, empatando, menos baterias)
    var solucao = Config.ArquivoBaterias is string arquivoBaterias
        ? otimizador.AvaliarDadas("Sobretensão + subtensão", LerBaterias(arquivoBaterias))
        : otimizador.Resolver("Sobretensão + subtensão", exigirSubtensao: true, cenario);
    List<OtimizadorBaterias.Solucao> solucoes = [solucao];

    // Se o catálogo não consegue resolver as duas, mostra também a solução mais barata que resolve
    // a sobretensão sem piorar a subtensão (para não sair sem nenhuma resposta útil)
    if (!solucao.Viavel && cenario.ExcessoSup > 0)
    {
        Console.WriteLine("\nNão foi possível resolver sobretensão e subtensão juntas; buscando a solução só para a sobretensão.");
        solucoes.Add(otimizador.Resolver("Só sobretensão (alternativa)", exigirSubtensao: false, cenario));
    }

    Relatorios.ImprimirSolucoes([.. solucoes]);

    var final = solucoes.FirstOrDefault(s => s.Viavel) ?? solucao;
    (string, ResultadoDia)[] antes = casoReal ? [("Caso real", casoBase)] : [("Sem GD", casoBase), ("Com GD", cenario)];
    Relatorios.CompararResumo(casoReal ? "CASO REAL x COM BATERIAS" : "ETAPA 3: SEM GD x COM GD x COM BATERIAS",
        "comparacao_resumo_baterias.csv", [.. antes, .. solucoes.Select(s => ($"Bat.: {s.Nome}", s.Resultado))]);
    Relatorios.CompararHoras($"PERFIL HORÁRIO: {nomeCenario.ToUpperInvariant()} x COM BATERIAS ({final.Nome})",
        "comparacao_horaria_baterias.csv", (nomeCenario, cenario), ("Com baterias", final.Resultado));

    // Perfis com baterias: na hora de sobretensão (dia) e na de subtensão (noite)
    string nomeBat = $"{nomeCenario} + baterias ({final.Baterias.Count})";
    string doCenario = casoReal ? "do caso real" : "do cenário com GD";
    foreach (var (arquivo, passo, quando) in new[] { ("perfil_baterias_dia", cenario.PassoVMax, "sobretensão"),
                                                     ("perfil_baterias_noite", cenario.PassoVMin, "subtensão") })
    {
        Perfil[] perfis = casoReal
            ? [PerfilNoPasso("Caso real", 0, null, passo), PerfilNoPasso(nomeBat, 0, final.Baterias, passo)]
            : [PerfilNoPasso("Sem GD", 0, null, passo),
               PerfilNoPasso($"Com GD ({cenario.KwGd:F0} kWp)", fatorEtapa3, null, passo),
               PerfilNoPasso(nomeBat, fatorEtapa3, final.Baterias, passo)];
        Relatorios.ExportarPerfil(arquivo + ".csv", perfis);
        GraficoPerfil.Gerar(Path.Combine(Config.PastaSaida, arquivo + ".html"),
            $"{Config.Relogio(passo)} (pior {quando} {doCenario}) · baterias: {final.Nome}, R$ {final.Custo:N0}",
            perfis, final.Baterias);
    }

    if (final.Baterias.Count > 0) sim.ExportarBaterias(Path.Combine(Config.PastaSaida, "baterias.dss"), final.Baterias);
    if (Config.Ilhamento) Ilhamento.Avaliar(sim, final);
    if (Config.TesteDias) TestarDias(final, fatorEtapa3);

    Console.WriteLine($"\nSaídas exportadas em {Config.PastaSaida}");
    Console.WriteLine("Gráficos: " + (casoReal ? "" : "perfil_tensao.html, ") + "perfil_baterias_dia.html, perfil_baterias_noite.html");
    return 0;
}

// Caso flagrado como inviável: no terminal, o usuário decide se otimiza mesmo assim (até Config.TempoMaxMin de espera
// pela otimização). Sem terminal (lote, script), não há quem responda: a otimização é pulada, e --sem-pre-diagnostico a força.
static bool PerguntarSeOtimiza()
{
    if (Console.IsInputRedirected)
    {
        Console.WriteLine("(sem terminal para perguntar: a otimização foi pulada; --sem-pre-diagnostico roda mesmo assim)");
        return false;
    }
    Console.Write($"\nRodar a otimização mesmo assim? Leva até {Config.TempoMaxMin:F0} min e provavelmente não vai resolver. [s/N] ");
    string? resposta = Console.ReadLine()?.Trim().ToLowerInvariant();
    bool sim = resposta is "s" or "sim" or "y" or "yes";
    Console.WriteLine(sim ? "Otimizando mesmo assim." : "Otimização pulada.");
    return sim;
}

// A solução é dimensionada num dia só (o típico, de céu claro, em passos de Config.ResolucaoMin) e com o despacho fixo dele. Aqui ela
// é simulada em passos de 1 minuto em dias diferentes, sem e com as baterias, para ver se continua valendo:
// - céu claro: o próprio dia típico, na resolução de 1 minuto (a referência);
// - parcialmente nublado: nuvens passando, cada usina coberta com o atraso da distância (veja Nuvens);
// - nublado: a geração baixa o dia todo, mas as baterias carregam nas mesmas horas (puxam da rede ao meio-dia);
// - domingo (carga leve), de céu claro: o pior caso de sobretensão, com a carga do domingo da mesma rede (o master
//   do dia típico DO ao lado do usado) ou, sem ele, toda a carga a Config.MultCargaLeve.
// A violação é contada em minutos e também em intervalos de 10 minutos, como o PRODIST mede a tensão em regime.
void TestarDias(OtimizadorBaterias.Solucao final, double fator)
{
    Console.WriteLine("\n===== TESTE DA SOLUÇÃO EM OUTROS DIAS (passos de 1 minuto) =====");
    var relogio = System.Diagnostics.Stopwatch.StartNew();
    bool temSol = sim.ContarFontesSolares(fator) > 0;
    var dias = DiasDeTeste(temSol);
    if (!temSol)
        Console.WriteLine("O circuito não tem geração solar: os dias nublados não se aplicam" +
                          (Config.CasoReal ? " (no caso real, a GD da BDGD entra com --gd-bdgd)." : "."));
    foreach (var dia in dias)
        Console.WriteLine($"  {dia.Nome,-15} {dia.Sol.Descricao}" +
                          (dia.Dss is string master ? $", carga de {Path.GetFileName(master)}" : "") +
                          (dia.MultCarga != 1 ? $", carga a {100 * dia.MultCarga:F0} %" : ""));
    var nublado = dias.FirstOrDefault(d => d.Sol.Variavel);
    if (nublado is not null)
        Console.WriteLine($"  Nuvens: {Nuvens.Descrever(nublado.Sol)}; andam a {Config.VelocidadeNuvem:0.#} m/s " +
                          $"no rumo {Config.RumoNuvem:0}° (--nuvem-vento, --nuvem-rumo)");

    bool comBaterias = final.Baterias.Count > 0;
    var pedidos = dias.SelectMany(d => comBaterias
        ? new (string, IReadOnlyList<Bateria>?, DiaTeste)[] { ($"{d.Nome}, sem bat.", null, d), ($"{d.Nome}, com bat.", final.Baterias, d) }
        : [($"{d.Nome}", null, d)]).ToList();
    var saidas = motores.SimularNuvens(fator, pedidos);
    foreach (var (_, erro) in saidas.Where(s => s.Erro is not null))
        Console.WriteLine(erro!.Message);
    if (saidas.Any(s => s.Resultado is null))
    {
        Console.WriteLine("O teste em outros dias não terminou (acima, a simulação que falhou).");
        return;
    }
    var casos = saidas.Select(s => s.Resultado!).ToList();
    int porDia = comBaterias ? 2 : 1;
    var sem = dias.Select((_, i) => casos[porDia * i]).ToList();
    var com = comBaterias ? dias.Select((_, i) => casos[2 * i + 1]).ToList() : null;
    Relatorios.CompararDias(dias, sem, com);

    if (comBaterias)
    {
        string quem = final.Viavel ? "A solução" : "A melhor tentativa de baterias (que não resolve o dia típico)";
        var falhas = dias.Select((d, i) => (d, s: sem[i], c: com![i])).Where(x => x.c.Intervalos10Fora > 0).ToList();
        var pioras = falhas.Where(x => x.c.Intervalos10Fora > x.s.Intervalos10Fora).ToList();
        Console.WriteLine(falhas.Count == 0
            ? $"Resultado: {quem.ToLowerInvariant()} vale em todos os dias testados: nenhum intervalo de 10 min com a tensão fora dos limites."
            : $"Resultado: {quem.ToLowerInvariant()} não resolve todos os dias: com as baterias, sobram intervalos de 10 min fora dos limites em " +
              string.Join(", ", falhas.Select(x => $"{x.d.Nome} ({x.c.Intervalos10Fora})")) + "." +
              (pioras.Count > 0 ? " Pioram com as baterias: " + string.Join(", ", pioras.Select(x => x.d.Nome)) +
                                  ". As baterias seguem o despacho fixo do dia típico e não reagem ao dia que acontece." : ""));

        // A potência das baterias muda de uma vez (na virada do passo do despacho, ou quando chegam à reserva ou enchem):
        // se a maior variação do dia nublado aparece no mesmo minuto no céu claro e é maior que sem as baterias, ela vem delas
        int claro = dias.FindIndex(d => !d.Sol.Variavel && d.Dss is null && d.MultCarga == 1), parcial = dias.IndexOf(nublado!);
        if (claro >= 0 && parcial >= 0 && com![parcial].MinutoMaiorVariacao == com[claro].MinutoMaiorVariacao
            && com[parcial].MaiorVariacaoPct > sem[parcial].MaiorVariacaoPct)
            Console.WriteLine($"A maior variação do dia {nublado!.Nome.ToLowerInvariant()} ({com[parcial].MaiorVariacaoPct:F1} % em " +
                              $"{com[parcial].NoMaiorVariacao} às {ResultadoNuvem.Hora(com[parcial].MinutoMaiorVariacao)}) acontece também " +
                              "no céu claro: vem das baterias, que mudam de potência de uma vez (virada do passo do despacho, reserva " +
                              "atingida ou carga completa), não das nuvens.");
    }
    Console.WriteLine($"Teste em outros dias em {relogio.Elapsed.TotalSeconds:F0} s; minuto a minuto em teste_dias_minutos.csv");
}

// Céu claro sempre; os nublados só com geração solar; o domingo pelo master do dia DO ao lado do usado (o nome com
// o tipo de dia trocado, como case_01_DU.dss -> case_01_DO.dss) ou, sem ele, pela carga multiplicada
static List<DiaTeste> DiasDeTeste(bool temSol)
{
    var dias = new List<DiaTeste> { new("Céu claro", Nuvens.CeuClaro()) };
    if (temSol)
    {
        dias.Add(new("Parc. nublado", Config.ArquivoNuvem is string arquivo ? Nuvens.Ler(arquivo) : Nuvens.Perfil(Config.SementeNuvem)));
        dias.Add(new("Nublado", Nuvens.Nublado(Config.TransmitanciaNublado)));
    }
    if (Config.TipoDia == "DO") return dias;   // o dia típico já é o domingo
    string nome = Path.GetFileName(Config.CaminhoDss);
    string domingo = System.Text.RegularExpressions.Regex.Replace(nome, $@"(?<=^|[_\-.]){Config.TipoDia}(?=[_\-.])", "DO",
                                                                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    string caminho = Path.Combine(Path.GetDirectoryName(Config.CaminhoDss)!, domingo);
    dias.Add(domingo != nome && File.Exists(caminho)
        ? new("Domingo", Nuvens.CeuClaro(), Dss: caminho)
        : new("Carga leve", Nuvens.CeuClaro(), MultCarga: Config.MultCargaLeve));
    return dias;
}

// Baterias do baterias.csv de uma rodada anterior (--avaliar): Barra e Modelo pelas colunas do cabeçalho, o modelo
// pelo Id no catálogo em uso (os monofásicos pedem --monofasicas, como na rodada original). Com mais de uma solução
// no arquivo, a primeira viável (ou a primeira).
static List<Bateria> LerBaterias(string arquivo)
{
    var linhas = File.ReadAllLines(arquivo).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
    var cabecalho = linhas[0].Split(';');
    int barra = Array.IndexOf(cabecalho, "Barra"), modelo = Array.IndexOf(cabecalho, "Modelo");
    int solucao = Array.IndexOf(cabecalho, "Solução"), viavel = Array.IndexOf(cabecalho, "Viável");
    if (barra < 0 || modelo < 0) throw new ArgumentException($"{arquivo}: faltam as colunas Barra e Modelo.");
    var dados = linhas.Skip(1).Select(l => l.Split(';')).Where(c => c.Length > modelo && c[modelo] != "").ToList();
    if (solucao >= 0 && dados.Count > 0)
    {
        var escolhida = dados.FirstOrDefault(c => viavel >= 0 && c[viavel] == "sim") ?? dados[0];
        dados = dados.Where(c => c[solucao] == escolhida[solucao]).ToList();
    }
    return dados.Select(c =>
        new Bateria(c[barra].ToLowerInvariant(), Config.Catalogo.FirstOrDefault(m => m.Id == c[modelo])
            ?? throw new ArgumentException($"{arquivo}: o modelo {c[modelo]} não está no catálogo (monofásico? use --monofasicas).")))
        .ToList();
}

// Fecha uma lista de barras no console que foi cortada em Config.MaxListadas
static void AvisarRestantes(int total)
{
    if (total > Config.MaxListadas)
        Console.WriteLine($"  ... e mais {total - Config.MaxListadas} barra(s) com a mesma regra");
}

// Resolve o dia até o passo pedido e lê o perfil de tensão x distância nesse instante
Perfil PerfilNoPasso(string nome, double fator, IReadOnlyList<Bateria>? baterias, int passo)
{
    sim.SimularDia(fator, baterias, pararNoPasso: passo);
    return sim.ColetarPerfil(nome);
}
