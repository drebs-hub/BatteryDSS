using System.Diagnostics;

namespace ProjetoDSS;

// Aloca baterias (barra + modelo do catálogo) para eliminar a sobretensão E a subtensão.
// Critério: 1º menor CUSTO total, 2º menor NÚMERO de baterias.
//
// Toda avaliação é uma simulação completa do dia no OpenDSS. O algoritmo tem três fases:
//
// 1) CONSTRUÇÃO (gulosa por custo-benefício): a cada passo, a triagem (sensibilidade por sonda, no
//    Simulador) ordena as barras mais promissoras; cada (barra, modelo) é simulada e pontuada por
//        redução da violação / custo do modelo   (pu·h evitados por real)
//    e a melhor entra na solução, até ficar viável ou nada mais ajudar. Dentro de cada modelo, o
//    teste para após Config.Paciencia barras seguidas sem melhorar a melhor nota.
// 2) BUSCA LOCAL na melhor solução viável: remover, rebaixar de modelo, mudar de barra com
//    modelo mais barato, consolidar as baterias de uma barra num só modelo e fundir duas baterias
//    em uma — aceita só se continuar viável e ficar mais barata (ou igual de custo com menos baterias).
// 3) RECONSTRUÇÕES PARCIAIS (busca em vizinhança grande): remove algumas baterias ao acaso da melhor
//    solução, reconstrói escolhendo aleatoriamente entre os 3 melhores custo-benefício e aplica a busca
//    local de novo. Serve para escapar do ótimo local do guloso.
//
// Qualquer conjunto simulado que fique viável é candidato a melhor solução (incumbente). Opções que
// já custam mais que a incumbente nem são simuladas (poda por custo).
public class OtimizadorBaterias
{
    readonly Simulador sim;
    readonly double fator;
    readonly List<string> candidatas;
    readonly ModeloBateria[] catalogo = Config.Catalogo.OrderBy(m => m.Custo).ToArray();
    readonly Dictionary<string, ResultadoDia?> cache = new();
    readonly Dictionary<string, List<string>> cacheTriagem = new();
    readonly Random rnd = new(Config.Semente);

    // Requisito da solução em curso
    bool exigirSubtensao;
    double tolSubtensao;   // excesso de subtensão tolerado (0 = resolver; > 0 = só não piorar)

    // Melhor solução viável encontrada até agora
    List<Bateria>? incumbente;
    ResultadoDia? resIncumbente;

    // Triagem parcial em redes grandes (veja Triar)
    List<string>? conjuntoPromissor;
    double excessoNaTriagemCompleta;

    // Estatísticas de cada Resolver (o cache de simulações continua valendo entre eles)
    int avaliacoes, triagens;
    readonly Stopwatch relogio = new(), tempoTriagem = new(), tempoSimulacao = new();

    public IReadOnlyList<string> Candidatas => candidatas;

    public OtimizadorBaterias(Simulador sim, double fator)
    {
        this.sim = sim;
        this.fator = fator;
        candidatas = sim.BarrasCandidatas();
        Console.WriteLine($"Barras candidatas: {candidatas.Count}" +
                          (candidatas.Count > Config.CandidatasPorPasso
                              ? $" (a triagem escolhe {Config.CandidatasPorPasso} por passo)" : " (todas avaliadas a cada passo)"));
    }

    public record Solucao(string Nome, List<Bateria> Baterias, ResultadoDia Resultado, bool Viavel)
    {
        public double Custo => Baterias.Sum(b => b.Modelo.Custo);
    }

