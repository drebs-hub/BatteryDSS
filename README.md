# ProjetoDSS

Estudo de geração distribuída (GD) e baterias no OpenDSS. Para um alimentador, o programa:

1. simula o dia (24 h) **sem GD** (caso base);
2. aumenta a GD fotovoltaica (um PV por carga, proporcional ao kW dela) até alguma barra passar de
   1,05 pu: encontra a **hosting capacity** e o **ponto de quebra** (varredura + busca binária);
3. escolhe **baterias** (barra + modelo do catálogo) que eliminam a sobretensão **e** a subtensão
   com o **menor custo** (e, empatando, com menos baterias).

Com `--caso-real`, o passo 2 é pulado: as baterias resolvem as violações que o alimentador **já tem**
(veja [Caso real](#caso-real)).

O alimentador pode vir de um `.dss` qualquer ou direto da **BDGD da ANEEL** (`.gdb` ou o `.zip`
dos Dados Abertos), convertida para OpenDSS pela metodologia de perdas técnicas da ANEEL.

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

**Rede reparada do projeto BDGD.** O cadastro da BDGD costuma ter a rede partida (chaves que ilham consumidores,
trechos sem ligação): na Copel, a conversão própria perde alimentadores inteiros (o 876920010 sai com 0 consumidores,
34 mil elementos desconectados). O projeto [BDGD](https://github.com/ortolanu/BDGD) conserta essa conectividade e
grava a rede reparada num snapshot (`network.adjusted.bdgdnet`). Com o clone dele ao lado deste repositório
(`..\BDGD`), o alimentador passa a vir **dessa rede** (10.997 consumidores no 876920010), montado pelo próprio código
do BDGD: o snapshot é procurado em `Downloads\data` (a pasta baixada do projeto) ou indicado com `--rede <pasta>`;
`--rede nenhuma` volta à conversão própria. A BDGD informada precisa ser a mesma de onde o snapshot saiu. Nessa rede, a
GD existente (com `--gd-bdgd`) é dimensionada pela energia medida e a curva do PVGIS, e os reguladores recebem o
mesmo alvo automático (1,03 pu, ou o `--vreg-max`). Sem o clone, o ProjetoDSS compila sem essa entrada.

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

## Teste com nuvens

A otimização simula o dia em passos de 1 h com uma curva solar suave, e assim não vê a geração saltar com a
passagem de nuvens (ex.: 100 %, 20 %, 80 %, 30 % em poucos minutos). Esses saltos fazem a tensão oscilar e
os reguladores trocarem de tap muitas vezes (Reno et al., Sandia, IEEE PVSC 2016; ORNL, simulação de um ano em
passos de 1 min no OpenDSS). Por isso, ao fim, a solução é simulada em **passos de 1 minuto** com a geração
solar (PVSystem e a GD da BDGD) multiplicada por um perfil sintético de nuvens: trechos de céu claro e de
nuvem com duração sorteada (média de 8 e 5 min) e, em cada nuvem, 15 a 65 % da geração de céu claro. A mesma
nuvem cobre toda a GD ao mesmo tempo, então é um caso exigente.

São três simulações: sem nuvem com as baterias (a referência na mesma resolução), com nuvem sem as baterias e
com nuvem com as baterias. A saída mostra os minutos com sobre e subtensão, a maior variação de tensão de um
minuto para o outro, os minutos com variação rápida (acima de 3 % na MT ou 5 % na BT, IEEE 1547-2018) e as
operações de tap, e diz se a solução continua válida com as nuvens (`teste_nuvem.csv`; minuto a minuto em
`teste_nuvem_minutos.csv`), com o horário e o nó da pior tensão e da maior variação. Quando a maior variação
aparece também sem nuvem, a saída avisa que ela vem das baterias (que mudam de potência de uma vez), não das
nuvens. As baterias seguem o despacho horário (não reagem às nuvens); o volt-var age a cada minuto.

O teste leva de 20 s a uns 15 min conforme o tamanho da rede (12 min num alimentador da Copel com 11 mil
consumidores; a simulação sem baterias roda em paralelo). `--sem-nuvem` o desliga e `--semente-nuvem <n>` troca o perfil sintético. Com `--nuvem-arquivo <csv>`, o perfil
vem de uma medição (ex.: estações da rede SONDA, do INPE): o índice de céu claro (irradiância medida / de céu
claro, de 0 a 1), um valor por linha, 1440 valores (1 por minuto) ou 288 (5 min), 96 (15 min) etc.

## Resultados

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
  Nuvens.cs              perfil sintético de nuvens do teste final em passos de 1 minuto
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
```

## Créditos

A conversão BDGD → OpenDSS é um porte para C# do
[bdgd2opendss](https://github.com/PauloRadatz/bdgd2opendss), de Paulo Radatz e colaboradores
(licença MIT, veja THIRD_PARTY_NOTICES.md). As diferenças em relação ao original estão listadas
no início de `src/Bdgd/OpenDss/OpenDssExporter.cs`.
