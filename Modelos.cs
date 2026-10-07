namespace ProjetoDSS;

public record ResultadoHora(int Hora, double VMax, double VMin, double PSubKw, double PGdKw, double PerdasKw);

public record ResultadoDia(double Fator, double KwGd, double VMax, string NoVMax, int HoraVMax,
                           double VMin, string NoVMin, int HoraVMin,
                           Dictionary<string, double> VMaxBarra, Dictionary<string, double> VMinBarra,
                           List<ResultadoHora> Horas)
{
    public bool Violou => VMax > Config.LimiteSuperiorPu;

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
