'use strict';
// Página Saúde: cada pessoa que administra escolhe os números, os gráficos, a barra de baixo, o nome e as cores.
const reais = v => v.toLocaleString('pt-BR'), emGb = v => v == null ? 'Sem leitura' : `${reais(v)} GB`, somarCanais = f => painel.dvrs.reduce((n, d) => n + d.canais.filter(f).length, 0);
// [código, nome curto da barra, nome no cartão, valor]. Valor nulo esconde o cartão.
const NUMEROS = [
  ['gravando', 'GRAVANDO', 'Gravando', s => `${s.gravando} de ${s.paraGravar}`],
  ['gravacoes', 'DISCO USADO', 'Gravações', s => emGb(s.usadoGb)],
  ['gravado-hoje', 'HOJE', 'Gravado hoje', (s, e) => emGb(e.gravacoes.porDia[e.gravacoes.porDia.length - 1].gb)],
  ['protegidas', 'PROTEGIDAS', 'Protegidas da limpeza', s => emGb(s.protegidoGb)],
  ['compactacao', 'ECONOMIZADO', 'Compactação', (s, e, curto) => !s.compactacao ? null : curto ? emGb(s.compactacao.economiaGb) : `${emGb(s.compactacao.economiaGb)} economizados em ${s.compactacao.arquivos} arquivos desde que o servidor ligou. ${s.compactacao.situacao}`],
  ['livre', 'LIVRE', 'Livre no disco', s => emGb(s.livreGb)],
  ['dias', 'DIAS QUE CABEM', 'Dias que ainda cabem', s => s.diasRestantes == null ? 'Calculando' : reais(s.diasRestantes)],
  ['mais-antiga', 'MAIS ANTIGA', 'Gravação mais antiga', (s, e) => e.gravacoes.maisAntiga || 'Nenhuma'],
  ['arquivos', 'ARQUIVOS', 'Arquivos gravados', (s, e) => reais(e.gravacoes.arquivos)],
  ['dvrs', 'DVRS NA REDE', 'DVRs na rede', () => `${painel.dvrs.filter(d => d.online).length} de ${painel.dvrs.length}`],
  ['cameras', 'CÂMERAS', 'Câmeras cadastradas', () => somarCanais(() => true)],
  ['com-problema', 'COM PROBLEMA', 'Câmeras com problema', () => somarCanais(c => c.problema)],
  ['ao-vivo', 'VÍDEOS AO VIVO', 'Vídeos ao vivo', s => s.aoVivo.length],
  ['telas', 'TELAS ABERTAS', 'Vídeos abertos nas telas', (s, e) => e.telas],
  ['imagens', 'EM IMAGENS', 'Câmeras enviadas como imagens', (s, e) => e.imagens],
  ['tvs', 'TVS', 'TVs autorizadas', () => painel.tvs.length],
  ['pessoas', 'PESSOAS', 'Pessoas com acesso', () => painel.usuarios.length],
  ['avisos', 'AVISOS 24 H', 'Avisos nas últimas 24 horas', (s, e) => e.avisos],
  ['cpu', 'PROCESSADOR', 'Processador do servidor', (s, e) => e.cpu == null ? 'Calculando' : `${e.cpu}%`],
  ['memoria', 'MEMÓRIA', 'Memória do programa', s => `${reais(s.memoriaMb)} MB`],
  ['processos', 'PROCESSOS', 'Processos de vídeo', s => s.ffmpeg],
  ['rede', 'ENVIANDO', 'Vídeo enviado pela rede', (s, e) => e.redeMbps == null ? 'Calculando' : `${reais(e.redeMbps)} Mbps`],
  ['ligado', 'LIGADO HÁ', 'Ligado há', s => `${reais(s.horas)} h`],
  ['hora', 'HORA', 'Hora do servidor', s => s.hora],
  ['versao', 'VERSÃO', 'Versão', s => s.versao],
];
const BLOCOS = [['b-dias', 'Gravado por dia', blocoDias], ['b-espaco', 'Espaço por câmera', blocoEspaco], ['b-situacao', 'Situação das câmeras', blocoSituacao], ['b-ao-vivo', 'Vídeos ao vivo', blocoAoVivo], ['b-avisos', 'Últimos avisos', blocoAvisos]];
const PADRAO = {
  cards: ['gravando', 'gravacoes', 'livre', 'dias', 'protegidas', 'compactacao', 'cpu', 'memoria', 'processos', 'ligado', 'hora', 'b-dias', 'b-ao-vivo'],
  bar: ['gravando', 'dvrs', 'ao-vivo', 'processos', 'memoria', 'gravacoes', 'ligado'],
};
const numero = new Map(NUMEROS.map(n => [n[0], n])), bloco = new Map(BLOCOS.map(b => [b[0], b]));
let rascunho = null, montado = '';