    // exigirSubtensao = true: resolve sobre e subtensão. false: resolve a sobretensão sem piorar a subtensão.
    public Solucao Resolver(string nome, bool exigirSubtensao, ResultadoDia cenario)
    {
        this.exigirSubtensao = exigirSubtensao;
        tolSubtensao = exigirSubtensao ? 0 : Math.Max(0, cenario.ExcessoInf);
        incumbente = null;
        resIncumbente = null;
        conjuntoPromissor = null;   // o objetivo pode ter mudado (com ou sem exigir a subtensão)
        avaliacoes = triagens = 0;
        relogio.Restart();
        tempoTriagem.Reset();
        tempoSimulacao.Reset();

        Console.WriteLine($"\n===== OTIMIZAÇÃO: {nome} =====");
        Console.WriteLine($"Critério: 1º menor custo, 2º menos baterias | limite de tempo {Config.TempoMaxMin:F0} min");
        var vazio = new List<Bateria>();
        var resVazio = Avaliar(vazio) ?? throw new NaoConvergiuException("O cenário sem baterias não converge.");

        // 1) Construção
        Console.WriteLine("-- Construção (custo-benefício)");
        var (parcial, resParcial) = Construir(vazio, resVazio, aleatorio: false, log: true);

        // 2) Busca local
        if (incumbente is not null)
        {
            Console.WriteLine($"-- Busca local (partindo de R$ {Custo(incumbente):N0}, {incumbente.Count} bateria(s))");
            PolirIncumbente();
        }

        // 3) Reconstruções parciais
        if (incumbente is { Count: > 0 } && Config.IteracoesLns > 0)
        {
            Console.WriteLine($"-- Reconstruções parciais ({Config.IteracoesLns} iterações)");
            for (int it = 1; it <= Config.IteracoesLns && !TempoEsgotado(); it++)
            {
                double antes = Custo(incumbente!);
                var baseLns = incumbente!.ToList();
                int remover = rnd.Next(1, Math.Max(1, (baseLns.Count + 1) / 2) + 1);
                for (int k = 0; k < remover && baseLns.Count > 0; k++)
                    baseLns.RemoveAt(rnd.Next(baseLns.Count));

                var resBase = Avaliar(baseLns);
                if (resBase is null) continue;
                var (s, r) = Construir(baseLns, resBase, aleatorio: true, log: false);
                if (Viavel(r)) BuscaLocal(s, r);
                if (Custo(incumbente!) < antes)
                {
                    Console.WriteLine($"   iteração {it}: nova melhor solução R$ {Custo(incumbente!):N0} ({incumbente!.Count} bateria(s))");
                    PolirIncumbente();
                }
            }
        }

        if (TempoEsgotado()) Console.WriteLine($"   (limite de {Config.TempoMaxMin:F0} min atingido; usando a melhor solução até aqui)");
        Console.WriteLine($"   {avaliacoes} simulações + {triagens} triagens " +
                          $"(simulações: {tempoSimulacao.Elapsed.TotalSeconds:F0} s, triagem: {tempoTriagem.Elapsed.TotalSeconds:F0} s) " +
                          $"em {relogio.Elapsed.TotalSeconds:F0} s");

        return incumbente is not null
            ? new Solucao(nome, Ordenar(incumbente), resIncumbente!, true)
            : new Solucao(nome, Ordenar(parcial), resParcial, false);
    }

    // ---------- 1) Construção gulosa ----------

