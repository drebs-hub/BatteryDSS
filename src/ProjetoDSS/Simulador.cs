using dss_sharp;

namespace ProjetoDSS;

public class NaoConvergiuException(string mensagem) : Exception(mensagem);

public class Simulador
{
    DSS dss;

    public Simulador() : this(new DSS()) { }

    Simulador(DSS dss)
    {
        this.dss = dss;
        dss.AllowEditor = false;   // "Show" dentro do .dss não abre o bloco de notas
    }

    // Outro motor OpenDSS independente (para simular em paralelo, veja Motores). Ele não muda a pasta
    // atual do processo ao compilar: com vários motores, um não pode mexer na pasta do outro.
    public Simulador NovoMotor() => new(NovoContexto()) { Despacho = Despacho };

    static DSS NovoContexto()
    {
        var ctx = DSS.NewContext();
        ctx.AllowChangeDir = false;
        return ctx;
    }

    // FALHA INTERNA DO OPENDSS: o InvControl (volt-var das baterias) do dss_sharp 0.14.4 às vezes dá
    // "Access violation" ao resolver, depois de muitos circuitos compilados no mesmo motor (Copel 846680006
    // e 846680007; mais frequente nos motores extras, por isso Motores deixa o volt-var no principal). O
    // motor fica inutilizável: ele é trocado por um novo e a simulação é repetida uma vez. Como toda
    // simulação recompila o circuito do zero, a repetição dá o mesmo resultado que a original daria.
    public static int Reinicios => reinicios;
    static int reinicios;

    T ComReinicio<T>(Func<T> simular)
    {
        try { return simular(); }
        catch (Exception e) when (e.Message.Contains("Access violation", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref reinicios);
            dss = NovoContexto();
            dss.AllowEditor = false;
            return simular();
        }
    }

    // Todo número que vai para o OpenDSS passa por aqui: o Windows em pt-BR formata 14.376 como "14,376",
    // e o OpenDSS lê a vírgula como separador (kV=14 e "376" vai para outro parâmetro).
    // Cmd: comando inteiro; Inv: um trecho (para montar comandos longos em partes legíveis).
    public void Cmd(FormattableString comando) =>
        dss.Text.Command = FormattableString.Invariant(comando);

    static string Inv(FormattableString trecho) => FormattableString.Invariant(trecho);

    // Janelas de carga/descarga das baterias (definidas a partir do caso com violação)
    public Despacho? Despacho { get; set; }

    readonly List<string> nomesBaterias = new();
    readonly List<string> comandosBaterias = new();

    // Recompila o circuito do zero, cria um PV por carga com Pmpp = fator x kW da carga e as baterias.
    // Recompilar a cada iteração garante que taps de regulador etc. não "herdem" o estado anterior.
    // master: outro .dss da mesma rede (o de outro dia típico, no teste da solução em outros dias)
    public double MontarCircuito(double fator, IReadOnlyList<Bateria>? baterias = null, string? master = null)
    {
        dss.Text.Command = $"Compile \"{master ?? Config.CaminhoDss}\"";
        // Reguladores em cascata e circuitos grandes (milhares de barras) passam dos limites padrão do OpenDSS
        dss.Text.Command = "Set MaxControlIter=100";
        dss.Text.Command = "Set MaxIterations=100";
        if (Config.VFontePu is double vFonte) Cmd($"Vsource.source.pu={vFonte}");   // --vfonte
        foreach (var elemento in Config.ElementosDesativados)
            dss.Text.Command = $"Disable {elemento}";
        AdicionarMedidor();
        nomesBaterias.Clear();
        comandosBaterias.Clear();
        if (baterias is { Count: > 0 }) AdicionarBaterias(baterias);
        if (fator <= 0) return 0;

        dss.Text.Command = Config.CmdCurvaSolar;

        var circ = dss.ActiveCircuit;
        var cargas = circ.Loads;
        var lista = new List<(string nome, string bus, int fases, bool delta, double kv, double kw)>();

        for (int i = cargas.First; i != 0; i = cargas.Next)
            lista.Add((cargas.Name, circ.ActiveCktElement.BusNames[0],
                       circ.ActiveCktElement.NumPhases, cargas.IsDelta, cargas.kV, cargas.kW));

        double totalKw = 0;
        foreach (var gd in lista.Where(c => c.kw > 0))
        {
            double pmpp = gd.kw * fator;
            double kva = pmpp * 1.1;
            totalKw += pmpp;
            string ligacao = Inv($"phases={gd.fases} {BusDoPv(gd.bus, gd.fases, gd.delta)} kV={gd.kv}");
            string potencia = Inv($"kVA={kva:F4} Pmpp={pmpp:F4}");
            dss.Text.Command = $"New PVSystem.GD_{gd.nome} {ligacao} {potencia} irradiance=1 daily=CurvaSolar";
        }
        return totalKw;
    }

    // O PV fica nos mesmos nós da carga, em estrela (padrão do OpenDSS). A exceção é a carga delta
    // com o nó de neutro explícito, como a BDGD escreve os consumidores trifásicos ("barra.1.2.3.4",
    // o OpenDSS ignora o 4 numa carga delta): em estrela, o PV usaria esse nó 4 como neutro. Na MT ele
    // fica solto e a solução degenera (a subestação passa a entregar 0 kW); na BT o neutro é aterrado
    // por um reator de 15 ohm, e um PV aterrado direto distorce as tensões fase-terra. Nesse caso o PV
    // vai em delta, só nas fases, como a própria carga.
    static string BusDoPv(string bus, int fases, bool delta)
    {
        var partes = bus.Split('.');
        if (!delta || !partes.Skip(1).Any(n => int.TryParse(n, out int no) && no > 3)) return $"bus1={bus}";
        var nosFase = partes.Skip(1).Where(n => n is "1" or "2" or "3").ToArray();
        int esperados = fases == 1 ? 2 : fases;
        return nosFase.Length == esperados
            ? $"bus1={string.Join('.', partes.Take(1).Concat(nosFase))} conn=delta"
            : $"bus1={bus}";
    }