const nomesCameras = () => new Map(canais().map(c => [chave(c), c.titulo]));
const vazio = texto => criar('p', texto, 'dica');
function blocoDias(s, e) {
  const dias = e.gravacoes.porDia, maior = Math.max(...dias.map(d => d.gb));
  if (!maior) return [vazio('Nenhuma gravação nos últimos 14 dias.')];
  const g = criar('div', undefined, 'grafico'); g.setAttribute('role', 'img'); g.setAttribute('aria-label', 'Gravado por dia: ' + dias.map(d => `${d.dia}, ${reais(d.gb)} GB`).join('; '));
  g.append(...dias.map(d => { const c = criar('div'), b = criar('i'); c.title = `${d.dia}: ${reais(d.gb)} GB`; b.style.height = `${d.gb ? Math.max(d.gb / maior * 100, 2) : 0}%`; const area = criar('span'); area.append(b); c.append(criar('b', d.gb ? reais(d.gb >= 10 ? Math.round(d.gb) : Math.round(d.gb * 10) / 10) : ''), area, criar('small', d.dia)); return c; }));
  return [g, criar('p', 'Em GB. O dia de hoje ainda não terminou.', 'dica')];
}
function blocoEspaco(s, e) {
  const nomes = nomesCameras(), lista = e.gravacoes.porCamera, maior = Math.max(...lista.map(c => c.gb), 0.01);
  if (!lista.length) return [vazio('Nenhuma gravação ainda.')];
  return lista.map(c => { const l = criar('div', undefined, 'medida'), faixa = criar('span'), b = criar('i'); b.style.width = `${c.gb / maior * 100}%`; faixa.append(b); l.append(criar('span', nomes.get(chave(c)) || 'Câmera excluída'), faixa, criar('b', emGb(c.gb))); return l; });
}
function blocoSituacao() {
  const lista = canais().filter(c => c.modo || c.problema);
  // As com problema vêm primeiro, porque são as que pedem atenção.
  return lista.length ? lista.sort((a, b) => b.problema - a.problema).map(c => { const i = item(c.titulo, c.estado || 'Fora do horário'); if (c.problema) i.querySelector('small').className = 'erro'; return i; }) : [vazio('Nenhuma câmera para gravar.')];
}
function blocoAoVivo(s) {
  const nomes = nomesCameras();
  return s.aoVivo.length ? s.aoVivo.map(v => item(nomes.get(chave(v)) || 'Câmera', `${v.estado} · ${v.telas} ${v.telas === 1 ? 'tela' : 'telas'} · ${v.hd ? 'HD' : 'Normal'}`)) : [vazio('Ninguém assistindo agora.')];
}
function blocoAvisos() { const a = painel.avisos.ultimos.slice(0, 8); return a.length ? a.map(x => item(x.texto, `${x.hora} · ${x.resultado}`)) : [vazio('Nenhum aviso desde que o servidor ligou.')]; }

/** Nome, tema e cor valem também na tela de entrada. */
function aplicarAparencia(a) {
  const raiz = document.documentElement;
  raiz.dataset.tema = a.theme; raiz.dataset.cor = a.color;
  document.querySelector('.marca-topo span').textContent = a.name || 'DvrNext';
  document.title = `${a.name || 'DvrNext'} · Administração`;
}

const escolhidos = () => rascunho || { cards: painel.aparencia.cards || PADRAO.cards, bar: painel.aparencia.bar || PADRAO.bar };

