'use strict';
const el = id => document.getElementById(id);
let painel = null, aba = 'dvrs', editandoDvr = null, editandoTela = null, editandoUsuario = null, ordem = [], relogio = 0, configurado = true;
var hojeServidor = '';

function criar(tag, texto, classe) { const e = document.createElement(tag); if (texto !== undefined) e.textContent = texto; if (classe) e.className = classe; return e; }
function botao(texto, acao) { const b = criar('button', texto); b.type = 'button'; b.onclick = () => executar(b, acao); return b; }
function dizer(texto, erro) { const m = el('mensagem'); m.textContent = texto; m.hidden = !texto; m.className = erro ? 'erro' : ''; clearTimeout(relogio); if (texto && !erro) relogio = setTimeout(() => dizer(''), 6000); }

async function pedir(metodo, url, corpo) {
  let r;
  try { r = await fetch(url, { method: metodo, headers: corpo ? { 'Content-Type': 'application/json' } : {}, body: corpo && JSON.stringify(corpo) }); }
  catch { throw new Error('Sem conexão com o servidor.'); }
  const d = await r.json().catch(() => ({}));
  if (!r.ok) { if (r.status === 401 && painel) abrirAcesso(); throw new Error(d.erro || 'O pedido falhou.'); }
  return d;
}
async function executar(b, acao) {
  if (b) b.disabled = true;
  dizer('');
  try { await acao(); } catch (e) { dizer(e.message, true); } finally { if (b) b.disabled = false; }
}
function aoEnviar(id, acao) { const f = el(id); f.onsubmit = e => { e.preventDefault(); executar(f.querySelector('.principal, button:not([type=button])'), () => acao(f)); }; }

function item(titulo, detalhe, ...botoes) { const i = criar('div', undefined, 'item'), t = criar('div', titulo); if (detalhe) t.append(criar('small', detalhe)); i.append(t, ...botoes); return i; }
function lista(id, itens, vazio) { el(id).replaceChildren(...(itens.length ? itens : [criar('p', vazio, 'dica')])); }
const canais = () => painel.dvrs.flatMap(d => d.canais.map(c => ({ ...c, device: d.id, titulo: painel.dvrs.length > 1 ? `${d.nome} · ${c.nome}` : c.nome })));
const chave = c => `${c.device}:${c.channel ?? c.numero}`;

function mostrarAba(nome) {
  aba = nome;
  for (const s of document.querySelectorAll('main > section')) s.hidden = s.id !== nome;
  for (const b of document.querySelectorAll('#abas button')) b.dataset.aba === nome ? b.setAttribute('aria-current', 'page') : b.removeAttribute('aria-current');
}

const soAssiste = () => painel?.papel === 'user';

/** Quem só assiste vê as câmeras liberadas e, se puder, as gravações delas. */
function desenharPessoa() {
  lista('lista-cameras', canais().map(c => { const a = criar('a', 'Abrir em HD'); a.href = `/tv/~${c.device}-${c.numero}`; a.setAttribute('aria-label', `Abrir ${c.titulo} em HD`); return item(c.titulo, '', a); }), 'Nenhuma câmera liberada para você. Fale com quem cuida do servidor.');
  el('todas-cameras').hidden = !canais().length;
}

