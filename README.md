# BatteryDSS

**Alocação, dimensionamento e despacho de baterias (BESS) para regularizar a tensão de alimentadores reais
dentro do PRODIST (Módulo 8).** A rede vem direto da BDGD da ANEEL e é simulada no OpenDSS em passos de 15 min.
O programa escolhe a barra e o modelo de cada bateria com o menor custo e testa a solução em outros meses e dias.

![Perfil de tensão do alimentador 805880014 no pior horário, com as 5 baterias](docs/perfil_tensao_805880014.png)

*Alimentador 805880014 (Copel, 3.944 consumidores), fevereiro às 20h15, o pior horário de subtensão: a tensão de
cada barra pela distância até a subestação, sem e com as 5 baterias da solução. Os limites do PRODIST são 0,93 pu
na MT, 0,92 pu na BT e 1,05 pu.*

Para um alimentador, o programa:

1. simula o dia típico (96 passos de 15 min) e encontra as violações de tensão que ele **já tem**
   (`--caso-real`), ou aumenta a GD fotovoltaica até achar a **hosting capacity** (modo padrão);
2. escolhe **baterias** (barra + modelo do catálogo, trifásicas ou monofásicas na BT) que eliminam a
   sobretensão **e** a subtensão com o **menor custo**, e o despacho delas (carga, descarga e volt-var);
3. testa a solução em outros dias (nuvens, nublado, domingo, em passos de 1 minuto), em outros meses
   (`--avaliar`) e numa falta (ilhamento), e exporta as baterias para a auditoria independente do projeto BDGD.

O alimentador pode vir de um `.dss` qualquer ou direto da **BDGD da ANEEL** (`.gdb` ou o `.zip`
dos Dados Abertos), convertida para OpenDSS pela metodologia de perdas técnicas da ANEEL.

## Resultados

