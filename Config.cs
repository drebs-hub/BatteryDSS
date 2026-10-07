using System.Globalization;

namespace ProjetoDSS;

// Parâmetros da execução. Os valores abaixo são os padrões; o arquivo .dss e qualquer
// ajuste vêm da linha de comando (veja Config.Uso).
public static class Config
{
    public static string CaminhoDss { get; set; } = "";
    public static string PastaSaida { get; set; } = "";

    public static double LimiteSuperiorPu { get; set; } = 1.05;   // PRODIST (MT): faixa adequada 0,93 a 1,05 pu
    public static double LimiteInferiorPu { get; set; } = 0.93;

    // Penetração de GD: fator x kW de cada carga (relativo ao tamanho do circuito, então vale para qualquer .dss)
    public static double PassoFator { get; set; } = 0.05;         // varredura grossa: +5% do kW de cada carga
    public static double FatorMaximo { get; set; } = 20.0;        // trava de segurança do laço
    public static double ToleranciaFator { get; set; } = 0.0025;  // precisão da busca binária (0,25% da carga)

    // Barras que não entram no critério de violação (fonte e secundário da subestação, cujas tensões
    // são impostas pelo .dss). Detectadas automaticamente, a menos que --ignorar seja informado.
    public static string[] BarrasIgnoradas { get; set; } = [];
    public static string[]? BarrasIgnoradasUsuario { get; set; }

    // Barras que já violam o limite superior SEM GD: o limite delas passa a ser a própria tensão
    // do caso base (a GD "quebra" o sistema se criar violação nova ou piorar uma existente).
    public static Dictionary<string, double> LimiteSuperiorBase { get; } = new();

    public static double LimiteSuperior(string barra) =>
        Math.Max(LimiteSuperiorPu, LimiteSuperiorBase.GetValueOrDefault(barra, 0));

    // ---------- Etapa 3: baterias ----------

    // Catálogo padrão (BESS trifásico, fp=1). VALORES ILUSTRATIVOS (~R$ 2.300–2.800/kWh instalado):
    // use --catalogo para carregar cotações reais de um CSV (veja catalogo_baterias.csv).
    public static ModeloBateria[] Catalogo { get; set; } =
    [
        new("BESS-50",    50,   100,   280_000),
        new("BESS-100",  100,   200,   520_000),
        new("BESS-250",  250,   500, 1_200_000),
        new("BESS-500",  500,  1000, 2_300_000),
        new("BESS-1000", 1000, 2000, 4_400_000),
    ];

    public const double ReservaPct = 20;        // SOC mínimo
    public const double EficienciaPct = 90;     // eficiência de carga e de descarga (cada uma)
    public static int MaxBaterias { get; set; } = 8;

    // Multiplica a GD do ponto de quebra antes de alocar baterias (1.0 = exatamente no ponto de quebra).
    public static double MultiplicadorGdEtapa3 { get; set; } = 1.0;

    // Curva solar (irradiância normalizada, 24 horas)
    public const string CmdCurvaSolar = "New LoadShape.CurvaSolar npts=24 interval=1 " +
        "mult=(0 0 0 0 0 0.05 0.2 0.45 0.7 0.9 1 1 0.95 0.85 0.65 0.4 0.2 0.05 0 0 0 0 0 0)";

    public const string Uso = """
        Uso: ProjetoDSS <arquivo.dss> [opções]
           (pelo dotnet: dotnet run -- <arquivo.dss> [opções])

        O arquivo deve ser o .dss "mestre" do circuito (o que define o circuit, as cargas e o
        Set VoltageBases). Sem argumentos, o caminho é pedido no terminal.

        Opções:
          --saida <pasta>          pasta dos resultados (padrão: saida\<nome do arquivo>)
          --vmax <pu>              limite superior de tensão (padrão 1,05)
          --vmin <pu>              limite inferior de tensão (padrão 0,93)
          --passo <fator>          incremento da GD na varredura, fração do kW das cargas (padrão 0,05)
          --ignorar <b1,b2,...>    barras fora do critério de violação (padrão: detecção automática
                                   da fonte e do secundário da subestação; "nenhuma" para não ignorar)
          --catalogo <arquivo.csv> catálogo de baterias: colunas Id;kW;kWh;Custo (padrão: interno)
          --max-baterias <n>       limite de baterias do otimizador (padrão 8)
          --multiplicador <x>      GD da etapa 3 = x vezes a GD do ponto de quebra (padrão 1,0)
          --ajuda                  mostra esta ajuda
        """;

