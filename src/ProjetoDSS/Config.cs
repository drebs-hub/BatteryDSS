using System.Globalization;

namespace ProjetoDSS;

// Parâmetros da execução. Os valores abaixo são os padrões; o arquivo .dss e qualquer
// ajuste vêm da linha de comando (veja Config.Uso).
public static class Config
{
    public static string CaminhoDss { get; set; } = "";
    public static string PastaSaida { get; set; } = "";

    // ---------- Entrada pela BDGD (ANEEL) ----------
    // Se o arquivo informado for uma BDGD (pasta .gdb ou o .zip baixado da ANEEL), o alimentador é
    // convertido para .dss (metodologia do ProgGeoPerdas, porte do bdgd2opendss) e o master do dia
    // típico escolhido vira o CaminhoDss.
    public static string? CaminhoBdgd { get; set; }
    // Rede reparada do projeto BDGD (veja RedeBdgd): o snapshot usado no lugar da conversão própria. Sem --rede, é
    // procurado na pasta Downloads\data; --rede nenhuma desliga.
    public static string? RedeBdgd { get; set; }
    static string? redeInformada;
    public static string? Alimentador { get; set; }
    public static string TipoDia { get; set; } = "DU";       // DU (dia útil), SA (sábado) ou DO (domingo/feriado)
    public static int Mes { get; set; } = 1;
    public static bool IncluirGdBdgd { get; set; }           // a GD que já existe na BDGD entra no caso "sem GD"
    // GD da BDGD no pico solar: fração do POT_INST (o bdgd2opendss usa 1,0, a potência de placa; o pico real de um
    // sistema FV fica bem abaixo: a energia injetada medida da Copel, espalhada pela curva do PVGIS, dá ~0,57). fp 1.
    // Com 1,0, 9 de 9 alimentadores da Copel com GD testados não convergiam ao meio-dia; com 0,57, convergiram.
    public static double FracaoPicoGd { get; set; } = 0.57;
    // Rede reparada: a GD é dimensionada pela energia medida no mês, mesmo acima do POT_INST. Uma leitura acumulada
    // (faturamento de vários meses num só) gera pico maior que o inversor (Copel 841640005: 40 kW instalados viraram
    // 121,7 kWp em janeiro, num trafo de 10 kVA, e a barra foi a 1,24 pu). O pico fica limitado a este múltiplo do
    // POT_INST (o projeto BDGD usa 5; 1 = o inversor nunca injeta mais que a placa).
    public static double TetoGdRede { get; set; } = 1.0;
    public static bool AjustarFasesBt { get; set; } = true;  // corrige fases da BT inconsistentes no cadastro

    // Alvo dos reguladores (TEN_REG). Algumas distribuidoras cadastram um alvo acima do limite PRODIST (a Copel
    // usa 1,1), e a MT fica acima de 1,05 pu sem nenhuma GD: não sobra nada para estudar. Por padrão, só os
    // reguladores cadastrados ACIMA do limite superior passam a ter alvo = limite - 0,02 (1,03 pu); os demais
    // ficam como cadastrados. --vreg-max <pu> força outro alvo máximo; --vreg-max nenhum mantém o cadastro.
    public static double? VregMaxPu { get; set; }            // alvo máximo informado pelo usuário
    public static bool VregAutomatico { get; set; } = true;
    public const double FolgaVregAutomaticoPu = 0.02;

    // Elementos desligados logo após compilar (ex.: "Line.RBT_10800"): dado ruim da BDGD que impede a convergência
    public static string[] ElementosDesativados { get; set; } = [];

    // PRODIST Módulo 8, faixa adequada: 0,93–1,05 pu na média tensão (1 kV < V < 69 kV) e
    // ~0,92–1,05 pu na baixa tensão (ex.: 220/127 V -> 202–231 V). O limite inferior é escolhido
    // pela tensão de base de cada barra, a menos que --vmin force um valor único.
    public static double LimiteSuperiorPu { get; set; } = 1.05;

    // Tensão da fonte (pu) que substitui a do .dss. Na BDGD ela vem do TEN_OPE do alimentador, e a Copel
    // cadastra 1,00 pu, enquanto o barramento da subestação costuma operar mais alto (o programa BDGD usa
    // 1,03). O resultado depende muito disso: em 12 alimentadores da Copel, com 1,00 nenhum caso real foi
    // resolvido por baterias; com 1,03, nove foram. null = a do .dss.
    public static double? VFontePu { get; set; }
    public static double LimiteInferiorPu { get; set; } = 0.93;     // MT
    public static double LimiteInferiorBtPu { get; set; } = 0.92;   // BT
    public static bool VminUsuario { get; set; }

