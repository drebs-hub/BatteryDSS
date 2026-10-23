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
    int horaCritica = quebra.HoraVMax;
    var perfilSem = PerfilNaHora("Sem GD", 0, null, horaCritica);
    var perfilQuebra = PerfilNaHora($"Com GD ({quebra.KwGd:F0} kWp)", quebra.Fator, null, horaCritica);

    // O circuito está no ponto de quebra, na hora crítica: relatórios nativos do OpenDSS desse estado
    sim.ExportarRelatoriosOpenDss(Config.PastaSaida);
    Relatorios.ExportarPerfil("perfil_tensao.csv", perfilSem, perfilQuebra);
    GraficoPerfil.Gerar(Path.Combine(Config.PastaSaida, "perfil_tensao.html"),
        $"Hora crítica {horaCritica}h · ponto de quebra com {quebra.KwGd:N0} kWp de GD (fator {quebra.Fator:F4})",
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
    Console.WriteLine($"Despacho: carga prioritária [{string.Join(", ", sim.Despacho.HorasCarga)}] " +
                      $"| carga extra [{string.Join(", ", sim.Despacho.HorasCargaExtra.Order())}] " +
                      $"| descarga prioritária [{string.Join(", ", sim.Despacho.HorasDescarga)}] " +
                      $"| descarga extra [{string.Join(", ", sim.Despacho.HorasDescargaExtra)}]");

    var otimizador = new OtimizadorBaterias(motores, sim, fatorEtapa3);
    if (otimizador.Candidatas.Count == 0)
    {
        Console.WriteLine("\nO circuito não tem barras trifásicas (fora as de referência) para instalar baterias.");
        return 1;
    }

    // Objetivo: resolver sobretensão E subtensão com o menor custo (e, empatando, menos baterias)
    var solucao = otimizador.Resolver("Sobretensão + subtensão", exigirSubtensao: true, cenario);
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
    foreach (var (arquivo, hora, quando) in new[] { ("perfil_baterias_dia", cenario.HoraVMax, "sobretensão"),
                                                     ("perfil_baterias_noite", cenario.HoraVMin, "subtensão") })
    {
        Perfil[] perfis = casoReal
            ? [PerfilNaHora("Caso real", 0, null, hora), PerfilNaHora(nomeBat, 0, final.Baterias, hora)]
            : [PerfilNaHora("Sem GD", 0, null, hora),
               PerfilNaHora($"Com GD ({cenario.KwGd:F0} kWp)", fatorEtapa3, null, hora),
               PerfilNaHora(nomeBat, fatorEtapa3, final.Baterias, hora)];
        Relatorios.ExportarPerfil(arquivo + ".csv", perfis);
        GraficoPerfil.Gerar(Path.Combine(Config.PastaSaida, arquivo + ".html"),
            $"Hora {hora}h (pior {quando} {doCenario}) · baterias: {final.Nome}, R$ {final.Custo:N0}",
            perfis, final.Baterias);
    }

    if (Config.TesteNuvem) TestarNuvens(final, fatorEtapa3);

    Console.WriteLine($"\nSaídas exportadas em {Config.PastaSaida}");
    Console.WriteLine("Gráficos: " + (casoReal ? "" : "perfil_tensao.html, ") + "perfil_baterias_dia.html, perfil_baterias_noite.html");
    return 0;
}

