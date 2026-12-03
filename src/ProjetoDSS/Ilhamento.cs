using System.Globalization;
using System.Text;

namespace ProjetoDSS;

// BATERIAS NUMA FALTA: quanto tempo cada bateria da solução seguraria sozinha a sua ilha (as barras que ficam ligadas
// a ela quando a proteção a montante abre, veja Simulador.Ilhas) se a falta começasse em cada passo do dia típico.
// - Potência: a carga da ilha (kW e kVA) precisa caber no inversor; quando passa dele, a ilha cai (ou precisa cortar
//   carga), mesmo com energia sobrando.
// - Energia: a armazenada naquele passo pelo despacho de tensão (Despacho.EnergiaArmazenada), até a reserva, entregue
//   com a eficiência de descarga. Sem recarga durante a falta.
// - GD da ilha: fica de fora. Pela NBR 16149 os inversores dos consumidores desligam quando a rede cai e só voltam
//   depois de 20 s a 5 min de tensão normal; com a bateria formando a rede eles voltariam, mas aí a bateria também
//   precisa absorver a sobra do meio-dia (e cheia não consegue). A conta sem GD é a conservadora.
// O que a conta NÃO cobre (veja o README): o inversor precisa ser formador de rede (grid-forming) e, na BT, a 4 fios
// (as cargas são fase-neutro; o modelo liga o BESS em delta); a ilha precisa de um dispositivo que a separe da rede
// em falta, com sincronismo para religar; a corrente de curto do inversor (1 a 1,5 vez a nominal) não queima os
// fusíveis da ilha; e a partida a frio da carga, ao energizar a ilha, pode passar do inversor.
public static class Ilhamento
{
    static readonly CultureInfo br = CultureInfo.GetCultureInfo("pt-BR");

