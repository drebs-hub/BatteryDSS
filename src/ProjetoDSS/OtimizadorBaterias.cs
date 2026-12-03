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
//
// PARALELISMO sem mudar a resposta: o algoritmo continua decidindo em sequência, opção por opção. O
// que muda é que as próximas opções da fila são simuladas antes, todas ao mesmo tempo (Antecipar), e
// ficam guardadas até a vez delas. Uma simulação antecipada só "conta" (vira incumbente, entra nas
// estatísticas) quando o algoritmo chega nela; as que ele não chega a usar são descartadas.
// Com o volt-var ligado (padrão), as simulações com baterias só rodam no motor principal (veja Motores)
// e não há antecipação.
public class OtimizadorBaterias
{
    readonly Motores motores;
    readonly double fator;
    readonly List<string> candidatas;
    // Modelos monofásicos só entram com --monofasicas (e só nas barras monofásicas: veja Config.Compativel)
    readonly ModeloBateria[] catalogo = Config.Catalogo.Where(m => Config.BateriasMonofasicas || !m.Monofasica)
                                                       .OrderBy(m => m.Custo).ToArray();
    readonly Dictionary<string, ResultadoDia?> cache = new();
    readonly Dictionary<string, Motores.Saida> antecipadas = new();   // simuladas, ainda não usadas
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
    readonly HashSet<string> triadasSoNoConjunto = new();   // estados cuja triagem foi só no conjunto promissor
    double excessoNaTriagemCompleta;

    // Estatísticas de cada Resolver (o cache de simulações continua valendo entre eles)
    int avaliacoes, triagens, descartadas;
    readonly Stopwatch relogio = new(), tempoTriagem = new(), tempoSimulacao = new();

    public IReadOnlyList<string> Candidatas => candidatas;