// A otimização usa passos de 1 h e uma curva solar suave, que não mostram as passagens de nuvem. Aqui a
// solução é simulada em passos de 1 minuto com a geração solar oscilando (Nuvens): sem nuvem (a referência
// na mesma resolução), com nuvem sem as baterias e com nuvem com as baterias.
void TestarNuvens(OtimizadorBaterias.Solucao final, double fator)
{
    Console.WriteLine("\n===== TESTE DA SOLUÇÃO COM NUVENS (passos de 1 minuto) =====");
    if (sim.ContarFontesSolares(fator) == 0)
    {
        Console.WriteLine("O circuito não tem geração solar: o teste com nuvens não se aplica" +
                          (Config.CasoReal ? " (no caso real, a GD da BDGD entra com --gd-bdgd)." : "."));
        return;
    }
    var relogio = System.Diagnostics.Stopwatch.StartNew();
    var nuvem = Config.ArquivoNuvem is string arquivo ? Nuvens.Ler(arquivo) : Nuvens.Perfil(Config.SementeNuvem);
    Console.WriteLine(Nuvens.Descrever(nuvem) +
                      (Config.ArquivoNuvem is null ? $" (sintético, --semente-nuvem {Config.SementeNuvem})" : $" ({Config.ArquivoNuvem})"));

    // Sem baterias na solução, as simulações "com bat." repetiriam as "sem bat."
    bool comBaterias = final.Baterias.Count > 0;
    (string, IReadOnlyList<Bateria>?, double[])[] pedidos = comBaterias
        ? [("Sem nuvem, com bat.", final.Baterias, Nuvens.CeuClaro()), ("Com nuvem, sem bat.", null, nuvem), ("Com nuvem, com bat.", final.Baterias, nuvem)]
        : [("Sem nuvem", null, Nuvens.CeuClaro()), ("Com nuvem", null, nuvem)];
    var saidas = motores.SimularNuvens(fator, pedidos);
    foreach (var (_, erro) in saidas.Where(s => s.Erro is not null))
        Console.WriteLine(erro!.Message);
    if (saidas.Any(s => s.Resultado is null))
    {
        Console.WriteLine("O teste com nuvens não terminou (acima, a simulação que falhou).");
        return;
    }
    var casos = saidas.Select(s => s.Resultado!).ToList();
    Relatorios.CompararNuvens(casos);

    var (referencia, comNuvem) = (casos[0], casos[^1]);
    string quem = !comBaterias ? "o circuito" : final.Viavel ? "a solução" : "a melhor tentativa de baterias (que não resolve o caso)";
    int violacoes = comNuvem.MinutosSobre + comNuvem.MinutosSub, violacoesRef = referencia.MinutosSobre + referencia.MinutosSub;
    Console.WriteLine(violacoes == 0
        ? $"Resultado: {quem} CONTINUA sem violações de tensão com as nuvens."
        : violacoes <= violacoesRef
            ? $"Resultado: com {quem}, as nuvens não aumentam as violações: {violacoes} minuto(s) com violação com nuvem, " +
              $"{violacoesRef} sem." + (final.Viavel && violacoesRef > 0
                  ? " As de sem nuvem aparecem só na resolução de 1 minuto: na de 1 h, a solução não tem violação." : "")
            : $"Resultado: com as nuvens, {quem} tem {comNuvem.MinutosSobre} minuto(s) com sobretensão e {comNuvem.MinutosSub} com " +
              $"subtensão ({violacoesRef} sem nuvem)." + (comBaterias ? " As baterias seguem o despacho horário e não compensam as nuvens." : ""));

    if (comNuvem.Reguladores == 0)
        Console.WriteLine("Reguladores: o circuito não tem.");
    else
        Console.WriteLine($"Reguladores: {comNuvem.OperacoesTap} operações de tap com nuvem e {referencia.OperacoesTap} sem" +
                          (referencia.OperacoesTap > 0 ? $" ({(double)comNuvem.OperacoesTap / referencia.OperacoesTap:F1} vezes)" : "") +
                          (comBaterias ? $"; com nuvem e sem as baterias, {casos[1].OperacoesTap}." : "."));

    // A potência das baterias muda de uma vez (na virada da hora do despacho, ou quando chegam à reserva ou enchem):
    // se a maior variação aparece no mesmo minuto sem nuvem e é maior que sem as baterias, ela vem delas
    if (comBaterias && comNuvem.MinutoMaiorVariacao == referencia.MinutoMaiorVariacao && comNuvem.MaiorVariacaoPct > casos[1].MaiorVariacaoPct)
        Console.WriteLine($"A maior variação ({comNuvem.MaiorVariacaoPct:F1} % em {comNuvem.NoMaiorVariacao} às " +
                          $"{ResultadoNuvem.Hora(comNuvem.MinutoMaiorVariacao)}) acontece também sem nuvem: vem das baterias, que mudam " +
                          "de potência de uma vez (virada da hora do despacho, reserva atingida ou carga completa), não das nuvens.");
    Console.WriteLine($"Teste com nuvens em {relogio.Elapsed.TotalSeconds:F0} s; minuto a minuto em teste_nuvem_minutos.csv");
}

// Fecha uma lista de barras no console que foi cortada em Config.MaxListadas
static void AvisarRestantes(int total)
{
    if (total > Config.MaxListadas)
        Console.WriteLine($"  ... e mais {total - Config.MaxListadas} barra(s) com a mesma regra");
}

// Resolve o dia até a hora pedida e lê o perfil de tensão x distância nesse instante
Perfil PerfilNaHora(string nome, double fator, IReadOnlyList<Bateria>? baterias, int hora)
{
    sim.SimularDia(fator, baterias, pararNaHora: hora);
    return sim.ColetarPerfil(nome);
}
