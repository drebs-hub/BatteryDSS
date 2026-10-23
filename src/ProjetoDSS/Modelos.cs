namespace ProjetoDSS;

// PBatKw: potência somada das baterias (positivo = descarregando, negativo = carregando)
// ExcessoSup/ExcessoInf: pior violação da hora em pu (> 0 = há sobretensão/subtensão), no pior nó
// SomaExcSup/SomaExcInf: violação somada em TODOS os nós; mede o tamanho do problema na rede inteira,
// então uma bateria que resolve uma região conta como melhoria mesmo que o pior nó esteja em outra
public record ResultadoHora(int Hora, double VMax, double VMin, double PSubKw, double PGdKw, double PerdasKw, double PBatKw,
                            double ExcessoSup, double ExcessoInf, double SomaExcSup, double SomaExcInf);

public record ResultadoDia(double Fator, double KwGd, double VMax, string NoVMax, int HoraVMax,
                           double VMin, string NoVMin, int HoraVMin,
                           Dictionary<string, double> VMaxBarra, Dictionary<string, double> VMinBarra,
                           List<ResultadoHora> Horas)
{
    public IReadOnlyList<Bateria> Baterias { get; init; } = [];

    public double ExcessoSup => Horas.Max(h => h.ExcessoSup);
    public double ExcessoInf => Horas.Max(h => h.ExcessoInf);
    public bool Violou => ExcessoSup > 0;          // sobretensão (critério da varredura de GD)
    public bool TemSubtensao => ExcessoInf > 0;
    public double CustoBaterias => Baterias.Sum(b => b.Modelo.Custo);

    // Passo de 1 h: kW somados hora a hora = kWh
    public double EnergiaSubKwh => Horas.Sum(h => h.PSubKw);
    public double EnergiaGdKwh => Horas.Sum(h => h.PGdKw);
    public double PerdasKwh => Horas.Sum(h => h.PerdasKw);
    public double PerdasPct => 100 * PerdasKwh / (EnergiaSubKwh + EnergiaGdKwh);
    public double PSubMinKw => Horas.Min(h => h.PSubKw);
}

// Teste com nuvens (passos de 1 minuto, veja Nuvens). Minuto: 1 a 1440, o fim do passo (o minuto 708 é 11:48).
// MinutosSobre/MinutosSub: minutos do dia com algum nó fora dos limites. MaiorVariacaoPct: maior variação da
// tensão de um nó entre dois minutos seguidos (% da nominal), no nó NoMaiorVariacao; MinutosVariacaoRapida:
// minutos com alguma variação acima de 3 % (MT) ou 5 % (BT), os limites de variação rápida de tensão da IEEE
// 1547-2018. OperacoesTap: mudanças de tap dos Reguladores (RegControl) no dia.
public record MinutoNuvem(int Minuto, double FatorNuvem, double VMax, double VMin, double PSubKw, double PGdKw, double PBatKw,
                          int OperacoesTap);

public record ResultadoNuvem(string Nome, double VMax, int MinutoVMax, double VMin, int MinutoVMin, int MinutosSobre, int MinutosSub,
                             double MaiorVariacaoPct, int MinutoMaiorVariacao, string NoMaiorVariacao, int MinutosVariacaoRapida,
                             int Reguladores, int OperacoesTap, List<MinutoNuvem> Minutos)
{
    public static string Hora(int minuto) => $"{minuto / 60:00}:{minuto % 60:00}";
}

// Perfil de tensão por distância numa hora fixa: um ponto por nó (barra + fase)
// e um trecho por fase de cada linha/transformador.
public record PontoPerfil(string Barra, int Fase, double DistKm, double Pu);
public record TrechoPerfil(int Fase, double X1, double Y1, double X2, double Y2);
public record Perfil(string Nome, int Hora, List<PontoPerfil> Pontos, List<TrechoPerfil> Trechos);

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