    public static void Avaliar(Simulador sim, OtimizadorBaterias.Solucao final)
    {
        if (final.Baterias.Count == 0 || sim.Despacho is not Despacho despacho) return;
        Console.WriteLine("\n===== BATERIAS NUMA FALTA (ilhamento intencional) =====");
        var relogio = System.Diagnostics.Stopwatch.StartNew();
        var grupos = final.Baterias.GroupBy(b => b.Barra).ToList();
        var ilhas = sim.Ilhas(grupos.Select(g => g.Key).ToList());
        int n = Config.Passos;
        double reserva = Config.ReservaPct / 100;

        var csv = new StringBuilder("Hora");
        var colunas = new List<double[]>();
        foreach (var (g, ilha) in grupos.Zip(ilhas))
        {
            double kw = g.Sum(b => b.Modelo.KW), kva = g.Sum(b => b.Modelo.KvaInversor), kwh = g.Sum(b => b.Modelo.KWh);
            var util = new double[n];   // kWh acima da reserva ao fim de cada passo
            foreach (var b in g)
            {
                var e = despacho.EnergiaArmazenada(b.Modelo);
                for (int k = 0; k < n; k++) util[k] += Math.Max(0, e[k] - reserva * b.Modelo.KWh);
            }
            var s = Enumerable.Range(0, n).Select(k => Math.Sqrt(ilha.CargaKw[k] * ilha.CargaKw[k] + ilha.CargaKvar[k] * ilha.CargaKvar[k])).ToArray();
            bool Cabe(int k) => ilha.CargaKw[k] <= kw && s[k] <= kva;
            var autonomia = Enumerable.Range(0, n).Select(k => Cabe(k) ? Autonomia(k, util[k], ilha.CargaKw, Cabe) : 0).ToArray();

            int pico = Array.IndexOf(s, s.Max());
            int cabe = Enumerable.Range(0, n).Count(Cabe);
            string tipo = g.All(b => b.Modelo.Monofasica) ? "monofásica, BT"
                        : Config.KvBaseLL.GetValueOrDefault(g.Key) < 1.0 ? "BT" : "MT";
            string onde = ilha.Subestacao ? "o alimentador até a subestação (não há chave entre a bateria e ela)"
                        : tipo.Contains("BT") ? "o circuito de BT do trafo" : "o trecho entre chaves";
            Console.WriteLine($"Barra {g.Key} ({string.Join(" + ", g.Select(b => b.Modelo.Id))}: {kw:F0} kW / {kwh:F0} kWh, {tipo})");
            Console.WriteLine($"  Ilha: {onde}, {ilha.Barras} barras e {ilha.Cargas} cargas; carga média {ilha.CargaKw.Average():F1} kW, " +
                              $"pico {s[pico]:F1} kVA às {Config.Relogio(pico + 1)} (inversor de {kva:F0} kVA)" +
                              (ilha.GdKw.Max() > 0.1 ? $"; GD da ilha até {ilha.GdKw.Max():F1} kW (fora da conta)" : ""));
            if (cabe == 0)
            {
                Console.WriteLine("  A carga da ilha passa do inversor o dia todo: a bateria sozinha não a sustenta (precisaria cortar carga).");
            }
            else
            {
                var validas = Enumerable.Range(0, n).Where(Cabe).ToList();
                int pior = validas.MinBy(k => autonomia[k]), melhor = validas.MaxBy(k => autonomia[k]);
                var ordenadas = validas.Select(k => autonomia[k]).Order().ToList();
                Console.WriteLine($"  A carga cabe no inversor em {Pct(cabe, n)} do dia. Falta começando nesses horários, até a reserva de " +
                                  $"{Config.ReservaPct:F0} %: autonomia de {Duracao(autonomia[pior])} (às {Config.Relogio(pior + 1)}) a " +
                                  $"{Duracao(autonomia[melhor])} (às {Config.Relogio(melhor + 1)}), mediana {Duracao(ordenadas[ordenadas.Count / 2])}");
                double reservaKwh = reserva * kwh * Config.EficienciaPct / 100;
                Console.WriteLine($"  Usar a reserva numa emergência ({reservaKwh:F0} kWh entregues) daria mais {Duracao(reservaKwh / ilha.CargaKw.Max())} " +
                                  "na carga de pico da ilha.");
            }

            csv.Append($";Carga da ilha {g.Key} (kW);Carga da ilha {g.Key} (kVA);GD da ilha {g.Key} (kW);" +
                       $"Energia acima da reserva {g.Key} (kWh);Autonomia {g.Key} (h)");
            colunas.AddRange([ilha.CargaKw, s, ilha.GdKw, util, autonomia]);
        }
        csv.AppendLine();
        for (int k = 0; k < n; k++)
            csv.AppendLine(string.Join(";", [Config.Relogio(k + 1), .. colunas.Select(c => c[k].ToString("F2", br))]));
        File.WriteAllText(Path.Combine(Config.PastaSaida, "ilhamento.csv"), csv.ToString(), new UTF8Encoding(true));
        Console.WriteLine("Requisitos fora da conta: inversor formador de rede (a 4 fios na BT), chave que isole a ilha e a ressincronize, " +
                          "proteção própria da ilha (o inversor não queima fusível) e acordo com a distribuidora (ilhamento intencional).");
        Console.WriteLine($"Ilhamento em {relogio.Elapsed.TotalSeconds:F0} s; passo a passo em ilhamento.csv");
    }

    // Horas que a bateria sustenta a ilha com a falta começando ao fim do passo 'inicio' (0 a Passos - 1) e 'energia'
    // kWh acima da reserva: segue a carga dos passos seguintes (dando a volta no dia) até a energia acabar ou a carga
    // passar do inversor. 24 h = o dia inteiro.
    static double Autonomia(int inicio, double energia, double[] cargaKw, Func<int, bool> cabe)
    {
        int n = cargaKw.Length;
        double dt = Config.PassoH, entregue = energia * Config.EficienciaPct / 100, horas = 0;
        for (int j = 1; j <= n; j++)
        {
            int k = (inicio + j) % n;
            if (!cabe(k)) return horas;
            double precisa = Math.Max(0, cargaKw[k]) * dt;
            if (precisa >= entregue) return horas + entregue / Math.Max(cargaKw[k], 1e-9);
            entregue -= precisa;
            horas += dt;
        }
        return 24;
    }

    static string Duracao(double horas)
    {
        if (horas >= 24) return "24 h ou mais";
        int minutos = (int)Math.Round(60 * horas);
        return minutos >= 60 ? $"{minutos / 60} h {minutos % 60:00} min" : $"{minutos} min";
    }

    static string Pct(int n, int total) => (100.0 * n / total).ToString("F0", br) + " %";
}