    (List<Bateria>, ResultadoDia) Construir(List<Bateria> inicio, ResultadoDia resInicio, bool aleatorio, bool log)
    {
        var atual = inicio.ToList();
        var resAtual = resInicio;

        while (!Viavel(resAtual) && !TempoEsgotado())
        {
            if (Config.MaxBaterias > 0 && atual.Count >= Config.MaxBaterias) break;

            double e0 = Excesso(resAtual);
            double custoAtual = Custo(atual);
            var opcoes = new List<(Bateria b, ResultadoDia r, double razao)>();
            bool podado = false;

            foreach (var modelo in catalogo)
            {
                // Poda: com este modelo a solução já custaria mais que a melhor conhecida
                if (incumbente is not null && custoAtual + modelo.Custo >= Custo(incumbente)) { podado = true; break; }

                // Barras na ordem da sensibilidade; para após 'Paciencia' barras seguidas sem
                // superar a melhor nota deste modelo (a melhor costuma estar entre as primeiras)
                double melhorDoModelo = 0;
                int semMelhora = 0;
                foreach (var barra in Triar(atual, resAtual))
                {
                    if (TempoEsgotado()) break;
                    if (Config.Paciencia > 0 && semMelhora >= Config.Paciencia) break;
                    var cand = new Bateria(barra, modelo);
                    var r = Avaliar([.. atual, cand]);
                    double ganho = r is null ? 0 : e0 - Excesso(r);
                    if (ganho > 1e-9) opcoes.Add((cand, r!, ganho / modelo.Custo));

                    if (ganho > 1e-9 && ganho / modelo.Custo > melhorDoModelo)
                    {
                        melhorDoModelo = ganho / modelo.Custo;
                        semMelhora = 0;
                    }
                    else semMelhora++;
                }
            }

            if (opcoes.Count == 0)
            {
                if (log)
                    Console.WriteLine(podado && incumbente is not null
                        ? $"   parar aqui: qualquer bateria a mais custaria mais que a melhor solução já encontrada (R$ {Custo(incumbente):N0})"
                        : "   nenhuma bateria do catálogo reduz mais a violação.");
                break;
            }

            var ordenadas = opcoes.OrderByDescending(o => o.razao).ToList();
            var escolha = aleatorio ? ordenadas[rnd.Next(Math.Min(3, ordenadas.Count))] : ordenadas[0];
            atual.Add(escolha.b);
            resAtual = escolha.r;
            if (log)
                Console.WriteLine($"   + {escolha.b.Modelo} na barra {escolha.b.Barra}  ->  violação {Excesso(resAtual):F4} pu·h" +
                                  (Viavel(resAtual) ? "  (viável)" : ""));
        }
        return (atual, resAtual);
    }

    // ---------- 2) Busca local ----------

    // A melhor solução pode surgir no meio de uma construção (qualquer conjunto viável simulado vira
    // incumbente), sem ter passado pela busca local. Aplica a busca nela até não mudar mais.
    void PolirIncumbente()
    {
        string? polida = null;
        while (incumbente is not null && Chave(incumbente) != polida && !TempoEsgotado())
        {
            polida = Chave(incumbente);
            BuscaLocal(incumbente, resIncumbente!);
        }
    }

