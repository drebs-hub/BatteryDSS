using dss_sharp;

namespace ProjetoDSS;

public class NaoConvergiuException(string mensagem) : Exception(mensagem);

public class Simulador
{
    readonly DSS dss = new();

    // Todo comando com número deve passar por aqui: o Windows em pt-BR formata 14.376 como "14,376",
    // e o OpenDSS lê a vírgula como separador (kV=14 e "376" vai para outro parâmetro).
    public void Cmd(FormattableString comando) =>
        dss.Text.Command = FormattableString.Invariant(comando);

    // Janelas de carga/descarga das baterias (definidas a partir do caso com violação)
    public Despacho? Despacho { get; set; }

    readonly List<string> nomesBaterias = new();

    // Recompila o circuito do zero, cria um PV por carga com Pmpp = fator x kW da carga e as baterias.
    // Recompilar a cada iteração garante que taps de regulador etc. não "herdem" o estado anterior.
    public double MontarCircuito(double fator, IReadOnlyList<Bateria>? baterias = null)
    {
        dss.Text.Command = $"Compile \"{Config.CaminhoDss}\"";
        AdicionarMedidor();
        nomesBaterias.Clear();
        if (baterias is { Count: > 0 }) AdicionarBaterias(baterias);
        if (fator <= 0) return 0;

        dss.Text.Command = Config.CmdCurvaSolar;

        var circ = dss.ActiveCircuit;
        var cargas = circ.Loads;
        var lista = new List<(string nome, string bus, int fases, double kv, double kw)>();

        for (int i = cargas.First; i != 0; i = cargas.Next)
            lista.Add((cargas.Name, circ.ActiveCktElement.BusNames[0],
                       circ.ActiveCktElement.NumPhases, cargas.kV, cargas.kW));

        double totalKw = 0;
        foreach (var gd in lista)
        {
            double pmpp = gd.kw * fator;
            double kva = pmpp * 1.1;
            totalKw += pmpp;
            Cmd($"New PVSystem.GD_{gd.nome} phases={gd.fases} bus1={gd.bus} kV={gd.kv} kVA={kva:F2} Pmpp={pmpp:F2} irradiance=1 daily=CurvaSolar");
        }
        return totalKw;
    }

    // Storage trifásico em modo "follow": segue a curva do Despacho (negativo = carrega, positivo = descarrega)
    void AdicionarBaterias(IReadOnlyList<Bateria> baterias)
    {
        if (Despacho is null) throw new InvalidOperationException("Defina Simulador.Despacho antes de simular baterias.");
        var circ = dss.ActiveCircuit;
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        var socInicial = new Dictionary<string, double>();
        foreach (var modelo in baterias.Select(b => b.Modelo).Distinct())
        {
            var (mult, soc0) = Despacho.Curva(modelo);
            socInicial[modelo.Id] = soc0;
            string pontos = string.Join(" ", mult.Select(m => m.ToString("F5", inv)));
            Cmd($"New LoadShape.Despacho_{modelo.Id} npts=24 interval=1 mult=({pontos})");
        }

        for (int i = 0; i < baterias.Count; i++)
        {
            var (barra, m) = baterias[i];
            circ.SetActiveBus(barra);
            double kvLL = circ.ActiveBus.kVBase * Math.Sqrt(3);
            string nome = $"BAT{i + 1}_{barra}";
            Cmd($"New Storage.{nome} phases=3 bus1={barra} kV={kvLL:F3} kWrated={m.KW} kWhrated={m.KWh} kva={m.KW} %reserve={Config.ReservaPct} %stored={socInicial[m.Id]:F3} %EffCharge={Config.EficienciaPct} %EffDischarge={Config.EficienciaPct} %IdlingkW=0 dispmode=follow daily=Despacho_{m.Id}");
            nomesBaterias.Add(nome);
        }
    }

