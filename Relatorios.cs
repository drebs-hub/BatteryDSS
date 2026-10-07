using System.Globalization;
using System.Text;

namespace ProjetoDSS;

// Saídas no console e CSVs (';' e vírgula decimal: abrem direto no Excel BR)
public static class Relatorios
{
    static readonly CultureInfo br = CultureInfo.GetCultureInfo("pt-BR");

    // Apaga as saídas da execução anterior (o Export Summary do OpenDSS acumula linhas entre execuções)
    public static void LimparSaida()
    {
        Directory.CreateDirectory(Config.PastaSaida);
        foreach (var arq in Directory.GetFiles(Config.PastaSaida))
            if (arq.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || arq.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                File.Delete(arq);
    }

    static string Status(double vmax, double vmin) =>
        vmax > Config.LimiteSuperiorPu ? "SOBRETENSÃO" : vmin < Config.LimiteInferiorPu ? "SUBTENSÃO" : "ok";

    public static void Imprimir(string titulo, ResultadoDia r)
    {
        Console.WriteLine($"\n===== {titulo} =====");
        Console.WriteLine($"Fator GD: {r.Fator:F4} | GD total: {r.KwGd:F1} kW");
        Console.WriteLine($"Vmax: {r.VMax:F4} pu em {r.NoVMax} às {r.HoraVMax}h" +
                          (r.Violou ? "  <-- ACIMA DO LIMITE" : ""));
        Console.WriteLine($"Vmin: {r.VMin:F4} pu em {r.NoVMin} às {r.HoraVMin}h" +
                          (r.VMin < Config.LimiteInferiorPu ? "  <-- ABAIXO DO LIMITE" : ""));
    }

    public static void ImprimirIteracao(ResultadoDia r) =>
        Console.WriteLine($"fator={r.Fator,7:F4} | GD={r.KwGd,8:F1} kW | Vmax={r.VMax:F4} pu ({r.NoVMax}, {r.HoraVMax}h)");

    // Indicadores do sistema inteiro, lado a lado
    public static void CompararResumo(ResultadoDia sem, ResultadoDia hc, ResultadoDia com)
    {
        var casos = new[] { ("Sem GD", sem), ("Hosting cap.", hc), ("Com violação", com) };
        var linhas = new (string nome, Func<ResultadoDia, string> valor)[]
        {
            ("Fator de penetração",          r => r.Fator.ToString("F4", br)),
            ("GD instalada (kWp)",           r => r.KwGd.ToString("F1", br)),
            ("Vmax (pu)",                    r => r.VMax.ToString("F4", br)),
            ("  local / hora",               r => $"{r.NoVMax} {r.HoraVMax}h"),
            ("Vmin (pu)",                    r => r.VMin.ToString("F4", br)),
            ("  local / hora",               r => $"{r.NoVMin} {r.HoraVMin}h"),
            ("Energia da subestação (kWh)",  r => r.EnergiaSubKwh.ToString("F1", br)),
            ("Energia gerada pela GD (kWh)", r => r.EnergiaGdKwh.ToString("F1", br)),
            ("Perdas no dia (kWh)",          r => r.PerdasKwh.ToString("F1", br)),
            ("Perdas (% da energia)",        r => r.PerdasPct.ToString("F2", br)),
            ("Menor P na subestação (kW)",   r => r.PSubMinKw.ToString("F1", br)),
            ("Fluxo reverso?",               r => r.PSubMinKw < 0 ? "SIM" : "não"),
            ("Barras em sobretensão",        r => ContarBarras(r, sobre: true).ToString()),
            ("Barras em subtensão",          r => ContarBarras(r, sobre: false).ToString()),
        };

        Console.WriteLine("\n===== COMPARAÇÃO DO SISTEMA: ANTES x DEPOIS DA GD =====");
        Console.WriteLine($"{"Indicador",-30}" + string.Concat(casos.Select(c => $"{c.Item1,16}")));
        foreach (var (nome, valor) in linhas)
            Console.WriteLine($"{nome,-30}" + string.Concat(casos.Select(c => $"{valor(c.Item2),16}")));

        var csv = new StringBuilder("Indicador;" + string.Join(";", casos.Select(c => c.Item1)) + "\n");
        foreach (var (nome, valor) in linhas)
            csv.AppendLine(nome.Trim() + ";" + string.Join(";", casos.Select(c => valor(c.Item2))));
        SalvarCsv("comparacao_resumo.csv", csv);
    }

    static int ContarBarras(ResultadoDia r, bool sobre) =>
        r.VMaxBarra.Keys.Where(b => !Config.BarrasIgnoradas.Contains(b))
                        .Count(b => sobre ? r.VMaxBarra[b] > Config.LimiteSuperiorPu : r.VMinBarra[b] < Config.LimiteInferiorPu);

    // Perfil ao longo do dia: mostra o efeito da GD concentrado nas horas de sol
    public static void CompararHoras(ResultadoDia sem, ResultadoDia com)
    {
        Console.WriteLine($"\n===== PERFIL HORÁRIO: SEM GD x FATOR {com.Fator:F4} =====");
        Console.WriteLine($"{"Hora",4} | {"Vmax sem",9} {"Vmax com",9} | {"Psub sem",9} {"Psub com",9} | {"P GD",8} | {"Perdas sem",10} {"Perdas com",10}");

        var csv = new StringBuilder("Hora;Vmax sem GD (pu);Vmax com GD (pu);Vmin sem GD (pu);Vmin com GD (pu);" +
                                    "P subestação sem GD (kW);P subestação com GD (kW);P GD (kW);Perdas sem GD (kW);Perdas com GD (kW)\n");
        for (int i = 0; i < sem.Horas.Count; i++)
        {
            var a = sem.Horas[i];
            var b = com.Horas[i];
            string alerta = b.VMax > Config.LimiteSuperiorPu ? "  <-- >1,05" : "";
            Console.WriteLine($"{a.Hora,4} | {a.VMax,9:F4} {b.VMax,9:F4} | {a.PSubKw,9:F1} {b.PSubKw,9:F1} | {b.PGdKw,8:F1} | {a.PerdasKw,10:F1} {b.PerdasKw,10:F1}{alerta}");
            csv.AppendLine(string.Join(";", a.Hora,
                a.VMax.ToString("F4", br), b.VMax.ToString("F4", br),
                a.VMin.ToString("F4", br), b.VMin.ToString("F4", br),
                a.PSubKw.ToString("F2", br), b.PSubKw.ToString("F2", br), b.PGdKw.ToString("F2", br),
                a.PerdasKw.ToString("F2", br), b.PerdasKw.ToString("F2", br)));
        }
        SalvarCsv("comparacao_horaria.csv", csv);
    }

    // Pior tensão do dia em cada barra, nos três cenários
    public static void CompararBarras(ResultadoDia sem, ResultadoDia hc, ResultadoDia com)
    {
        Console.WriteLine("\n===== TENSÃO MÁXIMA DO DIA POR BARRA (pu) =====");
        Console.WriteLine($"{"Barra",-10} {"Sem GD",8} {"HC",8} {"Violação",9} {"ΔV",8}  Status");

        var csv = new StringBuilder("Barra;Vmax sem GD;Vmax hosting capacity;Vmax violação;ΔVmax (violação - sem GD);" +
                                    "Vmin sem GD;Vmin violação;Status sem GD;Status violação\n");
        foreach (var barra in sem.VMaxBarra.Keys)
        {
            bool ignorada = Config.BarrasIgnoradas.Contains(barra);
            double dv = com.VMaxBarra[barra] - sem.VMaxBarra[barra];
            string stSem = ignorada ? "referência" : Status(sem.VMaxBarra[barra], sem.VMinBarra[barra]);
            string stCom = ignorada ? "referência" : Status(com.VMaxBarra[barra], com.VMinBarra[barra]);

            Console.WriteLine($"{barra,-10} {sem.VMaxBarra[barra],8:F4} {hc.VMaxBarra[barra],8:F4} {com.VMaxBarra[barra],9:F4} {dv,8:+0.0000;-0.0000}  {stCom}");
            csv.AppendLine(string.Join(";", barra,
                sem.VMaxBarra[barra].ToString("F4", br), hc.VMaxBarra[barra].ToString("F4", br),
                com.VMaxBarra[barra].ToString("F4", br), dv.ToString("F4", br),
                sem.VMinBarra[barra].ToString("F4", br), com.VMinBarra[barra].ToString("F4", br),
                stSem, stCom));
        }
        SalvarCsv("comparacao_barras.csv", csv);
    }

    // Curva "penetração x Vmax" (varredura + pontos da busca binária) — base para o gráfico de hosting capacity
    public static void ExportarVarredura(IEnumerable<ResultadoDia> resultados)
    {
        var csv = new StringBuilder("Fator;GD (kWp);Vmax (pu);Nó Vmax;Hora Vmax;Vmin (pu);Perdas (kWh);Menor P subestação (kW)\n");
        foreach (var r in resultados.OrderBy(r => r.Fator))
            csv.AppendLine(string.Join(";", r.Fator.ToString("F4", br), r.KwGd.ToString("F1", br),
                r.VMax.ToString("F4", br), r.NoVMax, r.HoraVMax, r.VMin.ToString("F4", br),
                r.PerdasKwh.ToString("F2", br), r.PSubMinKw.ToString("F1", br)));
        SalvarCsv("varredura_gd.csv", csv);
    }

    // Mesmos dados do gráfico de perfil, em tabela
    public static void ExportarPerfil(Perfil sem, Perfil com)
    {
        var mapaCom = com.Pontos.ToDictionary(p => (p.Barra, p.Fase));
        var csv = new StringBuilder($"Barra;Fase;Distância (km);V sem GD (pu);V com GD (pu);ΔV (pu)\n");
        foreach (var p in sem.Pontos.OrderBy(p => p.DistKm).ThenBy(p => p.Barra).ThenBy(p => p.Fase))
        {
            double vCom = mapaCom[(p.Barra, p.Fase)].Pu;
            csv.AppendLine(string.Join(";", p.Barra, "ABC"[p.Fase - 1], p.DistKm.ToString("F3", br),
                p.Pu.ToString("F4", br), vCom.ToString("F4", br), (vCom - p.Pu).ToString("F4", br)));
        }
        SalvarCsv("perfil_tensao.csv", csv);
    }

    static void SalvarCsv(string nome, StringBuilder conteudo) =>
        File.WriteAllText(Path.Combine(Config.PastaSaida, nome), conteudo.ToString(), new UTF8Encoding(true));
}