// Janelas de operação das baterias, iguais para todas. Carga e descarga têm horas PRIORITÁRIAS
// (onde está o problema) e horas EXTRAS (só recebem o que sobrar de energia):
// - carga prioritária: horas de sobretensão; extra: demais horas de sol;
// - descarga prioritária: horas de subtensão; extra: demais horas sem GD. Descarregar só nas horas
//   exatas de subtensão não basta: a descarga mexe nos taps dos reguladores e a subtensão "pula" de hora.
// Sem sobretensão nem GD (caso real só com subtensão), a carga é nas horas de menor demanda da subestação.
public record Despacho(int[] HorasCarga, int[] HorasCargaExtra, int[] HorasDescarga, int[] HorasDescargaExtra)
{
    const int HorasDeVale = 6;

    public static Despacho APartirDe(ResultadoDia r)
    {
        var carga = r.Horas.Where(h => h.ExcessoSup > 0).Select(h => h.Hora).ToArray();
        var descarga = r.Horas.Where(h => h.ExcessoInf > 0 && !carga.Contains(h.Hora))
                              .Select(h => h.Hora).ToArray();
        var cargaExtra = r.Horas.Where(h => h.PGdKw >= 1e-3 && !carga.Contains(h.Hora) && !descarga.Contains(h.Hora))
                                .Select(h => h.Hora).ToArray();
        if (carga.Length == 0 && cargaExtra.Length == 0)
        {
            // A bateria precisa carregar em algum momento: nas horas sem subtensão (ou com a menor, se ela
            // ocorre o dia todo) e, entre essas, nas de menor demanda
            cargaExtra = r.Horas.OrderBy(h => h.SomaExcInf).ThenBy(h => h.PSubKw).Take(HorasDeVale)
                                .Select(h => h.Hora).Order().ToArray();
            descarga = descarga.Except(cargaExtra).ToArray();
        }
        var descargaExtra = r.Horas.Where(h => h.PGdKw < 1e-3 && !carga.Contains(h.Hora) && !descarga.Contains(h.Hora)
                                               && !cargaExtra.Contains(h.Hora))
                                   .Select(h => h.Hora).ToArray();
        return new Despacho(carga, cargaExtra, descarga, descargaExtra);
    }

    // Distribui energia (kWh) por igual nas horas prioritárias, até a potência nominal,
    // e o que sobrar por igual nas horas extras. Devolve a energia que não coube.
    static double Distribuir(double[] mult, double energiaKwh, double kw, int[] prioritarias, int[] extras, int sinal)
    {
        foreach (var horas in new[] { prioritarias, extras })
        {
            if (horas.Length == 0 || energiaKwh <= 0) continue;
            double p = Math.Min(1, energiaKwh / (horas.Length * kw));
            foreach (int h in horas) mult[h - 1] = sinal * p;
            energiaKwh -= p * horas.Length * kw;
        }
        return energiaKwh;
    }

    // Curva "follow" do Storage (fração de kWrated por hora; negativo = carga) e SOC inicial (%).
    // A energia carregada é toda devolvida na descarga, e o SOC inicial é escolhido para o ciclo
    // fechar no mesmo valor ao fim do dia (a descarga da madrugada usa a carga do "dia anterior").
    public (double[] Mult, double SocInicialPct) Curva(ModeloBateria m)
    {
        double reserva = Config.ReservaPct / 100, ef = Config.EficienciaPct / 100;
        var mult = new double[24];

        // Energia que pode entrar pela rede até encher (0,999: folga para o OpenDSS não bater no
        // SOC máximo e cortar a carga antes da hora)
        double capacidadeRede = 0.999 * (1 - reserva) * m.KWh / ef;
        double naoCoube = Distribuir(mult, capacidadeRede, m.KW, HorasCarga, HorasCargaExtra, -1);
        double armazenado = (capacidadeRede - naoCoube) * ef;

        // Toda a energia armazenada volta para a rede (descontada a eficiência de descarga)
        Distribuir(mult, armazenado * ef, m.KW, HorasDescarga, HorasDescargaExtra, +1);

        // SOC inicial = reserva + o que a bateria entrega antes da primeira hora de carga
        int primeiraCarga = Enumerable.Range(1, 24).First(h => mult[h - 1] < 0);
        double antesDaCarga = Enumerable.Range(1, primeiraCarga - 1).Sum(h => Math.Max(0, mult[h - 1])) * m.KW / ef;
        double soc0 = 100 * (reserva * m.KWh + antesDaCarga) / m.KWh;
        return (mult, soc0);
    }
}
