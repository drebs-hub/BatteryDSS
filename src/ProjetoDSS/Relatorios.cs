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
            if (Path.GetExtension(arq).ToLowerInvariant() is ".csv" or ".html")
                File.Delete(arq);
    }

    // Barra sem tensão o dia inteiro (vmax = 0): desligada, fora da contagem de violações.
    // Subtensão crítica que já existia sem GD (e não piorou): pede obra na rede, fica fora da contagem.
    static string Status(string barra, double vmax, double vmin) =>
        vmax <= 0 ? "desligada"
        : vmax > Config.LimiteSuperior(barra) ? "SOBRETENSÃO"
        : vmin < Config.LimiteInferior(barra) ? "SUBTENSÃO"
        : vmin < Config.LimiteInferiorProdist(barra) ? "subtensão crítica pré-existente" : "ok";

    public static void Imprimir(string titulo, ResultadoDia r)
    {
        Console.WriteLine($"\n===== {titulo} =====");
        Console.WriteLine($"Fator GD: {r.Fator:F4} | GD total: {r.KwGd:F1} kW");
        Console.WriteLine($"Vmax: {r.VMax:F4} pu em {r.NoVMax} às {Config.Relogio(r.PassoVMax)}" +
                          (r.Violou ? "  <-- ACIMA DO LIMITE" : ""));
        Console.WriteLine($"Vmin: {r.VMin:F4} pu em {r.NoVMin} às {Config.Relogio(r.PassoVMin)}" +
                          (r.TemSubtensao ? "  <-- ABAIXO DO LIMITE" : ""));
    }

    public static void ImprimirIteracao(ResultadoDia r) =>
        Console.WriteLine($"fator={r.Fator,7:F4} | GD={r.KwGd,8:F1} kW | Vmax={r.VMax:F4} pu ({r.NoVMax}, {Config.Relogio(r.PassoVMax)})");

    // Indicadores do sistema inteiro, lado a lado (um cenário por coluna)
    public static void CompararResumo(string titulo, string arquivo, params (string nome, ResultadoDia r)[] casos)
    {
        var linhas = new (string nome, Func<ResultadoDia, string> valor)[]
        {
            ("Baterias",                     r => r.Baterias.Count.ToString()),
            ("Custo das baterias (R$)",      r => r.CustoBaterias.ToString("N0", br)),
            ("Fator de penetração",          r => r.Fator.ToString("F4", br)),
            ("GD instalada (kWp)",           r => r.KwGd.ToString("F1", br)),
            ("Vmax (pu)",                    r => r.VMax.ToString("F4", br)),
            ("  local / hora",               r => $"{r.NoVMax} {Config.Relogio(r.PassoVMax)}"),
            ("Vmin (pu)",                    r => r.VMin.ToString("F4", br)),
            ("  local / hora",               r => $"{r.NoVMin} {Config.Relogio(r.PassoVMin)}"),
            ("Energia da subestação (kWh)",  r => r.EnergiaSubKwh.ToString("F1", br)),
            ("Energia gerada pela GD (kWh)", r => r.EnergiaGdKwh.ToString("F1", br)),
            ("Perdas no dia (kWh)",          r => r.PerdasKwh.ToString("F1", br)),
            ("Perdas (% da energia)",        r => r.PerdasPct.ToString("F2", br)),
            ("Menor P na subestação (kW)",   r => r.PSubMinKw.ToString("F1", br)),
            ("Fluxo reverso?",               r => r.PSubMinKw < 0 ? "SIM" : "não"),
            ("Barras em sobretensão",        r => ContarBarras(r, sobre: true).ToString()),
            ("Barras em subtensão",          r => ContarBarras(r, sobre: false).ToString()),
            ("  crítica pré-existente",      r => ContarCriticas(r).ToString()),
        };

        // Largura de cada coluna = maior texto dela (nome do cenário ou valor) + 2
        var larguras = casos.Select(c => 2 + Math.Max(c.nome.Length, linhas.Max(l => l.valor(c.r).Length))).ToArray();
        Console.WriteLine($"\n===== {titulo} =====");
        Console.WriteLine($"{"Indicador",-30}" + string.Concat(casos.Select((c, i) => c.nome.PadLeft(larguras[i]))));
        foreach (var (nome, valor) in linhas)
            Console.WriteLine($"{nome,-30}" + string.Concat(casos.Select((c, i) => valor(c.r).PadLeft(larguras[i]))));

        var csv = new StringBuilder("Indicador;" + string.Join(";", casos.Select(c => c.nome)) + "\n");
        foreach (var (nome, valor) in linhas)
            csv.AppendLine(nome.Trim() + ";" + string.Join(";", casos.Select(c => valor(c.r))));
        SalvarCsv(arquivo, csv);
    }

    static int ContarBarras(ResultadoDia r, bool sobre) =>
        r.VMaxBarra.Keys.Where(b => !Config.BarrasIgnoradas.Contains(b) && r.VMaxBarra[b] > 0)
                        .Count(b => sobre ? r.VMaxBarra[b] > Config.LimiteSuperior(b) : r.VMinBarra[b] < Config.LimiteInferior(b));

    // Subtensão crítica que já havia sem GD e não piorou (fora de "Barras em subtensão")
    static int ContarCriticas(ResultadoDia r) =>
        Config.LimiteInferiorBase.Keys.Count(b => r.VMaxBarra.GetValueOrDefault(b) > 0
            && r.VMinBarra[b] >= Config.LimiteInferior(b) && r.VMinBarra[b] < Config.LimiteInferiorProdist(b));

    // Perfil ao longo do dia, cenário "antes" x "depois" (Vmax, Vmin, subestação, GD e baterias)
    public static void CompararHoras(string titulo, string arquivo,
                                     (string nome, ResultadoDia r) antes, (string nome, ResultadoDia r) depois)
    {
        var (na, ra) = antes;
        var (nd, rd) = depois;
        Console.WriteLine($"\n===== {titulo} =====");
        Console.WriteLine($"Colunas: [A] = {na} | [D] = {nd}   (P bat.: + descarrega, - carrega)");
        Console.WriteLine($"{"Hora",5} | {"Vmax A",7} {"Vmax D",7} | {"Vmin A",7} {"Vmin D",7} | " +
                          $"{"Psub A",8} {"Psub D",8} | {"P GD",7} {"P bat.",8} | {"Perdas A",8} {"Perdas D",8}");

        var csv = new StringBuilder($"Hora;Vmax {na} (pu);Vmax {nd} (pu);Vmin {na} (pu);Vmin {nd} (pu);" +
                                    $"P subestação {na} (kW);P subestação {nd} (kW);P GD {nd} (kW);P baterias {nd} (kW);" +
                                    $"Perdas {na} (kW);Perdas {nd} (kW)\n");
        for (int i = 0; i < ra.Horas.Count; i++)
        {
            var a = ra.Horas[i];
            var d = rd.Horas[i];
            string alerta = (d.ExcessoSup > 0 ? "  <-- sobretensão" : "") + (d.ExcessoInf > 0 ? "  <-- subtensão" : "");
            Console.WriteLine($"{Config.Relogio(a.Passo),5} | {a.VMax,7:F4} {d.VMax,7:F4} | {a.VMin,7:F4} {d.VMin,7:F4} | " +
                              $"{a.PSubKw,8:F1} {d.PSubKw,8:F1} | {d.PGdKw,7:F1} {d.PBatKw,8:F1} | " +
                              $"{a.PerdasKw,8:F1} {d.PerdasKw,8:F1}{alerta}");
            csv.AppendLine(string.Join(";", Config.Relogio(a.Passo),
                a.VMax.ToString("F4", br), d.VMax.ToString("F4", br),
                a.VMin.ToString("F4", br), d.VMin.ToString("F4", br),
                a.PSubKw.ToString("F2", br), d.PSubKw.ToString("F2", br), d.PGdKw.ToString("F2", br), d.PBatKw.ToString("F2", br),
                a.PerdasKw.ToString("F2", br), d.PerdasKw.ToString("F2", br)));
        }
        SalvarCsv(arquivo, csv);
    }

    // Baterias escolhidas em cada solução, com custo
    public static void ImprimirSolucoes(params OtimizadorBaterias.Solucao[] solucoes)
    {
        var csv = new StringBuilder("Solução;Viável;Barra;Modelo;kW;kWh;Custo (R$)\n");
        foreach (var s in solucoes)
        {
            int largura = Math.Max(8, s.Baterias.Select(b => b.Barra.Length).DefaultIfEmpty(0).Max());
            Console.WriteLine($"\n===== SOLUÇÃO: {s.Nome} =====");
            Console.WriteLine(s.Viavel ? "Status: RESOLVIDO"
                                       : "Status: NÃO RESOLVIDO com o catálogo (abaixo, a melhor tentativa encontrada)");
            Console.WriteLine($"{"Barra".PadRight(largura)} {"Modelo",-10} {"kW",7} {"kWh",7} {"Custo (R$)",14}");
            foreach (var b in s.Baterias)
            {
                Console.WriteLine($"{b.Barra.PadRight(largura)} {b.Modelo.Id,-10} {b.Modelo.KW,7:F0} {b.Modelo.KWh,7:F0} " +
                                  $"{b.Modelo.Custo.ToString("N0", br),14}");
                csv.AppendLine(string.Join(";", s.Nome, s.Viavel ? "sim" : "não", b.Barra, b.Modelo.Id,
                    b.Modelo.KW.ToString(br), b.Modelo.KWh.ToString(br), b.Modelo.Custo.ToString("F2", br)));
            }
            double kw = s.Baterias.Sum(b => b.Modelo.KW), kwh = s.Baterias.Sum(b => b.Modelo.KWh);
            Console.WriteLine($"{"TOTAL".PadRight(largura)} {s.Baterias.Count + " bateria(s)",-10} {kw,7:F0} {kwh,7:F0} " +
                              $"{s.Custo.ToString("N0", br),14}");
            Console.WriteLine($"Vmax: {s.Resultado.VMax:F4} pu ({s.Resultado.NoVMax}, {Config.Relogio(s.Resultado.PassoVMax)}) | " +
                              $"Vmin: {s.Resultado.VMin:F4} pu ({s.Resultado.NoVMin}, {Config.Relogio(s.Resultado.PassoVMin)})");
        }
        SalvarCsv("baterias.csv", csv);
    }

    // No console, no máximo esta quantidade de barras (as mais altas no ponto de quebra); o CSV tem todas.
    // Um alimentador da BDGD tem milhares de barras.
    const int MaxBarrasConsole = 40;

    // Pior tensão do dia em cada barra, nos três cenários
    public static void CompararBarras(ResultadoDia sem, ResultadoDia hc, ResultadoDia com)
    {
        var barras = sem.VMaxBarra.Keys.ToList();
        ICollection<string> noConsole = barras.Count <= MaxBarrasConsole ? barras :
            barras.OrderByDescending(b => com.VMaxBarra[b]).Take(MaxBarrasConsole).ToHashSet();
        int largura = Math.Max(10, noConsole.Max(b => b.Length));

        Console.WriteLine("\n===== TENSÃO MÁXIMA DO DIA POR BARRA (pu) =====");
        if (noConsole.Count < barras.Count)
            Console.WriteLine($"(as {noConsole.Count} barras mais altas no ponto de quebra, de {barras.Count}; todas em comparacao_barras.csv)");
        Console.WriteLine($"{"Barra".PadRight(largura)} {"Sem GD",8} {"HC",8} {"Violação",9} {"ΔV",8}  Status");

        var csv = new StringBuilder("Barra;Vmax sem GD;Vmax hosting capacity;Vmax violação;ΔVmax (violação - sem GD);" +
                                    "Vmin sem GD;Vmin violação;Status sem GD;Status violação\n");
        foreach (var barra in barras)
        {
            bool ignorada = Config.BarrasIgnoradas.Contains(barra);
            double dv = com.VMaxBarra[barra] - sem.VMaxBarra[barra];
            string stSem = ignorada ? "referência" : Status(barra, sem.VMaxBarra[barra], sem.VMinBarra[barra]);
            string stCom = ignorada ? "referência" : Status(barra, com.VMaxBarra[barra], com.VMinBarra[barra]);

            if (noConsole.Contains(barra))
                Console.WriteLine($"{barra.PadRight(largura)} {sem.VMaxBarra[barra],8:F4} {hc.VMaxBarra[barra],8:F4} " +
                                  $"{com.VMaxBarra[barra],9:F4} {dv,8:+0.0000;-0.0000}  {stCom}");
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
                r.VMax.ToString("F4", br), r.NoVMax, Config.Relogio(r.PassoVMax), r.VMin.ToString("F4", br),
                r.PerdasKwh.ToString("F2", br), r.PSubMinKw.ToString("F1", br)));
        SalvarCsv("varredura_gd.csv", csv);
    }

    // Teste em outros dias: um dia por linha, sem | com as baterias (console); os indicadores de cada simulação lado a
    // lado (teste_dias.csv) e a série minuto a minuto (teste_dias_minutos.csv). com = null: a solução não tem baterias.
    public static void CompararDias(IReadOnlyList<DiaTeste> dias, IReadOnlyList<ResultadoNuvem> sem, IReadOnlyList<ResultadoNuvem>? com)
    {
        static string Hora(int minuto) => ResultadoNuvem.Hora(minuto);
        var colunas = new (string nome, Func<ResultadoNuvem, string> valor)[]
        {
            ("10 min fora",   r => $"{r.Intervalos10Fora}"),
            ("Pior nó %",     r => r.PiorNo10Pct.ToString("F1", br)),
            ("Min. sobre",    r => $"{r.MinutosSobre}"),
            ("Min. sub",      r => $"{r.MinutosSub}"),
            ("Vmax",          r => r.VMax.ToString("F3", br)),
            ("Vmin",          r => r.VMin.ToString("F3", br)),
            ("Var. rápida",   r => $"{r.MinutosVariacaoRapida}"),
            ("Taps",          r => r.Reguladores == 0 ? "-" : $"{r.OperacoesTap}"),
        };
        string Celula(int i, Func<ResultadoNuvem, string> valor) =>
            com is null ? valor(sem[i]) : $"{valor(sem[i])} | {valor(com[i])}";
        int largDia = 2 + dias.Max(d => d.Nome.Length);
        var larg = colunas.Select(c => 2 + Math.Max(c.nome.Length, dias.Select((_, i) => Celula(i, c.valor).Length).Max())).ToArray();
        Console.WriteLine((com is null ? "" : "(em cada coluna: sem baterias | com baterias)\n") +
                          "Dia".PadRight(largDia) + string.Concat(colunas.Select((c, k) => c.nome.PadLeft(larg[k]))) +
                          (com is null ? "" : "  Com as baterias"));
        for (int i = 0; i < dias.Count; i++)
        {
            string veredito = com is null ? "" : com[i].Intervalos10Fora == 0 ? (sem[i].Intervalos10Fora == 0 ? "ok" : "resolvido")
                : com[i].Intervalos10Fora < sem[i].Intervalos10Fora ? "melhora, não resolve"
                : com[i].Intervalos10Fora == sem[i].Intervalos10Fora ? "não muda" : "PIORA";
            Console.WriteLine(dias[i].Nome.PadRight(largDia) + string.Concat(colunas.Select((c, k) => Celula(i, c.valor).PadLeft(larg[k]))) +
                              (com is null ? "" : $"  {veredito}"));
        }
        Console.WriteLine("(10 min fora: dos 144 intervalos de 10 min do dia, os com algum nó de média fora dos limites, como o PRODIST lê a " +
                          "tensão; pior nó %: a % do dia fora no nó mais atingido, a conta do DRP/DRC, cujo limite é 3 % (DRP); " +
                          "var. rápida: minutos em que algum nó variou mais de 3 % na MT ou 5 % na BT, IEEE 1547-2018)");

        var casos = com is null ? sem.ToList() : sem.Zip(com, (a, b) => new[] { a, b }).SelectMany(x => x).ToList();
        var linhas = new (string nome, Func<ResultadoNuvem, string> valor)[]
        {
            ("Intervalos de 10 min fora dos limites", r => $"{r.Intervalos10Fora}"),
            ("Pior nó: % dos intervalos fora",        r => r.PiorNo10Pct.ToString("F1", br)),
            ("  no nó",                               r => r.NoPior10),
            ("Minutos com sobretensão",               r => $"{r.MinutosSobre}"),
            ("Minutos com subtensão",                 r => $"{r.MinutosSub}"),
            ("Vmax (pu)",                             r => $"{r.VMax.ToString("F4", br)} às {Hora(r.MinutoVMax)}"),
            ("Vmin (pu)",                             r => $"{r.VMin.ToString("F4", br)} às {Hora(r.MinutoVMin)}"),
            ("Maior variação em 1 min (%)",           r => $"{r.MaiorVariacaoPct.ToString("F2", br)} às {Hora(r.MinutoMaiorVariacao)}"),
            ("  no nó",                               r => r.NoMaiorVariacao),
            ("Minutos com variação rápida",           r => $"{r.MinutosVariacaoRapida}"),
            ("Operações de tap",                      r => r.Reguladores == 0 ? "sem reguladores" : $"{r.OperacoesTap}"),
        };
        var csv = new StringBuilder("Indicador;" + string.Join(";", casos.Select(c => c.Nome)) + "\n");
        foreach (var (nome, valor) in linhas)
            csv.AppendLine(nome.Trim() + ";" + string.Join(";", casos.Select(valor)));
        SalvarCsv("teste_dias.csv", csv);

        var serie = new StringBuilder("Minuto;Hora;" + string.Join(";", casos.Select(c =>
            $"Fator de nuvem {c.Nome};Vmax {c.Nome} (pu);Vmin {c.Nome} (pu);P subestação {c.Nome} (kW);P GD {c.Nome} (kW);" +
            $"P baterias {c.Nome} (kW);Taps acumulados {c.Nome}")) + "\n");
        for (int m = 0; m < Nuvens.Minutos; m++)
            serie.AppendLine(string.Join(";", m + 1, Hora(m + 1),
                string.Join(";", casos.Select(c => c.Minutos[m]).Select(x => string.Join(";",
                    x.FatorNuvem.ToString("F3", br), x.VMax.ToString("F4", br), x.VMin.ToString("F4", br), x.PSubKw.ToString("F1", br),
                    x.PGdKw.ToString("F1", br), x.PBatKw.ToString("F1", br), x.OperacoesTap)))));
        SalvarCsv("teste_dias_minutos.csv", serie);
    }

    // Mesmos dados do gráfico de perfil, em tabela
    public static void ExportarPerfil(string arquivo, params Perfil[] perfis)
    {
        var mapas = perfis.Select(p => p.Pontos.ToDictionary(x => (x.Barra, x.Fase))).ToArray();
        var csv = new StringBuilder("Barra;Fase;Distância (km);" + string.Join(";", perfis.Select(p => $"V {p.Nome} (pu)")) + "\n");
        foreach (var p in perfis[0].Pontos.OrderBy(p => p.DistKm).ThenBy(p => p.Barra).ThenBy(p => p.Fase))
            csv.AppendLine(string.Join(";", p.Barra, "ABC"[p.Fase - 1], p.DistKm.ToString("F3", br),
                string.Join(";", mapas.Select(m => m[(p.Barra, p.Fase)].Pu.ToString("F4", br)))));
        SalvarCsv(arquivo, csv);
    }

    static void SalvarCsv(string nome, StringBuilder conteudo) =>
        File.WriteAllText(Path.Combine(Config.PastaSaida, nome), conteudo.ToString(), new UTF8Encoding(true));
}