function desenhar() {
  if (soAssiste()) { desenharPessoa(); return; }
  lista('lista-dvrs', painel.dvrs.map(d => item(d.nome, `${d.endereco}:${d.porta} · ${d.canais.length} câmeras · ${d.online == null ? 'Verificando' : d.online ? 'Responde na rede' : 'Não responde na rede'}`,
    botao('Editar', () => editarDvr(d)),
    botao('Excluir', async () => { if (!confirm(`Excluir ${d.nome}? As gravações já feitas continuam no disco.`)) return; await pedir('DELETE', '/api/admin/dvr/' + d.id); if (editandoDvr === d.id) editarDvr(null); await atualizar(true); }))), 'Nenhum DVR ainda. Adicione o primeiro abaixo.');
  lista('lista-telas', painel.telas.map(t => {
    const abrir = criar('a', 'Abrir'); abrir.href = '/tv/' + t.slug; abrir.target = '_blank';
    return item(t.name, `${location.host}/tv/${t.slug} · ${t.cameras.length} câmeras`, abrir, botao('Editar', () => editarTela(t)),
      botao('Excluir', async () => { if (!confirm(`Excluir a tela ${t.name}?`)) return; await pedir('DELETE', '/api/admin/tela/' + encodeURIComponent(t.slug)); if (editandoTela === t.slug) editarTela(null); await atualizar(); }));
  }), 'Nenhuma tela ainda.');
  lista('lista-tvs', painel.tvs.map(t => item(t.nome, `Autorizada em ${t.desde}`, botao('Remover', async () => { if (!confirm(`Remover o acesso de ${t.nome}?`)) return; await pedir('DELETE', '/api/admin/tv/' + t.id); await atualizar(); }))), 'Nenhuma TV autorizada.');
  lista('lista-usuarios', painel.usuarios.map(u => item(u.nome, `${u.todas ? 'Todas as câmeras' : u.cameras.length === 1 ? '1 câmera' : u.cameras.length + ' câmeras'} · ${u.gravacoes ? 'Vê gravações' : 'Só ao vivo'}`, botao('Editar', () => editarUsuario(u)),
    botao('Excluir', async () => { if (!confirm(`Excluir ${u.nome}? O acesso dessa pessoa termina agora.`)) return; await pedir('DELETE', '/api/admin/usuario/' + u.id); if (editandoUsuario === u.id) editarUsuario(null); await atualizar(); }))), 'Nenhum usuário ainda.');
  el('ultima-copia').textContent = painel.copia ? `Última cópia baixada em ${painel.copia}.` : 'Nenhuma cópia foi baixada ainda.';
  lista('ultimos', painel.avisos.ultimos.map(a => item(a.texto, `${a.hora} · ${a.resultado}`, ...(a.ver ? [botao('Ver gravação', () => verGravacao(a.ver, true))] : []))), 'Nenhum aviso ainda.');
  const s = painel.saude;
  const cuidados = [];
  if (s.dataErrada) cuidados.push(item('Confira a data do servidor', s.dataErrada, botao('A data está certa', async () => { if (!confirm(`Hoje é ${painel.saude.hora}? Se a data estiver errada, gravações podem ser apagadas antes da hora.`)) return; await pedir('POST', '/api/admin/gravacao/data-certa'); await atualizar(); })));
  if (s.semDisco) cuidados.push(item('O disco das gravações não está conectado', 'Se ele não vai mais ser usado, a gravação pode continuar na mesma pasta, no disco do sistema.', botao('Gravar mesmo assim', async () => { await pedir('POST', '/api/admin/gravacao/usar-pasta'); await atualizar(); })));
  // O painel se atualiza sozinho: só troca os botões quando o aviso muda, para não perder um clique no meio.
  const nova = desenharAtualizacao();
  if (nova) cuidados.push(nova);
  const caixa = el('cuidados'), avisos = JSON.stringify([s.dataErrada, s.semDisco, nova && nova.textContent]);
  if (caixa.dataset.avisos !== avisos) { caixa.dataset.avisos = avisos; caixa.replaceChildren(...cuidados); caixa.hidden = !cuidados.length; }
  desenharSaude();
  for (const c of canais()) { const td = document.querySelector(`[data-situacao="${chave(c)}"]`); if (td) { td.textContent = c.estado || '—'; td.className = c.problema ? 'erro' : ''; } }
}

