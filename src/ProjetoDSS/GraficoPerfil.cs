using System.Text;
using System.Text.Json;

namespace ProjetoDSS;

// Gera um HTML autocontido (sem dependências) com o perfil de tensão x distância,
// no estilo do "Plot Profile" do OpenDSS: um trecho por fase de cada linha/transformador.
public static class GraficoPerfil
{
    // Até 3 cenários (as 3 primeiras cores da paleta são distinguíveis por daltônicos em qualquer par).
    // baterias: marcadas no eixo de distância, na posição da barra onde foram instaladas.
    public static void Gerar(string caminho, string subtitulo, Perfil[] perfis, IEnumerable<Bateria>? baterias = null)
    {
        if (perfis.Length > 3) throw new ArgumentException("No máximo 3 cenários por gráfico.");

        // bt: o nó usa o limite inferior da BT (PRODIST: 0,92 pu na BT, 0,93 na MT; iguais com --vmin)
        object Serie(Perfil p) => new
        {
            nome = p.Nome,
            pontos = p.Pontos.Select(x => new
            {
                b = x.Barra, f = x.Fase, x = Math.Round(x.DistKm, 3), y = Math.Round(x.Pu, 5),
                bt = Config.LimiteInferiorProdist(x.Barra) != Config.LimiteInferiorPu,
            }),
            trechos = p.Trechos.Select(t => new[] { Math.Round(t.X1, 3), Math.Round(t.Y1, 5), Math.Round(t.X2, 3), Math.Round(t.Y2, 5) }),
        };

        var distancia = perfis[0].Pontos.GroupBy(p => p.Barra).ToDictionary(g => g.Key, g => g.First().DistKm);
        var dados = new
        {
            subtitulo,
            limSup = Config.LimiteSuperiorPu,
            limInf = Config.LimiteInferiorPu,
            limInfBt = Config.VminUsuario ? Config.LimiteInferiorPu : Config.LimiteInferiorBtPu,
            series = perfis.Select(Serie),
            baterias = (baterias ?? []).GroupBy(b => b.Barra).Select(g => new
            {
                barra = g.Key,
                x = Math.Round(distancia[g.Key], 3),
                rotulo = string.Join(" + ", g.Select(b => b.Modelo.Id)),
            }),
        };

        // Quebras de linha sempre LF: o modelo é uma string do código-fonte, cujas quebras dependem do checkout
        string html = Modelo.Replace("\r\n", "\n").Replace("__DADOS__", JsonSerializer.Serialize(dados));
        File.WriteAllText(caminho, html, new UTF8Encoding(false));
    }