**Triagem da Copel.** As auditorias de tensão dos 1.934 alimentadores da Copel (feitas pelo projeto
[BDGD](https://github.com/ortolanu/BDGD)) passaram pelo funil de `scripts/triagem_auditorias.py`:

| Etapa | Alimentadores |
|---|---:|
| Auditados | 1.934 |
| Com consumidores em subtensão | 1.298 |
| Porte ≥ 2.000 consumidores e ≥ 50 em subtensão | 695 |
| … e pior tensão ≥ 0,85 pu (subtensão tratável, não obra) | 217 |
| … e ≥ 60 % dos violados em 3 trafos (violação concentrada) | 170 |
| … e esses trafos até 150 % de carga (sem erro de cadastro aparente) | **129 candidatos** |

**O melhor caso: 805880014 (3.944 consumidores, 13,8 kV).** Otimizado no pior mês (fevereiro) com
`--caso-real --mes 2 --vfonte 1.03 --gd-bdgd --monofasicas`, saem **5 baterias por R$ 420 mil**: uma de
50 kW / 100 kWh e quatro monofásicas de 5 kW / 10 kWh na BT. As mesmas baterias, com o despacho refeito
para a carga de cada mês, foram verificadas pela auditoria do projeto BDGD, que conta **todos** os consumidores:

| Mês | Consumidores fora da faixa (sem → com) | Pior tensão, pu (sem → com) | Consumidores com DRP > 3 % (sem → com) |
|---|---:|---:|---:|
| Jan | 0 → 0 | 0,921 → 0,938 | 0 → 0 |
| **Fev** | **150 → 0** | **0,892 → 0,921** | **59 → 0** |
| Mar | 40 → 0 | 0,912 → 0,934 | 0 → 0 |
| Abr | 0 → 0 | 0,921 → 0,938 | 0 → 0 |
| Mai | 37 → 0 | 0,917 → 0,935 | 0 → 0 |
| Jun | 69 → 0 | 0,902 → 0,928 | 40 → 0 |
| Jul | 54 → 0 | 0,905 → 0,929 | 40 → 0 |
| Ago | 102 → 0 | 0,894 → 0,924 | 40 → 0 |
| Set | 104 → 0 | 0,896 → 0,925 | 40 → 0 |
| Out | 54 → 0 | 0,906 → 0,930 | 36 → 0 |
| Nov | 111 → 0 | 0,895 → 0,924 | 40 → 0 |

Nenhum consumidor fica fora da faixa em nenhum mês, e os que gerariam compensação por DRP somam 295 no ano, contra 0
com as baterias. Dezembro ficou fora: a energia dele na BDGD é o dobro da de novembro (erro de dado). As baterias, o
resumo por mês e a triagem completa estão em [docs/resultados/](docs/resultados/).

## Como usar

Requer o .NET 10 (Windows x64).

```
dotnet run --project src/ProjetoDSS -- <arquivo.dss> [opções]
dotnet run --project src/ProjetoDSS -- <BDGD.gdb.zip>                          (lista os alimentadores)
dotnet run --project src/ProjetoDSS -- <BDGD.gdb.zip> --alimentador <COD_ID>   (converte e analisa)
```

`--ajuda` lista todas as opções (limites de tensão, catálogo de baterias, tempo da otimização,
dia típico e mês da BDGD, número de threads etc.). `src/ProjetoDSS/catalogo_baterias.csv` é um exemplo de catálogo
para `--catalogo`.

Desempenho: a otimização tem limite de 30 min (`--tempo-max`) e simula até 4 dias ao mesmo tempo
(`--threads`; mais que isso costuma ficar mais lento, porque os motores disputam a memória do
processador). O número de threads muda só o tempo, não o resultado. Com o volt-var dos inversores
(padrão), as simulações com baterias rodam uma de cada vez: o InvControl do OpenDSS falha de vez em
quando nos motores extras (`--sem-voltvar` libera o paralelismo). Em alimentadores com milhares de
barras, uma conta linear pré-seleciona as 300 mais promissoras para a triagem (`--pre-selecao`).

**Resolução do dia típico (`--resolucao`).** A curva de carga da BDGD tem 96 pontos (15 min), e o dia é simulado
nessa resolução: a simulação, o despacho das baterias e a otimização usam passos de 15 min (num `.dss` qualquer, 1 h).
Em passos de 1 h, o otimizador via só a carga das horas cheias. No 864920023 da Copel, ele via 3.678 kW às 19h e
3.622 kW às 20h, mas não o pico de 3.970 kW das 19h30: a bateria descarregava das 18h30 às 19h30 e parava bem antes
desse pico. A solução "resolvia" o dia típico e deixava intervalos fora do limite no teste em 1 minuto. Cada simulação
do dia custa proporcionalmente aos passos (15 min = 4 vezes 1 h); `--resolucao 60` volta ao passo horário.

**Rede reparada do projeto BDGD.** O cadastro da BDGD costuma ter a rede partida (chaves que ilham consumidores,
trechos sem ligação): na Copel, a conversão própria perde alimentadores inteiros (o 876920010 sai com 0 consumidores,
34 mil elementos desconectados). O projeto [BDGD](https://github.com/ortolanu/BDGD) conserta essa conectividade e
grava a rede reparada num snapshot (`network.adjusted.bdgdnet`). Com o clone dele ao lado deste repositório
(`..\BDGD`), o alimentador passa a vir **dessa rede** (10.997 consumidores no 876920010), montado pelo próprio código
do BDGD: o snapshot é procurado em `Downloads\data` (a pasta baixada do projeto) ou indicado com `--rede <pasta>`;
`--rede nenhuma` volta à conversão própria. A BDGD informada precisa ser a mesma de onde o snapshot saiu. Nessa rede, a
GD existente (com `--gd-bdgd`) é dimensionada pela energia medida e a curva do PVGIS, e os reguladores recebem o
mesmo alvo automático (1,03 pu, ou o `--vreg-max`). A energia medida às vezes é uma leitura acumulada: no 841640005,
uma GD de 40 kW virou 121,7 kWp em janeiro, num trafo de 10 kVA, e a barra foi a 1,24 pu. Por isso o pico da GD fica
limitado ao POT_INST (o inversor não injeta mais que a placa; o projeto BDGD só limita acima de 5 vezes); o programa
avisa quantas GD foram limitadas, e `--gd-teto <x>` muda o múltiplo. Sem o clone, o ProjetoDSS compila sem essa entrada.

Na BDGD, o cadastro de fases nem sempre é coerente (ramal numa fase que o trecho de BT não tem,
consumidor fase-neutro em ramal sem neutro, regulador com ligações diferentes em cada lado...). Isso
deixa condutores soltos no OpenDSS e o fluxo de potência não converge. A conversão corrige esses
casos e avisa quantos elementos ajustou; `--sem-ajuste-fases` gera o modelo sem o ajuste da BT
(igual ao bdgd2opendss). A lista completa das correções está no início de
`src/Bdgd/OpenDss/OpenDssExporter.cs`.

Dois cuidados com redes reais:

- **Subtensão crítica já sem GD** (PRODIST: < 0,87 pu na BT, < 0,90 pu na MT) pede obra na rede, não
  bateria. Essas barras ficam fora do que a otimização precisa resolver: só não podem piorar.
  `--resolver-subtensao-critica` faz o programa tentar resolvê-las também.
- **Alvo dos reguladores:** algumas distribuidoras cadastram `TEN_REG` alto (a Copel usa 1,1), e a MT
  fica acima de 1,05 pu sem nenhuma GD. Nesse caso a conversão limita automaticamente o alvo desses
  reguladores a 1,03 pu e avisa; os cadastrados até 1,05 pu ficam como estão. `--vreg-max <pu>`
  escolhe outro alvo máximo e `--vreg-max nenhum` mantém o cadastro.

## Caso real

```
dotnet run --project src/ProjetoDSS -- <BDGD.gdb.zip> --alimentador <COD_ID> --caso-real
```

Sem adicionar GD, o programa aloca baterias para a sobretensão e a subtensão do caso base. A
sobretensão que já existe precisa ser resolvida (no modo normal ela só "não pode piorar"); a
subtensão crítica segue a regra acima. Sem sobretensão, as baterias carregam nas horas de menor
demanda (madrugada) e descarregam nas de subtensão.

**Baterias monofásicas (`--monofasicas`):** na Copel, a subtensão mais comum é a de um consumidor
monofásico grande no fim de um ramal de BT. Uma bateria trifásica a montante só a corrige elevando a
tensão de uma região inteira (ex.: R$ 11,6 mi para uma barra no 861080007). Com a opção, as barras de BT
com 1 ou 2 fases também recebem baterias monofásicas (fase-neutro, na fase de menor tensão), e o mesmo
caso sai com uma bateria de 10 kW (R$ 65 mil). O catálogo pode trazer os modelos monofásicos na coluna
`Fases` (= 1); sem eles, entram modelos ilustrativos de 5, 10 e 15 kW.

Cuidados que apareceram nos testes com a Copel:

- **Tensão da subestação (`--vfonte`):** a BDGD da Copel cadastra a tensão de operação (TEN_OPE) em
  1,00 pu, e o barramento da subestação costuma operar mais alto. Em 12 alimentadores com subtensão, o
  caso real com a fonte em 1,00 pu não foi resolvido em nenhum; com `--vfonte 1.03` (o valor que o
  programa BDGD usa), nove foram. Escolha esse valor de propósito em qualquer estudo.
- **Subtensão o dia todo** (ex.: das 8h às 22h) pede muita energia: a bateria pode melhorar a tensão
  sem conseguir resolvê-la, porque precisa recarregar justamente nas poucas horas sem violação.
- **Subtensão em centenas de barras** (rede subdimensionada) pede obra (recondutoramento, regulador,
  trafo), não dezenas de baterias.
- **Reguladores:** a BDGD não traz a compensação de queda na linha dos reguladores. Com o alvo
  limitado a 1,03 pu (ou mantido em 1,1), a tensão perto deles pode não representar a operação real;
  para estudar o caso real, prefira alimentadores sem reguladores.
- **GD da BDGD (`--gd-bdgd`):** a GD existente entra com **57 % do POT_INST no pico solar** e fp 1
  (`--gd-pico`; o bdgd2opendss usa a potência de placa e fp 0,92, o que dobra a geração ao meio-dia e,
  na Copel, impedia a convergência). O POT_INST da GD de MT (UGMT) da Copel está em **W**: a conversão
  detecta isso pela energia anual da camada e divide por 1000. É a sobretensão diurna dessa GD que as
  baterias resolvem melhor (carregam ao meio-dia): três alimentadores da Copel com sobretensão saíram
  por R$ 130 a 350 mil. Ainda há trafos com mais GD cadastrada que a própria potência (ex.: 102 kW num
  trafo de 45 kVA); sem o desligamento dos inversores por sobretensão (NBR 16149), esses podem não
  convergir.

## Pré-diagnóstico

Antes da otimização (que pode levar 30 min), uma avaliação de segundos diz se o caso tem chance com baterias. Ela
**cancela a otimização** quando a violação está espalhada pela rede: 200 barras ou mais **e** ao menos 4 % das
barras candidatas em subtensão (fora a crítica pré-existente) ou em sobretensão. A regra foi calibrada em 60 casos
reais da Copel: os resolvidos tinham no máximo 79 barras em subtensão, e nenhum com 200 ou mais foi resolvido. Entre
50 e 200 barras, o caso é marcado como difícil e a otimização segue.

O pré-diagnóstico também lista os **elementos problemáticos** (`elementos_problematicos.csv`): trafos e linhas
acima da capacidade no pior horário de subtensão e no de sobretensão. Acima de 300 %, ou com barra abaixo de 0,6 pu,
o mais provável é erro de cadastro (ex.: GD maior que o trafo). Os indicadores ficam em `pre_diagnostico.csv`.
No 876920010, o resultado sai em 1,5 min em vez de 45. Num caso inviável, o programa avisa e **pergunta** se
deve otimizar mesmo assim (num lote, sem terminal para responder, pula a otimização). `--sem-pre-diagnostico` otimiza
sem perguntar;
`--so-pre-diagnostico` para depois dele, para triar muitos alimentadores rapidamente.

## Teste da solução em outros dias

As baterias são dimensionadas num dia só (o dia típico da BDGD, de céu claro, em passos de 15 min) e seguem o
despacho fixo dele. Um dia real é diferente: tem nuvem, dia encoberto, domingo com carga baixa. Por isso, ao
fim, a solução é simulada em **passos de 1 minuto** em quatro dias, sem e com as baterias:

| Dia | O que muda | O que testa |
| --- | --- | --- |
| Céu claro | nada (o dia típico em 1 minuto) | a referência |
| Parcialmente nublado | nuvens passando pelas usinas | variação rápida, reguladores |
| Nublado | geração a 30 % do céu claro o dia todo (`--nublado`) | baterias carregando sem sol (puxam da rede) |
| Domingo | a carga do dia típico DO da mesma rede, céu claro | o pior caso de sobretensão |

O domingo usa o master do dia DO ao lado do usado (`case_01_DU.dss` → `case_01_DO.dss`); sem ele, a carga
toda a 75 %. Rodando já com `--dia DO`, o domingo sai do teste.

**Nuvens.** O perfil parcialmente nublado alterna céu claro e nuvem com duração sorteada (média de 8 e 5 min) e,
em cada nuvem, 15 a 65 % da geração de céu claro (Reno et al., Sandia, IEEE PVSC 2016; Lave e Kleissl). As
nuvens **andam com o vento**: cada usina vê o mesmo céu com o atraso da distância na direção do vento
(`--nuvem-vento`, padrão 10 m/s; `--nuvem-rumo`, padrão 90°, de oeste para leste). Assim as usinas espalhadas
pelo alimentador são cobertas uma depois da outra e a soma da GD varia menos que cada usina, como num
alimentador real. A posição vem das coordenadas das barras (longitude e latitude da BDGD); sem elas, da
distância elétrica até a subestação. A nuvem não tem largura: usinas lado a lado na direção perpendicular ao
vento veem o mesmo céu, então a suavização é a menor possível para a distância.

**Como a violação é medida.** Além dos minutos com sobre e subtensão, o teste usa a medida do PRODIST
(Módulo 8): a tensão em regime é lida em médias de 10 minutos, então um pico de 1 ou 2 minutos pesa pouco. Para
cada dia saem os intervalos de 10 min (de 144) com algum nó fora dos limites e, no nó mais atingido, a % do dia
fora (a conta do DRP/DRC, cujo limite é 3 % no DRP; aqui num dia e sem separar precária de crítica). Saem também
a maior variação de tensão de um minuto para o outro, os minutos com variação rápida (acima de 3 % na MT ou 5 %
na BT, IEEE 1547-2018) e as operações de tap. Cada dia recebe um veredito com as baterias (resolvido, melhora,
não muda ou PIORA); a tabela fica em `teste_dias.csv` e o minuto a minuto em `teste_dias_minutos.csv`. Quando a
maior variação do dia nublado aparece também no céu claro, a saída avisa que ela vem das baterias (que mudam de
potência de uma vez), não das nuvens.

As baterias seguem o despacho fixo do dia típico em todos os dias (não reagem ao dia que acontece); o volt-var
age a cada minuto. O teste leva de 1 a uns 30 min conforme o tamanho da rede (as simulações com baterias e
volt-var rodam só no motor principal). `--sem-teste-dias` o desliga e `--semente-nuvem <n>` troca o perfil
sintético. Com `--nuvem-arquivo <csv>`, o perfil vem de uma medição (ex.: estações da rede SONDA, do INPE): o
índice de céu claro (irradiância medida / de céu claro, de 0 a 1), um valor por linha, 1440 valores (1 por
minuto) ou 288 (5 min), 96 (15 min) etc.

`--avaliar <baterias.csv>` pula a otimização e avalia as baterias de uma rodada anterior (o `baterias.csv` dela)
no dia típico, na falta e nos outros dias; serve para retestar uma solução com outra opção (ex.: outra `--resolucao`).

As baterias da solução também saem em `baterias.dss` (curvas de despacho, `Storage` e volt-var), para outra
ferramenta com a mesma rede dar `redirect` depois do circuito. A auditoria de alimentador do projeto BDGD aceita esse
arquivo em `--storage`, e os dois relatórios dela (sem e com baterias) comparam a mesma rede no mesmo dia:

```
Bdgd.OpenDss audit 823620054 --gdb <gdb> --snapshot network.adjusted.bdgdnet --adjusted --month 1 --day DU \
    --head-pu 1.03 --reg-pu 1.03 --out saida/823620054_auditoria/com_baterias --storage saida/823620054_15min/baterias.dss
```

O despacho é o do mês e dia da otimização (aqui, 01 DU): auditar outro mês testa a mesma bateria com outra carga.

## Baterias numa falta (ilhamento)

As baterias são compradas para a tensão, mas numa falta poderiam funcionar como gerador da parte da rede que fica
ligada a elas. Ao fim, o programa calcula **por quanto tempo** cada bateria da solução seguraria sozinha a sua
**ilha**, se a falta começasse em cada passo do dia típico:

- **A ilha:** as barras que continuam ligadas à bateria quando a proteção a montante abre. Na BT, é o circuito de BT
  do trafo; na MT, o trecho entre as chaves da BDGD (UNSE). Se não há chave até a subestação, é o alimentador inteiro.
- **Potência:** a carga da ilha (kW e kVA) precisa caber no inversor. Quando passa, a ilha cai (ou é preciso cortar
  carga), mesmo com energia sobrando.
- **Energia:** a que o despacho de tensão deixou armazenada naquele horário, até a reserva, sem recarga durante a falta.
  A GD dos consumidores fica fora da conta (pela NBR 16149, ela desliga quando a rede cai).

O resumo sai no console e o passo a passo em `ilhamento.csv` (`--sem-ilhamento` desliga). No 864920023, as duas
baterias de 50 kW / 100 kWh estão na BT, cada uma num circuito de 150 a 180 consumidores (carga média de 32 a 37 kW).
De manhã e à tarde, elas seguram a ilha por 1,5 a 2,5 h (a mediana é 1,5 h). Das 17h às 22h, não seguram nada: a carga da ilha
(55 a 68 kVA) passa do inversor, e a energia já foi gasta no suporte de tensão. O despacho de tensão e o de reserva
disputam a mesma energia, justamente no horário de ponta.

O que a conta **não** cobre, e que decide se o ilhamento é viável na prática:

- **Inversor formador de rede (grid-forming)**, que impõe tensão e frequência. O inversor comum (grid-following)
  só segue a rede e não forma uma ilha. Na BT, ele precisa ser a **4 fios**: as cargas são fase-neutro, e o modelo
  liga o BESS em delta.
- **Separação da ilha:** um dispositivo que a isole da rede em falta (sem ele, a bateria energiza o trafo pelo lado
  de BT e a MT até o fusível aberto, um risco para as equipes) e que a ressincronize para religar.
- **Proteção da ilha:** a corrente de curto do inversor é de 1 a 1,5 vez a nominal e não queima os fusíveis da BT.
  A ilha precisa de proteção própria.
- **Partida a frio:** ao energizar a ilha, a corrente de partida (motores, geladeiras) pode passar do inversor.
- **Regulação:** a GD de consumidor tem anti-ilhamento obrigatório. O ilhamento intencional de uma rede da
  distribuidora precisa de procedimento e de acordo com ela.

## Saídas

Os resultados ficam em `saida/<circuito ou alimentador>/`: comparações em CSV (abrem no Excel),
gráficos de perfil de tensão em HTML, a lista de baterias escolhidas e, para a BDGD, o circuito
convertido em `dss/`.

## Organização

```
src/ProjetoDSS/        o programa
  Program.cs             fluxo das etapas (caso base, varredura de GD, baterias, relatórios)
  Config.cs              parâmetros e linha de comando
  Simulador.cs           tudo que fala com o OpenDSS (dss_sharp): simulação do dia, sonda da triagem
  Motores.cs             simulações em paralelo (varredura, busca binária, triagem, baterias)
  OtimizadorBaterias.cs  escolha das baterias (construção gulosa, busca local, reconstruções)
  Modelos.cs             resultados, baterias e despacho
  Relatorios.cs          saídas no console e CSV
  PreDiagnostico.cs      avaliação rápida antes da otimização e elementos problemáticos
  Ilhamento.cs           autonomia das baterias como gerador numa falta (a ilha de cada uma)
  Nuvens.cs              céus do teste da solução em outros dias (nuvens com atraso por usina)
  GraficoPerfil.cs       gráfico HTML do perfil de tensão
  ConversaoBdgd.cs       entrada pela BDGD
  RedeBdgd.cs            entrada pela rede reparada do projeto BDGD (snapshot em Downloads\data ou --rede)
src/Bdgd/              leitura da BDGD (GDAL) e conversão de alimentadores para OpenDSS
  OpenDss/OpenDssExporter.cs           fluxo da conversão e leitura das tabelas
  OpenDss/OpenDssExporter.Topology.cs  elementos isolados, tensões da MT, entradas do ajuste de fases
  OpenDss/OpenDssExporter.Elements.cs  texto OpenDSS de cada elemento
  OpenDss/BtPhaseRepair.cs             ajuste das fases da BT inconsistentes no cadastro
  OpenDss/BdgdCodes.cs, DayTypes.cs    tabelas de códigos da BDGD e contagem de dias úteis/sábados/domingos
tests/Bdgd.Tests/      testes do conversor (dotnet test)
scripts/               triagem dos alimentadores a partir das auditorias do projeto BDGD
docs/                  imagem do README e resultados do caso 805880014 (baterias, resumo anual, triagem)
```

## Créditos

A conversão BDGD → OpenDSS é um porte para C# do
[bdgd2opendss](https://github.com/PauloRadatz/bdgd2opendss), de Paulo Radatz e colaboradores
(licença MIT, veja THIRD_PARTY_NOTICES.md). As diferenças em relação ao original estão listadas
no início de `src/Bdgd/OpenDss/OpenDssExporter.cs`.

O código deste repositório é distribuído sob a licença MIT (veja LICENSE).