// Só refaz os formulários quando o cadastro muda, para não apagar o que está sendo digitado.
function desenharFormularios() {
  listarCamerasGravadas();
  if (soAssiste()) return;
  desenharAvisos();
  const g = painel.gravacao, f = el('form-gravacao').elements;
  if (painel.rodizio) { const fr = el('form-rodizio').elements; fr.ativo.checked = !!painel.rodizio.ativo; fr.segundos.value = String(painel.rodizio.segundos); }
  f.dias.value = g.dias; f.maximoGb.value = g.maximoGb; f.livreGb.value = g.livreGb; f.compactarDias.value = g.compactarDias; f.compactarAnalisar.checked = g.compactarAnalisar; el('pasta').textContent = g.pasta;
  const hora = m => `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`;
  el('cameras-gravacao').replaceChildren(...canais().map(c => {
    const tr = criar('tr'); tr.dataset.chave = chave(c);
    const escolha = (opcoes, valor, nome) => { const e = criar('select'); e.setAttribute('aria-label', `${nome}: ${c.titulo}`); opcoes.forEach(([v, t]) => { const o = criar('option', t); o.value = v; e.append(o); }); e.value = valor; return e; };
    const tempo = (valor, nome) => { const e = criar('input'); e.type = 'time'; e.value = hora(valor); e.required = true; e.setAttribute('aria-label', `${nome}: ${c.titulo}`); return e; };
    const modo = escolha([['0', 'Não'], ['1', 'Sempre'], ['2', 'Por horário']], c.modo, 'Gravar'), de = tempo(c.inicio, 'Início'), ate = tempo(c.fim, 'Fim'), hd = escolha([['1', 'HD'], ['', 'Normal']], c.hd ? '1' : '', 'Qualidade');
    const dias = criar('div', undefined, 'dias'); dias.setAttribute('role', 'group'); dias.setAttribute('aria-label', `Dias: ${c.titulo}`);
    ['domingo', 'segunda', 'terça', 'quarta', 'quinta', 'sexta', 'sábado'].forEach((d, i) => { const l = criar('label'), e = criar('input'); e.type = 'checkbox'; e.checked = !!(c.dias & 1 << i); e.setAttribute('aria-label', d); l.title = d; l.append(e, criar('span', d[0].toUpperCase())); dias.append(l); });
    const ligar = () => { de.disabled = ate.disabled = modo.value !== '2'; dias.querySelectorAll('input').forEach(e => { e.disabled = modo.value !== '2'; }); hd.disabled = modo.value === '0'; }; modo.onchange = ligar; ligar();
    const situacao = criar('td'); situacao.dataset.situacao = chave(c);
    tr.append(criar('td', c.titulo), ...[modo, dias, de, ate, hd].map(e => { const td = criar('td'); td.append(e); return td; }), situacao);
    return tr;
  }));
  editarTela(painel.telas.find(t => t.slug === editandoTela) || null);
  editarUsuario(painel.usuarios.find(u => u.id === editandoUsuario) || null);
}

function listarCamerasGravadas() {
  const camera = el('gv-camera'), antes = camera.value;
  camera.replaceChildren(...canais().map(c => { const o = criar('option', c.titulo); o.value = chave(c); return o; }));
  if ([...camera.options].some(o => o.value === antes)) camera.value = antes;
}

let papel = '';
async function atualizar(formularios) {
  const novo = await pedir('GET', papel === 'user' ? '/api/pessoa' : '/api/admin/painel');
  // Câmeras liberadas ou retiradas aparecem sem a pessoa entrar de novo.
  if (papel !== 'user' && painel && painel.saude.versao !== novo.saude.versao) { location.reload(); return; }
  if (papel === 'user' && painel && JSON.stringify(novo) !== JSON.stringify(painel)) formularios = true;
  painel = novo;
  if (papel === 'user') { mostrarAbas(); if (aba === 'assistir' && !painel.gravacoes) mostrarAba('cameras'); }
  if (formularios) desenharFormularios();
  desenhar();
}

