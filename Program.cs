using ProjetoDSS;

Relatorios.LimparSaida();
var sim = new Simulador();

// ---------- ETAPA 1: CASO BASE (SEM GD) ----------
var casoBase = sim.SimularDia(0);
Relatorios.Imprimir("CASO BASE (sem GD)", casoBase);

// ---------- ETAPA 2a: AUMENTAR A GD ATÉ VIOLAR 1,05 pu (varredura grossa) ----------
Console.WriteLine("\n===== VARREDURA DE PENETRAÇÃO DE GD =====");
var varredura = new List<ResultadoDia> { casoBase };
ResultadoDia ultimoOk = casoBase;
ResultadoDia? violacao = null;

for (double fator = Config.PassoFator; fator <= Config.FatorMaximo + 1e-9; fator += Config.PassoFator)
{
    var r = sim.SimularDia(fator);
    varredura.Add(r);
    Relatorios.ImprimirIteracao(r);

    if (r.Violou)
    {
        violacao = r;
        break;
    }
    ultimoOk = r;
}

if (violacao is null)
{
    Console.WriteLine($"\nNenhuma violação até fator {Config.FatorMaximo}. Aumente Config.FatorMaximo.");
    return;
}

// ---------- ETAPA 2b: REFINAR O PONTO DE QUEBRA (busca binária) ----------
Console.WriteLine($"\n===== REFINAMENTO DO PONTO DE QUEBRA (tolerância {Config.ToleranciaKw} kW) =====");
var (hostingCapacity, quebra, testados) = sim.RefinarPontoDeQuebra(ultimoOk, violacao);
varredura.AddRange(testados);

Relatorios.Imprimir("ÚLTIMO PONTO SEM VIOLAÇÃO (hosting capacity)", hostingCapacity);
Relatorios.Imprimir("PONTO DE QUEBRA (primeira violação)", quebra);

// ---------- COMPARAÇÃO ANTES x DEPOIS DA GD ----------
Relatorios.CompararResumo(casoBase, hostingCapacity, quebra);
Relatorios.CompararHoras(casoBase, quebra);
Relatorios.CompararBarras(casoBase, hostingCapacity, quebra);
Relatorios.ExportarVarredura(varredura);

// Perfil de tensão x distância na hora crítica, sem GD e no ponto de quebra
int horaCritica = quebra.HoraVMax;
sim.SimularDia(0, pararNaHora: horaCritica);
var perfilSem = sim.ColetarPerfil("Sem GD");
sim.SimularDia(quebra.Fator, pararNaHora: horaCritica);
var perfilCom = sim.ColetarPerfil($"Com GD ({quebra.KwGd:F0} kWp)");

// O circuito está no ponto de quebra, na hora crítica: relatórios nativos do OpenDSS desse estado
sim.ExportarRelatoriosOpenDss(Config.PastaSaida);
Relatorios.ExportarPerfil(perfilSem, perfilCom);
GraficoPerfil.Gerar(Path.Combine(Config.PastaSaida, "perfil_tensao.html"), perfilSem, perfilCom, quebra);

Console.WriteLine($"\nSaídas exportadas em {Config.PastaSaida} (gráfico: perfil_tensao.html)");

// ---------- ETAPA 3: BATERIAS (próximo passo) ----------
// TODO: com o circuito no estado "quebra", escolher barras e adicionar Storage
// até que SimularDia volte a ter VMax <= Config.LimiteSuperiorPu.