    // Storage trifásico em modo "follow": segue a curva do Despacho (negativo = carrega, positivo = descarrega).
    // Ligado em delta (3 fios, como o inversor de um BESS): funciona em sistemas aterrados e também em
    // sistemas a 3 fios isolados (ex.: IEEE 37), onde a estrela aterrada impede a convergência.
    //
    // As baterias da mesma barra com a mesma autonomia (kWh/kW; então a mesma curva de despacho) viram UM
    // elemento, com potência, energia e inversor somados: eletricamente é o mesmo, e vários InvControl
    // empilhados na mesma barra fazem o OpenDSS dar "Access violation" (Copel 846680007 com 14 baterias, 6
    // delas na mesma barra: 18 falhas em 30 dias simulados; agrupadas em 4 elementos, nenhuma).
    void AdicionarBaterias(IReadOnlyList<Bateria> baterias)
    {
        if (Despacho is null) throw new InvalidOperationException("Defina Simulador.Despacho antes de simular baterias.");
        var circ = dss.ActiveCircuit;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        void Bat(string comando) { comandosBaterias.Add(comando); dss.Text.Command = comando; }

        var socInicial = new Dictionary<string, double>();
        foreach (var modelo in baterias.Select(b => b.Modelo).Distinct())
        {
            var (mult, soc0) = Despacho.Curva(modelo);
            socInicial[modelo.Id] = soc0;
            string pontos = string.Join(" ", mult.Select(m => m.ToString("F5", inv)));
            Bat(Inv($"New LoadShape.Despacho_{modelo.Id} npts={Config.Passos} minterval={Config.ResolucaoMin} mult=({pontos})"));
        }

        // Curva volt-var: reativo máximo injetado na tensão mínima, absorvido na máxima, zona morta no meio
        if (Config.VoltVar)
        {
            double vInf = Config.LimiteInferiorPu, vSup = Config.LimiteSuperiorPu;
            string x = Inv($"0.5 {vInf} {vInf + 0.02} {vSup - 0.02} {vSup} 1.5");
            Bat($"New XYcurve.CurvaVoltVar npts=6 Xarray=[{x}] Yarray=[1 1 0 0 -1 -1]");
        }

        var grupos = baterias.GroupBy(b => (b.Barra, Autonomia: Math.Round(b.Modelo.KWh / b.Modelo.KW, 6), b.Modelo.Monofasica))
                             .ToList();
        for (int i = 0; i < grupos.Count; i++)
        {
            var g = grupos[i];
            string barra = g.Key.Barra;
            var m = g.First().Modelo;   // a curva de despacho (a mesma para todo o grupo)
            double kw = g.Sum(b => b.Modelo.KW), kwh = g.Sum(b => b.Modelo.KWh), kva = g.Sum(b => b.Modelo.KvaInversor);
            circ.SetActiveBus(barra);
            double kvFase = circ.ActiveBus.kVBase;
            string nome = $"BAT{i + 1}_{barra}";
            // Monofásica: entre a fase escolhida e o neutro (ou a terra, se a barra não tem o nó 4)
            // WattPriority: a potência ativa do despacho é respeitada; o reativo usa só a folga de kVA
            string ligacao = m.Monofasica
                ? Inv($"phases=1 bus1={BusMonofasico(barra)} kV={kvFase:F4}")
                : Inv($"phases=3 conn=delta bus1={barra} kV={kvFase * Math.Sqrt(3):F3}");
            string potencia = Inv($"kWrated={kw} kWhrated={kwh} kva={kva}") + " " +
                              Inv($"kvarMax={kva} kvarMaxAbs={kva} WattPriority=yes");
            string energia = Inv($"%reserve={Config.ReservaPct} %stored={socInicial[m.Id]:F3}") + " " +
                             Inv($"%EffCharge={Config.EficienciaPct} %EffDischarge={Config.EficienciaPct} %IdlingkW=0");
            Bat($"New Storage.{nome} {ligacao} {potencia} {energia} dispmode=follow daily=Despacho_{m.Id}");
            if (Config.VoltVar)
                Bat($"New InvControl.VV_{nome} DERList=[Storage.{nome}] mode=VOLTVAR voltage_curvex_ref=rated " +
                    "vvc_curve1=CurvaVoltVar RefReactivePower=VARMAX deltaQ_factor=0.3");
            nomesBaterias.Add(nome);
        }
    }

    // Grava num .dss os comandos que criam as baterias (curvas de despacho, Storage e volt-var), para outra
    // ferramenta com a mesma rede (ex.: a auditoria do projeto BDGD, --storage) dar redirect depois do circuito.
    // A GD adicionada pelo fator não entra: o arquivo só tem as baterias.
    public void ExportarBaterias(string arquivo, IReadOnlyList<Bateria> baterias)
    {
        MontarCircuito(0, baterias);
        File.WriteAllLines(arquivo, [$"! Baterias ({baterias.Count}) e despacho em passos de {Config.ResolucaoMin} min", .. comandosBaterias]);
    }

    // Barras onde dá para instalar um BESS trifásico: têm as 3 fases e não são a referência da fonte.
    // Com Config.BateriasMonofasicas, também as barras de BT com 1 ou 2 fases (uma bateria monofásica, na
    // fase de menor tensão no caso base estático); a ligação de cada uma fica em Config.LigacaoMonofasica.
    public List<string> BarrasCandidatas()
    {
        MontarEResolverEstatico();
        var circ = dss.ActiveCircuit;
        var candidatas = new List<string>();
        Config.LigacaoMonofasica.Clear();
        foreach (string barra in circ.AllBusNames)
        {
            if (Config.BarrasIgnoradas.Contains(NomeBarra(barra))) continue;
            circ.SetActiveBus(barra);
            var bus = circ.ActiveBus;
            var nos = bus.Nodes;
            if (bus.kVBase <= 0) continue;
            if (nos.Contains(1) && nos.Contains(2) && nos.Contains(3))
                candidatas.Add(NomeBarra(barra));
            else if (Config.BateriasMonofasicas && bus.kVBase * Math.Sqrt(3) < 1.0)
            {
                var pu = bus.puVmagAngle;
                var fases = Enumerable.Range(0, nos.Length).Where(k => nos[k] is >= 1 and <= 3).ToList();
                if (fases.Count == 0) continue;
                int fase = nos[fases.MinBy(k => pu[2 * k])];
                Config.LigacaoMonofasica[NomeBarra(barra)] = (fase, nos.Contains(4));
                candidatas.Add(NomeBarra(barra));
            }
        }
        return candidatas;
    }

