using System.Collections.Concurrent;

namespace ProjetoDSS;

// Vários motores OpenDSS independentes (um contexto do dss_sharp para cada thread), para simular
// muitos dias ao mesmo tempo. Cada simulação recompila o circuito do zero, então o resultado não
// depende de qual motor a fez: em paralelo ou em sequência, os números são os mesmos.
//
// Quem chama decide a ordem em que usa os resultados. Os resultados que não forem usados (ex.: a
// varredura já achou a violação) são só trabalho a mais, nunca mudam a resposta.
//
// O motor principal é o Simulador do programa; os demais são criados na primeira vez que fazem falta.
//
// Circuitos com InvControl (o volt-var dos inversores das baterias) só rodam no motor principal: nos motores
// criados com DSS.NewContext, o InvControl do OpenDSS (dss_sharp 0.14.4) dá "Access violation" de vez em
// quando, mesmo sem nada rodando em paralelo (Copel 846680007 com 9 baterias: ~1 falha em 15 dias simulados
// num motor extra, nenhuma em 30 no principal; sem volt-var, nenhuma em 30 no motor extra). Com o volt-var
// ligado (padrão), as simulações com baterias ficam em sequência; --sem-voltvar as deixa em paralelo.
public sealed class Motores
{
    // Pilha de cada thread de simulação: folga para a recursão do OpenDSS em circuitos grandes
    const int PilhaThread = 16 * 1024 * 1024;

    readonly Simulador principal;
    readonly List<Simulador> motores;

    public Motores(Simulador principal, int quantidade)
    {
        this.principal = principal;
        motores = [principal];
        Quantidade = Math.Max(1, quantidade);
    }

    public int Quantidade { get; }

    // Simulações com baterias podem usar mais de um motor? (veja o InvControl acima)
    public bool BateriasEmParalelo => !Config.VoltVar;

    static bool TemInvControl(IReadOnlyList<Bateria>? baterias) => Config.VoltVar && baterias is { Count: > 0 };

    public readonly record struct Caso(double Fator, IReadOnlyList<Bateria>? Baterias = null);

    // Resultado de um caso: o dia simulado ou o erro que a simulação sequencial teria lançado
    public readonly record struct Saida(ResultadoDia? Resultado, Exception? Erro)
    {
        public ResultadoDia Valor => Erro is null ? Resultado! : throw Erro;
    }

    // Simula todos os casos, distribuídos entre os motores. A ordem da saída é a ordem dos casos.
    public Saida[] Simular(IReadOnlyList<Caso> casos)
    {
        var (dias, erros) = Distribuir(casos.Count, (sim, i) => sim.SimularDia(casos[i].Fator, casos[i].Baterias),
                                       i => TemInvControl(casos[i].Baterias));
        return [.. dias.Select((r, i) => new Saida(r, erros[i]))];
    }

    // Os dias em passos de 1 minuto do teste da solução em outros dias, distribuídos como em Simular. Um caso que
    // não converge sai como null, com o erro.
    public (ResultadoNuvem? Resultado, Exception? Erro)[] SimularNuvens(double fator,
        IReadOnlyList<(string Nome, IReadOnlyList<Bateria>? Baterias, DiaTeste Dia)> casos)
    {
        var (resultados, erros) = Distribuir(casos.Count,
            (sim, i) => sim.SimularMinutos(casos[i].Nome, fator, casos[i].Baterias, casos[i].Dia),
            i => TemInvControl(casos[i].Baterias));
        return [.. resultados.Select((r, i) => (r, erros[i]))];
    }

    // Executa as tarefas 0..n-1 nos motores (cada motor pega a próxima da fila quando termina a sua).
    // As tarefas marcadas em soNoPrincipal só rodam no motor principal. Devolve o resultado de cada
    // tarefa ou a exceção que ela lançou.
    (T?[] Resultados, Exception?[] Erros) Distribuir<T>(int n, Func<Simulador, int, T> tarefa, Func<int, bool> soNoPrincipal)
    {
        var resultados = new T?[n];
        var erros = new Exception?[n];
        var exclusivas = new ConcurrentQueue<int>(Enumerable.Range(0, n).Where(soNoPrincipal));
        var fila = new ConcurrentQueue<int>(Enumerable.Range(0, n).Where(i => !soNoPrincipal(i)));
        int usar = Math.Min(Quantidade, Math.Max(1, fila.Count));
        while (motores.Count < usar) motores.Add(principal.NovoMotor());
        foreach (var m in motores) m.Despacho = principal.Despacho;

        void Trabalhar(Simulador sim)
        {
            while ((sim == principal && exclusivas.TryDequeue(out int i)) || fila.TryDequeue(out i))
            {
                try { resultados[i] = tarefa(sim, i); }
                catch (Exception e) { erros[i] = e; }
            }
        }

        if (usar <= 1) Trabalhar(principal);
        else
        {
            var threads = motores.Take(usar).Select(m => new Thread(() => Trabalhar(m), PilhaThread)).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
        }
        return (resultados, erros);
    }