    // Lê os argumentos; devolve false (e explica o motivo) se a execução não deve continuar
    public static bool CarregarArgumentos(string[] args)
    {
        string? arquivo = null;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string Valor() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Falta o valor de {a}.");

                switch (a.ToLowerInvariant())
                {
                    case "--ajuda" or "-h" or "--help" or "/?":
                        Console.WriteLine(Uso);
                        return false;
                    case "--saida": PastaSaida = Path.GetFullPath(Valor()); break;
                    case "--vmax": LimiteSuperiorPu = Numero(Valor(), a); break;
                    case "--vmin": LimiteInferiorPu = Numero(Valor(), a); break;
                    case "--passo": PassoFator = Numero(Valor(), a); break;
                    case "--max-baterias": MaxBaterias = (int)Numero(Valor(), a); break;
                    case "--multiplicador": MultiplicadorGdEtapa3 = Numero(Valor(), a); break;
                    case "--catalogo": Catalogo = LerCatalogo(Valor()); break;
                    case "--ignorar":
                        string v = Valor();
                        BarrasIgnoradasUsuario = v.Equals("nenhuma", StringComparison.OrdinalIgnoreCase) ? []
                            : v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                               .Select(b => b.ToLowerInvariant()).ToArray();
                        break;
                    default:
                        if (a.StartsWith("--")) throw new ArgumentException($"Opção desconhecida: {a}");
                        if (arquivo is not null) throw new ArgumentException($"Mais de um arquivo informado: \"{arquivo}\" e \"{a}\".");
                        arquivo = a;
                        break;
                }
            }

            if (arquivo is null)
            {
                if (Console.IsInputRedirected) throw new ArgumentException("Informe o arquivo .dss.");
                Console.Write("Caminho do arquivo .dss: ");
                arquivo = Console.ReadLine()?.Trim().Trim('"');
                if (string.IsNullOrEmpty(arquivo)) throw new ArgumentException("Nenhum arquivo informado.");
            }

            CaminhoDss = Path.GetFullPath(arquivo);
            if (!File.Exists(CaminhoDss)) throw new ArgumentException($"Arquivo não encontrado: {CaminhoDss}");
            if (LimiteInferiorPu >= LimiteSuperiorPu) throw new ArgumentException("--vmin deve ser menor que --vmax.");
            if (PassoFator <= 0) throw new ArgumentException("--passo deve ser positivo.");
            if (MultiplicadorGdEtapa3 < 1) throw new ArgumentException("--multiplicador deve ser >= 1.");

            if (PastaSaida == "")
                PastaSaida = Path.GetFullPath(Path.Combine("saida", Path.GetFileNameWithoutExtension(CaminhoDss)));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or IOException)
        {
            Console.WriteLine($"Erro: {e.Message}\n\n{Uso}");
            return false;
        }
    }

    // Aceita vírgula ou ponto decimal
    static double Numero(string s, string opcao) =>
        double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? v : throw new ArgumentException($"Valor inválido para {opcao}: {s}");

    // CSV com cabeçalho Id;kW;kWh;Custo (aceita ';' ou ',' como separador se o decimal for ponto)
    static ModeloBateria[] LerCatalogo(string caminho)
    {
        var linhas = File.ReadAllLines(caminho).Where(l => !string.IsNullOrWhiteSpace(l)).Skip(1);
        var modelos = linhas.Select(l =>
        {
            var c = l.Split(l.Contains(';') ? ';' : ',').Select(x => x.Trim()).ToArray();
            if (c.Length < 4) throw new FormatException($"Linha do catálogo com menos de 4 colunas: {l}");
            return new ModeloBateria(c[0], Numero(c[1], "kW"), Numero(c[2], "kWh"), Numero(c[3], "Custo"));
        }).ToArray();
        if (modelos.Length == 0) throw new FormatException($"Catálogo vazio: {caminho}");
        return modelos;
    }
}