    // "barra.fase.4" (ou "barra.fase", ligada à terra, se a barra não tem o neutro explícito)
    static string BusMonofasico(string barra)
    {
        var (fase, neutro) = Config.LigacaoMonofasica[barra];
        return neutro ? $"{barra}.{fase}.4" : $"{barra}.{fase}";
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

    // Roda o dia passo a passo (Config.Passos, de Config.ResolucaoMin) e guarda, por passo e por barra, as tensões e
    // potências. pararNoPasso deixa o circuito resolvido naquele passo (para exportar relatórios/perfil).
    public ResultadoDia SimularDia(double fator, IReadOnlyList<Bateria>? baterias = null, int pararNoPasso = 0) =>
        ComReinicio(() => SimularDiaUmaVez(fator, baterias, pararNoPasso > 0 ? pararNoPasso : Config.Passos));

    ResultadoDia SimularDiaUmaVez(double fator, IReadOnlyList<Bateria>? baterias, int pararNoPasso)
    {
        double kwGd = MontarCircuito(fator, baterias);
        var circ = dss.ActiveCircuit;

        IniciarDia();

        var vMaxBarra = new Dictionary<string, double>();
        var vMinBarra = new Dictionary<string, double>();
        var horas = new List<ResultadoHora>();
        double vMax = double.MinValue, vMin = double.MaxValue;
        string noMax = "", noMin = "";
        int passoMax = 0, passoMin = 0;
        MapaNos? mapa = null;

        for (int passo = 1; passo <= pararNoPasso; passo++)
        {
            // Erros de controle (ex.: "Max Control Iterations Exceeded") também contam como não convergência
            try { dss.Text.Command = "Solve"; }
            catch (Exception e) when (e is not NaoConvergiuException)
            {
                throw new NaoConvergiuException($"{e.Message} (fator={fator:F4}, {Config.Relogio(passo)})");
            }
            if (!circ.Solution.Converged)
                throw new NaoConvergiuException($"Não convergiu (fator={fator:F4}, {Config.Relogio(passo)}){NoSuspeito()}");

            passoResolvido = passo;
            mapa ??= new MapaNos(circ.AllNodeNames);   // a lista de nós não muda durante o dia
            string[] nos = mapa.Nomes;
            double[] pu = circ.AllBusVmagPu;
            double vMaxHora = double.MinValue, vMinHora = double.MaxValue;
            var med = mapa.Medir(pu);

            for (int k = 0; k < nos.Length; k++)
            {
                if (mapa.Neutro[k]) continue;
                string barra = mapa.Barras[k];
                vMaxBarra[barra] = Math.Max(vMaxBarra.GetValueOrDefault(barra, double.MinValue), pu[k]);
                if (pu[k] <= 0) continue;   // nó desligado (atrás de chave aberta, ilhado): não é tensão de atendimento
                vMinBarra[barra] = Math.Min(vMinBarra.GetValueOrDefault(barra, double.MaxValue), pu[k]);

                if (!mapa.Usar[k]) continue;

                vMaxHora = Math.Max(vMaxHora, pu[k]);
                vMinHora = Math.Min(vMinHora, pu[k]);
                if (pu[k] > vMax) { vMax = pu[k]; noMax = nos[k]; passoMax = passo; }
                if (pu[k] < vMin) { vMin = pu[k]; noMin = nos[k]; passoMin = passo; }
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
            horas.Add(new ResultadoHora(passo, vMaxHora, vMinHora, pSub, pGd, perdas, pBat,
                                        med.ExcSup, med.ExcInf, med.SomaSup, med.SomaInf));
        }
        // Barra desligada o dia inteiro: Vmax e Vmin = 0 (os relatórios a mostram como "desligada")
        foreach (var barra in vMaxBarra.Keys)
            vMinBarra.TryAdd(barra, 0);
        return new ResultadoDia(fator, kwGd, vMax, noMax, passoMax, vMin, noMin, passoMin, vMaxBarra, vMinBarra, horas)
        {
            Baterias = baterias ?? [],
        };
    }

    // Na divergência, o nó com a maior tensão costuma ser onde o modelo está mal condicionado
    // (na BDGD, um ramal ou consumidor com dado problemático): aponta para ele e para --desativar
    string NoSuspeito()
    {
        var circ = dss.ActiveCircuit;
        double[] pu = circ.AllBusVmagPu;
        if (pu.Length == 0) return "";
        int k = Array.IndexOf(pu, pu.Max());
        if (pu[k] < 1.5) return "";
        return $". Nó com tensão absurda: {circ.AllNodeNames[k]} ({pu[k]:G4} pu); verifique os elementos ligados " +
               "a essa barra no .dss e, se for dado ruim, desligue-os com --desativar <Classe.Nome,...>";
    }

    // Modo diário em passos de Config.ResolucaoMin, a partir da hora 0 (cada Solve avança um passo). Com a curva de
    // carga da BDGD (96 pontos de 15 min), o passo k de 15 min resolve exatamente o ponto k dela.
    void IniciarDia()
    {
        Cmd($"Set Mode=Daily Number=1 StepSize={Config.ResolucaoMin}m");
        dss.Text.Command = "Set Hour=0";
        passoResolvido = 0;
    }

    // Último passo do dia resolvido (o estado atual do circuito, lido por ColetarPerfil)
    int passoResolvido;

    // Trafos (potência no enrolamento 1 / kVA) e linhas (maior corrente de fase / normamps) acima de 100 % nos
    // passos pedidos; de cada elemento, o pior carregamento. Os reguladores e as chaves ficam de fora.
    public List<PreDiagnostico.Elemento> ElementosSobrecarregados(double fator, IReadOnlyList<Bateria>? baterias, IEnumerable<int> passos) =>
        ComReinicio(() =>
        {
            var piores = new Dictionary<string, PreDiagnostico.Elemento>();
            void Guardar(string nome, string tipo, double pct, int passo)
            {
                if (pct > 100 && (!piores.TryGetValue(nome, out var e) || pct > e.CarregamentoPct))
                    piores[nome] = new PreDiagnostico.Elemento(nome, tipo, pct, passo);
            }
            foreach (int passo in passos)
            {
                SimularDiaUmaVez(fator, baterias, passo);
                var circ = dss.ActiveCircuit;
                var reguladores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = circ.RegControls.First; i != 0; i = circ.RegControls.Next)
                    reguladores.Add(circ.RegControls.Transformer);
                for (int i = circ.Transformers.First; i != 0; i = circ.Transformers.Next)
                {
                    if (reguladores.Contains(circ.Transformers.Name) || !circ.ActiveCktElement.Enabled) continue;
                    circ.Transformers.Wdg = 1;
                    double kva = circ.Transformers.kVA;
                    double[] s = circ.ActiveCktElement.Powers;
                    int n = circ.ActiveCktElement.NumConductors;
                    double p = 0, q = 0;
                    for (int k = 0; k < n && 2 * k + 1 < s.Length; k++) { p += s[2 * k]; q += s[2 * k + 1]; }
                    if (kva > 0) Guardar(circ.Transformers.Name, "Transformador", 100 * Math.Sqrt(p * p + q * q) / kva, passo);
                }
                for (int i = circ.Lines.First; i != 0; i = circ.Lines.Next)
                {
                    if (circ.Lines.IsSwitch || !circ.ActiveCktElement.Enabled || circ.Lines.NormAmps <= 0) continue;
                    double[] c = circ.ActiveCktElement.CurrentsMagAng;
                    double amps = 0;
                    for (int k = 0; k < circ.Lines.Phases && 2 * k < c.Length; k++) amps = Math.Max(amps, c[2 * k]);
                    Guardar(circ.Lines.Name, "Linha", 100 * amps / circ.Lines.NormAmps, passo);
                }
            }
            return piores.Values.ToList();
        });

    // ---------- Bateria como gerador numa falta (veja Ilhamento) ----------
    // A ilha de uma barra: as barras que continuam ligadas a ela quando a proteção a montante abre. A busca anda pelas
    // linhas e para nas chaves (UNSE da BDGD, switch=yes) e nas barras de referência (a subestação); numa barra de BT,
    // para também nos trafos: a ilha é o circuito de BT do trafo, separado dele por um dispositivo que a rede ainda
    // não tem (veja Ilhamento). Cargas e GD da ilha: P e Q de cada passo do dia típico, sem as baterias.
    public record Ilha(string Barra, int Barras, int Cargas, bool Subestacao, double[] CargaKw, double[] CargaKvar, double[] GdKw);

    public List<Ilha> Ilhas(IReadOnlyList<string> barras) => ComReinicio(() => IlhasUmaVez(barras));

    List<Ilha> IlhasUmaVez(IReadOnlyList<string> barrasBateria)
    {
        MontarCircuito(0);
        var circ = dss.ActiveCircuit;
        var ligacoes = new Dictionary<string, List<(string Barra, bool Trafo)>>();
        void Ligar(string a, string b, bool trafo)
        {
            if (a == b) return;
            (ligacoes.TryGetValue(a, out var la) ? la : ligacoes[a] = []).Add((b, trafo));
            (ligacoes.TryGetValue(b, out var lb) ? lb : ligacoes[b] = []).Add((a, trafo));
        }
        for (int i = circ.Lines.First; i != 0; i = circ.Lines.Next)
            if (circ.ActiveCktElement.Enabled && !circ.Lines.IsSwitch)
                Ligar(NomeBarra(circ.Lines.Bus1), NomeBarra(circ.Lines.Bus2), false);
        for (int i = circ.Transformers.First; i != 0; i = circ.Transformers.Next)
        {
            if (!circ.ActiveCktElement.Enabled) continue;
            var barras = circ.ActiveCktElement.BusNames.Select(NomeBarra).Distinct().ToArray();
            for (int k = 1; k < barras.Length; k++) Ligar(barras[0], barras[k], true);
        }

        var referencia = new HashSet<string>(Config.BarrasIgnoradas);
        var membros = new List<HashSet<string>>();
        var subestacao = new List<bool>();
        foreach (string inicio in barrasBateria)
        {
            bool bt = Config.KvBaseLL.TryGetValue(inicio, out double kv) && kv < 1.0;
            var ilha = new HashSet<string> { inicio };
            var fila = new Queue<string>([inicio]);
            bool chegouNaSubestacao = false;
            while (fila.Count > 0)
                foreach (var (vizinha, trafo) in ligacoes.GetValueOrDefault(fila.Dequeue(), []))
                {
                    if (trafo && bt) continue;
                    if (referencia.Contains(vizinha)) { chegouNaSubestacao = true; continue; }
                    if (ilha.Add(vizinha)) fila.Enqueue(vizinha);
                }
            membros.Add(ilha);
            subestacao.Add(chegouNaSubestacao);
        }

        // Cargas e geradores de cada ilha (uma barra pode estar em mais de uma ilha)
        var cargas = new List<(string Nome, List<int> Ilhas)>();
        for (int i = circ.Loads.First; i != 0; i = circ.Loads.Next)
        {
            string barra = NomeBarra(circ.ActiveCktElement.BusNames[0]);
            var dentro = Enumerable.Range(0, membros.Count).Where(j => membros[j].Contains(barra)).ToList();
            if (dentro.Count > 0 && circ.ActiveCktElement.Enabled) cargas.Add(($"Load.{circ.Loads.Name}", dentro));
        }
        var geradores = new List<(string Nome, List<int> Ilhas)>();
        void GuardarGerador(string nome)
        {
            string barra = NomeBarra(circ.ActiveCktElement.BusNames[0]);
            var dentro = Enumerable.Range(0, membros.Count).Where(j => membros[j].Contains(barra)).ToList();
            if (dentro.Count > 0) geradores.Add((nome, dentro));
        }
        for (int i = circ.Generators.First; i != 0; i = circ.Generators.Next) GuardarGerador($"Generator.{circ.Generators.Name}");
        for (int i = circ.PVSystems.First; i != 0; i = circ.PVSystems.Next) GuardarGerador($"PVSystem.{circ.PVSystems.Name}");

        int n = Config.Passos;
        var p = membros.Select(_ => new double[n]).ToList();
        var q = membros.Select(_ => new double[n]).ToList();
        var gd = membros.Select(_ => new double[n]).ToList();
        IniciarDia();
        for (int passo = 1; passo <= n; passo++)
        {
            try { dss.Text.Command = "Solve"; }
            catch (Exception e) when (e is not NaoConvergiuException)
            {
                throw new NaoConvergiuException($"{e.Message} (ilhas, {Config.Relogio(passo)})");
            }
            foreach (var (nome, ilhas) in cargas)
            {
                circ.SetActiveElement(nome);
                double[] s = circ.ActiveCktElement.Powers;
                double kw = 0, kvar = 0;
                for (int k = 0; k + 1 < s.Length; k += 2) { kw += s[k]; kvar += s[k + 1]; }
                foreach (int j in ilhas) { p[j][passo - 1] += kw; q[j][passo - 1] += kvar; }
            }
            foreach (var (nome, ilhas) in geradores)
            {
                circ.SetActiveElement(nome);
                double[] s = circ.ActiveCktElement.Powers;
                double kw = 0;
                for (int k = 0; k < s.Length; k += 2) kw -= s[k];
                foreach (int j in ilhas) gd[j][passo - 1] += kw;
            }
        }
        return barrasBateria.Select((b, j) => new Ilha(b, membros[j].Count, cargas.Count(c => c.Ilhas.Contains(j)), subestacao[j],
                                                        p[j], q[j], gd[j])).ToList();
    }

    // ---------- Teste da solução em outros dias ----------
    // O dia em passos de 1 minuto, com a geração solar de cada usina multiplicada a cada minuto pelo céu que ela vê
    // (veja PerfilSol e AtrasosSolares). Solar: os PVSystem e os Generator com curva diária de FV (a GD da BDGD). As
    // baterias seguem o mesmo despacho do dia típico, sem reagir ao céu; o volt-var dos inversores age a cada minuto.
    public ResultadoNuvem SimularMinutos(string nome, double fator, IReadOnlyList<Bateria>? baterias, DiaTeste dia) =>
        ComReinicio(() => SimularMinutosUmaVez(nome, fator, baterias, dia));

    public int ContarFontesSolares(double fator)
    {
        MontarCircuito(fator);
        var (pvs, geradores) = FontesSolares();
        return pvs.Count + geradores.Count;
    }

    // Nome, valor de base (irradiância do PVSystem, kW do Generator) e barra de cada fonte solar do circuito montado
    (List<(string Nome, double Irradiancia, string Barra)> Pvs, List<(string Nome, double Kw, string Barra)> Geradores) FontesSolares()
    {
        var circ = dss.ActiveCircuit;
        var pvs = new List<(string, double, string)>();
        for (int i = circ.PVSystems.First; i != 0; i = circ.PVSystems.Next)
            pvs.Add((circ.PVSystems.Name, circ.PVSystems.Irradiance, NomeBarra(circ.ActiveCktElement.BusNames[0])));
        var geradores = new List<(string, double, string)>();
        for (int i = circ.Generators.First; i != 0; i = circ.Generators.Next)
        {
            // O kW de base vem da propriedade: antes do primeiro Solve, Generators.kW lê a saída (0)
            var propriedades = circ.ActiveCktElement.Properties;
            string curva = propriedades["daily"].Val;
            if (curva.Contains("pv", StringComparison.OrdinalIgnoreCase) || curva.Contains("solar", StringComparison.OrdinalIgnoreCase))
                geradores.Add((circ.Generators.Name, double.Parse(propriedades["kW"].Val, System.Globalization.CultureInfo.InvariantCulture),
                               NomeBarra(circ.ActiveCktElement.BusNames[0])));
        }
        return (pvs, geradores);
    }

    // Atraso (s) com que cada barra vê o céu da referência: a nuvem anda a Config.VelocidadeNuvem no rumo
    // Config.RumoNuvem, e a barra que ela alcança primeiro tem atraso 0. Posição: as coordenadas das barras quando
    // estão em graus (BDGD: longitude e latitude, buscoords); sem elas, a distância elétrica até a subestação (a
    // nuvem "andando" ao longo da rede, sem rumo). Chamar depois de um Solve (a distância vem da zona do medidor).
    Dictionary<string, double> AtrasosSolares(IEnumerable<string> barras)
    {
        var circ = dss.ActiveCircuit;
        var posicoes = barras.Distinct().Select(b =>
        {
            circ.SetActiveBus(b);
            var bus = circ.ActiveBus;
            return (Barra: b, bus.Coorddefined, X: bus.x, Y: bus.y, bus.Distance);
        }).ToList();
        if (posicoes.Count == 0) return [];

        bool graus = posicoes.All(p => p.Coorddefined && Math.Abs(p.X) <= 180 && Math.Abs(p.Y) <= 90 && (p.X != 0 || p.Y != 0))
                     && posicoes.Max(p => p.X) - posicoes.Min(p => p.X) < 1 && posicoes.Max(p => p.Y) - posicoes.Min(p => p.Y) < 1;
        double rumo = Config.RumoNuvem * Math.PI / 180;   // a partir do norte, sentido horário
        double lat0 = posicoes.Average(p => p.Y) * Math.PI / 180;
        var metros = posicoes.Select(p => graus
            ? (p.Barra, M: (p.X * 111_320 * Math.Cos(lat0)) * Math.Sin(rumo) + (p.Y * 110_540) * Math.Cos(rumo))
            : (p.Barra, M: 1000 * p.Distance)).ToList();
        double inicio = metros.Min(p => p.M);
        return metros.ToDictionary(p => p.Barra, p => (p.M - inicio) / Config.VelocidadeNuvem);
    }

    ResultadoNuvem SimularMinutosUmaVez(string nome, double fator, IReadOnlyList<Bateria>? baterias, DiaTeste dia)
    {
        MontarCircuito(fator, baterias, dia.Dss);
        var circ = dss.ActiveCircuit;
        var (pvs, geradores) = FontesSolares();
        if (dia.MultCarga != 1) Cmd($"Set LoadMult={dia.MultCarga}");
        dss.Text.Command = "Set Mode=Daily Number=1 StepSize=1m";
        dss.Text.Command = "Set Hour=0";

        var minutos = new List<MinutoNuvem>();
        double vMax = double.MinValue, vMin = double.MaxValue, maiorVariacao = 0;
        int minutoVMax = 0, minutoVMin = 0, minutoVariacao = 0;
        string noVariacao = "";
        int minutosSobre = 0, minutosSub = 0, minutosVariacao = 0, operacoesTap = 0, intervalos10Fora = 0;
        MapaNos? mapa = null;
        double[]? anterior = null, soma10 = null;
        int[]? tapsAnteriores = null, fora10 = null, minutosVivos10 = null;
        // O atraso de cada usina sai depois do primeiro Solve (a distância precisa da zona do medidor); à meia-noite
        // o sol é zero, então o primeiro minuto não depende dele
        Dictionary<string, double>? atraso = null;

        for (int m = 0; m < Nuvens.Minutos; m++)
        {
            double somaFator = 0;
            foreach (var (pv, irradiancia, barra) in pvs)
            {
                double f = dia.Sol.Fator(m, atraso?[barra] ?? 0);
                somaFator += f;
                circ.PVSystems.Name = pv;
                circ.PVSystems.Irradiance = irradiancia * f;
            }
            foreach (var (gerador, kw, barra) in geradores)
            {
                double f = dia.Sol.Fator(m, atraso?[barra] ?? 0);
                somaFator += f;
                circ.Generators.Name = gerador;
                circ.Generators.kW = kw * f;
            }
            try { dss.Text.Command = "Solve"; }
            catch (Exception e) when (e is not NaoConvergiuException)
            {
                throw new NaoConvergiuException($"{e.Message} ({nome}, minuto {m + 1})");
            }
            if (!circ.Solution.Converged)
                throw new NaoConvergiuException($"Não convergiu ({nome}, minuto {m + 1}){NoSuspeito()}");
            atraso ??= AtrasosSolares(pvs.Select(p => p.Barra).Concat(geradores.Select(g => g.Barra)));

            mapa ??= new MapaNos(circ.AllNodeNames);
            double[] pu = circ.AllBusVmagPu;
            var med = mapa.Medir(pu);
            if (med.ExcSup > 0) minutosSobre++;
            if (med.ExcInf > 0) minutosSub++;

            // Médias de 10 minutos de cada nó (PRODIST); nó desligado em algum minuto entra só com os minutos ligado
            soma10 ??= new double[pu.Length];
            fora10 ??= new int[pu.Length];
            minutosVivos10 ??= new int[pu.Length];
            for (int k = 0; k < pu.Length; k++)
                if (pu[k] > 0) { soma10[k] += pu[k]; minutosVivos10[k]++; }
            if (m % 10 == 9)
            {
                bool algumFora = false;
                for (int k = 0; k < pu.Length; k++)
                {
                    if (mapa.Usar[k] && minutosVivos10[k] > 0)
                    {
                        double media = soma10[k] / minutosVivos10[k];
                        if (media > mapa.Sup[k] || media < mapa.Inf[k]) { fora10[k]++; algumFora = true; }
                    }
                    soma10[k] = 0;
                    minutosVivos10[k] = 0;
                }
                if (algumFora) intervalos10Fora++;
            }

            double vMaxMin = double.MinValue, vMinMin = double.MaxValue;
            bool variacaoRapida = false;
            for (int k = 0; k < pu.Length; k++)
            {
                if (!mapa.Usar[k] || pu[k] <= 0) continue;
                vMaxMin = Math.Max(vMaxMin, pu[k]);
                vMinMin = Math.Min(vMinMin, pu[k]);
                if (anterior is null || anterior[k] <= 0) continue;
                double variacao = Math.Abs(pu[k] - anterior[k]);
                if (variacao > maiorVariacao) (maiorVariacao, minutoVariacao, noVariacao) = (variacao, m + 1, mapa.Nomes[k]);
                if (variacao > (mapa.Bt[k] ? 0.05 : 0.03)) variacaoRapida = true;
            }
            if (variacaoRapida) minutosVariacao++;
            if (vMaxMin > vMax) (vMax, minutoVMax) = (vMaxMin, m + 1);
            if (vMinMin < vMin) (vMin, minutoVMin) = (vMinMin, m + 1);
            anterior = pu;

            var taps = new List<int>();
            for (int i = circ.RegControls.First; i != 0; i = circ.RegControls.Next)
                taps.Add(circ.RegControls.TapNumber);
            if (tapsAnteriores is not null)
                operacoesTap += taps.Where((t, i) => t != tapsAnteriores[i]).Count();
            tapsAnteriores = [.. taps];

            double pGd = 0;
            for (int i = circ.PVSystems.First; i != 0; i = circ.PVSystems.Next)
                pGd += circ.PVSystems.kW;
            foreach (var (gerador, _, _) in geradores)
            {
                circ.SetActiveElement($"Generator.{gerador}");
                double[] s = circ.ActiveCktElement.Powers;
                for (int k = 0; k < s.Length; k += 2) pGd -= s[k];
            }
            double pBat = 0;
            foreach (var bateria in nomesBaterias)
            {
                circ.SetActiveElement($"Storage.{bateria}");
                double[] s = circ.ActiveCktElement.Powers;
                for (int k = 0; k < s.Length; k += 2) pBat -= s[k];
            }
            int fontes = pvs.Count + geradores.Count;
            minutos.Add(new MinutoNuvem(m + 1, fontes > 0 ? somaFator / fontes : dia.Sol.Fator(m, 0), vMaxMin, vMinMin,
                                        -circ.TotalPower[0], pGd, pBat, operacoesTap));
        }
        int pior = fora10 is null ? -1 : Array.IndexOf(fora10, fora10.Max());
        return new ResultadoNuvem(nome, vMax, minutoVMax, vMin, minutoVMin, minutosSobre, minutosSub, 100 * maiorVariacao, minutoVariacao,
                                  noVariacao, minutosVariacao, tapsAnteriores?.Length ?? 0, operacoesTap, intervalos10Fora,
                                  pior < 0 ? 0 : 100.0 * fora10![pior] / (Nuvens.Minutos / 10), pior < 0 || fora10![pior] == 0 ? "" : mapa!.Nomes[pior],
                                  minutos);
    }

    // Limites de cada nó, calculados UMA vez por lista de nós (o nome da barra, se ela é ignorada e os
    // limites PRODIST/caso base). Medir passa a ser só um laço sobre as tensões: em redes com milhares
    // de nós, isso pesa, porque a triagem mede a rede inteira a cada sonda.
    sealed class MapaNos
    {
        public readonly string[] Nomes, Barras;
        public readonly double[] Sup, Inf;
        public readonly bool[] Usar, Neutro, Bt;

        public MapaNos(string[] nomes)
        {
            Nomes = nomes;
            int n = nomes.Length;
            Barras = new string[n]; Sup = new double[n]; Inf = new double[n]; Usar = new bool[n]; Neutro = new bool[n]; Bt = new bool[n];
            var ignoradas = new HashSet<string>(Config.BarrasIgnoradas);
            for (int k = 0; k < n; k++)
            {
                string barra = NomeBarra(nomes[k]);
                Barras[k] = barra;
                Neutro[k] = EhNeutro(nomes[k]);
                Usar[k] = !ignoradas.Contains(barra) && !Neutro[k];
                Bt[k] = Config.KvBaseLL.TryGetValue(barra, out double kv) && kv < 1.0;
                Sup[k] = Config.LimiteSuperior(barra);
                Inf[k] = Config.LimiteInferior(barra);
            }
        }

        // Violações de tensão no estado atual, nó a nó. Nós desenergizados (0 pu, ex.: atrás de chave
        // aberta) não contam.
        public (double ExcSup, double ExcInf, double SomaSup, double SomaInf) Medir(double[] pu)
        {
            double excSup = double.MinValue, excInf = double.MinValue, somaSup = 0, somaInf = 0;
            for (int k = 0; k < pu.Length; k++)
            {
                if (!Usar[k] || pu[k] <= 0) continue;
                double sup = pu[k] - Sup[k];
                double inf = Inf[k] - pu[k];
                if (sup > excSup) excSup = sup;
                if (inf > excInf) excInf = inf;
                if (sup > 0) somaSup += sup;
                if (inf > 0) somaInf += inf;
            }
            return (excSup, excInf, somaSup, somaInf);
        }
    }

    // Uma passada do dia (da TRIAGEM, veja Motores.Triagem): nos passos pedidos, congela os controles, passa
    // a sonda por cada barra e acumula peso x (redução relativa da violação). Depois desliga a sonda e
    // segue o dia normalmente.
    public Dictionary<string, double> SondarHoras(double fator, IReadOnlyList<Bateria> baterias,
                                                  List<(int passo, bool sobre, double peso)> passos,
                                                  IReadOnlyList<string> barras, double kwSonda) =>
        ComReinicio(() => SondarHorasUmaVez(fator, baterias, passos, barras, kwSonda));

    Dictionary<string, double> SondarHorasUmaVez(double fator, IReadOnlyList<Bateria> baterias,
                                                 List<(int passo, bool sobre, double peso)> passos,
                                                 IReadOnlyList<string> barras, double kwSonda)
    {
        var pontos = barras.ToDictionary(b => b, _ => 0.0);
        if (passos.Count == 0 || barras.Count == 0) return pontos;

        MontarCircuito(fator, baterias);
        var circ = dss.ActiveCircuit;
        IniciarDia();
        double kvarSonda = Config.VoltVar ? kwSonda : 0;
        double kwSonda1 = KwSondaMonofasica, kvarSonda1 = Config.VoltVar ? kwSonda1 : 0;
        var criados = new HashSet<string>();
        int ultimo = passos.Max(h => h.passo);
        MapaNos? mapa = null;

        for (int passo = 1; passo <= ultimo; passo++)
        {
            try { dss.Text.Command = "Solve"; }
            catch (Exception e) { throw new NaoConvergiuException($"{e.Message} (triagem, {Config.Relogio(passo)})"); }
            var aqui = passos.Where(h => h.passo == passo).ToList();
            if (aqui.Count == 0) continue;

            int modoControle = circ.Solution.ControlMode;
            dss.Text.Command = "Set ControlMode=OFF";   // congela taps e inversores: mede o efeito elétrico
            mapa ??= new MapaNos(circ.AllNodeNames);    // a sonda fica em barras existentes: os nós não mudam
            var m0 = mapa.Medir(circ.AllBusVmagPu);

            foreach (var (_, sobre, peso) in aqui)
            {
                double e0 = sobre ? m0.SomaSup : m0.SomaInf;
                if (e0 <= 0) continue;
                // Uma sonda trifásica (delta) para as barras trifásicas e uma monofásica (fase-neutro, com a
                // potência do menor modelo monofásico) para as monofásicas; só uma fica ligada por vez
                string? ligada = null;
                foreach (var barra in barras)
                {
                    double kv = Config.KvBaseLL.GetValueOrDefault(barra);
                    if (kv <= 0) continue;
                    bool mono = Config.LigacaoMonofasica.ContainsKey(barra);
                    string elemento = (sobre ? "Load.Sonda" : "Generator.Sonda") + (mono ? "1" : "");
                    if (ligada is not null && ligada != elemento) Cmd($"{ligada}.enabled=no");
                    ligada = elemento;
                    if (mono)
                    {
                        double kvFase = kv / Math.Sqrt(3);
                        if (criados.Add(elemento))
                            dss.Text.Command = Inv($"New {elemento} phases=1 bus1={BusMonofasico(barra)} kV={kvFase:F4}") +
                                               Inv($" kW={kwSonda1} kvar={kvarSonda1} model=1 vminpu=0.5 vmaxpu=1.5");
                        else
                            Cmd($"{elemento}.bus1={BusMonofasico(barra)} kV={kvFase:F4} enabled=yes");
                    }
                    else if (criados.Add(elemento))
                        dss.Text.Command = Inv($"New {elemento} phases=3 conn=delta bus1={barra} kV={kv:F4}") +
                                           Inv($" kW={kwSonda} kvar={kvarSonda} model=1 vminpu=0.5 vmaxpu=1.5");
                    else
                        Cmd($"{elemento}.bus1={barra} kV={kv:F4} enabled=yes");

                    try { circ.Solution.SolveNoControl(); }
                    catch { continue; }
                    if (!circ.Solution.Converged) continue;

                    var m = mapa.Medir(circ.AllBusVmagPu);
                    pontos[barra] += peso * (e0 - (sobre ? m.SomaSup : m.SomaInf)) / e0;
                }
                if (ligada is not null) Cmd($"{ligada}.enabled=no");
            }
            circ.Solution.ControlMode = modoControle;
        }
        return pontos;
    }

    // PRÉ-SELEÇÃO LINEAR da triagem (veja Motores.Triagem): a mesma nota da sonda, para TODAS as barras de
    // uma vez, pela rede linearizada no ponto de operação. Em vez de pôr a sonda em cada barra (uma solução
    // por barra), usa a reciprocidade da rede (Zij = Zji): injeta correntes minúsculas nos nós que violam,
    // com peso igual à derivada da violação somada, e resolve UMA vez. A variação de tensão que aparece
    // em cada barra é quanto a violação mudaria com uma corrente injetada ali; com as correntes que a
    // sonda puxaria (carga trifásica em delta), sai a nota de cada barra.
    // É uma aproximação (as cargas não são lineares), por isso só escolhe quais barras vão para a sonda.
    public Dictionary<string, double> SensibilidadeLinear(double fator, IReadOnlyList<Bateria> baterias,
                                                          List<(int passo, bool sobre, double peso)> passos,
                                                          IReadOnlyList<string> barras, double kwSonda) =>
        ComReinicio(() => SensibilidadeLinearUmaVez(fator, baterias, passos, barras, kwSonda));

    Dictionary<string, double> SensibilidadeLinearUmaVez(double fator, IReadOnlyList<Bateria> baterias,
                                                         List<(int passo, bool sobre, double peso)> passos,
                                                         IReadOnlyList<string> barras, double kwSonda)
    {
        var pontos = barras.ToDictionary(b => b, _ => 0.0);
        if (passos.Count == 0 || barras.Count == 0) return pontos;

        MontarCircuito(fator, baterias);
        var circ = dss.ActiveCircuit;
        IniciarDia();
        var sonda = new System.Numerics.Complex(kwSonda, Config.VoltVar ? kwSonda : 0) * 1000 / 3;   // VA por ramo do delta
        var sonda1 = new System.Numerics.Complex(KwSondaMonofasica, Config.VoltVar ? KwSondaMonofasica : 0) * 1000;   // VA, fase-neutro
        int ultimo = passos.Max(h => h.passo);
        MapaNos? mapa = null;
        Dictionary<string, int>? indice = null;
        int fontes = 0;

        for (int passo = 1; passo <= ultimo; passo++)
        {
            try { dss.Text.Command = "Solve"; }
            catch (Exception e) { throw new NaoConvergiuException($"{e.Message} (triagem, {Config.Relogio(passo)})"); }
            var aqui = passos.Where(h => h.passo == passo).ToList();
            if (aqui.Count == 0) continue;

            int modoControle = circ.Solution.ControlMode;
            double tolerancia = circ.Solution.Tolerance;
            dss.Text.Command = "Set ControlMode=OFF";   // congela taps e inversores, como a sonda
            // As variações de tensão medidas são minúsculas: a solução precisa ser bem mais precisa que a padrão
            circ.Solution.Tolerance = 1e-10;
            circ.Solution.SolveNoControl();
            mapa ??= new MapaNos(circ.AllNodeNames);
            indice ??= mapa.Nomes.Select((n, k) => (n, k)).ToDictionary(x => x.n.ToLowerInvariant(), x => x.k);
            var v0 = Complexos(circ.AllBusVolts);
            double[] pu0 = circ.AllBusVmagPu;
            var m0 = mapa.Medir(pu0);

            foreach (var (_, sobre, peso) in aqui)
            {
                double e0 = sobre ? m0.SomaSup : m0.SomaInf;
                if (e0 <= 0) continue;

                // Violação somada = soma de s x (|Vi| / Vbase_i) nos nós que violam (s = +1 sobre, -1 subtensão).
                // Sua derivada em relação a Vi é a corrente injetada no nó i: s / Vbase_i x conj(Vi / |Vi|).
                var injecoes = new List<(int No, System.Numerics.Complex I)>();
                for (int k = 0; k < pu0.Length; k++)
                {
                    if (!mapa.Usar[k] || pu0[k] <= 0) continue;
                    double excesso = sobre ? pu0[k] - mapa.Sup[k] : mapa.Inf[k] - pu0[k];
                    if (excesso <= 0) continue;
                    double vbase = v0[k].Magnitude / pu0[k];
                    injecoes.Add((k, (sobre ? 1 : -1) / vbase * System.Numerics.Complex.Conjugate(v0[k] / v0[k].Magnitude)));
                }
                if (injecoes.Count == 0) continue;

                // Escala: a maior corrente fica em 0,01 A (resposta linear, bem acima da tolerância da solução)
                double escala = 0.01 / injecoes.Max(x => x.I.Magnitude);
                var nomes = new List<string>();
                foreach (var (k, i) in injecoes)
                {
                    var corrente = i * escala;
                    string nome = $"Linear{++fontes}";
                    nomes.Add(nome);
                    dss.Text.Command = Inv($"New Isource.{nome} phases=1 bus1={mapa.Nomes[k]} amps={corrente.Magnitude:R}") +
                                       Inv($" angle={corrente.Phase * 180 / Math.PI:R}");
                }
                try { circ.Solution.SolveNoControl(); }
                catch { foreach (var n in nomes) Cmd($"Isource.{n}.enabled=no"); continue; }
                var v1 = Complexos(circ.AllBusVolts);
                foreach (var n in nomes) Cmd($"Isource.{n}.enabled=no");
                if (!circ.Solution.Converged) continue;

                // Nota de cada barra: a sonda (delta, S por ramo) puxa I_ab = conj(S / V_ab) de a para b etc.
                // A variação da violação é Re(soma de lambda_n x dI_n), com lambda = dV / escala.
                foreach (var barra in barras)
                {
                    // Monofásica: puxa I = conj(S / (Vf - Vn)) da fase f para o neutro n (ou a terra)
                    if (Config.LigacaoMonofasica.TryGetValue(barra, out var lig))
                    {
                        if (!indice.TryGetValue($"{barra}.{lig.Fase}", out int f) || pu0[f] <= 0) continue;
                        int n = lig.Neutro && indice.TryGetValue(barra + ".4", out int nn) ? nn : -1;
                        var vn = n >= 0 ? v0[n] : System.Numerics.Complex.Zero;
                        var i1 = System.Numerics.Complex.Conjugate((sobre ? sonda1 : -sonda1) / (v0[f] - vn));
                        var dv = (v1[f] - v0[f]) * -i1 + (n >= 0 ? (v1[n] - v0[n]) * i1 : System.Numerics.Complex.Zero);
                        pontos[barra] += peso * -(dv / escala).Real / e0;
                        continue;
                    }
                    if (!indice.TryGetValue(barra + ".1", out int a) || !indice.TryGetValue(barra + ".2", out int b) ||
                        !indice.TryGetValue(barra + ".3", out int c)) continue;
                    if (pu0[a] <= 0 || pu0[b] <= 0 || pu0[c] <= 0) continue;   // barra desligada: a sonda não faria nada
                    var s = sobre ? sonda : -sonda;   // subtensão: a sonda injeta (gerador)
                    var iab = System.Numerics.Complex.Conjugate(s / (v0[a] - v0[b]));
                    var ibc = System.Numerics.Complex.Conjugate(s / (v0[b] - v0[c]));
                    var ica = System.Numerics.Complex.Conjugate(s / (v0[c] - v0[a]));
                    var variacao = ((v1[a] - v0[a]) * (ica - iab) + (v1[b] - v0[b]) * (iab - ibc) +
                                    (v1[c] - v0[c]) * (ibc - ica)) / escala;
                    pontos[barra] += peso * -variacao.Real / e0;
                }
            }
            circ.Solution.Tolerance = tolerancia;
            circ.Solution.ControlMode = modoControle;
        }
        return pontos;
    }

    // Potência da sonda nas barras monofásicas: a do menor modelo monofásico do catálogo
    static double KwSondaMonofasica =>
        Config.Catalogo.Where(m => m.Monofasica).OrderBy(m => m.Custo).Select(m => m.KW).FirstOrDefault(5);

    static System.Numerics.Complex[] Complexos(double[] reIm)
    {
        var v = new System.Numerics.Complex[reIm.Length / 2];
        for (int k = 0; k < v.Length; k++) v[k] = new(reIm[2 * k], reIm[2 * k + 1]);
        return v;
    }

    // Lê o estado atual do circuito (após SimularDia com pararNoPasso) e monta o perfil por distância.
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
        return new Perfil(nome, passoResolvido, pontos.Values.ToList(), trechos);
    }

