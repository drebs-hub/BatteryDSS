using System.Globalization;
using System.Text;

namespace ProjetoDSS;

// PRÉ-DIAGNÓSTICO: antes da otimização (que pode levar 30 min), uma avaliação de poucos segundos diz se o caso tem
// chance de ser resolvido por baterias e lista os elementos problemáticos da rede.
//
// Cancela a otimização quando a violação está espalhada pela rede: 200 barras ou mais E ao menos 4 % das barras
// candidatas em subtensão (fora a crítica pré-existente, que só não pode piorar) ou em sobretensão. Calibrado em 60
// casos reais da Copel (--caso-real): os resolvidos tinham no máximo 79 barras em subtensão (3,2 % das candidatas); dos
// que tinham 200 ou mais, nenhum foi resolvido (ex.: 876920010, 7.815 barras; 804920004, 712). Entre 50 e 200 barras,
// só um aviso. Num caso inviável, o programa pergunta se otimiza mesmo assim (sem terminal, pula); --sem-pre-diagnostico
// otimiza sempre, sem perguntar; --so-pre-diagnostico para depois dele (triagem de muitos casos).
//
// Elementos: no pior horário de subtensão e no de sobretensão, os trafos (potência / kVA) e as linhas (corrente /
// normamps) acima de 100 %. Acima de 300 %, ou barra abaixo de 0,6 pu, é provável erro de cadastro (um trafo real
// nessa sobrecarga já teria queimado): vale conferir o dado antes de tirar conclusões.
public static class PreDiagnostico
{
    const int BarrasEspalhado = 200, BarrasAviso = 50;
    const double FracaoEspalhado = 0.04, CarregamentoSuspeito = 300, TensaoSuspeita = 0.6;

    public record Elemento(string Nome, string Tipo, double CarregamentoPct, int Passo);