function editarDvr(d) {
  const form = el('form-dvr'), f = form.elements; form.reset(); editandoDvr = d ? d.id : null;
  el('titulo-dvr').textContent = d ? `Editar ${d.nome}` : 'Adicionar DVR'; el('cancelar-dvr').hidden = !d;
  el('dica-dvr').textContent = d ? 'Deixe a senha vazia para manter a atual. Ao mudar IP, porta ou usuário, digite a senha de novo.' : 'O servidor testa a conexão e encontra os canais sozinho.';
  if (d) { for (const n of ['nome', 'fabricante', 'endereco', 'porta', 'usuario']) f[n].value = d[n]; f.nome.focus(); }
}

function editarUsuario(u) {
  const form = el('form-usuario'), f = form.elements; form.reset(); editandoUsuario = u ? u.id : null;
  el('titulo-usuario').textContent = u ? `Editar ${u.nome}` : 'Criar usuário'; el('cancelar-usuario').hidden = !u;
  el('dica-usuario').textContent = u ? 'Deixe a senha vazia para manter a atual. Com uma senha nova, a pessoa precisa entrar de novo.' : 'Use uma senha de 8 letras ou mais.';
  f.senha.required = !u;
  if (u) { f.nome.value = u.nome; f.todas.checked = u.todas; f.gravacoes.checked = u.gravacoes; }
  const marcadas = new Set(u ? u.cameras.map(chave) : []);
  const caixas = canais().map(c => { const l = criar('label'), i = criar('input'); i.type = 'checkbox'; i.value = chave(c); i.checked = marcadas.has(chave(c)); l.append(i, criar('span', c.titulo)); return l; });
  el('cameras-usuario').replaceChildren(...(caixas.length ? caixas : [criar('p', 'Adicione um DVR primeiro.', 'dica')]));
  el('escolher-cameras').hidden = f.todas.checked;
}

function editarTela(t) {
  const form = el('form-tela'), f = form.elements; form.reset(); editandoTela = t ? t.slug : null;
  el('titulo-tela').textContent = t ? `Editar ${t.name}` : 'Criar tela'; el('cancelar-tela').hidden = !t;
  ordem = t ? t.cameras.map(chave) : [];
  if (t) { f.nome.value = t.name; f.colunas.value = t.columns; f.hd.value = t.hd ? '1' : ''; f.imagens.checked = t.images; }
  const caixas = canais().map(c => {
    const l = criar('label'), i = criar('input'); i.type = 'checkbox'; i.checked = ordem.includes(chave(c));
    i.onchange = () => { ordem = ordem.filter(x => x !== chave(c)); if (i.checked) ordem.push(chave(c)); desenharOrdem(); };
    l.append(i, criar('span', c.titulo)); return l;
  });
  el('cameras-tela').replaceChildren(...(caixas.length ? caixas : [criar('p', 'Adicione um DVR primeiro.', 'dica')]));
  desenharOrdem();
}

function desenharOrdem() {
  const nomes = new Map(canais().map(c => [chave(c), c.titulo])), lista = el('lista-ordem');
  ordem = ordem.filter(k => nomes.has(k));
  el('ordem').hidden = ordem.length < 2;
  const mover = (de, para, seta) => { const [k] = ordem.splice(de, 1); ordem.splice(para, 0, k); desenharOrdem(); if (seta) { const b = lista.children[para].querySelectorAll('button'), alvo = b[seta === 'subir' ? 0 : 1]; (alvo.disabled ? b[seta === 'subir' ? 1 : 0] : alvo).focus(); } };
  lista.replaceChildren(...ordem.map((k, i) => {
    const li = criar('li'); li.draggable = true;
    const seta = (texto, nome, para) => { const b = criar('button', texto); b.type = 'button'; b.disabled = para < 0 || para >= ordem.length; b.setAttribute('aria-label', `${nome === 'subir' ? 'Subir' : 'Descer'} ${nomes.get(k)}`); b.onclick = () => mover(i, para, nome); return b; };
    li.append(criar('span', `${i + 1}. ${nomes.get(k)}`), seta('↑', 'subir', i - 1), seta('↓', 'descer', i + 1));
    li.ondragstart = e => { e.dataTransfer.setData('text/plain', String(i)); e.dataTransfer.effectAllowed = 'move'; li.className = 'arrastando'; };
    li.ondragend = () => { li.className = ''; };
    li.ondragover = e => e.preventDefault();
    li.ondrop = e => { e.preventDefault(); const de = Number(e.dataTransfer.getData('text/plain')); if (Number.isInteger(de) && de >= 0 && de < ordem.length && de !== i) mover(de, i); };
    return li;
  }));
}

