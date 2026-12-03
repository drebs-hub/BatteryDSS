namespace ProjetoDSS;

// Passo: 1 a Config.Passos, o fim do passo do dia típico (Config.Relogio dá a hora do dia)
// PBatKw: potência somada das baterias (positivo = descarregando, negativo = carregando)
// ExcessoSup/ExcessoInf: pior violação do passo em pu (> 0 = há sobretensão/subtensão), no pior nó
// SomaExcSup/SomaExcInf: violação somada em TODOS os nós; mede o tamanho do problema na rede inteira,
// então uma bateria que resolve uma região conta como melhoria mesmo que o pior nó esteja em outra
public record ResultadoHora(int Passo, double VMax, double VMin, double PSubKw, double PGdKw, double PerdasKw, double PBatKw,
                            double ExcessoSup, double ExcessoInf, double SomaExcSup, double SomaExcInf);

public record ResultadoDia(double Fator, double KwGd, double VMax, string NoVMax, int PassoVMax,
                           double VMin, string NoVMin, int PassoVMin,
                           Dictionary<string, double> VMaxBarra, Dictionary<string, double> VMinBarra,
                           List<ResultadoHora> Horas)
{
    public IReadOnlyList<Bateria> Baterias { get; init; } = [];

    public double ExcessoSup => Horas.Max(h => h.ExcessoSup);
    public double ExcessoInf => Horas.Max(h => h.ExcessoInf);
    public bool Violou => ExcessoSup > 0;          // sobretensão (critério da varredura de GD)
    public bool TemSubtensao => ExcessoInf > 0;
    public double CustoBaterias => Baterias.Sum(b => b.Modelo.Custo);

    // kWh = kW de cada passo x a duração dele
    public double EnergiaSubKwh => Horas.Sum(h => h.PSubKw) * Config.PassoH;
    public double EnergiaGdKwh => Horas.Sum(h => h.PGdKw) * Config.PassoH;
    public double PerdasKwh => Horas.Sum(h => h.PerdasKw) * Config.PassoH;
    public double PerdasPct => 100 * PerdasKwh / (EnergiaSubKwh + EnergiaGdKwh);
    public double PSubMinKw => Horas.Min(h => h.PSubKw);
}

// Teste da solução em outros dias (passos de 1 minuto, veja Program.TestarDias). Minuto: 1 a 1440, o fim do passo
// (o minuto 708 é 11:48). FatorNuvem: média do céu visto pelas usinas (cada uma com o seu atraso, veja PerfilSol).
// MinutosSobre/MinutosSub: minutos do dia com algum nó fora dos limites. MaiorVariacaoPct: maior variação da
// tensão de um nó entre dois minutos seguidos (% da nominal), no nó NoMaiorVariacao; MinutosVariacaoRapida:
// minutos com alguma variação acima de 3 % (MT) ou 5 % (BT), os limites de variação rápida de tensão da IEEE
// 1547-2018. OperacoesTap: mudanças de tap dos Reguladores (RegControl) no dia.
// Medida do PRODIST (Módulo 8): a tensão em regime é lida em médias de 10 minutos, então um pico de 1 ou 2 minutos
// pesa pouco. Intervalos10Fora: dos 144 intervalos de 10 min do dia, quantos têm algum nó com a média fora dos limites;
// PiorNo10Pct: no nó com mais intervalos fora (NoPior10), a % deles, a mesma conta do DRP/DRC (que o PRODIST faz em
// 1008 leituras, uma semana; aqui num dia, e sem separar precária de crítica).
public record MinutoNuvem(int Minuto, double FatorNuvem, double VMax, double VMin, double PSubKw, double PGdKw, double PBatKw,
                          int OperacoesTap);

public record ResultadoNuvem(string Nome, double VMax, int MinutoVMax, double VMin, int MinutoVMin, int MinutosSobre, int MinutosSub,
                             double MaiorVariacaoPct, int MinutoMaiorVariacao, string NoMaiorVariacao, int MinutosVariacaoRapida,
                             int Reguladores, int OperacoesTap, int Intervalos10Fora, double PiorNo10Pct, string NoPior10,
                             List<MinutoNuvem> Minutos)
{
    public static string Hora(int minuto) => $"{minuto / 60:00}:{minuto % 60:00}";
}