    // Devolve true quando a otimização deve seguir
    public static bool Avaliar(Simulador sim, ResultadoDia cenario, double fator, int candidatas)
    {
        var relogio = System.Diagnostics.Stopwatch.StartNew();
        Console.WriteLine("\n===== PRÉ-DIAGNÓSTICO (o caso tem chance com baterias?) =====");
        var barras = cenario.VMaxBarra.Keys.Where(b => !Config.BarrasIgnoradas.Contains(b) && cenario.VMaxBarra[b] > 0).ToList();
        int sub = barras.Count(b => cenario.VMinBarra[b] < Config.LimiteInferior(b));
        int sobre = barras.Count(b => cenario.VMaxBarra[b] > Config.LimiteSuperior(b));
        int criticas = Config.LimiteInferiorBase.Count;
        int passosSub = cenario.Horas.Count(h => h.ExcessoInf > 0), passosSobre = cenario.Horas.Count(h => h.ExcessoSup > 0);
        string horasSub = Horas(passosSub), horasSobre = Horas(passosSobre);
        var absurdas = barras.Where(b => cenario.VMinBarra[b] < TensaoSuspeita).ToList();

        var passos = new[] { cenario.PassoVMin, cenario.PassoVMax }.Distinct().ToList();
        var elementos = sim.ElementosSobrecarregados(fator, cenario.Baterias, passos);
        int trafos = elementos.Count(e => e.Tipo == "Transformador"), linhas = elementos.Count - trafos;
        var suspeitos = elementos.Where(e => e.CarregamentoPct > CarregamentoSuspeito).ToList();

        bool Espalhado(int n) => n >= BarrasEspalhado && n >= FracaoEspalhado * candidatas;
        var motivos = new List<string>();
        if (Espalhado(sub))
            motivos.Add($"subtensão espalhada: {sub} barras ({Pct(sub, candidatas)} das candidatas); nos casos já rodados, nenhum " +
                        $"com {BarrasEspalhado} ou mais foi resolvido por baterias");
        if (Espalhado(sobre))
            motivos.Add($"sobretensão espalhada: {sobre} barras ({Pct(sobre, candidatas)} das candidatas)");
        bool cancelar = motivos.Count > 0;

        string Linha(string nome, string valor) => $"  {nome,-34}{valor}";
        Console.WriteLine(Linha("Barras em subtensão", $"{sub} ({Pct(sub, candidatas)} das {candidatas} candidatas), em {horasSub} h do dia"));
        Console.WriteLine(Linha("Barras em sobretensão", $"{sobre} ({Pct(sobre, candidatas)}), em {horasSobre} h do dia"));
        Console.WriteLine(Linha("Subtensão crítica pré-existente", $"{criticas} barras (pedem obra; só não podem piorar)"));
        Console.WriteLine(Linha("Elementos acima da capacidade", $"{trafos} trafo(s) e {linhas} linha(s) (às {string.Join(" e ", passos.Select(Config.Relogio))})"));
        Console.WriteLine(Linha("Suspeitas de cadastro", $"{suspeitos.Count} elemento(s) acima de {CarregamentoSuspeito:F0} % e " +
                                $"{absurdas.Count} barra(s) abaixo de {TensaoSuspeita:F1} pu"));
        foreach (var e in elementos.OrderByDescending(e => e.CarregamentoPct).Take(5))
            Console.WriteLine($"    {e.Tipo} {e.Nome}: {e.CarregamentoPct:F0} % às {Config.Relogio(e.Passo)}" +
                              (e.CarregamentoPct > CarregamentoSuspeito ? "  <-- confira o cadastro" : ""));
        if (passosSub == Config.Passos && sub > 0)
            Console.WriteLine("  Subtensão nas 24 horas: não há horário livre para as baterias recarregarem sem piorá-la.");

        if (cancelar)
        {
            Console.WriteLine("AVISO -- Veredito: INVIÁVEL COM BATERIAS");
            foreach (var m in motivos) Console.WriteLine($"  - {m}");
            Console.WriteLine("  O caso pede obra na rede (trafos, recondutoramento, regulador): comece pelos elementos de " +
                              "elementos_problematicos.csv.");
        }
        else
        {
            string segue = Config.SoPreDiagnostico ? " (--so-pre-diagnostico: sem otimizar)" : " A otimização segue.";
            Console.WriteLine(sub >= BarrasAviso || sobre >= BarrasAviso
                ? $"Veredito: DIFÍCIL ({Math.Max(sub, sobre)} barras em violação; os casos resolvidos tinham até 79).{segue}"
                : $"Veredito: VIÁVEL (violação concentrada).{segue}");
        }
        Console.WriteLine($"Pré-diagnóstico em {relogio.Elapsed.TotalSeconds:F0} s");

        Exportar(elementos, absurdas.Select(b => (b, cenario.VMinBarra[b])).ToList(), [
            ("Veredito", cancelar ? "inviável com baterias" : sub >= BarrasAviso || sobre >= BarrasAviso ? "difícil" : "viável"),
            ("Barras candidatas", candidatas.ToString()),
            ("Barras em subtensão", sub.ToString()), ("Horas com subtensão", horasSub),
            ("Barras em sobretensão", sobre.ToString()), ("Horas com sobretensão", horasSobre),
            ("Subtensão crítica pré-existente", criticas.ToString()),
            ("Trafos acima de 100 %", trafos.ToString()), ("Linhas acima de 100 %", linhas.ToString()),
            ("Elementos acima de 300 %", suspeitos.Count.ToString()), ("Barras abaixo de 0,6 pu", absurdas.Count.ToString()),
            .. motivos.Select((m, i) => ($"Motivo {i + 1}", m))]);
        return !cancelar;
    }

    static string Horas(int passos) => (passos * Config.PassoH).ToString("0.##", CultureInfo.GetCultureInfo("pt-BR"));

    static string Pct(int n, int total) => (100.0 * n / Math.Max(total, 1)).ToString("F1", CultureInfo.GetCultureInfo("pt-BR")) + " %";

    static void Exportar(List<Elemento> elementos, List<(string Barra, double Pu)> absurdas, (string, string)[] indicadores)
    {
        var br = CultureInfo.GetCultureInfo("pt-BR");
        var csv = new StringBuilder("Indicador;Valor\n");
        foreach (var (nome, valor) in indicadores) csv.AppendLine($"{nome};{valor}");
        File.WriteAllText(Path.Combine(Config.PastaSaida, "pre_diagnostico.csv"), csv.ToString(), new UTF8Encoding(true));

        var lista = new StringBuilder("Elemento;Tipo;Carregamento (%);Hora;Suspeita de cadastro\n");
        foreach (var e in elementos.OrderByDescending(e => e.CarregamentoPct))
            lista.AppendLine(string.Join(";", e.Nome, e.Tipo, e.CarregamentoPct.ToString("F1", br), Config.Relogio(e.Passo),
                                         e.CarregamentoPct > CarregamentoSuspeito ? "sim" : ""));
        foreach (var (barra, pu) in absurdas.OrderBy(a => a.Pu))
            lista.AppendLine(string.Join(";", barra, $"Barra a {pu.ToString("F3", br)} pu", "", "", "sim"));
        File.WriteAllText(Path.Combine(Config.PastaSaida, "elementos_problematicos.csv"), lista.ToString(), new UTF8Encoding(true));
    }
}