    // Tensão de base fase-fase (kV) de cada barra, preenchida pelo Simulador ao carregar o circuito
    public static Dictionary<string, double> KvBaseLL { get; } = new();

    static bool EhBt(string barra) => KvBaseLL.TryGetValue(barra, out double kv) && kv > 0 && kv < 1.0;

    // Limite PRODIST da barra (sem as exceções do caso base)
    public static double LimiteInferiorProdist(string barra) =>
        !VminUsuario && EhBt(barra) ? LimiteInferiorBtPu : LimiteInferiorPu;

    // PRODIST Módulo 8: abaixo destes valores a tensão é CRÍTICA (BT 220/127 V: < 0,87 pu; MT: < 0,90 pu).
    // Subtensão crítica já SEM GD é problema da rede (precisa de obra: reforço, troca de transformador),
    // não algo que uma bateria deva resolver: essas barras só não podem piorar (veja LimiteInferiorBase).
    public static double LimiteCriticoPu(string barra) => EhBt(barra) ? 0.87 : 0.90;
    public static bool ResolverSubtensaoCritica { get; set; }

    // Barras com subtensão crítica SEM GD: o limite delas passa a ser a tensão do caso base - folga
    public static Dictionary<string, double> LimiteInferiorBase { get; } = new();

    public static double LimiteInferior(string barra) =>
        Math.Min(LimiteInferiorProdist(barra), LimiteInferiorBase.GetValueOrDefault(barra, double.MaxValue));

    // Penetração de GD: fator x kW de cada carga (relativo ao tamanho do circuito, então vale para qualquer .dss)
    public static double PassoFator { get; set; } = 0.05;         // varredura grossa: +5% do kW de cada carga
    public static double FatorMaximo { get; set; } = 20.0;        // trava de segurança do laço
    public static double ToleranciaFator { get; set; } = 0.0025;  // precisão da busca binária (0,25% da carga)

    // Barras que não entram no critério de violação (fonte e secundário da subestação, cujas tensões
    // são impostas pelo .dss). Detectadas automaticamente, a menos que --ignorar seja informado.
    public static string[] BarrasIgnoradas { get; set; } = [];
    public static string[]? BarrasIgnoradasUsuario { get; set; }

    // Barras que já violam o limite superior SEM GD: o limite delas passa a ser a própria tensão
    // do caso base (a GD "quebra" o sistema se criar violação nova ou piorar uma existente).
    public static Dictionary<string, double> LimiteSuperiorBase { get; } = new();

    // Folga numérica do "não pode piorar": sem ela, 0,0001 pu de diferença (ruído de tap/LDC)
    // já contaria como quebra
    public static double ToleranciaPioraPu { get; set; } = 0.001;

    // Barras listadas no console em cada aviso (um alimentador da BDGD pode ter centenas)
    public const int MaxListadas = 15;

    public static double LimiteSuperior(string barra) =>
        Math.Max(LimiteSuperiorPu, LimiteSuperiorBase.GetValueOrDefault(barra, 0));

    // ---------- Etapa 3: baterias ----------

    // Catálogo padrão (BESS trifásico; kVA do inversor = kW). VALORES ILUSTRATIVOS (~R$ 2.300–2.800/kWh
    // instalado): use --catalogo para carregar cotações reais de um CSV (veja catalogo_baterias.csv).
    public static ModeloBateria[] Catalogo { get; set; } =
    [
        new("BESS-50",    50,   100,   280_000),
        new("BESS-100",  100,   200,   520_000),
        new("BESS-250",  250,   500, 1_200_000),
        new("BESS-500",  500,  1000, 2_300_000),
        new("BESS-1000", 1000, 2000, 4_400_000),
    ];

    // BATERIAS MONOFÁSICAS (--monofasicas): além das barras trifásicas, as barras de BT com 1 ou 2 fases
    // (ramais e pontas de rede monofásicos) recebem baterias monofásicas, ligadas entre a fase de menor
    // tensão e o neutro. Servem para a subtensão de um consumidor no fim de um ramal monofásico, que uma
    // bateria trifásica a montante só corrige elevando a tensão de uma região inteira. Se o catálogo não
    // tiver modelos monofásicos (coluna Fases = 1), entram os abaixo. VALORES ILUSTRATIVOS (~R$ 3.200/kWh).
    public static bool BateriasMonofasicas { get; set; }
    public static ModeloBateria[] CatalogoMonofasico { get; } =
    [
        new("BESS-M5",   5, 10, 35_000, Fases: 1),
        new("BESS-M10", 10, 20, 65_000, Fases: 1),
        new("BESS-M15", 15, 30, 95_000, Fases: 1),
    ];