    // Barras onde dá para instalar um BESS trifásico: têm as 3 fases e não são a referência da fonte
    public List<string> BarrasCandidatas()
    {
        MontarCircuito(0);
        var circ = dss.ActiveCircuit;
        var candidatas = new List<string>();
        foreach (string barra in circ.AllBusNames)
        {
            if (Config.BarrasIgnoradas.Contains(NomeBarra(barra))) continue;
            circ.SetActiveBus(barra);
            var nos = circ.ActiveBus.Nodes;
            if (nos.Contains(1) && nos.Contains(2) && nos.Contains(3) && circ.ActiveBus.kVBase > 0)
                candidatas.Add(NomeBarra(barra));
        }
        return candidatas;
    }

    // EnergyMeter no primeiro elemento ligado à fonte: sem ele o OpenDSS não calcula
    // a distância de cada barra até a subestação (usada no gráfico de perfil).
    void AdicionarMedidor()
    {
        var circ = dss.ActiveCircuit;
        _ = circ.Vsources.First;   // ativa a fonte como elemento corrente
        string barraFonte = NomeBarra(circ.ActiveCktElement.BusNames[0]);

        var pd = circ.PDElements;
        for (int i = pd.First; i != 0; i = pd.Next)
        {
            int terminal = Array.FindIndex(circ.ActiveCktElement.BusNames, b => NomeBarra(b) == barraFonte) + 1;
            if (terminal > 0)
            {
                Cmd($"New EnergyMeter.Medidor element={pd.Name} terminal={terminal}");
                return;
            }
        }
    }

    // Roda as 24 horas passo a passo e guarda, por hora e por barra, as tensões e potências.
    // pararNaHora deixa o circuito resolvido naquela hora (para exportar relatórios/perfil).
    public ResultadoDia SimularDia(double fator, IReadOnlyList<Bateria>? baterias = null, int pararNaHora = 24)
    {
        double kwGd = MontarCircuito(fator, baterias);
        var circ = dss.ActiveCircuit;

        dss.Text.Command = "Set Mode=Daily Number=1 StepSize=1h";
        dss.Text.Command = "Set Hour=0";

        var vMaxBarra = new Dictionary<string, double>();
        var vMinBarra = new Dictionary<string, double>();
        var horas = new List<ResultadoHora>();
        double vMax = double.MinValue, vMin = double.MaxValue;
        string noMax = "", noMin = "";
        int horaMax = 0, horaMin = 0;

        for (int passo = 1; passo <= pararNaHora; passo++)
        {
            dss.Text.Command = "Solve";
            if (!circ.Solution.Converged)
                throw new NaoConvergiuException($"Não convergiu (fator={fator:F4}, hora={passo})");

            int hora = circ.Solution.Hour;
            string[] nos = circ.AllNodeNames;
            double[] pu = circ.AllBusVmagPu;
            double vMaxHora = double.MinValue, vMinHora = double.MaxValue;

            for (int k = 0; k < nos.Length; k++)
            {
                string barra = NomeBarra(nos[k]);
                vMaxBarra[barra] = Math.Max(vMaxBarra.GetValueOrDefault(barra, double.MinValue), pu[k]);
                vMinBarra[barra] = Math.Min(vMinBarra.GetValueOrDefault(barra, double.MaxValue), pu[k]);

                if (Config.BarrasIgnoradas.Contains(barra)) continue;

                vMaxHora = Math.Max(vMaxHora, pu[k]);
                vMinHora = Math.Min(vMinHora, pu[k]);
                if (pu[k] > vMax) { vMax = pu[k]; noMax = nos[k]; horaMax = hora; }
                if (pu[k] < vMin) { vMin = pu[k]; noMin = nos[k]; horaMin = hora; }
            }

            double pGd = 0;
            var pvs = circ.PVSystems;
            for (int i = pvs.First; i != 0; i = pvs.Next)
                pGd += pvs.kW;

            // TotalPower é negativo quando a subestação injeta no circuito; negativo aqui = fluxo reverso
            double pSub = -circ.TotalPower[0];
            double perdas = circ.Losses[0] / 1000;

            // Powers = kW entrando em cada condutor; invertido fica positivo quando a bateria injeta
            double pBat = 0;
            foreach (var nome in nomesBaterias)
            {
                circ.SetActiveElement($"Storage.{nome}");
                double[] s = circ.ActiveCktElement.Powers;
                for (int k = 0; k < s.Length; k += 2) pBat -= s[k];
            }
            horas.Add(new ResultadoHora(hora, vMaxHora, vMinHora, pSub, pGd, perdas, pBat));
        }
        return new ResultadoDia(fator, kwGd, vMax, noMax, horaMax, vMin, noMin, horaMin, vMaxBarra, vMinBarra, horas)
        {
            Baterias = baterias ?? [],
        };
    }

