'use strict';
// Linha do tempo das gravações. Horários são segundos desde a meia-noite do dia escolhido, no relógio do servidor.
(() => {
  const DIA = 86400, video = el('gravado'), tela = el('gv-linha'), ctx = tela.getContext('2d');
  let trechos = [], movimento = [], dia = '', hoje = '', anterior = null, proximo = null, atual = null, posicao = 0, carga = 0;
  let janela = DIA, esquerda = 0, inicio = null, fim = null, querTocar = false, pulo = null;

  const limitar = (v, a, b) => Math.min(Math.max(v, a), b);
  const relogio = s => { s = Math.floor(limitar(s, 0, DIA - 1)); return [s / 3600, s / 60 % 60, s % 60].map(n => String(Math.floor(n)).padStart(2, '0')).join(':'); };
  const segundos = t => { const [h, m, s = 0] = t.split(':').map(Number); return h * 3600 + m * 60 + s; };
  const duracao = s => { s = Math.round(s); const h = Math.floor(s / 3600), m = Math.floor(s / 60) % 60; return h ? `${h} h ${m} min` : m ? `${m} min ${s % 60} s` : `${s} s`; };
  const base = () => { const { device, channel } = separar(el('gv-camera').value); return `device=${device}&channel=${channel}`; };
  const visivel = () => painel && !el('assistir').hidden;
  const vazio = texto => { el('gv-vazio').textContent = texto; };

  // ---- Dados ----

  async function carregar(outroDia, manter) {
    if (!el('gv-camera').value) { trechos = movimento = []; vazio('Adicione um DVR para gravar e assistir.'); desenhar(); return; }
    const vez = ++carga, pedido = outroDia || dia || el('gv-dia').value || window.hojeServidor || new Date().toLocaleDateString('sv-SE');
    const r = await pedir('GET', `/api/admin/linha?${base()}&dia=${pedido}`);
    if (vez !== carga) return;
    hoje = r.hoje;
    // Na primeira abertura, vai para o último dia que tem gravação.
    if (!dia && !r.trechos.length && r.anterior) { dia = r.anterior; await carregar(r.anterior); return; }
    dia = pedido; el('gv-dia').value = dia; trechos = r.trechos; movimento = r.movimento.filter(([a, b]) => trechos.some(t => b >= t.inicio && a < t.fim)); anterior = r.anterior; proximo = r.proximo;
    el('gv-mov-antes').hidden = el('gv-mov-depois').hidden = el('gv-leg-mov').hidden = !movimento.length;
    el('gv-anterior').disabled = !anterior; el('gv-proximo').disabled = !proximo;
    if (!manter) {
      parar(); inicio = fim = null; esquerda = 0;
      if (trechos.length) { posicao = Math.max(0, trechos[0].inicio); vazio('Toque na linha do tempo ou em Reproduzir.'); }
      else { posicao = 0; vazio('Sem gravação neste dia.'); }
      enquadrar();
    }
    resumir(); desenhar();
  }

  /** Usada pelos avisos: começa cinco segundos antes do movimento. */
  window.abrirGravacao = async (camera, outroDia, segundo, tocar) => {
    el('gv-camera').value = camera;
    await carregar(outroDia);
    if (dia !== outroDia || !trechos.length) { dizer('Não há mais gravação desse dia.', true); return; }
    if (el('gv-zoom').value === '86400') { el('gv-zoom').value = '3600'; }
    posicao = segundo; enquadrar(); ir(segundo - 5, tocar);
    el('gv-quadro').scrollIntoView({ block: 'nearest' });
  };

  async function protegidos() {
    if (soAssiste()) return;
    const nomes = new Map(canais().map(c => [chave(c), c.titulo]));
    lista('gv-protegidos', (await pedir('GET', '/api/admin/protegidos')).map(p => {
      const d = p.inicio.slice(0, 10), corpo = { device: p.device, channel: p.channel, inicio: p.inicio, fim: p.fim };
      return item(nomes.get(chave(p)) || 'Câmera removida', `${d.split('-').reverse().join('/')}, ${p.inicio.slice(11)} a ${p.fim.slice(11)} · ${p.mb.toLocaleString('pt-BR')} MB`,
        ...(nomes.has(chave(p)) ? [botao('Ver', async () => { el('gv-camera').value = chave(p); await carregar(d); ir(segundos(p.inicio.slice(11)), false); el('gv-quadro').scrollIntoView({ block: 'nearest' }); })] : []),
        botao('Tirar proteção', async () => { if (!confirm('Tirar a proteção? A limpeza automática poderá apagar estas gravações.')) return; await pedir('POST', '/api/admin/proteger', { ...corpo, proteger: false }); await Promise.all([protegidos(), carregar(null, true)]); }));
    }), 'Nada protegido.');
  }

  // ---- Reprodução: um arquivo por vez, passando sozinho para o próximo ----

  function parar() { querTocar = false; atual = null; pulo = null; video.pause(); video.removeAttribute('src'); video.load(); estado(); }
  function estado() { el('gv-tocar').textContent = querTocar ? 'Pausar' : 'Reproduzir'; }

  function abrir(t, segundo) {
    vazio('');
    if (!atual || atual.dia !== t.dia || atual.hora !== t.hora || atual.fim !== t.fim || video.error) {
      atual = t; pulo = segundo;
      // "v" muda quando o arquivo cresce; sem isso, o navegador reaproveita a cópia curta que já tinha.
      video.src = `/api/admin/arquivo?${base()}&dia=${t.dia}&hora=${encodeURIComponent(t.hora)}&v=${t.fim}`;
    } else if (video.readyState) video.currentTime = segundo; else pulo = segundo;
    video.playbackRate = Number(el('gv-velocidade').value);
    if (querTocar) video.play().catch(() => { });
    estado();
  }

  function ir(s, tocar) {
    s = limitar(s, 0, DIA - 1);
    if (tocar !== undefined) querTocar = tocar;
    let t = trechos.find(x => s >= x.inicio && s < x.fim);
    if (!t) {
      t = trechos.find(x => x.inicio > s);
      if (!t) { posicao = s; querTocar = false; video.pause(); estado(); vazio('Sem gravação depois deste horário.'); desenhar(); return; }
      if (t.inicio - s > 5) dizer(`Sem gravação às ${relogio(s)}. Pulei para ${relogio(t.inicio)}.`);
      s = t.inicio;
    }
    posicao = Math.max(s, 0); acompanhar(); abrir(t, posicao - t.inicio); desenhar();
  }

  video.addEventListener('loadedmetadata', () => { if (pulo != null) { video.currentTime = pulo; pulo = null; } video.playbackRate = Number(el('gv-velocidade').value); });
  video.addEventListener('timeupdate', () => { if (!atual || pulo != null) return; posicao = limitar(atual.inicio + video.currentTime, 0, DIA); acompanhar(); desenhar(); });
  video.addEventListener('ended', async () => {
    const ultimo = atual;
    if (!ultimo) return;
    let t = trechos.find(x => x.inicio > ultimo.inicio);
    if (!t && dia === hoje) {
      // O arquivo que ainda está sendo gravado cresceu desde que foi aberto.
      try { await carregar(null, true); } catch { /* a próxima atualização tenta de novo */ }
      if (atual !== ultimo) return;
      t = trechos.find(x => x.inicio > ultimo.inicio);
      const mesmo = trechos.find(x => x.dia === ultimo.dia && x.hora === ultimo.hora);
      if (!t && mesmo && mesmo.fim - posicao > 3) { abrir(mesmo, posicao - mesmo.inicio); return; }
    }
    if (t) { posicao = Math.max(0, t.inicio); abrir(t, Math.max(0, -t.inicio)); return; }
    querTocar = false; estado(); dizer('Fim das gravações deste dia.');
  });
  video.addEventListener('error', () => {
    if (!atual || !video.getAttribute('src')) return;
    querTocar = false; estado();
    vazio('O navegador não abriu esta gravação. Se a câmera usa H.265, baixe o trecho e assista em outro programa.');
  });

  // ---- Desenho ----

  function enquadrar() { janela = Number(el('gv-zoom').value); esquerda = limitar(janela === DIA ? 0 : posicao - janela / 2, 0, DIA - janela); }
  function acompanhar() { if (!arrasto && (posicao < esquerda || posicao > esquerda + janela)) esquerda = limitar(posicao - janela * 0.1, 0, DIA - janela); }

  function desenhar() {
    el('gv-compacto').hidden = !trechos.some(t => t.compactado && posicao >= t.inicio && posicao < t.fim);
    el('gv-relogio').textContent = trechos.length ? relogio(posicao) : '--:--:--';
    tela.setAttribute('aria-valuenow', String(Math.floor(posicao))); tela.setAttribute('aria-valuetext', relogio(posicao));
    const largura = tela.clientWidth, altura = tela.clientHeight, escala = window.devicePixelRatio || 1;
    if (!largura) return;
    if (tela.width !== Math.round(largura * escala)) { tela.width = Math.round(largura * escala); tela.height = Math.round(altura * escala); }
    ctx.setTransform(escala, 0, 0, escala, 0, 0); ctx.clearRect(0, 0, largura, altura);
    const cor = getComputedStyle(document.documentElement), tom = n => cor.getPropertyValue(n).trim(), x = s => (s - esquerda) / janela * largura, topo = 26, barra = altura - topo - 8;
    ctx.fillStyle = tom('--falha'); ctx.fillRect(0, topo, largura, barra);
    for (const t of trechos) {
      const a = Math.max(x(t.inicio), 0), b = Math.min(x(t.fim), largura);
      if (b <= 0 || a >= largura) continue;
      ctx.fillStyle = tom(t.protegido ? '--protegido' : '--gravado'); ctx.fillRect(a, topo, Math.max(b - a, 1), barra);
    }
    // Faixa fina no alto: o verde ou o laranja de baixo continua dizendo o que está gravado e protegido.
    ctx.fillStyle = tom('--movimento');
    for (const [de, ate] of movimento) { const a = Math.max(x(de), 0), b = Math.min(x(ate), largura); if (x(ate) >= 0 && a < largura) ctx.fillRect(a, topo, Math.max(b - a, 2), Math.round(barra / 3)); }
    const passo = [10, 30, 60, 300, 600, 1800, 3600, 7200, 10800, 21600].find(p => p / janela * largura >= 64) || 21600;
    ctx.font = '12px system-ui, sans-serif'; ctx.textAlign = 'center';
    for (let s = Math.ceil(esquerda / passo) * passo; s <= esquerda + janela; s += passo) {
      const texto = s === DIA ? '24:00' : relogio(s).slice(0, passo < 60 ? 8 : 5), meio = ctx.measureText(texto).width / 2;
      ctx.fillStyle = tom('--linha'); ctx.fillRect(x(s), topo - 6, 1, 6);
      ctx.fillStyle = tom('--suave'); ctx.fillText(texto, limitar(x(s), meio + 2, largura - meio - 2), 15);
    }
    if (inicio != null || fim != null) {
      const a = x(inicio ?? fim), b = x(fim ?? inicio);
      ctx.fillStyle = tom('--texto'); ctx.globalAlpha = 0.22; ctx.fillRect(a, topo, b - a, barra); ctx.globalAlpha = 1;
      for (const m of [inicio, fim]) if (m != null) ctx.fillRect(x(m) - 1, topo - 4, 2, barra + 8);
    }
    ctx.fillStyle = tom('--erro'); ctx.fillRect(x(posicao) - 1, topo - 8, 3, barra + 14);
  }

  // ---- Linha: tocar vai ao horário, arrastar move, a roda aproxima ----

  let arrasto = null;
  tela.onpointerdown = e => { arrasto = { x: e.clientX, esquerda, moveu: false }; tela.setPointerCapture(e.pointerId); };
  tela.onpointermove = e => {
    if (!arrasto) return;
    const dx = e.clientX - arrasto.x;
    if (Math.abs(dx) > 5) arrasto.moveu = true;
    if (arrasto.moveu) { esquerda = limitar(arrasto.esquerda - dx / tela.clientWidth * janela, 0, DIA - janela); desenhar(); }
  };
  tela.onpointerup = e => {
    const a = arrasto; arrasto = null;
    if (a && !a.moveu) { dizer(''); ir(esquerda + (e.clientX - tela.getBoundingClientRect().left) / tela.clientWidth * janela, true); }
  };
  tela.onpointercancel = () => { arrasto = null; };
  tela.addEventListener('wheel', e => {
    e.preventDefault();
    const f = (e.clientX - tela.getBoundingClientRect().left) / tela.clientWidth, alvo = esquerda + f * janela, opcoes = [600, 3600, 21600, DIA];
    janela = opcoes[limitar(opcoes.indexOf(janela) + Math.sign(e.deltaY), 0, 3)];
    el('gv-zoom').value = String(janela); esquerda = limitar(alvo - f * janela, 0, DIA - janela); desenhar();
  }, { passive: false });
  tela.onkeydown = e => {
    const passo = { ArrowLeft: -10, ArrowRight: 10, PageDown: -300, PageUp: 300 }[e.key] * (e.shiftKey ? 6 : 1);
    if (e.key === 'Home' && trechos.length) ir(trechos[0].inicio); else if (e.key === 'End' && trechos.length) ir(trechos[trechos.length - 1].fim - 5);
    else if (passo) ir(posicao + passo); else if (e.key === ' ') el('gv-tocar').click(); else return;
    e.preventDefault();
  };

  // ---- Trecho ----

  function resumir() {
    el('gv-inicio').value = inicio == null ? '' : relogio(inicio); el('gv-fim').value = fim == null ? '' : relogio(fim);
    const completo = inicio != null && fim != null, dentro = completo ? trechos.filter(t => t.fim > inicio && t.inicio < fim) : [];
    let texto = completo ? '' : 'Nenhum trecho marcado.';
    if (completo && fim <= inicio) texto = 'O fim precisa ser depois do começo.';
    else if (completo && !dentro.length) texto = 'Não há gravação nesse trecho.';
    else if (completo) {
      const comum = t => Math.min(t.fim, fim) - Math.max(t.inicio, inicio), gravado = dentro.reduce((s, t) => s + comum(t), 0), mb = dentro.reduce((s, t) => s + t.mb * comum(t) / (t.fim - t.inicio), 0), falta = fim - inicio - gravado;
      texto = `${duracao(fim - inicio)}, cerca de ${Math.max(1, Math.round(mb)).toLocaleString('pt-BR')} MB.` + (falta > 5 ? ` Faltam ${duracao(falta)} sem gravação, e o vídeo pula essa parte.` : '');
    }
    el('gv-resumo').textContent = texto;
    const pronto = completo && fim > inicio && dentro.length > 0;
    el('gv-baixar').disabled = el('gv-proteger').disabled = !pronto;
    el('gv-desproteger').disabled = !pronto || !dentro.some(t => t.protegido);
    el('gv-limpar').disabled = inicio == null && fim == null;
  }
  const marcar = (qual, s) => { if (qual === 'inicio') inicio = s; else fim = s; resumir(); desenhar(); };
  const corpo = () => ({ ...separar(el('gv-camera').value), inicio: `${dia}T${relogio(inicio)}`, fim: `${dia}T${relogio(fim)}` });
  const proteger = async ligar => { await pedir('POST', '/api/admin/proteger', { ...corpo(), proteger: ligar }); await Promise.all([carregar(null, true), protegidos()]); dizer(ligar ? 'Trecho protegido da limpeza.' : 'Proteção retirada.'); };
  el('gv-inicio').onchange = e => marcar('inicio', e.target.value ? segundos(e.target.value) : null);
  el('gv-fim').onchange = e => marcar('fim', e.target.value ? segundos(e.target.value) : null);
  el('gv-marcar-inicio').onclick = () => marcar('inicio', Math.floor(posicao));
  el('gv-marcar-fim').onclick = () => marcar('fim', Math.ceil(posicao));
  el('gv-limpar').onclick = () => { inicio = fim = null; resumir(); desenhar(); };
  el('gv-proteger').onclick = () => executar(el('gv-proteger'), () => proteger(true)).then(resumir);
  el('gv-desproteger').onclick = () => executar(el('gv-desproteger'), async () => { if (confirm('Tirar a proteção? A limpeza automática poderá apagar estas gravações.')) await proteger(false); }).then(resumir);
  el('gv-baixar').onclick = () => executar(el('gv-baixar'), async () => {
    dizer('Preparando o trecho…');
    const r = await pedir('POST', '/api/admin/corte', corpo()), a = criar('a');
    a.href = '/api/admin/corte/' + r.id; a.download = ''; document.body.append(a); a.click(); a.remove();
    dizer(`Trecho pronto, ${r.mb.toLocaleString('pt-BR')} MB. O download começou.`);
  }).then(resumir);

  // ---- Controles ----

  el('gv-tocar').onclick = () => {
    if (querTocar) { querTocar = false; video.pause(); estado(); }
    else if (trechos.length) ir(posicao, true);
  };
  el('gv-voltar').onclick = () => ir(posicao - 10);
  el('gv-avancar').onclick = () => ir(posicao + 10);
  // Três segundos antes, para ver o movimento começar; a folga evita ficar preso no mesmo.
  el('gv-mov-antes').onclick = () => { const m = movimento.findLast(([a]) => a - 3 < posicao - 4); if (m) ir(m[0] - 3); else dizer('Não há movimento antes deste horário.'); };
  el('gv-mov-depois').onclick = () => { const m = movimento.find(([a]) => a - 3 > posicao + 3); if (m) ir(m[0] - 3); else dizer('Não há movimento depois deste horário.'); };
  el('gv-velocidade').onchange = () => { video.playbackRate = Number(el('gv-velocidade').value); };
  el('gv-cheia').onclick = () => { const q = el('gv-quadro'); if (q.requestFullscreen) q.requestFullscreen().catch(() => { }); else if (video.webkitEnterFullscreen) video.webkitEnterFullscreen(); };
  el('gv-zoom').onchange = () => { enquadrar(); desenhar(); };
  el('gv-camera').onchange = () => executar(null, () => carregar());
  el('gv-dia').onchange = () => { if (el('gv-dia').value) executar(null, () => carregar(el('gv-dia').value)); };
  el('gv-anterior').onclick = () => executar(null, () => carregar(anterior));
  el('gv-proximo').onclick = () => executar(null, () => carregar(proximo));
  document.addEventListener('aba', () => { if (visivel()) executar(null, () => Promise.all([carregar(null, !!atual), protegidos()])); else if (!painel) { dia = ''; trechos = []; movimento = []; parar(); } else if (querTocar) el('gv-tocar').click(); });
  new ResizeObserver(desenhar).observe(tela);
  matchMedia('(prefers-color-scheme: dark)').addEventListener('change', desenhar);
  setInterval(() => { if (visivel() && !document.hidden && dia && dia === hoje) carregar(null, true).catch(() => { }); }, 20000);
})();