    // Barras monofásicas candidatas (preenchido pelo Simulador): fase da bateria e se a barra tem neutro (nó 4)
    public static Dictionary<string, (int Fase, bool Neutro)> LigacaoMonofasica { get; } = new();

    // Modelo trifásico só em barra trifásica; monofásico só em barra monofásica
    public static bool Compativel(string barra, ModeloBateria m) => LigacaoMonofasica.ContainsKey(barra) == m.Monofasica;

    public const double ReservaPct = 20;        // SOC mínimo
    public const double EficienciaPct = 90;     // eficiência de carga e de descarga (cada uma)

    // ---------- Otimizador ----------
    // Critério: 1º menor CUSTO total, 2º menor NÚMERO de baterias. Não há limite de baterias por
    // padrão: a construção para quando nenhuma bateria reduz mais a violação, e a busca para no
    // limite de tempo ou ao fim das iterações.
    public static int MaxBaterias { get; set; } = 0;              // 0 = sem limite
    public static int CandidatasPorPasso { get; set; } = 30;      // barras avaliadas por passo (após a triagem)

    // PRIORIZAÇÃO (para simular menos): a triagem ordena as barras pela sensibilidade da tensão
    // (dV/dP e dV/dQ medidas por perturbação, como em Saini 2022 / Stecca 2020b) e, dentro de cada
    // modelo, o teste para depois de 'Paciencia' barras seguidas sem melhorar a melhor nota.
    public static int Paciencia { get; set; } = 4;                // 0 = testa todas as barras da lista
    // Sensibilidade ponderada no tempo: usa as N piores horas de sobretensão e as N piores de
    // subtensão, cada uma com peso proporcional à violação naquela hora.
    public static int HorasSensibilidade { get; set; } = 3;
    // Redes com mais candidatas que isto (alimentadores rurais têm milhares): uma conta linear da mesma
    // sensibilidade escolhe estas barras, e só elas passam pela sonda (veja Motores.Triagem). Nos testes
    // (Copel e IEEE 8500), as 90 melhores barras da sonda estavam sempre entre as 300 da conta linear.
    public static int PreSelecaoTriagem { get; set; } = 300;      // 0 = a sonda passa por todas
    public static int IteracoesLns { get; set; } = 15;            // reconstruções parciais (fuga de ótimo local)
    public static double TempoMaxMin { get; set; } = 30;          // limite de tempo da otimização
    public static int Semente { get; set; } = 1;                  // semente aleatória (resultado reproduzível)

