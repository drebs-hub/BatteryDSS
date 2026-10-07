using System.Diagnostics;

namespace ProjetoDSS;

// Aloca baterias (barra + modelo do catálogo) para eliminar violações de tensão.
// Critério: primeiro o MENOR NÚMERO de baterias, depois o MENOR CUSTO.
//
// 1) Guloso: a cada passo testa todas as (barra, modelo).
//    - Se alguma bateria sozinha já resolve: pega a mais barata (empate: a de maior folga de tensão).
//    - Senão: pega a que mais reduz a violação (para chegar à solução com menos baterias).
// 2) Enxugamento: tenta remover cada bateria e trocar cada uma por modelos mais baratos,
//    mantendo a solução viável, até não haver mais melhoria.
public class OtimizadorBaterias
{
    readonly Simulador sim;
    readonly double fator;
    readonly List<string> candidatas;
    readonly Dictionary<string, ResultadoDia?> cache = new();
    readonly ModeloBateria[] catalogo = Config.Catalogo.OrderBy(m => m.Custo).ToArray();

    public int Avaliacoes { get; private set; }

    public OtimizadorBaterias(Simulador sim, double fator)
    {
        this.sim = sim;
        this.fator = fator;
        candidatas = sim.BarrasCandidatas();
        Console.WriteLine($"Barras candidatas ({candidatas.Count}): {string.Join(", ", candidatas)}");
    }

    public record Solucao(string Nome, List<Bateria> Baterias, ResultadoDia Resultado, bool Viavel, double LimInfAlvo)
    {
        public double Custo => Baterias.Sum(b => b.Modelo.Custo);
    }

    // limInfAlvo: tensão mínima exigida (para só "não piorar" a subtensão pré-existente, passe a Vmin atual)
    public Solucao Resolver(string nome, double limInfAlvo, Solucao? inicial = null)
    {
        var relogio = Stopwatch.StartNew();
        int avaliacoesAntes = Avaliacoes;
        Console.WriteLine($"\n===== OTIMIZAÇÃO: {nome} (Vmax <= {Config.LimiteSuperiorPu:F2}, Vmin >= {limInfAlvo:F4}) =====");

        var atual = inicial?.Baterias.ToList() ?? new List<Bateria>();
        var resAtual = Avaliar(atual) ?? throw new NaoConvergiuException("O cenário inicial não converge.");

        while (!Viavel(resAtual, limInfAlvo) && atual.Count < Config.MaxBaterias)
        {
            var (escolhida, resEscolhida) = MelhorAdicao(atual, resAtual, limInfAlvo);
            if (escolhida is null)
            {
                Console.WriteLine("  Nenhuma bateria do catálogo reduz mais a violação.");
                break;
            }
            atual.Add(escolhida);
            resAtual = resEscolhida!;
            Console.WriteLine($"  + {escolhida.Modelo} na barra {escolhida.Barra}  ->  Vmax={resAtual.VMax:F4}  Vmin={resAtual.VMin:F4}" +
                              (Viavel(resAtual, limInfAlvo) ? "  (viável)" : ""));
        }

        bool viavel = Viavel(resAtual, limInfAlvo);
        if (viavel)
            (atual, resAtual) = Enxugar(atual, resAtual, limInfAlvo);

        Console.WriteLine($"  {Avaliacoes - avaliacoesAntes} simulações em {relogio.Elapsed.TotalSeconds:F0} s");
        return new Solucao(nome, atual, resAtual, viavel, limInfAlvo);
    }

