// Escrito sem recursos novos da linguagem, para funcionar em navegadores antigos de TV.
(function () {
  'use strict';
  function el(id) { return document.getElementById(id); }
  var caminho = location.pathname.replace(/^\/tv\/?/, '').replace(/\/$/, ''), slug = caminho;
  try { slug = decodeURIComponent(caminho); } catch (e) { slug = caminho; }
  var cameras = [], assinatura = '', versao = '';
  var rotacaoAtiva = false, rotacaoSegundos = 30, rotacaoTelas = [], rotacaoIndice = 0, rotacaoTimer = null, rotacaoSlug = '', rotacaoPoll = null;
  // Uma TV fraca só aceita testar um vídeo por vez. emProva é a função que desiste do teste em andamento.
  var emProva = null, aberta = Date.now();
  var MINUTO = 60000;

  // A escolha entre vídeo e imagens fica guardada nesta TV, para não repetir as falhas a cada abertura.
  function ler(chave) { try { return JSON.parse(localStorage.getItem(chave)); } catch (e) { return null; } }
  function guardar(chave, valor) { try { if (valor) localStorage.setItem(chave, JSON.stringify(valor)); else localStorage.removeItem(chave); } catch (e) { } }

  function pedir(metodo, url, corpo, pronto) {
    var x = new XMLHttpRequest(), fim = false;
    function responder(status, dados) { if (!fim) { fim = true; pronto(status, dados); } }
    x.open(metodo, url);
    x.timeout = 15000;
    x.onload = function () { var d = {}; try { d = JSON.parse(x.responseText); } catch (e) { } responder(x.status, d); };
    x.onerror = x.ontimeout = function () { responder(0, {}); };
    if (corpo) { x.setRequestHeader('Content-Type', 'application/json'); x.send(JSON.stringify(corpo)); } else x.send();
  }

  function aviso(titulo, texto, codigo) {
    fecharCameras();
    el('grade').hidden = true; el('cheia').hidden = true; el('aviso').hidden = false;
    el('telas').textContent = '';
    el('titulo').textContent = titulo; el('texto').textContent = texto;
    el('codigo').hidden = !codigo; el('codigo').textContent = codigo || '';
  }

  function fecharCameras() { if (emProva) emProva(true); cameras.forEach(function (c) { c.fechar(); }); cameras = []; assinatura = ''; el('grade').textContent = ''; }

  function parear() {
    pedir('POST', '/api/tv/parear', {}, function (status, d) {
      if (status !== 200) { aviso('DvrNext', d.erro || 'Sem conexão com o servidor. Tentando de novo…'); setTimeout(parear, 10000); return; }
      aviso('Autorize esta TV', 'No computador ou celular, abra ' + location.host + '/admin, entre e digite este código em Acesso.', d.codigo);
      function conferir() {
        pedir('POST', '/api/tv/parear/estado', { segredo: d.segredo }, function (s, r) {
          if (s === 200 && r.autorizada) carregar();
          else if (s === 410) parear();
          else setTimeout(conferir, 3000);
        });
      }
      setTimeout(conferir, 3000);
    });
  }

  function agendarCarregar(ms) { clearTimeout(rotacaoPoll); rotacaoPoll = setTimeout(carregar, ms); }
  function pararRodizio() { if (rotacaoTimer) { clearTimeout(rotacaoTimer); rotacaoTimer = null; } }

  // Mostra uma tela escolhida pelo rodízio. Resposta atrasada de uma tela que já trocou não vale.
  function mostrarTela(slugTela) {
    pedir('GET', '/api/tv/tela/' + encodeURIComponent(slugTela), null, function (status, d) {
      if (status === 401) { rotacaoAtiva = false; pararRodizio(); parear(); return; }
      if (status === 200) { if (!rotacaoAtiva || slugTela !== rotacaoSlug) return; mostrar(d); return; }
      if (status === 404 && rotacaoAtiva) { rotacaoAtiva = false; rotacaoSlug = ''; pararRodizio(); agendarCarregar(0); }
    });
  }

  function agendarRodizio() {
    pararRodizio();
    if (!rotacaoAtiva || rotacaoTelas.length <= 1) return;
    rotacaoTimer = setTimeout(function () {
      rotacaoTimer = null;
      if (!rotacaoAtiva) return;
      rotacaoIndice = (rotacaoIndice + 1) % rotacaoTelas.length;
      rotacaoSlug = rotacaoTelas[rotacaoIndice].slug;
      mostrarTela(rotacaoSlug);
      agendarRodizio();
    }, rotacaoSegundos * 1000);
  }

  // Sem tela fixa no endereço: lista as telas ou entra no rodízio automático, conforme a administração.
  function carregarRodizio() {
    pedir('GET', '/api/tv/rodizio', null, function (st, cfg) {
      if (st === 401) { rotacaoAtiva = false; pararRodizio(); parear(); return; }
      if (st !== 200) semConexao();
      else pedir('GET', '/api/tv/telas', null, function (status, d) {
        if (status === 401) { rotacaoAtiva = false; pararRodizio(); parear(); return; }
        if (status !== 200 || !d || typeof d.length !== 'number') { semConexao(); return; }
        var ativa = !!(cfg && cfg.ativo) && d.length > 0;
        rotacaoSegundos = cfg && cfg.segundos > 0 ? cfg.segundos : 30;
        rotacaoTelas = d;
        if (!ativa) {
          if (rotacaoAtiva) { rotacaoAtiva = false; rotacaoSlug = ''; fecharCameras(); }
          pararRodizio(); rotacaoTelas = []; listar(d); agendarCarregar(30000); return;
        }
        rotacaoAtiva = true;
        var atual = -1;
        for (var i = 0; i < rotacaoTelas.length; i++) if (rotacaoTelas[i].slug === rotacaoSlug) atual = i;
        if (atual < 0) { rotacaoIndice = 0; rotacaoSlug = rotacaoTelas[0].slug; mostrarTela(rotacaoSlug); }
        else { rotacaoIndice = atual; mostrarTela(rotacaoSlug); }
        if (!rotacaoTimer) agendarRodizio();
        agendarCarregar(30000);
      });
    });
  }

  function semConexao() {
    if (!cameras.length) aviso('DvrNext', 'Sem conexão com o servidor. Tentando de novo…');
    agendarCarregar(5000);
  }

  function carregar() {
    if (!slug) { carregarRodizio(); return; }
    pedir('GET', '/api/tv/tela/' + encodeURIComponent(slug), null, function (status, d) {
      if (status === 401) { parear(); return; }
      if (status === 200) mostrar(d);
      else if (status === 404) aviso('Tela não encontrada', 'Confira o endereço ou crie esta tela na administração.');
      else if (!cameras.length) aviso('DvrNext', 'Sem conexão com o servidor. Tentando de novo…');
      // Mudanças feitas na administração aparecem aqui sem ninguém tocar na TV.
      setTimeout(carregar, status === 200 ? 30000 : 5000);
    });
  }

  function listar(telas) {
    var chave = JSON.stringify(telas);
    if (chave === assinatura) return;
    aviso('Escolha a tela', telas.length ? '' : 'Nenhuma tela criada ainda. Crie uma na administração.');
    assinatura = chave;
    telas.forEach(function (t, i) {
      var a = document.createElement('a');
      a.href = '/tv/' + t.slug;
      var icone = el('icone-tela').cloneNode(true); icone.removeAttribute('id');
      a.appendChild(icone); a.appendChild(document.createTextNode(t.name));
      el('telas').appendChild(a);
      if (i === 0) a.focus();
    });
  }

  function mostrar(d) {
    if (versao && versao !== d.versao) { location.reload(); return; }
    versao = d.versao;
    var chave = JSON.stringify(d);
    if (chave === assinatura) return;
    fecharCameras();
    assinatura = chave;
    document.title = d.name;
    if (!d.cameras.length) { aviso(d.name, 'Esta tela não tem câmeras.'); assinatura = chave; return; }
    el('aviso').hidden = true; el('grade').hidden = false;
    el('cheia').hidden = !document.documentElement.requestFullscreen || !!document.fullscreenElement;
    var total = d.cameras.length, colunas = Math.min(d.columns || Math.ceil(Math.sqrt(total)), total), linhas = Math.ceil(total / colunas);
    d.cameras.forEach(function (c, i) {
      var caixa = document.createElement('div');
      caixa.className = 'camera';
      caixa.style.left = (i % colunas) * 100 / colunas + '%'; caixa.style.top = Math.floor(i / colunas) * 100 / linhas + '%';
      caixa.style.width = 100 / colunas + '%'; caixa.style.height = 100 / linhas + '%';
      el('grade').appendChild(caixa);
      cameras.push(new Camera(caixa, c, d.hd, d.images));
      // Quem entrou com uma conta toca numa câmera para vê-la inteira em HD, e toca de novo para voltar.
      if (d.ampliar) {
        caixa.className += ' ampliavel';
        caixa.onclick = function () { if (slug.charAt(0) !== '~' || total > 1) location.href = '/tv/~' + c.device + '-' + c.channel; else if (history.length > 1) history.back(); else location.href = '/admin'; };
      }
    });
  }

  // Começa pelo vídeo. Se a TV não consegue tocá-lo, passa sozinha para fotos em sequência, que qualquer navegador mostra.
  // Mais tarde testa o vídeo de novo por trás das fotos, e só troca se ele tocar bem. prova existe apenas durante esse teste.
  function Camera(caixa, dados, hd, imagens, prova) {
    var eu = this, fixas = !!imagens, chave = 'dvrnext-imagens:' + dados.device + '-' + dados.channel + (hd ? '-hd' : '');
    var lembranca = fixas || prova ? null : ler(chave);
    if (lembranca && !lembranca.video) imagens = true;
    var video = document.createElement('video'), foto = document.createElement('img'), nome = document.createElement('div'), estado = document.createElement('div');
    video.muted = true; video.autoplay = true; video.setAttribute('muted', ''); video.setAttribute('playsinline', '');
    nome.className = 'nome'; nome.textContent = dados.name; estado.className = 'estado'; estado.textContent = 'Conectando…';
    foto.alt = ''; foto.hidden = true;
    if (prova) { nome.hidden = true; estado.hidden = true; caixa.insertBefore(video, caixa.firstChild); } else caixa.appendChild(video);
    caixa.appendChild(foto); caixa.appendChild(estado); caixa.appendChild(nome);
    var socket = null, fonte = null, buffer = null, endereco = '', fila = [], fechado = false, espera = 0, falhas = 0;
    var ultimoTrecho = 0, ultimoTempo = -1, mudou = 0;
    var recusas = 0, tocandoDesde = 0, proxima = null, enderecoFoto = '', carregando = false;
    var MS = window.MediaSource || window.WebKitMediaSource;

    // Em destaque, o que quem assiste entende; embaixo, pequeno, o motivo para o T.I.
    function dizer(texto, motivo) {
      if (prova) return;
      estado.textContent = texto; estado.hidden = !texto;
      if (motivo) { var m = document.createElement('small'); m.textContent = motivo; estado.appendChild(m); }
      nome.className = texto ? 'nome' : 'nome viva';
    }

    function soltarVideo() {
      fila = []; buffer = null; fonte = null;
      if (endereco) { URL.revokeObjectURL(endereco); endereco = ''; video.removeAttribute('src'); video.load(); }
    }

    function iniciar(mime) {
      soltarVideo();
      if (!MS || !MS.isTypeSupported(mime)) { usarImagens(); return; }
      var esta = fonte = new MS();
      endereco = URL.createObjectURL(fonte);
      fonte.addEventListener('sourceopen', function () {
        if (esta !== fonte || buffer) return;
        try { buffer = fonte.addSourceBuffer(mime); } catch (e) { recusou(1); return; }
        buffer.addEventListener('updateend', function () { if (esta === fonte) { acompanhar(); avancar(); } });
        avancar();
      });
      video.src = endereco;
      mudou = Date.now(); ultimoTempo = -1;
    }

    // Muitas TVs só tocam dois ou três vídeos ao mesmo tempo e recusam os outros logo no começo.
    function recusou(peso) {
      if (prova) { prova(false); return; }
      // O vídeo em teste pode ter tomado o lugar deste: desiste do teste e devolve a vez.
      if (emProva) { emProva(); reconectar(); return; }
      recusas += peso;
      if (recusas >= 2) usarImagens(); else reconectar();
    }

    function usarImagens() {
      if (prova) { prova(false); return; }
      adiar(); imagens = true; falhas = 0; reconectar();
    }

    // 5 minutos, 10, 20… até 6 horas: uma TV que nunca vai conseguir quase não é incomodada.
    function adiar() {
      var vezes = lembranca ? lembranca.vezes + 1 : 1;
      lembranca = { vezes: vezes, proxima: Date.now() + Math.min(5 * MINUTO * Math.pow(2, vezes - 1), 360 * MINUTO) };
      guardar(chave, lembranca);
    }

    function provar() {
      var fim = false, limite = 0;
      function resultado(tocou, semPena) {
        if (fim) return;
        fim = true; clearTimeout(limite); emProva = null;
        if (!tocou) { teste.fechar(); teste.remover(); if (!semPena) adiar(); return; }
        guardar(chave, { vezes: lembranca ? lembranca.vezes : 1, proxima: 0, video: true });
        cameras[cameras.indexOf(eu)] = teste;
        eu.fechar(); eu.remover(); teste.assumir();
      }
      emProva = function (semPena) { resultado(false, semPena === true); };
      limite = setTimeout(function () { resultado(false); }, 40000);
      var teste = new Camera(caixa, dados, hd, false, resultado);
    }

    function horaDeProvar(agora) {
      if (fixas || !lembranca || emProva || foto.hidden || document.hidden || agora - aberta < MINUTO) return false;
      // O relógio de uma TV pode voltar no tempo: uma espera maior que o máximo não vale.
      if (agora < lembranca.proxima && lembranca.proxima - agora <= 360 * MINUTO) return false;
      return cameras.every(function (c) { return c.estavel(); });
    }

    function mostrarFoto(dados) {
      proxima = dados;
      if (carregando || fechado) return;
      carregando = true;
      var antiga = enderecoFoto;
      enderecoFoto = URL.createObjectURL(new Blob([proxima], { type: 'image/jpeg' })); proxima = null;
      foto.onload = foto.onerror = function (e) {
        if (antiga) URL.revokeObjectURL(antiga);
        carregando = false;
        if (e.type === 'load' && !fechado && socket) { foto.hidden = false; video.hidden = true; falhas = 0; if (!estado.hidden) dizer(''); }
        // A TV lenta pula para a foto mais nova, em vez de acumular atraso.
        if (proxima && !fechado) mostrarFoto(proxima);
        else if (e.type === 'error' && enderecoFoto) { URL.revokeObjectURL(enderecoFoto); enderecoFoto = ''; }
      };
      foto.src = enderecoFoto;
    }

    function avancar() {
      if (!buffer || buffer.updating || !fila.length) return;
      try { buffer.appendBuffer(fila[0]); fila.shift(); }
      catch (e) {
        if (e.name === 'QuotaExceededError' && limpar(2)) return;
        // O erro do vídeo aparece aqui antes do aviso do navegador.
        if (video.error) recusou(1); else reconectar();
      }
    }

    function limpar(segundos) {
      var b = buffer.buffered;
      if (!b.length || buffer.updating) return false;
      var ate = video.currentTime - segundos;
      if (ate <= b.start(0) + 1) return false;
      buffer.remove(0, ate); return true;
    }

    // Mantém a imagem perto do ao vivo e não deixa a memória crescer.
    function acompanhar() {
      var b = buffer.buffered;
      if (!b.length) return;
      var fim = b.end(b.length - 1), inicio = b.start(b.length - 1);
      if (video.currentTime < inicio || fim - video.currentTime > 4) video.currentTime = Math.max(inicio, fim - 0.8);
      if (video.paused) { var p = video.play(); if (p && p.catch) p.catch(function () { }); }
      if (video.currentTime - b.start(0) > 30) limpar(10);
    }

    function conectar() {
      if (fechado) return;
      espera = 0; ultimoTrecho = Date.now();
      var este = socket = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/api/video?device=' + dados.device + '&channel=' + dados.channel + '&hd=' + !!hd + (imagens ? '&imagens=true' : ''));
      este.binaryType = 'arraybuffer';
      este.onmessage = function (m) {
        if (este !== socket) return;
        ultimoTrecho = Date.now();
        if (typeof m.data === 'string') {
          var d = null;
          try { d = JSON.parse(m.data); } catch (e) { return; }
          if (!d) return;
          if (d.mime) iniciar(d.mime); else if (d.estado) {
            if (/senha recusada/i.test(d.estado)) dizer('Usuário ou senha do DVR recusados', d.estado);
            else if (/Nova tentativa/.test(d.estado)) dizer('Sem imagem. Tentando de novo sozinho', d.estado);
            else dizer(d.estado);
          }
          return;
        }
        if (imagens) { mostrarFoto(m.data); return; }
        if (!fonte) return;
        fila.push(m.data);
        if (fila.length > 300) { recusou(1); return; }
        avancar();
      };
      este.onclose = function () { if (este === socket) reconectar(); };
    }

    function reconectar() {
      if (fechado || espera) return;
      if (prova) { prova(false); return; }
      var antigo = socket; socket = null;
      if (antigo) { try { antigo.close(); } catch (e) { } }
      soltarVideo(); falhas++; tocandoDesde = 0;
      dizer('Reconectando…');
      espera = setTimeout(conectar, Math.min(1000 * falhas, 10000));
    }

    video.addEventListener('playing', function () { tocandoDesde = Date.now(); dizer(''); });
    video.addEventListener('error', function () { if (endereco && !imagens) recusou(1); });

    var vigia = setInterval(function () {
      if (espera || !socket) return;
      var agora = Date.now();
      if (imagens) { if (agora - ultimoTrecho > 30000) reconectar(); else if (horaDeProvar(agora)) provar(); return; }
      if (video.currentTime !== ultimoTempo) {
        ultimoTempo = video.currentTime; mudou = agora;
        if (fonte && ultimoTempo > 0) falhas = 0;
        if (prova && tocandoDesde && agora - tocandoDesde > 12000 && ultimoTempo > 5) { prova(true); return; }
        if (tocandoDesde && agora - tocandoDesde > 30000) recusas = 0;
        if (tocandoDesde && lembranca && agora - tocandoDesde > 30 * MINUTO) { lembranca = null; guardar(chave, null); }
      }
      // Aba escondida não decodifica; a conferência volta quando ela aparecer.
      if (document.hidden) { mudou = agora; return; }
      // Os dados chegam, mas a imagem não anda: é a TV que não dá conta, e não a rede.
      if (fonte && agora - mudou > 20000) { if (agora - ultimoTrecho < 5000) recusou(2); else reconectar(); }
      else if (agora - ultimoTrecho > 90000) reconectar();
    }, 2000);

    this.remover = function () { [video, foto, estado, nome].forEach(function (e) { if (e.parentNode) e.parentNode.removeChild(e); }); };
    /** O teste deu certo: passa a ser a câmera de verdade. */
    this.assumir = function () { prova = null; lembranca = ler(chave); nome.hidden = false; dizer(''); };
    this.emImagens = function () { return !!imagens; };
    this.estavel = function () { return !!socket && !espera && estado.hidden; };
    this.fechar = function () {
      fechado = true; clearInterval(vigia); clearTimeout(espera);
      var antigo = socket; socket = null;
      if (antigo) antigo.close();
      soltarVideo();
      proxima = null; if (enderecoFoto) URL.revokeObjectURL(enderecoFoto); enderecoFoto = '';
      foto.onload = foto.onerror = null;
    };
    conectar();
  }

  // Impede a TV de apagar. O pedido direto só existe em HTTPS; na rede local, quem segura a tela acesa é um vídeo tocando.
  // Com todas as câmeras em imagens não há vídeo nenhum, então toca um vazio atrás delas.
  var trava = null, acordada = null;
  function manterAcesa() {
    if (!navigator.wakeLock || document.hidden || trava) return;
    navigator.wakeLock.request('screen').then(function (t) { trava = t; t.addEventListener('release', function () { trava = null; }); }).catch(function () { });
  }
  setInterval(function () {
    var precisa = !trava && !emProva && !document.hidden && cameras.length > 0 && cameras.every(function (c) { return c.emImagens(); });
    if (!precisa && acordada) { document.body.removeChild(acordada); acordada.removeAttribute('src'); acordada.load(); acordada = null; }
    if (!precisa) return;
    if (!acordada) {
      acordada = document.createElement('video');
      acordada.className = 'acordada'; acordada.muted = true; acordada.loop = true; acordada.setAttribute('muted', ''); acordada.setAttribute('playsinline', '');
      acordada.src = '/acordada.mp4';
      document.body.insertBefore(acordada, document.body.firstChild);
    }
    if (acordada.paused) { var p = acordada.play(); if (p && p.catch) p.catch(function () { }); }
  }, 3000);
  document.addEventListener('visibilitychange', manterAcesa);
  manterAcesa();
  var parado = 0;
  function mexeu() {
    document.body.className = '';
    if (!el('grade').hidden && document.documentElement.requestFullscreen) el('cheia').hidden = !!document.fullscreenElement;
    clearTimeout(parado);
    parado = setTimeout(function () { if (!el('grade').hidden) { document.body.className = 'parado'; el('cheia').hidden = true; } }, 5000);
  }
  ['mousemove', 'keydown', 'touchstart', 'click'].forEach(function (e) { document.addEventListener(e, mexeu); });
  document.addEventListener('fullscreenchange', mexeu);
  el('cheia').onclick = function () { document.documentElement.requestFullscreen(); };
  mexeu();
  pedir('GET', '/api/estado', null, function (s, d) { if (s === 200) { el('versao').textContent = d.versao; el('fonte').href = d.fonte; } });
  carregar();
  if ('serviceWorker' in navigator) { try { navigator.serviceWorker.register('/sw.js').catch(function () { }); } catch (e) { } }
})();