    // Simulações em paralelo (um motor OpenDSS por thread). Não muda a resposta, só o tempo. Mais threads
    // nem sempre é melhor: os motores disputam a memória e o cache do processador. Num i7-12700 (20
    // threads lógicas), alimentador Copel: 1 thread 345 s, 4 threads 170 s, 8 threads 224 s, 20 threads 368 s.
    public static int Threads { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    // Inversor da bateria com controle volt-var (IEEE 1547): injeta reativo com tensão baixa e
    // absorve com tensão alta, sem gastar energia armazenada. A potência ativa tem prioridade.
    public static bool VoltVar { get; set; } = true;

    // CASO REAL: em vez de aumentar a GD até violar, aloca as baterias direto no caso base, para as violações
    // que o circuito já tem (com --gd-bdgd, inclusive as da GD que já existe na BDGD). A sobretensão do caso base
    // passa a ser resolvida em vez de só "não piorar"; a subtensão crítica segue a regra de sempre.
    public static bool CasoReal { get; set; }

    // RESOLUÇÃO DO DIA TÍPICO (minutos por passo): a simulação do dia, o despacho das baterias e a otimização usam
    // passos deste tamanho. A curva de carga da BDGD muda a cada 15 min: em passos de 1 h, o otimizador via só a carga
    // das horas cheias e não o pico do meio da hora (Copel 864920023: 3.678 kW às 19h e 3.970 kW às 19h30), e a
    // bateria parava bem antes dele. Padrão: 15 min para a BDGD e 60 min para um .dss qualquer (--resolucao). Cada
    // simulação do dia custa proporcionalmente aos passos (15 min = 4 vezes 1 h).
    public static int ResolucaoMin { get; set; } = 60;
    static int? resolucaoInformada;
    public static int Passos => 24 * 60 / ResolucaoMin;
    public static double PassoH => ResolucaoMin / 60.0;
    // Fim do passo (1 a Passos) como hora do dia: o passo 78 de 15 min é "19:30"
    public static string Relogio(int passo) => $"{passo * ResolucaoMin / 60:00}:{passo * ResolucaoMin % 60:00}";

    // TESTE DA SOLUÇÃO EM OUTROS DIAS: ao fim, a solução (dimensionada no dia típico, em passos de ResolucaoMin) é simulada em
    // passos de 1 minuto em dias diferentes dele: céu claro, parcialmente nublado, nublado e de carga leve (veja
    // Program.TestarDias). Leva de 1 a uns 30 min conforme o tamanho da rede (--sem-teste-dias desliga).
    public static bool TesteDias { get; set; } = true;

    // BATERIAS NUMA FALTA (veja Ilhamento): ao fim, quanto tempo cada bateria seguraria sozinha a sua ilha (o circuito
    // de BT do trafo ou o trecho entre chaves) se a falta começasse em cada passo do dia (--sem-ilhamento desliga)
    public static bool Ilhamento { get; set; } = true;
    // Baterias de uma rodada anterior (o baterias.csv dela): pula a otimização e só avalia essas (--avaliar)
    public static string? ArquivoBaterias { get; set; }

    // PRÉ-DIAGNÓSTICO (veja PreDiagnostico): antes da otimização, cancela os casos em que a violação está espalhada
    // pela rede (pedem obra) e lista os elementos problemáticos. --so-pre-diagnostico para depois dele.
    public static bool UsarPreDiagnostico { get; set; } = true;
    public static bool SoPreDiagnostico { get; set; }
    public static int SementeNuvem { get; set; } = 1;
    public static string? ArquivoNuvem { get; set; }                // perfil medido no lugar do sintético
    // As nuvens andam a VelocidadeNuvem (m/s; nuvens baixas, de 5 a 15 m/s) no rumo RumoNuvem (graus a partir do
    // norte, para onde vão; 90 = do oeste para o leste, o mais comum no Sul e Sudeste com o vento de oeste em altitude)
    public static double VelocidadeNuvem { get; set; } = 10;
    public static double RumoNuvem { get; set; } = 90;
    public static double TransmitanciaNublado { get; set; } = 0.3;  // dia nublado: fração da geração de céu claro
    // Dia de carga leve quando a rede não tem o master de domingo (fora da rede reparada e da conversão da BDGD)
    public static double MultCargaLeve { get; set; } = 0.75;

    // Multiplica a GD do ponto de quebra antes de alocar baterias (1.0 = exatamente no ponto de quebra).
    public static double MultiplicadorGdEtapa3 { get; set; } = 1.0;

    // Curva solar (irradiância normalizada, 24 horas)
    public const string CmdCurvaSolar = "New LoadShape.CurvaSolar npts=24 interval=1 " +
        "mult=(0 0 0 0 0 0.05 0.2 0.45 0.7 0.9 1 1 0.95 0.85 0.65 0.4 0.2 0.05 0 0 0 0 0 0)";

    public const string Uso = """
        Uso: ProjetoDSS <arquivo.dss> [opções]
             ProjetoDSS <BDGD.gdb | BDGD.gdb.zip> --alimentador <COD_ID> [opções]
           (pelo dotnet, na raiz do repositório: dotnet run --project src/ProjetoDSS -- <arquivo> [opções])

        O arquivo deve ser o .dss "mestre" do circuito (o que define o circuit, as cargas e o
        Set VoltageBases). Sem argumentos, o caminho é pedido no terminal.

        BDGD da ANEEL (pasta .gdb ou o .zip baixado dos Dados Abertos): o alimentador é convertido
        para .dss (metodologia de perdas técnicas da ANEEL, como no bdgd2opendss) em <saída>\dss e
        a análise roda sobre o master do dia típico escolhido.
          --alimentador <COD_ID>   alimentador (CTMT.COD_ID); sem ele, lista os alimentadores da BDGD
          --dia <DU|SA|DO>         dia típico: útil, sábado ou domingo/feriado (padrão DU)
          --mes <1-12>             mês da energia das cargas (padrão 1)
          --gd-bdgd                inclui a GD já existente na BDGD no caso "sem GD" (padrão: não inclui)
          --gd-pico <fração>       potência da GD da BDGD no pico solar, fração do POT_INST (padrão 0,57;
                                   1 = potência de placa, como o bdgd2opendss)
          --gd-teto <x>            rede reparada: pico da GD da BDGD (pela energia medida) limitado a x vezes
                                   o POT_INST (padrão 1; o projeto BDGD usa 5)
          --vreg-max <pu|nenhum>   alvo dos reguladores (TEN_REG). Padrão automático: os cadastrados acima
                                   de 1,05 pu (a Copel usa 1,1, o que deixa a MT acima do limite sem GD)
                                   passam a 1,03 pu, e os demais ficam como cadastrados. Com um valor,
                                   limita a ele os cadastrados acima dele; "nenhum" mantém o cadastro
          --sem-ajuste-fases       não corrige as fases da BT inconsistentes no cadastro (modelo igual ao
                                   do bdgd2opendss; alimentadores com esse defeito podem não convergir)
          --rede <pasta|nenhuma>   rede reparada do projeto BDGD (snapshot network.adjusted.bdgdnet, da mesma
                                   BDGD): o alimentador vem dela, com a conectividade consertada. Padrão:
                                   procura em Downloads\data; "nenhuma" usa a conversão própria do cadastro
          --desativar <e1,e2,...>  elementos desligados após compilar (ex.: Line.RBT_123), para contornar
                                   dado ruim que impede a convergência (vale também para um .dss qualquer)

        Opções:
          --saida <pasta>          pasta dos resultados (padrão: saida\<nome do arquivo>)
          --vmax <pu>              limite superior de tensão (padrão 1,05)
          --vmin <pu>              limite inferior único (padrão PRODIST: 0,93 em MT e 0,92 em BT)
          --folga <pu>             folga do "a GD não pode piorar" para barras que já violam sem GD
                                   (padrão 0,001 pu)
          --resolver-subtensao-critica  tenta resolver também a subtensão CRÍTICA que já existe sem GD
                                   (< 0,87 pu na BT, < 0,90 pu na MT). Padrão: essas barras só não podem
                                   piorar, porque pedem obra na rede e não bateria
          --vfonte <pu>            tensão da fonte (subestação) no lugar da do .dss / TEN_OPE da BDGD
                                   (ex.: 1,03; a Copel cadastra 1,00, o que costuma subestimar a tensão)
          --passo <fator>          incremento da GD na varredura, fração do kW das cargas (padrão 0,05)
          --ignorar <b1,b2,...>    barras fora do critério de violação (padrão: detecção automática
                                   da fonte e do secundário da subestação; "nenhuma" para não ignorar)
          --catalogo <arquivo.csv> catálogo de baterias: colunas Id;kW;kWh;Custo[;kVA[;Fases]] (padrão: interno)
          --monofasicas            também aloca baterias monofásicas nas barras de BT com 1 ou 2 fases
                                   (catálogo: modelos com Fases = 1; sem eles, 5, 10 e 15 kW ilustrativos)
          --multiplicador <x>      GD da etapa 3 = x vezes a GD do ponto de quebra (padrão 1,0)
          --caso-real              não adiciona GD: aloca baterias para as violações que o circuito já tem
                                   (sobre e subtensão do caso base; com --gd-bdgd, inclui a GD da BDGD)
          --sem-pre-diagnostico    otimiza sem perguntar mesmo quando o pré-diagnóstico diz que o caso é inviável
                                   com baterias (violação espalhada: 200 barras ou mais e 4 % das candidatas).
                                   Sem ela, o programa avisa e pergunta (num lote, sem terminal, pula)
          --so-pre-diagnostico     só o caso base e o pré-diagnóstico, sem otimizar (triagem rápida de casos)
          --sem-teste-dias         não faz o teste final da solução em outros dias (passos de 1 minuto: céu
                                   claro, parcialmente nublado, nublado e domingo; de 1 a uns 30 min conforme a rede)
          --avaliar <baterias.csv> não otimiza: avalia as baterias do baterias.csv de uma rodada anterior (colunas
                                   Barra e Modelo; modelos do catálogo em uso) no dia típico, na falta e nos outros dias
          --sem-ilhamento          não calcula a autonomia das baterias como gerador numa falta (a ilha de cada uma:
                                   o circuito de BT do trafo ou o trecho entre chaves; saída em ilhamento.csv)
          --semente-nuvem <n>      semente do perfil sintético do dia parcialmente nublado (padrão 1)
          --nuvem-arquivo <csv>    perfil medido no lugar do sintético: o índice de céu claro (0 a 1), um
                                   valor por linha, 1440 (1 por minuto) ou 288 (5 min), 96 (15 min) etc.
          --nuvem-vento <m/s>      velocidade das nuvens, que cobrem as usinas uma depois da outra (padrão 10)
          --nuvem-rumo <graus>     para onde as nuvens andam, a partir do norte (padrão 90: de oeste para leste)
          --nublado <x>            dia nublado: geração em x do céu claro o dia todo (padrão 0,3)

        Otimizador (1º menor custo, 2º menos baterias):
          --tempo-max <min>        limite de tempo da otimização (padrão 30)
          --candidatas <n>         barras avaliadas a cada passo, escolhidas pela triagem (padrão 30)
          --paciencia <n>          barras seguidas sem melhora antes de parar de testar um modelo,
                                   na ordem da sensibilidade (padrão 4; 0 = testa todas). Se nenhuma
                                   bateria ajudar, o passo é refeito testando todas antes de desistir
          --horas-sensibilidade <n> piores horas de sobre e de subtensão usadas na triagem (padrão 3)
          --resolucao <min>        passo do dia típico na simulação e no despacho das baterias: 15, 30 ou 60
                                   (padrão 15 na BDGD, cuja curva de carga é de 15 min, e 60 num .dss qualquer)
          --pre-selecao <n>        em redes com mais candidatas que isso, uma conta linear escolhe as n
                                   que passam pela triagem por sonda (padrão 300; 0 = sonda em todas)
          --iteracoes <n>          reconstruções parciais para escapar de ótimos locais (padrão 15)
          --max-baterias <n>       limite de baterias (padrão 0 = sem limite)
          --semente <n>            semente aleatória (padrão 1)
          --sem-voltvar            inversor da bateria sem controle de reativo (só potência ativa)
          --threads <n>            simulações em paralelo (padrão 4; 1 = uma por vez). Muda só o tempo,
                                   não o resultado. Acima de 4 costuma ficar MAIS lento (os motores
                                   disputam a memória do processador)
          --ajuda                  mostra esta ajuda
        """;

    // Lê os argumentos; devolve false (e explica o motivo) se a execução não deve continuar
    public static bool CarregarArgumentos(string[] args)
    {
        string? arquivo = null;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string Valor() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Falta o valor de {a}.");

                switch (a.ToLowerInvariant())
                {
                    case "--ajuda" or "-h" or "--help" or "/?":
                        Console.WriteLine(Uso);
                        return false;
                    case "--saida": PastaSaida = Path.GetFullPath(Valor()); break;
                    case "--vmax": LimiteSuperiorPu = Numero(Valor(), a); break;
                    case "--vfonte":
                        VFontePu = Numero(Valor(), a);
                        if (VFontePu is < 0.9 or > 1.1) throw new ArgumentException("--vfonte deve estar entre 0,9 e 1,1 pu.");
                        break;
                    case "--vmin": LimiteInferiorPu = LimiteInferiorBtPu = Numero(Valor(), a); VminUsuario = true; break;
                    case "--folga": ToleranciaPioraPu = Numero(Valor(), a); break;
                    case "--tempo-max": TempoMaxMin = Numero(Valor(), a); break;
                    case "--candidatas": CandidatasPorPasso = (int)Numero(Valor(), a); break;
                    case "--paciencia": Paciencia = (int)Numero(Valor(), a); break;
                    case "--pre-selecao": PreSelecaoTriagem = Math.Max(0, (int)Numero(Valor(), a)); break;
                    case "--horas-sensibilidade": HorasSensibilidade = Math.Max(1, (int)Numero(Valor(), a)); break;
                    case "--iteracoes": IteracoesLns = (int)Numero(Valor(), a); break;
                    case "--semente": Semente = (int)Numero(Valor(), a); break;
                    case "--sem-voltvar": VoltVar = false; break;
                    case "--threads": Threads = Math.Max(1, (int)Numero(Valor(), a)); break;
                    case "--passo": PassoFator = Numero(Valor(), a); break;
                    case "--resolucao":
                        resolucaoInformada = (int)Numero(Valor(), a);
                        if (resolucaoInformada is not (15 or 30 or 60)) throw new ArgumentException("--resolucao deve ser 15, 30 ou 60.");
                        break;
                    case "--max-baterias": MaxBaterias = (int)Numero(Valor(), a); break;
                    case "--caso-real": CasoReal = true; break;
                    case "--rede": redeInformada = Valor(); break;
                    case "--sem-pre-diagnostico": UsarPreDiagnostico = false; break;
                    case "--so-pre-diagnostico": SoPreDiagnostico = true; break;
                    case "--sem-teste-dias" or "--sem-nuvem": TesteDias = false; break;
                    case "--sem-ilhamento": Ilhamento = false; break;
                    case "--avaliar":
                        ArquivoBaterias = Path.GetFullPath(Valor());
                        if (!File.Exists(ArquivoBaterias)) throw new ArgumentException($"Arquivo não encontrado: {ArquivoBaterias}");
                        break;
                    case "--nuvem-vento": VelocidadeNuvem = Numero(Valor(), a); if (VelocidadeNuvem <= 0) throw new ArgumentException("--nuvem-vento deve ser maior que 0."); break;
                    case "--nuvem-rumo": RumoNuvem = Numero(Valor(), a); break;
                    case "--nublado": TransmitanciaNublado = Numero(Valor(), a); if (TransmitanciaNublado is <= 0 or > 1) throw new ArgumentException("--nublado deve estar entre 0 e 1."); break;
                    case "--semente-nuvem": SementeNuvem = (int)Numero(Valor(), a); break;
                    case "--nuvem-arquivo":
                        ArquivoNuvem = Path.GetFullPath(Valor());
                        Nuvens.Ler(ArquivoNuvem);   // erro no arquivo aparece já, não depois da otimização
                        break;
                    case "--multiplicador": MultiplicadorGdEtapa3 = Numero(Valor(), a); break;
                    case "--catalogo": Catalogo = LerCatalogo(Valor()); break;
                    case "--monofasicas": BateriasMonofasicas = true; break;
                    case "--alimentador": Alimentador = Valor(); break;
                    case "--dia":
                        TipoDia = Valor().ToUpperInvariant();
                        if (TipoDia is not ("DU" or "SA" or "DO")) throw new ArgumentException("--dia deve ser DU, SA ou DO.");
                        break;
                    case "--mes":
                        Mes = (int)Numero(Valor(), a);
                        if (Mes is < 1 or > 12) throw new ArgumentException("--mes deve estar entre 1 e 12.");
                        break;
                    case "--gd-bdgd": IncluirGdBdgd = true; break;
                    case "--gd-pico":
                        FracaoPicoGd = Numero(Valor(), a);
                        if (FracaoPicoGd is <= 0 or > 1) throw new ArgumentException("--gd-pico deve estar entre 0 e 1.");
                        break;
                    case "--gd-teto":
                        TetoGdRede = Numero(Valor(), a);
                        if (TetoGdRede <= 0) throw new ArgumentException("--gd-teto deve ser maior que 0.");
                        break;
                    case "--sem-ajuste-fases": AjustarFasesBt = false; break;
                    case "--resolver-subtensao-critica": ResolverSubtensaoCritica = true; break;
                    case "--vreg-max":
                        string vreg = Valor();
                        VregAutomatico = false;
                        if (vreg.Equals("nenhum", StringComparison.OrdinalIgnoreCase)) { VregMaxPu = null; break; }
                        VregMaxPu = Numero(vreg, a);
                        if (VregMaxPu is < 0.9 or > 1.1) throw new ArgumentException("--vreg-max deve estar entre 0,9 e 1,1 pu (ou \"nenhum\").");
                        break;
                    case "--desativar":
                        ElementosDesativados = Valor().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (ElementosDesativados.Any(e => !e.Contains('.')))
                            throw new ArgumentException("--desativar espera Classe.Nome (ex.: Line.RBT_123).");
                        break;
                    case "--ignorar":
                        string v = Valor();
                        BarrasIgnoradasUsuario = v.Equals("nenhuma", StringComparison.OrdinalIgnoreCase) ? []
                            : v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                               .Select(b => b.ToLowerInvariant()).ToArray();
                        break;
                    default:
                        if (a.StartsWith("--")) throw new ArgumentException($"Opção desconhecida: {a}");
                        if (arquivo is not null) throw new ArgumentException($"Mais de um arquivo informado: \"{arquivo}\" e \"{a}\".");
                        arquivo = a;
                        break;
                }
            }

            if (arquivo is null)
            {
                if (Console.IsInputRedirected) throw new ArgumentException("Informe o arquivo .dss.");
                Console.Write("Caminho do arquivo .dss (ou da BDGD .gdb/.zip): ");
                arquivo = Console.ReadLine()?.Trim().Trim('"');
                if (string.IsNullOrEmpty(arquivo)) throw new ArgumentException("Nenhum arquivo informado.");
            }

            string caminho = Path.GetFullPath(arquivo.TrimEnd('\\', '/'));
            if (Directory.Exists(caminho) || caminho.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(caminho) && !File.Exists(caminho)) throw new ArgumentException($"Arquivo não encontrado: {caminho}");
                CaminhoBdgd = caminho;   // o CaminhoDss sai da conversão (ConversaoBdgd ou RedeBdgd)
                if (redeInformada is null)
                    RedeBdgd = global::ProjetoDSS.RedeBdgd.Disponivel ? global::ProjetoDSS.RedeBdgd.Achar() : null;
                else if (!redeInformada.Equals("nenhuma", StringComparison.OrdinalIgnoreCase))
                {
                    if (!global::ProjetoDSS.RedeBdgd.Disponivel)
                        throw new ArgumentException("--rede: este ProjetoDSS foi compilado sem o projeto BDGD (clone em ..\\BDGD).");
                    RedeBdgd = global::ProjetoDSS.RedeBdgd.Achar(Path.GetFullPath(redeInformada))
                        ?? throw new ArgumentException($"--rede: não há network.adjusted.bdgdnet em {redeInformada}.");
                }
            }
            else
            {
                CaminhoDss = caminho;
                if (!File.Exists(CaminhoDss)) throw new ArgumentException($"Arquivo não encontrado: {CaminhoDss}");
                if (Alimentador is not null) throw new ArgumentException("--alimentador só vale para uma BDGD (.gdb ou .zip).");
                if (redeInformada is not null) throw new ArgumentException("--rede só vale para uma BDGD (.gdb ou .zip).");
            }
            ResolucaoMin = resolucaoInformada ?? (CaminhoBdgd is null ? 60 : 15);
            if (LimiteInferiorPu >= LimiteSuperiorPu) throw new ArgumentException("--vmin deve ser menor que --vmax.");
            if (PassoFator <= 0) throw new ArgumentException("--passo deve ser positivo.");
            if (ToleranciaPioraPu < 0) throw new ArgumentException("--folga não pode ser negativa.");
            if (MultiplicadorGdEtapa3 < 1) throw new ArgumentException("--multiplicador deve ser >= 1.");