function desenharSaude() {
  const s = painel.saude, e = painel.estatisticas, { cards, bar } = escolhidos();
  if (!rascunho) aplicarAparencia(painel.aparencia);
  el('barra').replaceChildren(...bar.map(id => numero.get(id)).filter(Boolean).map(([, curto, , valor]) => [curto, valor(s, e, true)]).filter(([, v]) => v != null).map(([t, v]) => { const d = criar('span'); d.append(criar('small', t), criar('b', String(v))); return d; }));
  const numeros = cards.filter(id => numero.has(id) && (rascunho || numero.get(id)[3](s, e) != null)), blocos = cards.filter(id => bloco.has(id));
  // A página se atualiza a cada 5 segundos: só refaz os cartões quando eles mudam, para não perder o clique nem o foco.
  const novo = JSON.stringify([numeros, blocos, !!rascunho, !!s.problema]);
  if (novo !== montado) {
    montado = novo;
    const quadro = (id, nome, irmaos) => { const d = criar('div'); d.append(criar('dt', nome)); const v = criar('dd'); v.dataset.numero = id; d.append(v); if (rascunho && irmaos) d.append(controles(id, nome, irmaos)); return d; };
    el('numeros').replaceChildren(...(s.problema ? [quadro('problema', 'Problema no disco')] : []), ...numeros.map(id => quadro(id, numero.get(id)[2], numeros)));
    el('numeros').hidden = !el('numeros').children.length;
    el('blocos').replaceChildren(...blocos.map(id => { const d = criar('section', undefined, 'bloco'), topo = criar('div', undefined, 'bloco-topo'), corpo = criar('div', undefined, 'corpo'); corpo.dataset.bloco = id; topo.append(criar('h2', bloco.get(id)[1])); if (rascunho) topo.append(controles(id, bloco.get(id)[1], blocos)); d.append(topo, corpo); return d; }));
    desenharEscolhas();
  }
  for (const v of document.querySelectorAll('[data-numero]')) { const id = v.dataset.numero; v.textContent = id === 'problema' ? s.problema : numero.get(id)[3](s, e) ?? 'Desligada'; v.className = id === 'problema' || id === 'com-problema' && v.textContent !== '0' ? 'erro' : ''; }
  for (const c of document.querySelectorAll('[data-bloco]')) c.replaceChildren(...bloco.get(c.dataset.bloco)[2](s, e));
}

function controles(id, nome, irmaos) {
  const c = criar('div', undefined, 'controles'), i = irmaos.indexOf(id);
  const b = (texto, rotulo, acao, ligado) => { const x = criar('button', texto); x.type = 'button'; x.disabled = !ligado; x.title = rotulo; x.setAttribute('aria-label', `${rotulo}: ${nome}`); x.onclick = () => { acao(); desenharSaude(); const volta = document.querySelector(`[data-controle="${id}"] button:not(:disabled)`); if (volta) volta.focus(); }; return x; };
  const trocar = outro => { const a = rascunho.cards.indexOf(id), z = rascunho.cards.indexOf(outro); [rascunho.cards[a], rascunho.cards[z]] = [outro, id]; };
  c.dataset.controle = id;
  c.append(b('←', 'Mover para antes', () => trocar(irmaos[i - 1]), i > 0), b('→', 'Mover para depois', () => trocar(irmaos[i + 1]), i < irmaos.length - 1), b('×', 'Esconder', () => { rascunho.cards = rascunho.cards.filter(x => x !== id); }, true));
  return c;
}

function desenharEscolhas() {
  el('form-painel').hidden = !rascunho; el('personalizar').hidden = !!rascunho;
  if (!rascunho) return;
  const fora = [...BLOCOS, ...NUMEROS.map(n => [n[0], n[2]])].filter(([id]) => !rascunho.cards.includes(id));
  el('painel-mais').replaceChildren(...(fora.length ? fora.map(([id, nome]) => { const b = criar('button', `+ ${nome}`); b.type = 'button'; b.onclick = () => { rascunho.cards.push(id); desenharSaude(); }; return b; }) : [vazio('Tudo já está na página.')]));
  el('painel-barra').replaceChildren(...NUMEROS.map(([id, , nome]) => { const l = criar('label'), i = criar('input'); i.type = 'checkbox'; i.checked = rascunho.bar.includes(id); i.onchange = () => { rascunho.bar = i.checked ? [...rascunho.bar, id] : rascunho.bar.filter(x => x !== id); desenharSaude(); }; l.append(i, criar('span', nome)); return l; }));
}