    // Busca binária entre o último fator sem violação e o primeiro com violação,
    // até a diferença de GD instalada ficar abaixo de Config.ToleranciaKw.
    // Obs.: supõe Vmax crescente com a GD; os taps dos reguladores podem quebrar isso localmente.
    public (ResultadoDia ok, ResultadoDia violou, List<ResultadoDia> testados) RefinarPontoDeQuebra(
        ResultadoDia ok, ResultadoDia violou)
    {
        var testados = new List<ResultadoDia>();
        while (violou.KwGd - ok.KwGd > Config.ToleranciaKw)
        {
            var r = SimularDia((ok.Fator + violou.Fator) / 2);
            testados.Add(r);
            Console.WriteLine($"fator={r.Fator,7:F4} | GD={r.KwGd,8:F1} kW | Vmax={r.VMax:F4} pu ({r.NoVMax}, {r.HoraVMax}h)" +
                              (r.Violou ? "  viola" : "  ok"));
            if (r.Violou) violou = r; else ok = r;
        }
        return (ok, violou, testados);
    }

    // Lê o estado atual do circuito (após SimularDia com pararNaHora) e monta o perfil por distância.
    public Perfil ColetarPerfil(string nome)
    {
        var circ = dss.ActiveCircuit;
        var pontos = new Dictionary<(string, int), PontoPerfil>();

        PontoPerfil? Ponto(string barra, int fase)
        {
            if (pontos.TryGetValue((barra, fase), out var p)) return p;
            circ.SetActiveBus(barra);
            var bus = circ.ActiveBus;
            int idx = Array.IndexOf(bus.Nodes, fase);
            if (idx < 0) return null;
            p = new PontoPerfil(barra, fase, bus.Distance, bus.puVmagAngle[2 * idx]);
            pontos[(barra, fase)] = p;
            return p;
        }

        // Pega só linhas e transformadores (reguladores aparecem como "degrau" vertical)
        var elementos = new List<string[]>();
        var pd = circ.PDElements;
        for (int i = pd.First; i != 0; i = pd.Next)
            if (pd.Name.StartsWith("Line.", StringComparison.OrdinalIgnoreCase) ||
                pd.Name.StartsWith("Transformer.", StringComparison.OrdinalIgnoreCase))
                elementos.Add(circ.ActiveCktElement.BusNames);

        var trechos = new List<TrechoPerfil>();
        foreach (var buses in elementos)
        {
            if (buses.Length < 2) continue;
            foreach (int fase in FasesDoBus(buses[0]))
            {
                var a = Ponto(NomeBarra(buses[0]), fase);
                var b = Ponto(NomeBarra(buses[1]), fase);
                if (a is not null && b is not null)
                    trechos.Add(new TrechoPerfil(fase, a.DistKm, a.Pu, b.DistKm, b.Pu));
            }
        }
        return new Perfil(nome, circ.Solution.Hour, pontos.Values.ToList(), trechos);
    }

    public void ExportarRelatoriosOpenDss(string pasta)
    {
        dss.Text.Command = $"Set DataPath=\"{pasta}\"";
        foreach (var cmd in new[] { "Export Voltages", "Export Currents", "Export Powers", "Export Losses", "Export Summary" })
            dss.Text.Command = cmd;
    }

    public static string NomeBarra(string no) => no.Split('.')[0].ToLowerInvariant();

    // "808.2" -> [2]; "800" (sem nós explícitos) -> [1, 2, 3]
    static IEnumerable<int> FasesDoBus(string bus)
    {
        var nos = bus.Split('.').Skip(1).Select(int.Parse).Where(n => n > 0).ToArray();
        return nos.Length > 0 ? nos : new[] { 1, 2, 3 };
    }
}
