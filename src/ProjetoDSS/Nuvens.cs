namespace ProjetoDSS;

// Perfil sintético de nuvens para testar a solução em passos de 1 minuto: o fator de nuvem (índice de céu
// claro, de 0 a 1) multiplica a geração solar minuto a minuto.
//
// Num dia parcialmente nublado, a geração de um sistema fotovoltaico salta entre o céu claro e a sombra de
// uma nuvem em segundos (de 100 % para 20-30 % e de volta), e cada passagem dura poucos minutos (Reno et al.,
// Sandia, IEEE PVSC 2016; Alam, Muttaqi e Sutanto, IEEE Trans. Energy Conversion 2014; Lave e Kleissl). O
// perfil alterna trechos de céu claro e de nuvem com durações sorteadas (exponenciais) e, em cada nuvem, uma
// transmitância sorteada entre 15 % e 65 %, com oscilação de minuto a minuto. É um caso exigente: a mesma
// nuvem cobre toda a GD ao mesmo tempo (num alimentador real, a distância entre as usinas suaviza a soma).
public static class Nuvens
{
    public const int Minutos = 24 * 60;

    const double MediaCeuClaroMin = 8, MediaNuvemMin = 5;
    const double TransmitanciaMin = 0.15, TransmitanciaMax = 0.65, OscilacaoNaNuvem = 0.10;

    public static double[] Perfil(int semente)
    {
        var rnd = new Random(semente);
        var fator = new double[Minutos];
        bool nuvem = false;
        for (int m = 0; m < Minutos; nuvem = !nuvem)
        {
            double media = nuvem ? MediaNuvemMin : MediaCeuClaroMin;
            int duracao = Math.Max(1, (int)Math.Round(-media * Math.Log(1 - rnd.NextDouble())));
            double transmitancia = TransmitanciaMin + (TransmitanciaMax - TransmitanciaMin) * rnd.NextDouble();
            for (int i = 0; i < duracao && m < Minutos; i++, m++)
                fator[m] = nuvem ? Math.Clamp(transmitancia + OscilacaoNaNuvem * (2 * rnd.NextDouble() - 1), 0.05, 1) : 1;
        }
        return fator;
    }

    public static double[] CeuClaro() => Enumerable.Repeat(1.0, Minutos).ToArray();

    // Perfil medido (--nuvem-arquivo): o índice de céu claro (irradiância medida / de céu claro, de 0 a 1), um
    // valor por linha (numa linha com ';' ou ',' entre colunas, o último); linhas que não são número, como o
    // cabeçalho, são puladas. 1440 valores (1 por minuto) ou um divisor disso, como 288 (5 min) ou 96 (15 min):
    // cada valor vale pelos minutos do seu intervalo.
    public static double[] Ler(string arquivo)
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
        int passo = Minutos / valores.Count;
        return [.. Enumerable.Range(0, Minutos).Select(m => valores[m / passo])];
    }

    // Resumo nas horas de sol (6h às 18h): passagens de nuvem, tempo sob nuvem e maior salto em 1 minuto
    public static string Descrever(double[] fator)
    {
        int inicio = 6 * 60, fim = 18 * 60;
        int passagens = Enumerable.Range(inicio, fim - inicio).Count(m => fator[m] < 1 && fator[m - 1] >= 1);
        int sombra = Enumerable.Range(inicio, fim - inicio).Count(m => fator[m] < 1);
        double maiorSalto = Enumerable.Range(inicio, fim - inicio).Max(m => Math.Abs(fator[m] - fator[m - 1]));
        return $"Perfil de nuvens: {passagens} passagens entre 6h e 18h ({100.0 * sombra / (fim - inicio):F0} % do tempo " +
               $"sob nuvem); maior salto da geração em 1 minuto: {100 * maiorSalto:F0} % da potência de céu claro";
    }
}