function lerAparencia() { const f = document.getElementById('form-painel').elements; return { name: f.nome.value.trim(), theme: f.tema.value, color: f.cor.value, start: f.inicio.value }; }
function editarPainel(ligar) {
  if (ligar) {
    const atual = escolhidos(), a = painel.aparencia, f = el('form-painel').elements;
    f.nome.value = a.name; f.tema.value = a.theme; f.cor.value = a.color; f.inicio.value = a.start;
    rascunho = { cards: [...atual.cards], bar: [...atual.bar] };
  } else rascunho = null;
  montado = '';
  if (painel && !soAssiste()) desenharSaude();
}

(() => {
  const id = n => document.getElementById(n), form = id('form-painel');
  id('personalizar').onclick = () => { editarPainel(true); dizer('Use as setas para mudar a ordem e o × para esconder. Salve no fim da página.'); };
  id('cancelar-painel').onclick = () => { editarPainel(false); dizer(''); };
  id('padrao-painel').onclick = () => { form.elements.nome.value = ''; form.elements.tema.value = 'auto'; form.elements.cor.value = 'verde'; form.elements.inicio.value = 'dvrs'; rascunho = { cards: [...PADRAO.cards], bar: [...PADRAO.bar] }; aplicarAparencia(lerAparencia()); montado = ''; desenharSaude(); dizer('Este é o padrão. Salve para confirmar.'); };
  form.oninput = () => aplicarAparencia(lerAparencia());
  form.onsubmit = e => { e.preventDefault(); executar(form.querySelector('.principal'), async () => {
    const igual = (a, b) => JSON.stringify(a) === JSON.stringify(b);
    // Quem fica no padrão recebe as novidades das próximas versões.
    await pedir('POST', '/api/admin/aparencia', { ...lerAparencia(), cards: igual(rascunho.cards, PADRAO.cards) ? null : rascunho.cards, bar: igual(rascunho.bar, PADRAO.bar) ? null : rascunho.bar });
    rascunho = null; montado = ''; await atualizar(); dizer('Painel salvo.');
  }); };
})();

/** Situação das versões. Devolve o aviso para o alto da página quando há algo para instalar. */
function desenharAtualizacao() {
  const a = painel.atualizacao, u = a.ultimo, escolha = document.getElementById('modo-atualizacao'), texto = document.getElementById('situacao-atualizacao');
  if (document.activeElement !== escolha) escolha.value = a.modo;
  const madrugada = escolha.querySelector('[value=auto]'); madrugada.disabled = !a.instala;
  const partes = [`Versão ${painel.saude.versao}.`];
  if (a.instalando) partes.push(`Instalando a versão ${a.nova}. Esta página volta sozinha em alguns minutos.`);
  else if (a.erro) partes.push(a.erro);
  else if (a.nova) partes.push(`A versão ${a.nova} já saiu.`);
  else if (a.procurou) partes.push(`É a mais nova publicada. Última procura: ${a.procurou}.`);
  if (u && !a.instalando && (!u.ok || u.versao === painel.saude.versao)) partes.push(`Última atualização, em ${new Date(u.quando).toLocaleString('pt-BR')}${u.versao ? `, versão ${u.versao}` : ''}: ${u.texto}`);
  if (!a.instala) partes.push('Este servidor ainda não se atualiza sozinho. Rode o install.sh do pacote novo uma vez para ativar.');
  const junto = partes.join(' ');
  if (texto.textContent !== junto) texto.textContent = junto;
  if (!a.nova || a.instalando) return null;
  if (a.instala) return item(`A versão ${a.nova} está disponível`, 'A gravação e as telas param por cerca de um minuto. Se a versão nova não ligar, a atual volta.', botao('Atualizar agora', async () => { if (!confirm(`Atualizar para a versão ${a.nova} agora?`)) return; await pedir('POST', '/api/admin/atualizacao/instalar'); await atualizar(); }));
  const link = criar('a', 'Abrir a página'); link.href = a.pagina; link.target = '_blank'; link.rel = 'noopener';
  return item(`A versão ${a.nova} está disponível`, 'Baixe o pacote do servidor e rode o install.sh.', link);
}
(() => {
  const escolha = document.getElementById('modo-atualizacao');
  escolha.onchange = () => executar(null, async () => { await pedir('POST', '/api/admin/atualizacao/modo', { modo: escolha.value }); await atualizar(); dizer('Escolha salva.'); });
  const b = document.getElementById('procurar-atualizacao');
  b.onclick = () => executar(b, async () => { await pedir('POST', '/api/admin/atualizacao/procurar'); await atualizar(); });
})();