function desenharAvisos() {
  const a = painel.avisos, f = el('form-avisos').elements;
  for (const n of ['delayMinutes', 'telegramChat', 'smtpHost', 'smtpPort', 'smtpUser', 'emailTo']) f[n].value = a[n];
  f.telegram.checked = a.telegram; f.email.checked = a.email; f.telegramToken.value = f.smtpPassword.value = '';
  f.telegramToken.placeholder = a.temToken ? 'Já salva' : ''; f.smtpPassword.placeholder = a.temSenha ? 'Já salva' : '';
  f.motion.checked = a.motion; f.motionPhoto.checked = a.motionPhoto; f.motionPause.value = a.motionPause; f.motionSensitivity.value = a.motionSensitivity;
  f.motionAllDay.checked = a.motionAllDay; f.publicUrl.value = a.publicUrl ?? location.origin;
  f.motionStart.value = deMinutos(a.motionStart); f.motionEnd.value = deMinutos(a.motionEnd);
  const marcadas = new Set(a.motionCameras.map(chave));
  el('cameras-movimento').replaceChildren(...canais().map(c => { const l = criar('label'), e = criar('input'); e.type = 'checkbox'; e.value = chave(c); e.checked = marcadas.has(e.value); l.append(e, ` ${c.titulo}`); return l; }));
  el('opcoes-movimento').hidden = !a.motion;
}
const deMinutos = m => `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`;
const emMinutos = t => { const [h, m] = t.split(':').map(Number); return h * 60 + m || 0; };
function lerAvisos() {
  const f = el('form-avisos').elements, r = {};
  for (const n of ['telegramToken', 'telegramChat', 'smtpHost', 'smtpUser', 'smtpPassword', 'emailTo']) r[n] = f[n].value;
  return { ...r, delayMinutes: Number(f.delayMinutes.value), smtpPort: Number(f.smtpPort.value) || 587, telegram: f.telegram.checked, email: f.email.checked,
    motion: f.motion.checked, motionPhoto: f.motionPhoto.checked, motionAllDay: f.motionAllDay.checked, publicUrl: f.publicUrl.value, motionStart: emMinutos(f.motionStart.value), motionEnd: emMinutos(f.motionEnd.value), motionPause: Number(f.motionPause.value), motionSensitivity: Number(f.motionSensitivity.value),
    motionCameras: [...document.querySelectorAll('#cameras-movimento input:checked')].map(i => separar(i.value)) };
}
const separar = k => { const [device, channel] = k.split(':').map(Number); return { device, channel }; };

function abrirAcesso() {
  painel = null; editarPainel(false); el('topo').hidden = el('barra').hidden = true; document.body.className = ''; mostrarAba(''); document.dispatchEvent(new Event('aba')); aba = 'dvrs';
  el('acesso').hidden = false; el('acesso').reset();
  el('acesso-titulo').textContent = configurado ? 'Entrar' : 'Criar a senha';
  el('acesso').querySelector('.principal, button').textContent = configurado ? 'Entrar' : 'Criar senha';
  el('acesso-texto').textContent = configurado ? 'O administrador entra com o usuário admin.' : 'Primeiro acesso: escolha a senha do usuário admin.';
  el('linha-repetir').hidden = configurado; el('linha-usuario').hidden = el('linha-manter').hidden = !configurado;
  const f = el('acesso').elements; f.repetir.required = !configurado; f.senha.autocomplete = configurado ? 'current-password' : 'new-password';
  (configurado && f.usuario.value !== 'admin' ? f.usuario : f.senha).focus();
}
function mostrarAbas() {
  for (const b of document.querySelectorAll('#abas button')) b.hidden = soAssiste() ? !(b.dataset.aba === 'cameras' || b.dataset.aba === 'assistir' && painel.gravacoes) : 'pessoa' in b.dataset;
  el('gv-proteger').hidden = el('gv-desproteger').hidden = el('gv-area-protegidos').hidden = soAssiste();
}
async function abrirPainel() {
  const estado = await pedir('GET', '/api/estado');
  papel = estado.papel; if (estado.hoje) hojeServidor = estado.hoje;
  await atualizar(true); mostrarAbas(); aba = soAssiste() ? 'cameras' : painel.aparencia.start;
  el('acesso').hidden = true; el('topo').hidden = false; el('barra').hidden = soAssiste(); document.body.className = 'dentro'; mostrarAba(aba); document.dispatchEvent(new Event('aba'));
  await seguirLink();
}

