"""Triagem de alimentadores para baterias a partir das auditorias do projeto BDGD.

Lê a pasta com uma auditoria por alimentador (a saída de `Bdgd.OpenDss audit`, uma subpasta <CTMT>/ com
bands.csv, loads.csv e branches.csv) e separa os casos em que baterias têm chance dos que pedem obra:

- porte: pelo menos --min-consumidores consumidores;
- subtensão tratável: pelo menos --min-sub consumidores abaixo da faixa PRODIST, e o pior acima de --pior-pu;
- violação concentrada: os 3 trafos com mais consumidores violados somam pelo menos --concentracao % deles;
- sem sobrecarga absurda nesses trafos (acima de --carga-max % é mais provável erro de cadastro, e a troca do
  trafo sai mais barata que qualquer bateria).

Grava um CSV com todos os alimentadores lidos e imprime o funil. Uso:
    python scripts/triagem_auditorias.py <pasta das auditorias> [--saida triagem.csv]
"""
import argparse
import collections
import csv
import os

csv.field_size_limit(10**8)


def bandas(pasta):
    """Consumidores, os abaixo e acima da faixa PRODIST e a pior tensão abaixo dela (todos os níveis)."""
    r = {'consumidores': 0, 'sub': 0, 'sobre': 0, 'pior_pu': None}
    for linha in csv.DictReader(open(os.path.join(pasta, 'bands.csv'), encoding='utf-8')):
        if linha['band'] != 'prodist' or linha['level'] != 'ALL' or linha['class'] != 'out':
            continue
        r['consumidores'] = int(linha['consumers'])
        if linha['event'] == 'under':
            r['sub'] = int(linha['affected'])
            r['pior_pu'] = float(linha['worst_pu']) if linha['worst_pu'] else None
        else:
            r['sobre'] = int(linha['affected'])
    return r


def pontos_quentes(pasta):
    """Consumidores violados por trafo (o último elemento do caminho que não é linha, chave ou ramal; MT se nenhum)."""
    por_trafo = collections.Counter()
    for linha in csv.DictReader(open(os.path.join(pasta, 'loads.csv'), encoding='utf-8')):
        if float(linha['shortfall']) <= 0:
            continue
        trafos = [e for e in linha['path'].split('>') if not e.startswith(('ss', 'un', 'ram', 'reg', 'REG'))]
        por_trafo['MT' if linha['level'] == 'MV' or not trafos else trafos[-1]] += 1
    return por_trafo


def carga_de_pico(pasta, elementos):
    """Carregamento de pico (%) de cada elemento pedido, pelo branches.csv."""
    carga = {}
    for linha in csv.DictReader(open(os.path.join(pasta, 'branches.csv'), encoding='utf-8')):
        if linha['element'] in elementos:
            carga[linha['element']] = float(linha['peak_load_pct'] or linha['load_pct'] or 0)
    return carga


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('pasta')
    p.add_argument('--saida', default='triagem.csv')
    p.add_argument('--min-consumidores', type=int, default=2000)
    p.add_argument('--min-sub', type=int, default=50)
    p.add_argument('--pior-pu', type=float, default=0.85)
    p.add_argument('--concentracao', type=float, default=60)
    p.add_argument('--carga-max', type=float, default=150)
    a = p.parse_args()

    linhas, funil = [], collections.Counter()
    for ctmt in sorted(os.listdir(a.pasta)):
        pasta = os.path.join(a.pasta, ctmt)
        if not os.path.exists(os.path.join(pasta, 'bands.csv')):
            continue
        b = bandas(pasta)
        funil['lidos'] += 1
        r = {'ctmt': ctmt, **b, 'pontos': 0, 'top3_pct': 0.0, 'carga_top3_pct': '', 'candidato': False}
        if b['sub'] > 0:
            funil['com subtensão'] += 1
        if b['sub'] > 0 and b['sobre'] > 0:
            funil['com subtensão e sobretensão'] += 1
        porte = b['consumidores'] >= a.min_consumidores
        tratavel = porte and b['sub'] >= a.min_sub and b['pior_pu'] is not None and b['pior_pu'] >= a.pior_pu
        if porte and b['sub'] >= a.min_sub:
            funil[f'porte >= {a.min_consumidores} e >= {a.min_sub} em subtensão'] += 1
        if tratavel:
            funil[f'... e pior >= {a.pior_pu} pu'] += 1
            quentes = pontos_quentes(pasta)
            top3 = quentes.most_common(3)
            violados = sum(quentes.values())
            r['pontos'] = len(quentes)
            r['top3_pct'] = round(100 * sum(n for _, n in top3) / violados, 1) if violados else 0.0
            carga = carga_de_pico(pasta, {e for e, _ in top3})
            r['carga_top3_pct'] = max(carga.values(), default=0.0)
            if r['top3_pct'] >= a.concentracao:
                funil[f'... e >= {a.concentracao:g} % nos 3 piores trafos'] += 1
                if r['carga_top3_pct'] <= a.carga_max:
                    funil[f'... e trafos até {a.carga_max:g} % de carga (candidatos)'] += 1
                    r['candidato'] = True
        linhas.append(r)

    with open(a.saida, 'w', newline='', encoding='utf-8') as f:
        w = csv.DictWriter(f, fieldnames=list(linhas[0]))
        w.writeheader()
        w.writerows(sorted(linhas, key=lambda r: (not r['candidato'], -r['sub'])))
    for etapa, n in funil.items():
        print(f'{n:6d}  {etapa}')
    print(f'\nCandidatos: {", ".join(r["ctmt"] for r in linhas if r["candidato"])}')
    print(f'Tabela completa em {a.saida}')


if __name__ == '__main__':
    main()