    public void ExportarRelatoriosOpenDss(string pasta)
    {
        dss.Text.Command = $"Set DataPath=\"{pasta}\"";
        foreach (var cmd in new[] { "Export Voltages", "Export Currents", "Export Powers", "Export Losses", "Export Summary" })
            dss.Text.Command = cmd;
    }

    public static string NomeBarra(string no) => no.Split('.')[0].ToLowerInvariant();

    // Nó de neutro: os modelos da BDGD (padrão ANEEL) trazem o neutro explícito no nó 4, aterrado por
    // reator. A tensão dele fica perto de 0 pu e não é tensão de atendimento: fica fora do critério.
    static bool EhNeutro(string no)
    {
        int ponto = no.LastIndexOf('.');
        return ponto >= 0 && int.TryParse(no.AsSpan(ponto + 1), out int n) && n > 3;
    }

    // "808.2" -> [2]; "800" (sem nós explícitos) -> [1, 2, 3]; o neutro (nó 4 ou mais) não é fase
    static IEnumerable<int> FasesDoBus(string bus)
    {
        var nos = bus.Split('.').Skip(1).Select(int.Parse).Where(n => n is > 0 and <= 3).ToArray();
        return nos.Length > 0 ? nos : new[] { 1, 2, 3 };
    }
}