    const string Modelo = """
<!doctype html>
<html lang="pt-BR">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Perfil de tensão</title>
<style>
  :root {
    color-scheme: light;
    --page: #f9f9f7; --surface: #fcfcfb;
    --ink-1: #0b0b0b; --ink-2: #52514e; --muted: #898781;
    --grid: #e1e0d9; --axis: #c3c2b7; --border: rgba(11,11,11,0.10);
    --s1: #2a78d6; --s2: #eb6834; --s3: #1baf7a; --limite: #52514e;
  }
  @media (prefers-color-scheme: dark) {
    :root:not([data-theme="light"]) {
      color-scheme: dark;
      --page: #0d0d0d; --surface: #1a1a19;
      --ink-1: #ffffff; --ink-2: #c3c2b7; --muted: #898781;
      --grid: #2c2c2a; --axis: #383835; --border: rgba(255,255,255,0.10);
      --s1: #3987e5; --s2: #d95926; --s3: #199e70; --limite: #c3c2b7;
    }
  }
  :root[data-theme="dark"] {
    color-scheme: dark;
    --page: #0d0d0d; --surface: #1a1a19;
    --ink-1: #ffffff; --ink-2: #c3c2b7; --muted: #898781;
    --grid: #2c2c2a; --axis: #383835; --border: rgba(255,255,255,0.10);
    --s1: #3987e5; --s2: #d95926; --s3: #199e70; --limite: #c3c2b7;
  }
  * { box-sizing: border-box; }
  body { margin: 0; padding: 24px 16px; background: var(--page); color: var(--ink-1);
         font: 14px/1.45 system-ui, -apple-system, "Segoe UI", sans-serif; }
  main { max-width: 980px; margin: 0 auto; }
  h1 { font-size: 20px; margin: 0 0 4px; font-weight: 600; }
  .sub { color: var(--ink-2); margin: 0 0 16px; }
  .card { background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 16px; position: relative; }
  .legenda { display: flex; flex-wrap: wrap; gap: 8px 20px; margin-bottom: 8px; color: var(--ink-2); }
  .legenda span { display: inline-flex; align-items: center; gap: 8px; }
  .chave { width: 18px; height: 2px; border-radius: 1px; display: inline-block; }
  svg { width: 100%; height: auto; display: block; overflow: visible; }
  svg text { font-size: 12px; fill: var(--muted); font-variant-numeric: tabular-nums; }
  svg .rotulo-limite { fill: var(--ink-2); }
  #tip { position: absolute; pointer-events: none; opacity: 0; transition: opacity .1s;
         background: var(--surface); border: 1px solid var(--border); border-radius: 8px;
         box-shadow: 0 4px 16px rgba(0,0,0,.12); padding: 8px 10px; font-size: 13px; white-space: nowrap; }
  #tip .linha { display: flex; align-items: center; gap: 8px; color: var(--ink-2); }
  #tip .linha b { color: var(--ink-1); font-variant-numeric: tabular-nums; margin-left: auto; padding-left: 12px; }
  #tip .titulo { font-weight: 600; margin-bottom: 4px; }
  .ponto { width: 8px; height: 8px; border-radius: 50%; display: inline-block; }
  details { margin-top: 16px; }
  summary { cursor: pointer; color: var(--ink-2); }
  .tabela { overflow-x: auto; }
  table { border-collapse: collapse; margin-top: 8px; font-variant-numeric: tabular-nums; width: 100%; }
  th, td { text-align: right; padding: 4px 10px; border-bottom: 1px solid var(--grid); }
  th:first-child, td:first-child, th:nth-child(2), td:nth-child(2) { text-align: left; }
  th { color: var(--ink-2); font-weight: 600; }
  .viola { color: var(--limite); font-weight: 600; }
</style>
</head>
<body>
<main>
  <h1>Perfil de tensão ao longo do alimentador</h1>
  <p class="sub" id="sub"></p>
  <div class="card">
    <div class="legenda" id="legenda"></div>
    <svg id="grafico" role="img"></svg>
    <div id="tip"></div>
  </div>
  <details>
    <summary>Ver dados em tabela</summary>
    <div class="tabela"><table id="tabela"></table></div>
  </details>
</main>
<script>
const D = __DADOS__;
const fmt = (v, d) => v.toLocaleString('pt-BR', { minimumFractionDigits: d, maximumFractionDigits: d });
const FASE = ['A', 'B', 'C'];
const COR = ['var(--s1)', 'var(--s2)', 'var(--s3)'];

document.getElementById('sub').textContent =
  `${D.subtitulo} · cada linha é uma fase; degraus verticais são reguladores/transformadores`;

document.getElementById('legenda').innerHTML =
  D.series.map((s, i) => `<span><i class="chave" style="background:${COR[i]}"></i>${s.nome}</span>`).join('') +
  `<span><i class="chave" style="background:var(--limite)"></i>Limites ${D.limInfBt !== D.limInf
    ? `${fmt(D.limInf, 2)} (MT), ${fmt(D.limInfBt, 2)} (BT)` : fmt(D.limInf, 2)} e ${fmt(D.limSup, 2)} pu</span>` +
  (D.baterias.length ? `<span><svg style="width:12px;height:10px" viewBox="0 0 12 10"><path d="M6 0 L12 10 L0 10 Z" fill="var(--ink-2)"/></svg>Bateria instalada</span>` : '');

// ----- escalas -----
const W = 920, H = 460, M = { l: 56, r: 44, t: 12, b: 44 };
const todos = D.series.flatMap(s => s.pontos);
const passoBonito = alvo => { const p = 10 ** Math.floor(Math.log10(alvo)); return [1, 2, 5, 10].map(m => m * p).find(v => v >= alvo); };
const xPasso = passoBonito(Math.max(...todos.map(p => p.x)) / 6);
const xMax = Math.ceil(Math.max(...todos.map(p => p.x)) / xPasso) * xPasso;
const yLo = Math.floor((Math.min(D.limInf, D.limInfBt, ...todos.map(p => p.y)) - 0.005) * 100) / 100;
const viola = (v, bt) => v > D.limSup || v < (bt ? D.limInfBt : D.limInf);
const yHi = Math.ceil((Math.max(D.limSup, ...todos.map(p => p.y)) + 0.005) * 100) / 100;
const yPasso = (yHi - yLo) > 0.12 ? 0.02 : 0.01;
const X = v => M.l + v / xMax * (W - M.l - M.r);
const Y = v => H - M.b - (v - yLo) / (yHi - yLo) * (H - M.t - M.b);

let svg = '';
for (let v = yLo; v <= yHi + 1e-9; v += yPasso) {
  svg += `<line x1="${M.l}" x2="${W - M.r}" y1="${Y(v)}" y2="${Y(v)}" stroke="var(--grid)" stroke-width="1"/>`;
  svg += `<text x="${M.l - 8}" y="${Y(v) + 4}" text-anchor="end">${fmt(v, 2)}</text>`;
}
for (let v = 0; v <= xMax + 1e-9; v += xPasso)
  svg += `<text x="${X(v)}" y="${H - M.b + 18}" text-anchor="middle">${fmt(v, 0)}</text>`;
svg += `<line x1="${M.l}" x2="${W - M.r}" y1="${H - M.b}" y2="${H - M.b}" stroke="var(--axis)" stroke-width="1"/>`;
svg += `<text x="${(M.l + W - M.r) / 2}" y="${H - 6}" text-anchor="middle">Distância da subestação (km)</text>`;
svg += `<text transform="translate(14 ${(M.t + H - M.b) / 2}) rotate(-90)" text-anchor="middle">Tensão (pu)</text>`;

const limites = D.limInfBt !== D.limInf
  ? [[D.limSup, 'máx.', ''], [D.limInf, 'MT', ''], [D.limInfBt, 'BT', ' stroke-dasharray="4 3"']]
  : [[D.limSup, 'máx.', ''], [D.limInf, 'mín.', '']];
for (const [lim, nome, traco] of limites) {
  svg += `<line x1="${M.l}" x2="${W - M.r}" y1="${Y(lim)}" y2="${Y(lim)}" stroke="var(--limite)" stroke-width="1"${traco}/>`;
  svg += `<text class="rotulo-limite" x="${W - M.r + 8}" y="${Y(lim) + 4}">${nome}</text>`;
}

// ----- trechos (2px, uma linha por fase) -----
D.series.forEach((s, i) => {
  svg += `<g stroke="${COR[i]}" stroke-width="2" stroke-linecap="round">`;
  for (const [x1, y1, x2, y2] of s.trechos)
    svg += `<line x1="${X(x1)}" y1="${Y(y1)}" x2="${X(x2)}" y2="${Y(y2)}"/>`;
  svg += `</g>`;
});

// ----- marcadores só onde há violação (seleção, não um ponto em cada nó) -----
D.series.forEach((s, i) => {
  for (const p of s.pontos.filter(p => viola(p.y, p.bt)))
    svg += `<circle cx="${X(p.x)}" cy="${Y(p.y)}" r="5" fill="${COR[i]}" stroke="var(--surface)" stroke-width="2"/>`;
});

// ----- baterias: triângulo sobre o eixo x na distância da barra, com rótulo -----
// Rótulos de baterias próximas não cabem lado a lado: cada um sobe para a primeira fileira livre (largura estimada
// em 6,5 px por caractere), da esquerda para a direita.
// Os rótulos vão por último, por cima das linhas-guia (o halo da cor do fundo apaga a linha atrás do texto).
const fileiras = [];
let rotulos = '';
for (const b of D.baterias.slice().sort((a, c) => a.x - c.x)) {
  const bx = X(b.x), by = H - M.b, texto = `${b.barra} · ${b.rotulo}`, meia = texto.length * 3.25 + 4;
  let f = fileiras.findIndex(fim => fim < bx - meia);
  if (f < 0) f = fileiras.push(0) - 1;
  fileiras[f] = bx + meia;
  svg += `<path d="M${bx} ${by - 12} L${bx + 6} ${by - 2} L${bx - 6} ${by - 2} Z" fill="var(--ink-2)"/>`;
  if (f > 0) svg += `<line x1="${bx}" x2="${bx}" y1="${by - 13}" y2="${by - 14 - 14 * f}" stroke="var(--axis)" stroke-width="1"/>`;
  rotulos += `<text class="rotulo-limite" x="${bx}" y="${by - 16 - 14 * f}" text-anchor="middle" ` +
             `style="paint-order:stroke;stroke:var(--surface);stroke-width:4px">${texto}</text>`;
}
svg += rotulos;

// ----- camada de hover: um alvo por nó, maior que a marca -----
const chave = p => p.b + '.' + p.f;
const porNo = new Map();
D.series.forEach((s, i) => s.pontos.forEach(p => {
  if (!porNo.has(chave(p))) porNo.set(chave(p), { b: p.b, f: p.f, x: p.x, bt: p.bt, v: [] });
  porNo.get(chave(p)).v[i] = p.y;
}));
const nos = [...porNo.values()];
D.series.forEach((s, i) =>
  svg += `<circle id="foco${i}" r="5" fill="${COR[i]}" stroke="var(--surface)" stroke-width="2" visibility="hidden"/>`);
svg += `<rect id="area" x="${M.l}" y="${M.t}" width="${W - M.l - M.r}" height="${H - M.t - M.b}" fill="transparent"/>`;

const el = document.getElementById('grafico');
el.setAttribute('viewBox', `0 0 ${W} ${H}`);
el.setAttribute('aria-label', `Perfil de tensão por distância: ${D.series.map(s => s.nome).join(', ')}`);
el.innerHTML = svg;

const tip = document.getElementById('tip');
const card = tip.parentElement;
const focos = D.series.map((_, i) => document.getElementById('foco' + i));

el.addEventListener('mousemove', ev => {
  const pt = el.createSVGPoint(); pt.x = ev.clientX; pt.y = ev.clientY;
  const m = pt.matrixTransform(el.getScreenCTM().inverse());
  // nó mais próximo do cursor (distância em tela)
  let melhor = null, dMin = Infinity;
  for (const n of nos) for (const v of n.v) {
    if (v === undefined) continue;
    const d = Math.hypot(X(n.x) - m.x, Y(v) - m.y);
    if (d < dMin) { dMin = d; melhor = n; }
  }
  if (!melhor || dMin > 24) { esconder(); return; }
  melhor.v.forEach((v, i) => {
    focos[i].setAttribute('cx', X(melhor.x)); focos[i].setAttribute('cy', Y(v));
    focos[i].setAttribute('visibility', 'visible');
  });
  tip.innerHTML = `<div class="titulo">Barra ${melhor.b} · fase ${FASE[melhor.f - 1]}</div>` +
    `<div class="linha">Distância<b>${fmt(melhor.x, 2)} km</b></div>` +
    D.series.map((s, i) => `<div class="linha"><i class="ponto" style="background:${COR[i]}"></i>${s.nome}<b>${fmt(melhor.v[i], 4)} pu</b></div>`).join('');
  const r = card.getBoundingClientRect();
  let left = ev.clientX - r.left + 14, top = ev.clientY - r.top + 14;
  if (left + tip.offsetWidth > r.width) left = ev.clientX - r.left - tip.offsetWidth - 14;
  tip.style.left = left + 'px'; tip.style.top = top + 'px'; tip.style.opacity = 1;
});
const esconder = () => { tip.style.opacity = 0; focos.forEach(f => f.setAttribute('visibility', 'hidden')); };
el.addEventListener('mouseleave', esconder);

// ----- tabela -----
const linhas = nos.slice().sort((a, b) => a.x - b.x || a.b.localeCompare(b.b) || a.f - b.f);
const cls = (v, bt) => viola(v, bt) ? ' class="viola"' : '';
document.getElementById('tabela').innerHTML =
  `<tr><th>Barra</th><th>Fase</th><th>Distância (km)</th>${D.series.map(s => `<th>${s.nome} (pu)</th>`).join('')}</tr>` +
  linhas.map(n => `<tr><td>${n.b}</td><td>${FASE[n.f - 1]}</td><td>${fmt(n.x, 2)}</td>` +
    n.v.map(v => `<td${cls(v, n.bt)}>${fmt(v, 4)}</td>`).join('') + `</tr>`).join('');
</script>
</body>
</html>
""";
}
