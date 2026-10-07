namespace ProjetoDSS;

public static class Config
{
    public const string CaminhoDss = @"C:\Program Files\OpenDSS\IEEETestCases\34Bus\ieee34Mod1.dss";
    public const string PastaSaida = @"C:\Users\drebs\ProjetoDSS\saida";

    public const double LimiteSuperiorPu = 1.05;   // PRODIST (MT): faixa adequada 0,93 a 1,05 pu
    public const double LimiteInferiorPu = 0.93;

    public const double PassoFator = 0.05;         // varredura grossa: +5% do kW de cada carga por iteração
    public const double FatorMaximo = 20.0;        // trava de segurança do laço
    public const double ToleranciaKw = 5.0;        // precisão da busca binária do ponto de quebra (kW de GD)

    // A fonte do .dss é fixada em pu=1.05, então a subestação já nasce no limite.
    // Essas barras não entram no critério de violação (senão o sistema "quebra" sem GD nenhuma).
    public static readonly string[] BarrasIgnoradas = { "sourcebus", "800" };

    // Curva solar (irradiância normalizada, 24 horas)
    public const string CmdCurvaSolar = "New LoadShape.CurvaSolar npts=24 interval=1 " +
        "mult=(0 0 0 0 0 0.05 0.2 0.45 0.7 0.9 1 1 0.95 0.85 0.65 0.4 0.2 0.05 0 0 0 0 0 0)";
}