    void BuscaLocal(List<Bateria> inicio, ResultadoDia resInicio)
    {
        var atual = inicio.ToList();
        var resAtual = resInicio;
        bool melhorou = true;

        while (melhorou && !TempoEsgotado())
        {
            melhorou = false;

            // a) remover (da mais cara para a mais barata)
            foreach (int i in Indices(atual).OrderByDescending(i => atual[i].Modelo.Custo))
                if (Tentar(atual.Where((_, j) => j != i).ToList(), ref atual, ref resAtual, $"removida {atual[i].Modelo.Id} da barra {atual[i].Barra}"))
                { melhorou = true; break; }
            if (melhorou) continue;

            // b) rebaixar na mesma barra (o primeiro modelo viável, do mais barato, é o melhor)
            foreach (int i in Indices(atual))
            {
                foreach (var m in catalogo.Where(m => m.Custo < atual[i].Modelo.Custo))
                {
                    var teste = atual.ToList();
                    teste[i] = atual[i] with { Modelo = m };
                    if (Tentar(teste, ref atual, ref resAtual, $"barra {atual[i].Barra}: {atual[i].Modelo.Id} -> {m.Id}")) { melhorou = true; break; }
                }
                if (melhorou) break;
            }
            if (melhorou) continue;

            // c) mudar de barra com um modelo mais barato
            foreach (int i in Indices(atual))
            {
                var resto = atual.Where((_, j) => j != i).ToList();
                var resResto = Avaliar(resto);
                if (resResto is null) continue;
                var barras = Triar(resto, resResto).Where(b => b != atual[i].Barra).Take(10).ToList();
                foreach (var m in catalogo.Where(m => m.Custo < atual[i].Modelo.Custo))
                {
                    foreach (var barra in barras)
                        if (Tentar([.. resto, new Bateria(barra, m)], ref atual, ref resAtual,
                                   $"{atual[i].Modelo.Id} da barra {atual[i].Barra} -> {m.Id} na barra {barra}"))
                        { melhorou = true; break; }
                    if (melhorou) break;
                }
                if (melhorou) break;
            }
            if (melhorou) continue;

            // d) consolidar todas as baterias de uma mesma barra em um único modelo (o catálogo costuma
            //    ter economia de escala: uma BESS-500 sai mais barata que 50+100+100+250)
            foreach (var grupo in atual.GroupBy(b => b.Barra).Where(g => g.Count() >= 2))
            {
                var resto = atual.Where(b => b.Barra != grupo.Key).ToList();
                double custoBarra = grupo.Sum(b => b.Modelo.Custo);
                foreach (var m in catalogo.Where(m => m.Custo <= custoBarra))
                    if (Tentar([.. resto, new Bateria(grupo.Key, m)], ref atual, ref resAtual,
                               $"barra {grupo.Key}: {string.Join(" + ", grupo.Select(b => b.Modelo.Id))} -> {m.Id}"))
                    { melhorou = true; break; }
                if (melhorou) break;
            }
            if (melhorou) continue;

            // e) fundir duas baterias em uma (mais barata que as duas juntas, ou igual com menos baterias)
            for (int i = 0; i < atual.Count && !melhorou; i++)
                for (int j = i + 1; j < atual.Count && !melhorou; j++)
                {
                    var resto = atual.Where((_, k) => k != i && k != j).ToList();
                    var resResto = Avaliar(resto);
                    if (resResto is null) continue;
                    double custoPar = atual[i].Modelo.Custo + atual[j].Modelo.Custo;
                    var barras = new[] { atual[i].Barra, atual[j].Barra }.Concat(Triar(resto, resResto).Take(5)).Distinct().ToList();
                    foreach (var m in catalogo.Where(m => m.Custo <= custoPar))
                    {
                        foreach (var barra in barras)
                            if (Tentar([.. resto, new Bateria(barra, m)], ref atual, ref resAtual,
                                       $"fundidas {atual[i].Modelo.Id}@{atual[i].Barra} + {atual[j].Modelo.Id}@{atual[j].Barra} -> {m.Id}@{barra}"))
                            { melhorou = true; break; }
                        if (melhorou) break;
                    }
                }
        }
    }

    // Aceita 'teste' se for viável e melhor que 'atual' (custo, depois número de baterias)
    bool Tentar(List<Bateria> teste, ref List<Bateria> atual, ref ResultadoDia resAtual, string descricao)
    {
        if (TempoEsgotado() || !Melhor(teste, atual)) return false;
        var r = Avaliar(teste);
        if (!Viavel(r)) return false;
        Console.WriteLine($"   ~ {descricao}  ->  R$ {Custo(teste):N0}");
        (atual, resAtual) = (teste, r!);
        return true;
    }

    // ---------- Triagem ----------