    (Bateria?, ResultadoDia?) MelhorAdicao(List<Bateria> atual, ResultadoDia resAtual, double limInfAlvo)
    {
        Bateria? melhor = null;
        ResultadoDia? resMelhor = null;
        double menorExcesso = Excesso(resAtual, limInfAlvo);

        // Modelos do mais barato ao mais caro: o primeiro modelo que resolve sozinho já é o mais barato possível
        foreach (var modelo in catalogo)
        {
            Bateria? viavel = null;
            ResultadoDia? resViavel = null;

            foreach (var barra in candidatas)
            {
                var cand = new Bateria(barra, modelo);
                var r = Avaliar([.. atual, cand]);

                if (Viavel(r, limInfAlvo))
                {
                    if (resViavel is null || Folga(r!, limInfAlvo) > Folga(resViavel, limInfAlvo))
                        (viavel, resViavel) = (cand, r);
                }
                else if (Excesso(r, limInfAlvo) < menorExcesso - 1e-9)
                {
                    menorExcesso = Excesso(r, limInfAlvo);
                    (melhor, resMelhor) = (cand, r);
                }
            }
            if (viavel is not null) return (viavel, resViavel);
        }
        return (melhor, resMelhor);
    }

    (List<Bateria>, ResultadoDia) Enxugar(List<Bateria> atual, ResultadoDia resAtual, double limInfAlvo)
    {
        bool mudou = true;
        while (mudou)
        {
            mudou = false;

            // Remover: da mais cara para a mais barata
            foreach (int i in Enumerable.Range(0, atual.Count).OrderByDescending(i => atual[i].Modelo.Custo))
            {
                var teste = atual.Where((_, j) => j != i).ToList();
                var r = Avaliar(teste);
                if (Viavel(r, limInfAlvo))
                {
                    Console.WriteLine($"  - removida {atual[i].Modelo} da barra {atual[i].Barra} (desnecessária)");
                    (atual, resAtual, mudou) = (teste, r!, true);
                    break;
                }
            }
            if (mudou) continue;

            // Rebaixar: troca pelo modelo mais barato que ainda mantém a solução viável
            for (int i = 0; i < atual.Count && !mudou; i++)
            {
                foreach (var modelo in catalogo.Where(m => m.Custo < atual[i].Modelo.Custo))
                {
                    var teste = atual.ToList();
                    teste[i] = atual[i] with { Modelo = modelo };
                    var r = Avaliar(teste);
                    if (Viavel(r, limInfAlvo))
                    {
                        Console.WriteLine($"  ~ barra {atual[i].Barra}: {atual[i].Modelo.Id} -> {modelo.Id}");
                        (atual, resAtual, mudou) = (teste, r!, true);
                        break;
                    }
                }
            }
        }
        return (atual, resAtual);
    }

    // null = configuração em que o fluxo de potência não converge (ex.: bateria grande demais para
    // o transformador local) — tratada como inválida, nunca escolhida
    ResultadoDia? Avaliar(List<Bateria> baterias)
    {
        string chave = string.Join("|", baterias.Select(b => $"{b.Barra}:{b.Modelo.Id}").Order());
        if (cache.TryGetValue(chave, out var r)) return r;
        Avaliacoes++;
        try
        {
            return cache[chave] = sim.SimularDia(fator, baterias);
        }
        catch (NaoConvergiuException e)
        {
            Console.WriteLine($"  descartada [{chave.Replace("|", " + ")}]: {e.Message}");
            return cache[chave] = null;
        }
    }

    static bool Viavel(ResultadoDia? r, double limInfAlvo) =>
        r is not null && r.VMax <= Config.LimiteSuperiorPu && r.VMin >= limInfAlvo - 1e-6;

    // Soma, hora a hora, do quanto a tensão passou dos limites (0 = viável)
    static double Excesso(ResultadoDia? r, double limInfAlvo) =>
        r is null ? double.PositiveInfinity
                  : r.Horas.Sum(h => Math.Max(0, h.VMax - Config.LimiteSuperiorPu) + Math.Max(0, limInfAlvo - h.VMin));

    static double Folga(ResultadoDia r, double limInfAlvo) =>
        Math.Min(Config.LimiteSuperiorPu - r.VMax, r.VMin - limInfAlvo);
}