// Um dia do teste: o céu (Sol) e, para a carga de outro dia típico, o master .dss dele (Dss) ou um multiplicador de
// toda a carga (MultCarga, quando a rede não tem o outro dia típico)
public record DiaTeste(string Nome, PerfilSol Sol, string? Dss = null, double MultCarga = 1);

// Perfil de tensão por distância numa hora fixa: um ponto por nó (barra + fase)
// e um trecho por fase de cada linha/transformador.
public record PontoPerfil(string Barra, int Fase, double DistKm, double Pu);
public record TrechoPerfil(int Fase, double X1, double Y1, double X2, double Y2);
public record Perfil(string Nome, int Passo, List<PontoPerfil> Pontos, List<TrechoPerfil> Trechos);

// ---------- Baterias ----------

// KVA: potência aparente do inversor (0 = igual ao kW). Acima do kW sobra capacidade para reativo
// mesmo com a bateria em potência ativa máxima. Fases: 3 (BESS trifásico, nas barras trifásicas) ou 1
// (monofásica, fase-neutro, nas barras de BT com 1 ou 2 fases; veja Config.BateriasMonofasicas).
public record ModeloBateria(string Id, double KW, double KWh, double Custo, double KVA = 0, int Fases = 3)
{
    public double KvaInversor => KVA > 0 ? KVA : KW;
    public bool Monofasica => Fases == 1;

    public override string ToString() => $"{Id} ({KW:F0} kW / {KWh:F0} kWh{(Monofasica ? ", monofásica" : "")})";
}

public record Bateria(string Barra, ModeloBateria Modelo);

// Janelas de operação das baterias, iguais para todas, em passos do dia típico (Config.ResolucaoMin). Carga e
// descarga têm passos PRIORITÁRIOS (onde está o problema) e passos EXTRAS (só recebem o que sobrar de energia):
// - carga prioritária: passos de sobretensão; extra: demais passos de sol;
// - descarga prioritária: passos de subtensão; extra: demais passos sem GD. Descarregar só nos passos
//   exatos de subtensão não basta: a descarga mexe nos taps dos reguladores e a subtensão "pula" de passo.
// Sem sol para a carga extra (caso real: a GD da BDGD não entra no PGdKw), a carga extra é nas horas de menor
// demanda da subestação. Sem ela, uma única hora de sobretensão era toda a carga do dia, e a bateria não tinha
// energia para a subtensão da noite (Copel 861080011: carga só às 13h, descarga às 9h e das 17h às 20h).
public record Despacho(int[] PassosCarga, int[] PassosCargaExtra, int[] PassosDescarga, int[] PassosDescargaExtra)
{
    const double HorasDeVale = 6;

    public static Despacho APartirDe(ResultadoDia r)
    {
        var carga = r.Horas.Where(h => h.ExcessoSup > 0).Select(h => h.Passo).ToArray();
        var descarga = r.Horas.Where(h => h.ExcessoInf > 0 && !carga.Contains(h.Passo))
                              .Select(h => h.Passo).ToArray();
        var cargaExtra = r.Horas.Where(h => h.PGdKw >= 1e-3 && !carga.Contains(h.Passo) && !descarga.Contains(h.Passo))
                                .Select(h => h.Passo).ToArray();
        if (cargaExtra.Length == 0)
        {
            // A bateria precisa carregar em algum momento: nos passos sem subtensão (ou com a menor, se ela
            // ocorre o dia todo) e, entre esses, nos de menor demanda
            cargaExtra = r.Horas.Where(h => !carga.Contains(h.Passo))
                                .OrderBy(h => h.SomaExcInf).ThenBy(h => h.PSubKw).Take((int)(HorasDeVale / Config.PassoH))
                                .Select(h => h.Passo).Order().ToArray();
            descarga = descarga.Except(cargaExtra).ToArray();
        }
        var descargaExtra = r.Horas.Where(h => h.PGdKw < 1e-3 && !carga.Contains(h.Passo) && !descarga.Contains(h.Passo)
                                               && !cargaExtra.Contains(h.Passo))
                                   .Select(h => h.Passo).ToArray();
        return new Despacho(carga, cargaExtra, descarga, descargaExtra);
    }

