namespace ProjetoDSS;

// PBatKw: potência somada das baterias (positivo = descarregando, negativo = carregando)
public record ResultadoHora(int Hora, double VMax, double VMin, double PSubKw, double PGdKw, double PerdasKw, double PBatKw);

public record ResultadoDia(double Fator, double KwGd, double VMax, string NoVMax, int HoraVMax,
                           double VMin, string NoVMin, int HoraVMin,
                           Dictionary<string, double> VMaxBarra, Dictionary<string, double> VMinBarra,
                           List<ResultadoHora> Horas)
{
    public IReadOnlyList<Bateria> Baterias { get; init; } = [];

    public bool Violou => VMax > Config.LimiteSuperiorPu;
    public double CustoBaterias => Baterias.Sum(b => b.Modelo.Custo);

    // Passo de 1 h: kW somados hora a hora = kWh
    public double EnergiaSubKwh => Horas.Sum(h => h.PSubKw);
    public double EnergiaGdKwh => Horas.Sum(h => h.PGdKw);
    public double PerdasKwh => Horas.Sum(h => h.PerdasKw);
    public double PerdasPct => 100 * PerdasKwh / (EnergiaSubKwh + EnergiaGdKwh);
    public double PSubMinKw => Horas.Min(h => h.PSubKw);
}

// Perfil de tensão por distância numa hora fixa: um ponto por nó (barra + fase)
// e um trecho por fase de cada linha/transformador.
public record PontoPerfil(string Barra, int Fase, double DistKm, double Pu);
public record TrechoPerfil(int Fase, double X1, double Y1, double X2, double Y2);
public record Perfil(string Nome, int Hora, List<PontoPerfil> Pontos, List<TrechoPerfil> Trechos);

// ---------- Baterias ----------

public record ModeloBateria(string Id, double KW, double KWh, double Custo)
{
    public override string ToString() => $"{Id} ({KW:F0} kW / {KWh:F0} kWh)";
}

public record Bateria(string Barra, ModeloBateria Modelo);

// Janelas de operação das baterias, iguais para todas: carrega nas horas de sobretensão
// e devolve a energia nas horas de subtensão (ou, se não houver, nas horas sem GD).
public record Despacho(int[] HorasCarga, int[] HorasDescarga)
{
    public static Despacho APartirDe(ResultadoDia r)
    {
        var carga = r.Horas.Where(h => h.VMax > Config.LimiteSuperiorPu).Select(h => h.Hora).ToArray();
        var descarga = r.Horas.Where(h => h.VMin < Config.LimiteInferiorPu && !carga.Contains(h.Hora)).Select(h => h.Hora).ToArray();
        if (descarga.Length == 0)
            descarga = r.Horas.Where(h => h.PGdKw < 1e-3).Select(h => h.Hora).ToArray();
        return new Despacho(carga, descarga);
    }

    // Curva "follow" do Storage (fração de kWrated por hora; negativo = carga) e SOC inicial (%).
    // A energia carregada é toda devolvida na descarga, e o SOC inicial é escolhido para o ciclo
    // fechar no mesmo valor ao fim do dia (a descarga da madrugada usa a carga do "dia anterior").
    public (double[] Mult, double SocInicialPct) Curva(ModeloBateria m)
    {
        double reserva = Config.ReservaPct / 100, ef = Config.EficienciaPct / 100;
        double util = (1 - reserva) * m.KWh;
        int nC = HorasCarga.Length, nD = HorasDescarga.Length;

        // 0,999: folga para o OpenDSS não bater no SOC máximo e cortar a carga na última hora
        double c = Math.Min(1, util / (ef * nC * m.KW)) * 0.999;
        double armazenado = c * m.KW * nC * ef;
        double d = nD > 0 ? armazenado * ef / (nD * m.KW) : 0;

        var mult = new double[24];
        foreach (int h in HorasCarga) mult[h - 1] = -c;
        foreach (int h in HorasDescarga) mult[h - 1] = d;

        int nAntes = HorasDescarga.Count(h => h < HorasCarga.Min());
        double soc0 = 100 * (reserva * m.KWh + (nD > 0 ? armazenado * nAntes / nD : 0)) / m.KWh;
        return (mult, soc0);
    }
}