// Um aviso abre /admin#ver=<DVR>-<canal>-<dia>T<hora>. Sem login, o endereço espera a pessoa entrar.
async function verGravacao(marca, tocar) {
  const m = /^#ver=(\d+)-(\d+)-(\d{4}-\d\d-\d\d)T(\d\d)-(\d\d)-(\d\d)$/.exec(marca);
  if (!m) return;
  if (soAssiste() && !painel.gravacoes) throw new Error('Esta conta não pode ver gravações.');
  if (!canais().some(c => chave(c) === `${m[1]}:${m[2]}`)) throw new Error('Esta câmera não está liberada para você ou não existe mais.');
  mostrarAba('assistir'); document.dispatchEvent(new Event('aba'));
  await abrirGravacao(`${m[1]}:${m[2]}`, m[3], m[4] * 3600 + m[5] * 60 + Number(m[6]), tocar);
}
async function seguirLink() {
  const marca = location.hash;
  if (!marca.startsWith('#ver=') || !painel) return;
  history.replaceState(null, '', location.pathname);
  try { await verGravacao(marca, false); } catch (e) { dizer(e.message, true); }
}
addEventListener('hashchange', seguirLink);

aoEnviar('acesso', async form => {
  const f = form.elements;
  if (!configurado) { if (f.senha.value !== f.repetir.value) throw new Error('As senhas não são iguais.'); await pedir('POST', '/api/configurar', { senha: f.senha.value }); configurado = true; }
  else await pedir('POST', '/api/entrar', { usuario: f.usuario.value, senha: f.senha.value, manter: f.manter.checked });
  form.reset(); await abrirPainel();
});
aoEnviar('form-dvr', async form => {
  const f = form.elements;
  dizer('Conectando ao DVR…');
  const r = await pedir('POST', '/api/admin/dvr', { id: editandoDvr, nome: f.nome.value, endereco: f.endereco.value, porta: Number(f.porta.value), usuario: f.usuario.value, senha: f.senha.value, fabricante: f.fabricante.value });
  editarDvr(null); await atualizar(true); dizer(`DVR salvo com ${r.canais} câmeras.`);
});
aoEnviar('form-tela', async form => {
  const f = form.elements;
  const r = await pedir('POST', '/api/admin/tela', { slug: editandoTela, nome: f.nome.value, colunas: Number(f.colunas.value), hd: !!f.hd.value, imagens: f.imagens.checked, cameras: ordem.map(separar) });
  await atualizar(); editarTela(null); dizer(`Tela salva. Abra ${location.host}/tv/${r.slug} na TV.`);
});
aoEnviar('form-rodizio', async form => {
  const f = form.elements;
  await pedir('POST', '/api/admin/rodizio', { ativo: f.ativo.checked, segundos: Number(f.segundos.value) });
  await atualizar(); dizer('Rodízio salvo.');
});
aoEnviar('form-tv', async form => { const f = form.elements; await pedir('POST', '/api/admin/tv', { codigo: f.codigo.value, nome: f.nome.value }); form.reset(); dizer('TV autorizada. Ela abre em alguns segundos.'); setTimeout(() => painel && atualizar().catch(() => { }), 4000); });
aoEnviar('form-usuario', async form => {
  const f = form.elements, cameras = [...document.querySelectorAll('#cameras-usuario input:checked')].map(i => separar(i.value));
  if (!f.todas.checked && !cameras.length) throw new Error('Escolha pelo menos uma câmera.');
  const nome = f.nome.value;
  await pedir('POST', '/api/admin/usuario', { id: editandoUsuario, nome, senha: f.senha.value, todas: f.todas.checked, gravacoes: f.gravacoes.checked, cameras });
  await atualizar(); editarUsuario(null); dizer(`Usuário salvo. ${nome} entra em ${location.host}/admin.`);
});
el('form-usuario').elements.todas.onchange = e => { el('escolher-cameras').hidden = e.target.checked; };
el('cancelar-usuario').onclick = () => editarUsuario(null);
aoEnviar('form-senha', async form => {
  const f = form.elements;
  if (f.nova.value !== f.repetir.value) throw new Error('As senhas novas não são iguais.');
  await pedir('POST', '/api/admin/senha', { atual: f.atual.value, nova: f.nova.value }); form.reset(); dizer('Senha trocada.');
});
el('desconectar').onclick = () => executar(el('desconectar'), async () => { if (!confirm('Todos os outros computadores e celulares precisarão entrar de novo. Continuar?')) return; const r = await pedir('POST', '/api/admin/desconectar', {}); dizer(r.encerrados ? 'Os outros aparelhos foram desconectados.' : 'Nenhum outro aparelho estava conectado.'); });
aoEnviar('form-importar', async form => {
  const f = form.elements, arquivo = f.arquivo.files[0];
  if (arquivo.size > 200000) throw new Error('Este arquivo é grande demais para ser um cadastro do DvrNext.');
  const r = await pedir('POST', '/api/admin/importar', { arquivo: await arquivo.text(), senha: f.senha.value });
  form.reset(); await atualizar(true);
  dizer(`${r.novos} DVRs importados.${r.ignorados ? ` ${r.ignorados} já existiam ou usam conexão por nuvem.` : ''}`);
});
el('form-avisos').elements.motion.onchange = e => { el('opcoes-movimento').hidden = !e.target.checked; };
aoEnviar('form-copia', async form => {
  const f = form.elements;
  if (f.senha.value !== f.repetir.value) throw new Error('As senhas do arquivo não são iguais.');
  const r = await pedir('POST', '/api/admin/copia', { atual: f.atual.value, senha: f.senha.value });
  const link = criar('a'); link.href = URL.createObjectURL(new Blob([r.arquivo], { type: 'application/octet-stream' })); link.download = r.nome;
  document.body.append(link); link.click(); link.remove(); setTimeout(() => URL.revokeObjectURL(link.href), 60000);
  form.reset(); await atualizar(); dizer(`Cópia pronta: ${r.nome}. Guarde fora deste computador.`);
});
aoEnviar('form-restaurar', async form => {
  const f = form.elements, arquivo = f.arquivo.files[0];
  if (arquivo.size > 12000000) throw new Error('Este arquivo é grande demais para ser uma cópia do DvrNext.');
  if (!confirm('Tudo o que está configurado neste servidor será trocado pelo conteúdo do arquivo. As gravações ficam. Continuar?')) return;
  const corpo = { arquivo: await arquivo.text(), senha: f.senha.value };
  let r = await pedir('POST', '/api/admin/restaurar', corpo);
  if (r.pergunta) r = await pedir('POST', '/api/admin/restaurar', { ...corpo, limites: confirm(`${r.pergunta}\n\nOK: usar os limites da cópia, mesmo que apaguem vídeos.\nCancelar: restaurar o resto, manter os limites deste servidor e não apagar nada.`) ? 'copia' : 'atuais' });
  form.reset(); configurado = true; abrirAcesso();
  dizer(`Cópia de ${r.data} restaurada com ${r.dvrs === 1 ? '1 DVR' : r.dvrs + ' DVRs'}. Entre com a senha de administrador daquela época.`);
});
aoEnviar('form-avisos', async () => { await pedir('POST', '/api/admin/avisos', lerAvisos()); await atualizar(); desenharAvisos(); dizer('Avisos salvos.'); });
el('testar').onclick = () => executar(el('testar'), async () => { dizer('Enviando…'); await pedir('POST', '/api/admin/avisos/teste', lerAvisos()); dizer('Teste enviado. Confira se chegou.'); });
el('procurar').onclick = () => executar(el('procurar'), async () => {
  const achadas = await pedir('POST', '/api/admin/avisos/conversas', lerAvisos());
  if (!achadas.length) throw new Error('Nenhuma conversa encontrada. Mande uma mensagem ao robô e tente de novo.');
  el('conversas').replaceChildren(...achadas.map(c => { const b = criar('button', `Usar ${c.nome}`); b.type = 'button'; b.onclick = () => { el('form-avisos').elements.telegramChat.value = c.id; el('form-avisos').elements.telegram.checked = true; el('conversas').replaceChildren(); dizer(`Conversa com ${c.nome} escolhida. Salve os avisos.`); }; return b; }));
});
aoEnviar('form-gravacao', async form => {
  const f = form.elements, minutos = t => { const [h, m] = t.split(':').map(Number); return h * 60 + m; };
  const cameras = [...document.querySelectorAll('#cameras-gravacao tr')].map(tr => { const [modo, hd] = tr.querySelectorAll('select'), [de, ate] = tr.querySelectorAll('input[type=time]'), dias = [...tr.querySelectorAll('.dias input')].reduce((m, e, i) => m | (e.checked ? 1 << i : 0), 0);
    if (modo.value === '2' && !dias) throw new Error(`Escolha pelo menos um dia para ${tr.firstChild.textContent}.`);
    return { ...separar(tr.dataset.chave), mode: Number(modo.value), hd: !!hd.value, days: dias, start: minutos(de.value), end: minutos(ate.value) }; });
  const corpo = { dias: Number(f.dias.value), maximoGb: Number(f.maximoGb.value), livreGb: Number(f.livreGb.value), compactarDias: Number(f.compactarDias.value), compactarAnalisar: f.compactarAnalisar.checked, confirmado: false, cameras };
  const r = await pedir('POST', '/api/admin/gravacao', corpo);
  if (r.confirmar) { if (!confirm(r.confirmar + ' Continuar?')) return; await pedir('POST', '/api/admin/gravacao', { ...corpo, confirmado: true }); }
  await atualizar(true); dizer('Gravação salva.');
});
el('cancelar-dvr').onclick = () => editarDvr(null);
el('cancelar-tela').onclick = () => editarTela(null);
el('form-dvr').elements.fabricante.onchange = e => { const p = el('form-dvr').elements.porta; if (['37777', '34567'].includes(p.value)) p.value = e.target.value === 'jufeng' ? 34567 : 37777; };
el('sair').onclick = () => executar(el('sair'), async () => { await pedir('POST', '/api/sair', {}); abrirAcesso(); });
for (const b of document.querySelectorAll('#abas button')) b.onclick = () => { dizer(''); mostrarAba(b.dataset.aba); document.dispatchEvent(new Event('aba')); };
el('endereco-tv').textContent = location.host + '/tv';
setInterval(() => { if (painel && !document.hidden) atualizar().catch(e => dizer(e.message, true)); }, 5000);

(async () => {
  try {
    const e = await pedir('GET', '/api/estado');
    el('versao').textContent = e.versao; el('fonte').href = e.fonte; configurado = e.configurado; hojeServidor = e.hoje || hojeServidor; aplicarAparencia({ name: e.nome, theme: e.tema, color: e.cor });
    if (e.papel === 'admin' || e.papel === 'user') await abrirPainel(); else abrirAcesso();
  } catch (e) { dizer(e.message, true); }
})();
if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(() => { });
