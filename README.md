# ProjetoDSS

Estudo de geração distribuída (GD) e baterias no OpenDSS. Para um alimentador, o programa:

1. simula o dia (24 h) **sem GD** (caso base);
2. aumenta a GD fotovoltaica (um PV por carga, proporcional ao kW dela) até alguma barra passar de
   1,05 pu: encontra a **hosting capacity** e o **ponto de quebra** (varredura + busca binária);
3. escolhe **baterias** (barra + modelo do catálogo) que eliminam a sobretensão **e** a subtensão
   com o **menor custo** (e, empatando, com menos baterias).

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
dia típico e mês da BDGD etc.). `src/ProjetoDSS/catalogo_baterias.csv` é um exemplo de catálogo
para `--catalogo`.

Os resultados ficam em `saida/<circuito ou alimentador>/`: comparações em CSV (abrem no Excel),
gráficos de perfil de tensão em HTML, a lista de baterias escolhidas e, para a BDGD, o circuito
convertido em `dss/`.

## Organização

```
src/ProjetoDSS/        o programa
  Program.cs             fluxo das etapas (caso base, varredura de GD, baterias, relatórios)
  Config.cs              parâmetros e linha de comando
  Simulador.cs           tudo que fala com o OpenDSS (dss_sharp): simulação do dia, triagem por sonda
  OtimizadorBaterias.cs  escolha das baterias (construção gulosa, busca local, reconstruções)
  Modelos.cs             resultados, baterias e despacho
  Relatorios.cs          saídas no console e CSV
  GraficoPerfil.cs       gráfico HTML do perfil de tensão
  ConversaoBdgd.cs       entrada pela BDGD
src/Bdgd/              leitura da BDGD (GDAL) e conversão de alimentadores para OpenDSS
tests/Bdgd.Tests/      testes do conversor (dotnet test)
```

## Créditos

A conversão BDGD → OpenDSS é um porte para C# do
[bdgd2opendss](https://github.com/PauloRadatz/bdgd2opendss), de Paulo Radatz e colaboradores
(licença MIT, veja THIRD_PARTY_NOTICES.md). As diferenças em relação ao original estão listadas
no início de `src/Bdgd/OpenDss/OpenDssExporter.cs`.