    public OtimizadorBaterias(Motores motores, Simulador sim, double fator)
    {
        this.motores = motores;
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

    // Baterias já escolhidas (--avaliar): só simula o dia típico com elas, sem otimizar
    public Solucao AvaliarDadas(string nome, List<Bateria> baterias)
    {
        exigirSubtensao = true;
        tolSubtensao = 0;
        Console.WriteLine($"\n===== BATERIAS INFORMADAS (--avaliar): {baterias.Count}, R$ {Custo(baterias):N0} =====");
        var r = Avaliar(baterias) ?? throw new NaoConvergiuException("O dia típico com as baterias informadas não converge.");
        return new Solucao(nome, baterias, r, Viavel(r));
    }

    // exigirSubtensao = true: resolve sobre e subtensão. false: resolve a sobretensão sem piorar a subtensão.
    public Solucao Resolver(string nome, bool exigirSubtensao, ResultadoDia cenario)
    {
        this.exigirSubtensao = exigirSubtensao;
        tolSubtensao = exigirSubtensao ? 0 : Math.Max(0, cenario.ExcessoInf);
        incumbente = null;
        resIncumbente = null;
        conjuntoPromissor = null;   // o objetivo pode ter mudado (com ou sem exigir a subtensão)
        avaliacoes = triagens = descartadas = 0;
        antecipadas.Clear();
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
        descartadas += antecipadas.Count;
        antecipadas.Clear();
        Console.WriteLine($"   {avaliacoes} simulações + {triagens} triagens " +
                          $"(simulações: {tempoSimulacao.Elapsed.TotalSeconds:F0} s, triagem: {tempoTriagem.Elapsed.TotalSeconds:F0} s) " +
                          $"em {relogio.Elapsed.TotalSeconds:F0} s" +
                          (motores.Quantidade > 1 && motores.BateriasEmParalelo ? $" | {motores.Quantidade} motores em paralelo, {descartadas} simulações antecipadas sem uso" : "") +
                          (Simulador.Reinicios > 0 ? $" | {Simulador.Reinicios} simulação(ões) repetida(s) por falha interna do OpenDSS" : ""));

        return incumbente is not null
            ? new Solucao(nome, Ordenar(incumbente), resIncumbente!, true)
            : new Solucao(nome, Ordenar(parcial), resParcial, false);
    }

    // ---------- 1) Construção gulosa ----------

    (List<Bateria>, ResultadoDia) Construir(List<Bateria> inicio, ResultadoDia resInicio, bool aleatorio, bool log)
    {
        var atual = inicio.ToList();
        var resAtual = resInicio;
        bool semPaciencia = false;   // passo refeito testando todas as barras (veja abaixo)

        while (!Viavel(resAtual) && !TempoEsgotado())
        {
            if (Config.MaxBaterias > 0 && atual.Count >= Config.MaxBaterias) break;

            double e0 = Excesso(resAtual);
            double custoAtual = Custo(atual);
            var opcoes = new List<(Bateria b, ResultadoDia r, double razao)>();
            bool podado = false, cortadoPelaPaciencia = false;
            int paciencia = semPaciencia ? 0 : Config.Paciencia;

            foreach (var modelo in catalogo)
            {
                // Poda: com este modelo a solução já custaria mais que a melhor conhecida
                if (incumbente is not null && custoAtual + modelo.Custo >= Custo(incumbente)) { podado = true; break; }

                // Barras na ordem da sensibilidade; para após 'Paciencia' barras seguidas sem
                // superar a melhor nota deste modelo (a melhor costuma estar entre as primeiras)
                double melhorDoModelo = 0;
                int semMelhora = 0;
                var barras = Triar(atual, resAtual).Where(b => Config.Compativel(b, modelo)).ToList();
                for (int k = 0; k < barras.Count; k++)
                {
                    if (TempoEsgotado()) break;
                    if (paciencia > 0 && semMelhora >= paciencia) { cortadoPelaPaciencia = true; break; }
                    // Simula as próximas barras da lista de uma vez, uma por motor
                    if (k % motores.Quantidade == 0)
                        Antecipar(barras.Skip(k).Take(motores.Quantidade)
                                        .Select(b => (List<Bateria>)[.. atual, new Bateria(b, modelo)]));
                    var cand = new Bateria(barras[k], modelo);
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

            // Nada ajudou, mas só o conjunto promissor foi sondado: a violação que sobrou pode estar em outra
            // região da rede (ex.: vários circuitos de BT, cada um com a sua queda). Antes de desistir, refaz a
            // triagem completa neste estado e tenta o passo de novo.
            if (opcoes.Count == 0 && !podado && triadasSoNoConjunto.Remove(Chave(atual)))
            {
                if (log) Console.WriteLine("   nada ajudou entre as barras promissoras; refazendo a triagem em todas as candidatas");
                cacheTriagem.Remove(Chave(atual));
                conjuntoPromissor = null;
                continue;
            }

            // Nada ajudou, mas a paciência cortou a lista de barras: a que ajuda pode estar mais abaixo na ordem da
            // sensibilidade (Copel 861080011: com a paciência, nenhuma bateria; testando todas, de 23 barras em
            // subtensão para 2). Refaz o passo testando todas as barras da triagem antes de desistir.
            if (opcoes.Count == 0 && !podado && cortadoPelaPaciencia)
            {
                if (log) Console.WriteLine("   nada ajudou nas primeiras barras de cada modelo; testando todas as barras da triagem");
                semPaciencia = true;
                continue;
            }

            if (opcoes.Count == 0)
            {
                if (log)
                    Console.WriteLine(podado && incumbente is not null
                        ? $"   parar aqui: qualquer bateria a mais custaria mais que a melhor solução já encontrada (R$ {Custo(incumbente):N0})"
                        : "   nenhuma bateria do catálogo reduz mais a violação.");
                break;
            }

            semPaciencia = false;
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
            AnteciparMelhores(Indices(atual).Select(i => Sem(atual, i)), atual);
            foreach (int i in Indices(atual).OrderByDescending(i => atual[i].Modelo.Custo))
                if (Tentar(Sem(atual, i), ref atual, ref resAtual, $"removida {atual[i].Modelo.Id} da barra {atual[i].Barra}"))
                { melhorou = true; break; }
            if (melhorou) continue;

            // b) rebaixar na mesma barra (o primeiro modelo viável, do mais barato, é o melhor)
            AnteciparMelhores(Indices(atual).SelectMany(i => MaisBaratos(atual[i].Barra, atual[i].Modelo.Custo)
                                                                     .Select(m => Trocar(atual, i, atual[i] with { Modelo = m }))), atual);
            foreach (int i in Indices(atual))
            {
                foreach (var m in MaisBaratos(atual[i].Barra, atual[i].Modelo.Custo))
                {
                    if (Tentar(Trocar(atual, i, atual[i] with { Modelo = m }), ref atual, ref resAtual, $"barra {atual[i].Barra}: {atual[i].Modelo.Id} -> {m.Id}")) { melhorou = true; break; }
                }
                if (melhorou) break;
            }
            if (melhorou) continue;

            // c) mudar de barra com um modelo mais barato
            foreach (int i in Indices(atual))
            {
                var resto = Sem(atual, i);
                var resResto = Avaliar(resto);
                if (resResto is null) continue;
                var barras = Triar(resto, resResto).Where(b => b != atual[i].Barra).Take(10).ToList();
                AnteciparMelhores(catalogo.Where(m => m.Custo < atual[i].Modelo.Custo)
                                          .SelectMany(m => barras.Where(b => Config.Compativel(b, m))
                                                                 .Select(b => (List<Bateria>)[.. resto, new Bateria(b, m)])), atual);
                foreach (var m in catalogo.Where(m => m.Custo < atual[i].Modelo.Custo))
                {
                    foreach (var barra in barras.Where(b => Config.Compativel(b, m)))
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
                AnteciparMelhores(MaisBaratos(grupo.Key, custoBarra, inclusive: true)
                                          .Select(m => (List<Bateria>)[.. resto, new Bateria(grupo.Key, m)]), atual);
                foreach (var m in MaisBaratos(grupo.Key, custoBarra, inclusive: true))
                    if (Tentar([.. resto, new Bateria(grupo.Key, m)], ref atual, ref resAtual,
                               $"barra {grupo.Key}: {string.Join(" + ", grupo.Select(b => b.Modelo.Id))} -> {m.Id}"))
                    { melhorou = true; break; }
                if (melhorou) break;
            }
            if (melhorou) continue;

            // e) fundir duas baterias em uma (mais barata que as duas juntas, ou igual com menos baterias)
            Antecipar(Indices(atual).SelectMany(i => Indices(atual).Where(j => j > i).Select(j => Sem(atual, i, j))));
            for (int i = 0; i < atual.Count && !melhorou; i++)
                for (int j = i + 1; j < atual.Count && !melhorou; j++)
                {
                    var resto = Sem(atual, i, j);
                    var resResto = Avaliar(resto);
                    if (resResto is null) continue;
                    double custoPar = atual[i].Modelo.Custo + atual[j].Modelo.Custo;
                    var barras = new[] { atual[i].Barra, atual[j].Barra }.Concat(Triar(resto, resResto).Take(5)).Distinct().ToList();
                    AnteciparMelhores(catalogo.Where(m => m.Custo <= custoPar)
                                              .SelectMany(m => barras.Where(b => Config.Compativel(b, m))
                                                                     .Select(b => (List<Bateria>)[.. resto, new Bateria(b, m)])), atual);
                    foreach (var m in catalogo.Where(m => m.Custo <= custoPar))
                    {
                        foreach (var barra in barras.Where(b => Config.Compativel(b, m)))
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
    // problema pode ter mudado de região (outra parte da rede passa a dominar), e também quando nada do
    // conjunto ajuda (veja Construir).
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
        if (!completa) triadasSoNoConjunto.Add(chave);

        triagens++;
        double kwSonda = catalogo.First(m => !m.Monofasica).KW;   // nas monofásicas, o Simulador usa o menor monofásico
        tempoTriagem.Start();
        var pontos = motores.Triagem(fator, atual, resAtual, sondadas, kwSonda, Config.CandidatasPorPasso);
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
        // O cache vale entre os Resolver, e a melhor solução de cada um começa vazia: um conjunto simulado no objetivo
        // anterior também precisa disputar a melhor solução (Copel 861080011: a busca local aceitava a BESS-100 de
        // R$ 520 mil, vinda do cache, mas a solução entregue ficava a de R$ 560 mil)
        if (cache.TryGetValue(chave, out var r))
        {
            if (Viavel(r) && (incumbente is null || Melhor(baterias, incumbente)))
                (incumbente, resIncumbente) = (baterias.ToList(), r);
            return r;
        }
        avaliacoes++;
        if (!antecipadas.Remove(chave, out var saida))
        {
            tempoSimulacao.Start();
            saida = motores.Simular([new(fator, baterias)])[0];
            tempoSimulacao.Stop();
        }
        // Não convergir (ex.: bateria grande demais para o transformador local) só descarta a opção;
        // qualquer outro erro é do circuito e interrompe a execução, como antes
        r = saida.Erro is NaoConvergiuException ? null : saida.Valor;
        cache[chave] = r;

        if (Viavel(r) && (incumbente is null || Melhor(baterias, incumbente)))
            (incumbente, resIncumbente) = (baterias.ToList(), r);
        return r;
    }

    // Simula de uma vez, em paralelo, os conjuntos que o algoritmo provavelmente vai avaliar em seguida
    // (na ordem em que vai avaliá-los). Os já simulados ficam de fora. Com um motor só, não faz nada:
    // cada Avaliar simula na hora, exatamente como antes.
    void Antecipar(IEnumerable<List<Bateria>> conjuntos)
    {
        if (motores.Quantidade <= 1 || !motores.BateriasEmParalelo || TempoEsgotado()) return;
        var novos = new List<(string Chave, List<Bateria> Baterias)>();
        var vistas = new HashSet<string>();
        foreach (var c in conjuntos)
        {
            string chave = Chave(c);
            if (!cache.ContainsKey(chave) && !antecipadas.ContainsKey(chave) && vistas.Add(chave)) novos.Add((chave, c));
        }
        if (novos.Count <= 1) return;   // um só: o próprio Avaliar simula

        tempoSimulacao.Start();
        var saidas = motores.Simular(novos.Select(n => new Motores.Caso(fator, n.Baterias)).ToList());
        tempoSimulacao.Stop();
        for (int i = 0; i < novos.Count; i++) antecipadas[novos[i].Chave] = saidas[i];
    }

    // Na busca local, Tentar só simula o que seria melhor que a solução atual: antecipa só esses
    void AnteciparMelhores(IEnumerable<List<Bateria>> testes, List<Bateria> atual) =>
        Antecipar(testes.Where(t => Melhor(t, atual)));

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
    static List<Bateria> Sem(List<Bateria> b, params int[] fora) => b.Where((_, j) => !fora.Contains(j)).ToList();
    // Modelos do catálogo que cabem na barra e custam menos que 'custo' (ou até 'custo', se inclusive)
    IEnumerable<ModeloBateria> MaisBaratos(string barra, double custo, bool inclusive = false) =>
        catalogo.Where(m => Config.Compativel(barra, m) && (m.Custo < custo || inclusive && m.Custo <= custo));

    static List<Bateria> Trocar(List<Bateria> b, int i, Bateria nova) => b.Select((x, j) => j == i ? nova : x).ToList();
    static List<Bateria> Ordenar(List<Bateria> b) => b.OrderBy(x => x.Barra).ThenBy(x => x.Modelo.Custo).ToList();
}
