using dss_sharp;

namespace ProjetoDSS;

public class NaoConvergiuException(string mensagem) : Exception(mensagem);

public class Simulador
{
    readonly DSS dss = new() { AllowEditor = false };   // "Show" dentro do .dss não abre o bloco de notas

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
        dss.Text.Command = "Set MaxControlIter=100";   // reguladores em cascata podem precisar de mais que o padrão
        dss.Text.Command = "Set MaxIterations=100";    // circuitos grandes (milhares de barras) passam das 15 iterações padrão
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
        foreach (var gd in lista.Where(c => c.kw > 0))
        {
            double pmpp = gd.kw * fator;
            double kva = pmpp * 1.1;
            totalKw += pmpp;
            Cmd($"New PVSystem.GD_{gd.nome} phases={gd.fases} bus1={gd.bus} kV={gd.kv} kVA={kva:F2} Pmpp={pmpp:F2} irradiance=1 daily=CurvaSolar");
        }
        return totalKw;
    }

    // Storage trifásico em modo "follow": segue a curva do Despacho (negativo = carrega, positivo = descarrega).
    // Ligado em delta (3 fios, como o inversor de um BESS): funciona em sistemas aterrados e também em
    // sistemas a 3 fios isolados (ex.: IEEE 37), onde a estrela aterrada impede a convergência.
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

        // Curva volt-var: reativo máximo injetado na tensão mínima, absorvido na máxima, zona morta no meio
        if (Config.VoltVar)
        {
            double vInf = Config.LimiteInferiorPu, vSup = Config.LimiteSuperiorPu;
            Cmd($"New XYcurve.CurvaVoltVar npts=6 Xarray=[0.5 {vInf} {vInf + 0.02} {vSup - 0.02} {vSup} 1.5] Yarray=[1 1 0 0 -1 -1]");
        }

        for (int i = 0; i < baterias.Count; i++)
        {
            var (barra, m) = baterias[i];
            circ.SetActiveBus(barra);
            double kvLL = circ.ActiveBus.kVBase * Math.Sqrt(3);
            string nome = $"BAT{i + 1}_{barra}";
            // WattPriority: a potência ativa do despacho é respeitada; o reativo usa só a folga de kVA
            Cmd($"New Storage.{nome} phases=3 conn=delta bus1={barra} kV={kvLL:F3} kWrated={m.KW} kWhrated={m.KWh} kva={m.KvaInversor} kvarMax={m.KvaInversor} kvarMaxAbs={m.KvaInversor} WattPriority=yes %reserve={Config.ReservaPct} %stored={socInicial[m.Id]:F3} %EffCharge={Config.EficienciaPct} %EffDischarge={Config.EficienciaPct} %IdlingkW=0 dispmode=follow daily=Despacho_{m.Id}");
            if (Config.VoltVar)
                Cmd($"New InvControl.VV_{nome} DERList=[Storage.{nome}] mode=VOLTVAR voltage_curvex_ref=rated vvc_curve1=CurvaVoltVar RefReactivePower=VARMAX deltaQ_factor=0.3");
            nomesBaterias.Add(nome);
        }
    }

    // Barras onde dá para instalar um BESS trifásico: têm as 3 fases e não são a referência da fonte
    public List<string> BarrasCandidatas()
    {
        MontarEResolverEstatico();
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

    // Barras com tensão imposta pelo próprio .dss, que não fazem sentido no critério de violação:
    // a barra de cada fonte e, se a fonte alimenta um transformador de subestação (não regulador),
    // o secundário dele.
    public string[] DetectarBarrasReferencia()
    {
        MontarCircuito(0);
        var circ = dss.ActiveCircuit;

        var fontes = new HashSet<string>();
        for (int i = circ.Vsources.First; i != 0; i = circ.Vsources.Next)
            fontes.Add(NomeBarra(circ.ActiveCktElement.BusNames[0]));

        var reguladores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = circ.RegControls.First; i != 0; i = circ.RegControls.Next)
            reguladores.Add(circ.RegControls.Transformer);

        var referencia = new HashSet<string>(fontes);
        for (int i = circ.Transformers.First; i != 0; i = circ.Transformers.Next)
        {
            if (reguladores.Contains(circ.Transformers.Name)) continue;
            var barras = circ.ActiveCktElement.BusNames.Select(NomeBarra).ToArray();
            if (barras.Any(fontes.Contains))
                referencia.UnionWith(barras);
        }
        return referencia.ToArray();
    }

    // O OpenDSS só monta a lista de barras na primeira solução (ou no CalcVoltageBases),
    // então qualquer inspeção de barras precisa de um Solve estático antes
    void MontarEResolverEstatico()
    {
        MontarCircuito(0);
        dss.Text.Command = "Set Mode=Snap";
        dss.Text.Command = "Solve";
    }

    // Barras de saída de reguladores (enrolamento controlado de cada RegControl), com o nome do controle
    public Dictionary<string, string> BarrasReguladas()
    {
        MontarCircuito(0);
        var circ = dss.ActiveCircuit;
        var controles = new List<(string nome, string trafo, int enrolamento)>();
        for (int i = circ.RegControls.First; i != 0; i = circ.RegControls.Next)
            controles.Add((circ.RegControls.Name, circ.RegControls.Transformer, circ.RegControls.Winding));

        var reguladas = new Dictionary<string, string>();
        foreach (var (nome, trafo, enrolamento) in controles)
        {
            circ.SetActiveElement($"Transformer.{trafo}");
            var barras = circ.ActiveCktElement.BusNames;
            if (enrolamento >= 1 && enrolamento <= barras.Length)
                reguladas.TryAdd(NomeBarra(barras[enrolamento - 1]), nome);
        }
        return reguladas;
    }

    // Verificações de sanidade do circuito (devolve a lista de problemas encontrados)
    public List<string> Diagnosticar()
    {
        MontarEResolverEstatico();
        var circ = dss.ActiveCircuit;
        var problemas = new List<string>();
        if (circ.Loads.Count == 0) problemas.Add("O circuito não tem cargas (Load): não há onde instalar a GD.");
        // O OpenDSS tem uma lista padrão de VoltageBases, então o teste é se cada barra recebeu uma base
        var semBase = new List<string>();
        Config.KvBaseLL.Clear();
        foreach (string barra in circ.AllBusNames)
        {
            circ.SetActiveBus(barra);
            double kvBase = circ.ActiveBus.kVBase;
            if (kvBase <= 0) semBase.Add(barra);
            Config.KvBaseLL[NomeBarra(barra)] = kvBase * Math.Sqrt(3);   // usado no limite PRODIST (BT x MT)
        }
        if (semBase.Count > 0)
            problemas.Add($"{semBase.Count} barra(s) sem tensão de base (ex.: {string.Join(", ", semBase.Take(5))}). " +
                          "Inclua no .dss \"Set VoltageBases=[...]\" com as tensões do circuito e \"CalcVoltageBases\".");
        return problemas;
    }

    // EnergyMeter no primeiro elemento ligado à fonte: sem ele o OpenDSS não calcula
    // a distância de cada barra até a subestação (usada no gráfico de perfil).
    // Se o .dss já tem medidores, as distâncias já existem e nada é criado.
    void AdicionarMedidor()
    {
        var circ = dss.ActiveCircuit;
        if (circ.Meters.Count > 0) return;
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
            // Erros de controle (ex.: "Max Control Iterations Exceeded") também contam como não convergência
            try { dss.Text.Command = "Solve"; }
            catch (Exception e) when (e is not NaoConvergiuException)
            {
                throw new NaoConvergiuException($"{e.Message} (fator={fator:F4}, hora={passo})");
            }
            if (!circ.Solution.Converged)
                throw new NaoConvergiuException($"Não convergiu (fator={fator:F4}, hora={passo})");

            int hora = circ.Solution.Hour;
            string[] nos = circ.AllNodeNames;
            double[] pu = circ.AllBusVmagPu;
            double vMaxHora = double.MinValue, vMinHora = double.MaxValue;
            var med = Medir(nos, pu);

            for (int k = 0; k < nos.Length; k++)
            {
                string barra = NomeBarra(nos[k]);
                vMaxBarra[barra] = Math.Max(vMaxBarra.GetValueOrDefault(barra, double.MinValue), pu[k]);
                vMinBarra[barra] = Math.Min(vMinBarra.GetValueOrDefault(barra, double.MaxValue), pu[k]);

                if (Config.BarrasIgnoradas.Contains(barra) || pu[k] <= 0) continue;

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
            horas.Add(new ResultadoHora(hora, vMaxHora, vMinHora, pSub, pGd, perdas, pBat,
                                        med.ExcSup, med.ExcInf, med.SomaSup, med.SomaInf));
        }
        return new ResultadoDia(fator, kwGd, vMax, noMax, horaMax, vMin, noMin, horaMin, vMaxBarra, vMinBarra, horas)
        {
            Baterias = baterias ?? [],
        };
    }

    // Violações de tensão no estado atual, nó a nó, com os limites de cada barra (PRODIST BT/MT,
    // relaxação do caso base). Nós desenergizados (0 pu, ex.: atrás de chave aberta) não contam.
    static (double ExcSup, double ExcInf, double SomaSup, double SomaInf) Medir(string[] nos, double[] pu)
    {
        double excSup = double.MinValue, excInf = double.MinValue, somaSup = 0, somaInf = 0;
        for (int k = 0; k < nos.Length; k++)
        {
            string barra = NomeBarra(nos[k]);
            if (pu[k] <= 0 || Config.BarrasIgnoradas.Contains(barra)) continue;
            double sup = pu[k] - Config.LimiteSuperior(barra);
            double inf = Config.LimiteInferior(barra) - pu[k];
            excSup = Math.Max(excSup, sup);
            excInf = Math.Max(excInf, inf);
            if (sup > 0) somaSup += sup;
            if (inf > 0) somaInf += inf;
        }
        return (excSup, excInf, somaSup, somaInf);
    }

    // TRIAGEM das barras candidatas: em vez de simular 24 h para cada barra e modelo, coloca uma
    // pequena carga de teste ("sonda") em cada candidata, resolve só a hora crítica (com os taps
    // congelados) e mede quanto a violação somada da rede diminui.
    //  - hora de pior sobretensão: a sonda ABSORVE kW (e kvar, se volt-var), como a bateria carregando;
    //  - hora de pior subtensão: a sonda INJETA kW (e kvar), como a bateria descarregando.
    // Pontuação da barra = soma das reduções relativas (0 a 1 em cada hora). Barras com pontuação
    // alta são as que mais aliviam a violação por kW, e só elas vão para a avaliação completa.
    public Dictionary<string, double> Triagem(double fator, IReadOnlyList<Bateria> baterias, ResultadoDia r,
                                              IReadOnlyList<string> candidatas, double kwSonda)
    {
        var pontos = candidatas.ToDictionary(c => c, _ => 0.0);
        var horas = new List<(int hora, bool sobre)>();
        var hSup = r.Horas.Where(h => h.SomaExcSup > 0).MaxBy(h => h.SomaExcSup);
        var hInf = r.Horas.Where(h => h.SomaExcInf > 0).MaxBy(h => h.SomaExcInf);
        if (hSup is not null) horas.Add((hSup.Hora, true));
        if (hInf is not null) horas.Add((hInf.Hora, false));

        var circ = dss.ActiveCircuit;
        double kvarSonda = Config.VoltVar ? kwSonda : 0;
        foreach (var (hora, sobre) in horas)
        {
            SimularDia(fator, baterias, pararNaHora: hora);
            dss.Text.Command = "Set ControlMode=OFF";   // congela taps: mede só o efeito elétrico local
            var m0 = Medir(circ.AllNodeNames, circ.AllBusVmagPu);
            double e0 = sobre ? m0.SomaSup : m0.SomaInf;
            if (e0 <= 0) continue;

            string elemento = sobre ? "Load.Sonda" : "Generator.Sonda";
            bool criado = false;
            foreach (var barra in candidatas)
            {
                double kv = Config.KvBaseLL.GetValueOrDefault(barra);
                if (kv <= 0) continue;
                if (!criado)
                {
                    Cmd($"New {elemento} phases=3 conn=delta bus1={barra} kV={kv:F4} kW={kwSonda} kvar={kvarSonda} model=1 vminpu=0.5 vmaxpu=1.5");
                    criado = true;
                }
                else Cmd($"{elemento}.bus1={barra} kV={kv:F4}");

                try { circ.Solution.SolveNoControl(); }
                catch { continue; }
                if (!circ.Solution.Converged) continue;

                var m = Medir(circ.AllNodeNames, circ.AllBusVmagPu);
                pontos[barra] += (e0 - (sobre ? m.SomaSup : m.SomaInf)) / e0;
            }
        }
        return pontos;
    }

    // Busca binária entre o último fator sem violação e o primeiro com violação,
    // até a diferença de fator ficar abaixo de Config.ToleranciaFator.
    // Obs.: supõe Vmax crescente com a GD; os taps dos reguladores podem quebrar isso localmente.
    public (ResultadoDia ok, ResultadoDia violou, List<ResultadoDia> testados) RefinarPontoDeQuebra(
        ResultadoDia ok, ResultadoDia violou)
    {
        var testados = new List<ResultadoDia>();
        while (violou.Fator - ok.Fator > Config.ToleranciaFator)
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
