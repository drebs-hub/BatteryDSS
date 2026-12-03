namespace ProjetoDSS;

// Sol do dia num ponto de referência: o índice de céu claro (de 0 a 1), segundo a segundo, que multiplica a geração
// solar. Cada usina vê o mesmo céu com um atraso (Fator): a nuvem chega a ela depois, conforme a distância na direção
// em que as nuvens andam (veja Simulador.AtrasosSolares). A série começa MargemSeg antes da meia-noite, para as usinas
// que a nuvem alcança por último terem céu "de antes" para ver.
public sealed class PerfilSol(string descricao, double[] porSegundo)
{
    public const int MargemSeg = 3 * 3600;

    public string Descricao { get; } = descricao;

    // minuto: 0 a 1439 (o passo da simulação); atrasoSeg: quanto depois da referência a usina vê o céu
    public double Fator(int minuto, double atrasoSeg)
    {
        int t = MargemSeg + 60 * minuto - (int)Math.Round(atrasoSeg);
        return porSegundo[Math.Clamp(t, 0, porSegundo.Length - 1)];
    }

    public bool Variavel => porSegundo.Distinct().Skip(1).Any();
}

// Os céus do teste da solução em outros dias (Program.TestarDias).
//
// Parcialmente nublado (sintético): num dia assim, a geração de um sistema fotovoltaico salta entre o céu claro e a
// sombra de uma nuvem em segundos (de 100 % para 20-30 % e de volta), e cada passagem dura poucos minutos (Reno et al.,
// Sandia, IEEE PVSC 2016; Alam, Muttaqi e Sutanto, IEEE Trans. Energy Conversion 2014; Lave e Kleissl). O perfil
// alterna trechos de céu claro e de nuvem com durações sorteadas (exponenciais) e, em cada nuvem, uma transmitância
// sorteada entre 15 % e 65 %, com oscilação a cada minuto. As nuvens andam com o vento (--nuvem-vento, --nuvem-rumo):
// as usinas espalhadas pelo alimentador são cobertas uma depois da outra, e a soma da GD varia menos que cada usina,
// como num alimentador real. Limite do modelo: a nuvem é "congelada" e sem largura (duas usinas lado a lado na direção
// perpendicular ao vento veem o mesmo céu ao mesmo tempo), então a suavização fica a menor possível para a distância.
public static class Nuvens
{
    public const int Minutos = 24 * 60;

    const double MediaCeuClaroMin = 8, MediaNuvemMin = 5;
    const double TransmitanciaMin = 0.15, TransmitanciaMax = 0.65, OscilacaoNaNuvem = 0.10;
    const int Segundos = PerfilSol.MargemSeg + 24 * 3600 + 60;

    public static PerfilSol Perfil(int semente)
    {
        var rnd = new Random(semente);
        var fator = new double[Segundos];
        bool nuvem = false;
        for (int s = 0; s < Segundos; nuvem = !nuvem)
        {
            double media = 60 * (nuvem ? MediaNuvemMin : MediaCeuClaroMin);
            int duracao = Math.Max(60, (int)Math.Round(-media * Math.Log(1 - rnd.NextDouble())));
            double transmitancia = TransmitanciaMin + (TransmitanciaMax - TransmitanciaMin) * rnd.NextDouble();
            double oscilacao = 0;
            for (int i = 0; i < duracao && s < Segundos; i++, s++)
            {
                if (i % 60 == 0) oscilacao = OscilacaoNaNuvem * (2 * rnd.NextDouble() - 1);
                fator[s] = nuvem ? Math.Clamp(transmitancia + oscilacao, 0.05, 1) : 1;
            }
        }
        return new PerfilSol($"parcialmente nublado (sintético, --semente-nuvem {semente})", fator);
    }

    public static PerfilSol CeuClaro() => new("céu claro", Enumerable.Repeat(1.0, Segundos).ToArray());

    // Dia encoberto: a geração fica numa fração do céu claro o dia todo, sem passagens de nuvem
    public static PerfilSol Nublado(double transmitancia) =>
        new($"nublado (geração a {100 * transmitancia:F0} % do céu claro)", Enumerable.Repeat(transmitancia, Segundos).ToArray());

    // Perfil medido (--nuvem-arquivo): o índice de céu claro (irradiância medida / de céu claro, de 0 a 1), um
    // valor por linha (numa linha com ';' ou ',' entre colunas, o último); linhas que não são número, como o
    // cabeçalho, são puladas. 1440 valores (1 por minuto) ou um divisor disso, como 288 (5 min) ou 96 (15 min):
    // cada valor vale pelos minutos do seu intervalo. Antes da meia-noite (a margem do atraso), vale o primeiro.
    public static PerfilSol Ler(string arquivo)
    {
        var valores = new List<double>();
        foreach (var linha in File.ReadLines(arquivo))
        {
            string ultimo = linha.Split(';', '\t').Last().Trim();
            if (!linha.Contains(';') && !linha.Contains('\t')) ultimo = ultimo.Split(',').Last().Trim();
            if (double.TryParse(ultimo.Replace(',', '.'), System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out double v))
                valores.Add(v);
        }
        if (valores.Count == 0 || Minutos % valores.Count != 0)
            throw new ArgumentException($"{arquivo}: {valores.Count} valores; são necessários 1440 (1 por minuto) ou um divisor, como 288 ou 96.");
        if (valores.Any(v => v is < 0 or > 1.5))
            throw new ArgumentException($"{arquivo}: os valores são o índice de céu claro (0 a 1), não a irradiância em W/m².");
        int passo = 60 * Minutos / valores.Count;
        var fator = Enumerable.Range(0, Segundos)
                              .Select(s => valores[Math.Clamp((s - PerfilSol.MargemSeg) / passo, 0, valores.Count - 1)]).ToArray();
        return new PerfilSol($"parcialmente nublado (medido, {Path.GetFileName(arquivo)})", fator);
    }

    // Resumo nas horas de sol (6h às 18h), no ponto de referência: passagens de nuvem, tempo sob nuvem e maior
    // salto em 1 minuto
    public static string Descrever(PerfilSol sol)
    {
        int inicio = 6 * 60, fim = 18 * 60;
        double F(int m) => sol.Fator(m, 0);
        int passagens = Enumerable.Range(inicio, fim - inicio).Count(m => F(m) < 1 && F(m - 1) >= 1);
        int sombra = Enumerable.Range(inicio, fim - inicio).Count(m => F(m) < 1);
        double maiorSalto = Enumerable.Range(inicio, fim - inicio).Max(m => Math.Abs(F(m) - F(m - 1)));
        return $"{passagens} passagens de nuvem entre 6h e 18h ({100.0 * sombra / (fim - inicio):F0} % do tempo sob nuvem); " +
               $"maior salto num ponto em 1 minuto: {100 * maiorSalto:F0} % da potência de céu claro";
    }
}