    // Passos como faixas de horário, para o console: [73, 74, 75, 76, 80] (15 min) -> "18:15 a 19:00, 20:00"
    public static string Faixas(IEnumerable<int> passos)
    {
        var faixas = new List<string>();
        int[] ordem = passos.Order().ToArray();
        for (int i = 0; i < ordem.Length; i++)
        {
            int inicio = ordem[i];
            while (i + 1 < ordem.Length && ordem[i + 1] == ordem[i] + 1) i++;
            faixas.Add(ordem[i] == inicio ? Config.Relogio(inicio) : $"{Config.Relogio(inicio)} a {Config.Relogio(ordem[i])}");
        }
        return string.Join(", ", faixas);
    }

    // Distribui energia (kWh) por igual nos passos prioritários, até a potência nominal,
    // e o que sobrar por igual nos passos extras. Devolve a energia que não coube.
    static double Distribuir(double[] mult, double energiaKwh, double kw, int[] prioritarios, int[] extras, int sinal)
    {
        double kwhPorPasso = kw * Config.PassoH;
        foreach (var passos in new[] { prioritarios, extras })
        {
            if (passos.Length == 0 || energiaKwh <= 0) continue;
            double p = Math.Min(1, energiaKwh / (passos.Length * kwhPorPasso));
            foreach (int k in passos) mult[k - 1] = sinal * p;
            energiaKwh -= p * passos.Length * kwhPorPasso;
        }
        return energiaKwh;
    }

    // Curva "follow" do Storage (fração de kWrated por passo; negativo = carga) e SOC inicial (%).
    // A energia carregada é toda devolvida na descarga, e o SOC inicial é escolhido para o ciclo
    // fechar no mesmo valor ao fim do dia (a descarga da madrugada usa a carga do "dia anterior").
    public (double[] Mult, double SocInicialPct) Curva(ModeloBateria m)
    {
        double reserva = Config.ReservaPct / 100, ef = Config.EficienciaPct / 100;
        var mult = new double[Config.Passos];

        // Energia que pode entrar pela rede até encher (0,999: folga para o OpenDSS não bater no
        // SOC máximo e cortar a carga antes da hora)
        double capacidadeRede = 0.999 * (1 - reserva) * m.KWh / ef;
        double naoCoube = Distribuir(mult, capacidadeRede, m.KW, PassosCarga, PassosCargaExtra, -1);
        double armazenado = (capacidadeRede - naoCoube) * ef;

        // Toda a energia armazenada volta para a rede (descontada a eficiência de descarga)
        Distribuir(mult, armazenado * ef, m.KW, PassosDescarga, PassosDescargaExtra, +1);

        // SOC inicial = reserva + o que a bateria entrega antes do primeiro passo de carga
        int primeiraCarga = Enumerable.Range(1, mult.Length).First(k => mult[k - 1] < 0);
        double antesDaCarga = Enumerable.Range(1, primeiraCarga - 1).Sum(k => Math.Max(0, mult[k - 1])) * m.KW * Config.PassoH / ef;
        double soc0 = 100 * (reserva * m.KWh + antesDaCarga) / m.KWh;
        return (mult, soc0);
    }

    // Energia armazenada (kWh) ao fim de cada passo, seguindo a Curva: a carga entra com a eficiência de carga e a
    // descarga sai dividida pela de descarga, como no Storage do OpenDSS
    public double[] EnergiaArmazenada(ModeloBateria m)
    {
        var (mult, soc0) = Curva(m);
        double ef = Config.EficienciaPct / 100, e = soc0 / 100 * m.KWh;
        var energia = new double[mult.Length];
        for (int k = 0; k < mult.Length; k++)
        {
            double kwh = mult[k] * m.KW * Config.PassoH;
            e -= kwh > 0 ? kwh / ef : kwh * ef;
            energia[k] = e;
        }
        return energia;
    }
}