    // TRIAGEM das barras candidatas (sensibilidade por perturbação): em vez de simular 24 h para cada
    // barra e modelo, coloca uma pequena carga de teste ("sonda") em cada candidata, resolve só as horas
    // críticas (com os controles congelados) e mede quanto a violação somada da rede diminui.
    //  - horas de sobretensão: a sonda ABSORVE kW (e kvar, se volt-var), como a bateria carregando;
    //  - horas de subtensão:   a sonda INJETA kW (e kvar), como a bateria descarregando.
    // Só os nós que violam entram na soma (como a "pontuação por nós críticos" de Babacan 2016).
    //
    // Sensibilidade ponderada no tempo (ideia de matriz de sensibilidade com peso temporal): usa as
    // N piores horas de cada tipo, com peso = violação daquela hora / violação das N horas. Cada tipo
    // soma no máximo 1, então sobre e subtensão pesam igual. Nota final da barra: 0 a 2. Com passos menores
    // que 1 h, cada hora entra pelo seu pior passo: os N piores passos seriam quase sempre quartos de hora
    // vizinhos do mesmo pico, e a triagem perderia os outros horários.
    //
    // Custo: todas as horas são medidas numa ÚNICA passada do dia (as sondas não alteram o estado das
    // baterias nem os taps). Em redes grandes, as horas extras só são medidas nas barras mais promissoras
    // da pior hora, para a triagem não ficar mais cara.
    //
    // TRIAGEM HÍBRIDA (redes com mais de Config.PreSelecaoTriagem candidatas): a sonda custa uma solução do
    // fluxo por barra, e um alimentador rural tem milhares de barras. Antes dela, a sensibilidade linear
    // (Simulador.SensibilidadeLinear: a mesma nota, para todas as barras, em uma solução por hora) escolhe
    // as Config.PreSelecaoTriagem mais promissoras, e só essas passam pela sonda, que decide a ordem.
    public Dictionary<string, double> Triagem(double fator, IReadOnlyList<Bateria> baterias, ResultadoDia r,
                                              IReadOnlyList<string> candidatas, double kwSonda, int manter)
    {
        var horas = new List<(int passo, bool sobre, double peso, bool pior)>();
        foreach (bool sobre in new[] { true, false })
        {
            var piores = r.Horas.Select(h => (h.Passo, exc: sobre ? h.SomaExcSup : h.SomaExcInf))
                                .Where(x => x.exc > 0)
                                .GroupBy(x => (int)Math.Ceiling(x.Passo * Config.PassoH))
                                .Select(g => g.MaxBy(x => x.exc))
                                .OrderByDescending(x => x.exc)
                                .Take(Config.HorasSensibilidade).ToList();
            double total = piores.Sum(x => x.exc);
            for (int i = 0; i < piores.Count; i++)
                horas.Add((piores[i].Passo, sobre, piores[i].exc / total, i == 0));
        }

        if (Config.PreSelecaoTriagem > 0 && candidatas.Count > Config.PreSelecaoTriagem)
        {
            var linear = principal.SensibilidadeLinear(fator, baterias, horas.Select(h => (h.passo, h.sobre, h.peso)).ToList(),
                                                       candidatas, kwSonda);
            // Só filtra: as escolhidas seguem na ordem original. Com a violação já pequena, a sonda dá a nota
            // máxima a muitas barras, e o desempate é essa ordem; reordenar pela conta linear mudaria as
            // barras testadas (na Copel 803 isso fez a construção parar sem resolver a subtensão).
            var escolhidas = candidatas.OrderByDescending(b => linear[b]).Take(Config.PreSelecaoTriagem).ToHashSet();
            candidatas = candidatas.Where(escolhidas.Contains).ToList();
        }

        // Circuito pequeno: todas as horas em todas as barras, numa passada
        if (candidatas.Count <= 2 * manter)
            return Sondar(fator, baterias, horas.Select(h => (h.passo, h.sobre, h.peso)).ToList(), candidatas, kwSonda);

        // Circuito grande: 1ª passada só na pior hora de cada tipo (todas as barras);
        // 2ª passada nas demais horas, só nas 2 x 'manter' barras melhores da 1ª
        var piorHora = horas.Where(h => h.pior).Select(h => (h.passo, h.sobre, h.peso)).ToList();
        var resto = horas.Where(h => !h.pior).Select(h => (h.passo, h.sobre, h.peso)).ToList();
        var etapa1 = Sondar(fator, baterias, piorHora, candidatas, kwSonda);
        if (resto.Count == 0) return etapa1;
        var melhores = etapa1.OrderByDescending(p => p.Value).Take(2 * manter).Select(p => p.Key).ToList();
        foreach (var (barra, nota) in Sondar(fator, baterias, resto, melhores, kwSonda))
            etapa1[barra] += nota;
        return etapa1;
    }