            if (BateriasMonofasicas && !Catalogo.Any(m => m.Monofasica)) Catalogo = [.. Catalogo, .. CatalogoMonofasico];
            if (!Catalogo.Any(m => !m.Monofasica)) throw new ArgumentException("O catálogo precisa de ao menos um modelo trifásico.");

            if (PastaSaida == "")
                PastaSaida = Path.GetFullPath(Path.Combine("saida",
                    CaminhoBdgd is null ? Path.GetFileNameWithoutExtension(CaminhoDss) : Alimentador ?? "bdgd"));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or FormatException or IOException)
        {
            Console.WriteLine($"Erro: {e.Message}\n\n{Uso}");
            return false;
        }
    }

    // Aceita vírgula ou ponto decimal
    static double Numero(string s, string opcao) =>
        double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? v : throw new ArgumentException($"Valor inválido para {opcao}: {s}");

    // CSV com cabeçalho Id;kW;kWh;Custo[;kVA[;Fases]] (aceita ';' ou ',' como separador se o decimal for ponto)
    static ModeloBateria[] LerCatalogo(string caminho)
    {
        var linhas = File.ReadAllLines(caminho).Where(l => !string.IsNullOrWhiteSpace(l)).Skip(1);
        var modelos = linhas.Select(l =>
        {
            var c = l.Split(l.Contains(';') ? ';' : ',').Select(x => x.Trim()).ToArray();
            if (c.Length < 4) throw new FormatException($"Linha do catálogo com menos de 4 colunas: {l}");
            double kva = c.Length >= 5 && c[4] != "" ? Numero(c[4], "kVA") : 0;
            int fases = c.Length >= 6 && c[5] != "" ? (int)Numero(c[5], "Fases") : 3;
            if (fases is not (1 or 3)) throw new FormatException($"Fases deve ser 1 ou 3: {l}");
            return new ModeloBateria(c[0], Numero(c[1], "kW"), Numero(c[2], "kWh"), Numero(c[3], "Custo"), kva, fases);
        }).ToArray();
        if (modelos.Length == 0) throw new FormatException($"Catálogo vazio: {caminho}");
        return modelos;
    }
}