    // Barras a avaliar no próximo passo, da mais para a menos promissora pela triagem por sonda
    // (até Config.CandidatasPorPasso). A ORDEM importa: com a paciência, as últimas podem nem ser testadas.
    // Sem paciência e com poucas candidatas, a triagem não muda nada e é pulada.
    // A triagem é sempre refeita para o conjunto exato de baterias: reaproveitar a ordenação de um
    // conjunto parecido foi testado e piorou as soluções (IEEE 34, 34 Mod2 e 8500), sem ganho de tempo.
    //
    // Em redes grandes (mais de 3 x CandidatasPorPasso barras), sondar todas as barras a cada triagem é a
    // parte cara. Então só a triagem COMPLETA sonda todas; as seguintes sondam, de forma exata e no estado
    // atual, apenas o "conjunto promissor" (as 3 x CandidatasPorPasso melhores da última completa). A
    // triagem completa é refeita quando a violação cai abaixo da metade da que havia nela, porque o
    // problema pode ter mudado de região (outra parte da rede passa a dominar).
    List<string> Triar(List<Bateria> atual, ResultadoDia resAtual)
    {
        if (Config.Paciencia <= 0 && candidatas.Count <= Config.CandidatasPorPasso) return candidatas;
        string chave = Chave(atual);
        if (cacheTriagem.TryGetValue(chave, out var lista)) return lista;

        int tamanhoConjunto = 3 * Config.CandidatasPorPasso;
        bool redeGrande = candidatas.Count > tamanhoConjunto;
        double excesso = Excesso(resAtual);
        bool completa = !redeGrande || conjuntoPromissor is null || excesso < 0.5 * excessoNaTriagemCompleta;
        var sondadas = completa ? candidatas : conjuntoPromissor!;

        triagens++;
        double kwSonda = catalogo[0].KW;
        tempoTriagem.Start();
        var pontos = sim.Triagem(fator, atual, resAtual, sondadas, kwSonda, Config.CandidatasPorPasso);
        tempoTriagem.Stop();
        var ordenadas = pontos.OrderByDescending(p => p.Value).Select(p => p.Key).ToList();

        if (completa && redeGrande)
        {
            conjuntoPromissor = ordenadas.Take(tamanhoConjunto).ToList();
            excessoNaTriagemCompleta = excesso;
        }
        lista = ordenadas.Take(Config.CandidatasPorPasso).ToList();
        return cacheTriagem[chave] = lista;
    }

    // ---------- Avaliação ----------

    // Simula o dia com as baterias (com cache). null = não converge (ex.: bateria grande demais
    // para o transformador local) e nunca é escolhida. Toda solução viável vira candidata a incumbente.
    ResultadoDia? Avaliar(List<Bateria> baterias)
    {
        string chave = Chave(baterias);
        if (cache.TryGetValue(chave, out var r)) return r;
        avaliacoes++;
        try
        {
            tempoSimulacao.Start();
            try { r = sim.SimularDia(fator, baterias); }
            finally { tempoSimulacao.Stop(); }
        }
        catch (NaoConvergiuException)
        {
            r = null;
        }
        cache[chave] = r;

        if (Viavel(r) && (incumbente is null || Melhor(baterias, incumbente)))
            (incumbente, resIncumbente) = (baterias.ToList(), r);
        return r;
    }

    bool Viavel(ResultadoDia? r) =>
        r is not null && r.ExcessoSup <= 0 && r.ExcessoInf <= tolSubtensao + 1e-6;

    // Tamanho da violação (pu·h, somado em todos os nós). Ao exigir a subtensão, ela entra inteira;
    // senão só conta o quanto passou do que já existia.
    double Excesso(ResultadoDia r) =>
        r.Horas.Sum(h => h.SomaExcSup) +
        (exigirSubtensao ? r.Horas.Sum(h => h.SomaExcInf) : r.Horas.Sum(h => Math.Max(0, h.ExcessoInf - tolSubtensao)));

    static double Custo(List<Bateria> b) => b.Sum(x => x.Modelo.Custo);

    // 1º custo, 2º número de baterias
    static bool Melhor(List<Bateria> a, List<Bateria> b) =>
        Custo(a) < Custo(b) - 1e-6 || (Math.Abs(Custo(a) - Custo(b)) <= 1e-6 && a.Count < b.Count);

    bool TempoEsgotado() => relogio.Elapsed.TotalMinutes >= Config.TempoMaxMin;

    static string Chave(List<Bateria> b) => string.Join("|", b.Select(x => $"{x.Barra}:{x.Modelo.Id}").Order());
    static IEnumerable<int> Indices(List<Bateria> b) => Enumerable.Range(0, b.Count);
    static List<Bateria> Ordenar(List<Bateria> b) => b.OrderBy(x => x.Barra).ThenBy(x => x.Modelo.Custo).ToList();
}