    // A sonda passa pelas barras uma a uma, em trechos seguidos da lista; cada trecho vai para um motor.
    // A divisão em trechos NÃO depende do número de threads: cada trecho começa de um circuito recém-
    // montado e a sonda de uma barra parte da solução da barra anterior, então trechos diferentes dariam
    // notas minimamente diferentes (e, num empate, outra ordem). Com a divisão fixa, o resultado é o mesmo
    // com qualquer --threads. Cada trecho custa uma montagem e o dia até a última hora medida, por isso
    // trechos com poucas barras não compensam.
    const int TrechosTriagem = 4, MinimoPorTrecho = 8;

    Dictionary<string, double> Sondar(double fator, IReadOnlyList<Bateria> baterias,
                                      List<(int passo, bool sobre, double peso)> passos,
                                      IReadOnlyList<string> barras, double kwSonda)
    {
        int trechos = Math.Clamp(barras.Count / MinimoPorTrecho, 1, TrechosTriagem);
        var (partes, erros) = Distribuir(trechos, (sim, t) =>
        {
            int inicio = t * barras.Count / trechos, fim = (t + 1) * barras.Count / trechos;
            return sim.SondarHoras(fator, baterias, passos, barras.Skip(inicio).Take(fim - inicio).ToList(), kwSonda);
        }, _ => TemInvControl(baterias));

        if (erros.FirstOrDefault(e => e is not null) is { } erro) throw erro;
        var pontos = new Dictionary<string, double>();
        foreach (var parte in partes)
            foreach (var (barra, nota) in parte!) pontos[barra] = nota;
        return pontos;
    }

    // Varredura de GD: fator = passo, 2 x passo, ... até a primeira violação (ou o fator máximo).
    // Simula um lote de fatores por vez (um por motor) e lê os resultados em ordem.
    public (ResultadoDia ultimoOk, ResultadoDia? violacao, List<ResultadoDia> testados) Varrer(ResultadoDia casoBase)
    {
        var fatores = new List<double>();
        for (double fator = Config.PassoFator; fator <= Config.FatorMaximo + 1e-9; fator += Config.PassoFator)
            fatores.Add(fator);

        var testados = new List<ResultadoDia>();
        var ultimoOk = casoBase;
        for (int k = 0; k < fatores.Count; k += Quantidade)
            foreach (var saida in Simular(fatores.Skip(k).Take(Quantidade).Select(f => new Caso(f)).ToList()))
            {
                var r = saida.Valor;
                testados.Add(r);
                Relatorios.ImprimirIteracao(r);
                if (r.Violou) return (ultimoOk, r, testados);
                ultimoOk = r;
            }
        return (ultimoOk, null, testados);
    }

    // Busca binária entre o último fator sem violação e o primeiro com violação,
    // até a diferença de fator ficar abaixo de Config.ToleranciaFator.
    // Obs.: supõe Vmax crescente com a GD; os taps dos reguladores podem quebrar isso localmente.
    //
    // Em paralelo: simula de uma vez todos os pontos que a busca pode visitar nos próximos níveis
    // (1 + 2 + 4 + ... pontos, cabendo nos motores) e depois percorre a busca normalmente.
    public (ResultadoDia ok, ResultadoDia violou, List<ResultadoDia> testados) RefinarPontoDeQuebra(
        ResultadoDia ok, ResultadoDia violou)
    {
        int niveis = 1;
        while ((1 << (niveis + 1)) - 1 <= Quantidade) niveis++;

        var prontos = new Dictionary<double, Saida>();
        var testados = new List<ResultadoDia>();
        while (violou.Fator - ok.Fator > Config.ToleranciaFator)
        {
            double meio = (ok.Fator + violou.Fator) / 2;
            if (!prontos.ContainsKey(meio))
            {
                var pontos = new List<double>();
                PontosDaBusca(ok.Fator, violou.Fator, niveis, pontos);
                var saidas = Simular(pontos.Select(f => new Caso(f)).ToList());
                for (int i = 0; i < pontos.Count; i++) prontos[pontos[i]] = saidas[i];
            }
            var r = prontos[meio].Valor;
            testados.Add(r);
            Console.WriteLine($"fator={r.Fator,7:F4} | GD={r.KwGd,8:F1} kW | Vmax={r.VMax:F4} pu ({r.NoVMax}, {Config.Relogio(r.PassoVMax)})" +
                              (r.Violou ? "  viola" : "  ok"));
            if (r.Violou) violou = r; else ok = r;
        }
        return (ok, violou, testados);
    }

    // Os pontos médios que a busca binária pode visitar a partir de [ok, violou], nível a nível,
    // calculados com a mesma conta da busca (então os fatores batem exatamente)
    static void PontosDaBusca(double ok, double violou, int niveis, List<double> pontos)
    {
        if (niveis == 0 || violou - ok <= Config.ToleranciaFator) return;
        double meio = (ok + violou) / 2;
        pontos.Add(meio);
        PontosDaBusca(ok, meio, niveis - 1, pontos);
        PontosDaBusca(meio, violou, niveis - 1, pontos);
    }
}
