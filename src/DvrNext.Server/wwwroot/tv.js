// Escrito sem recursos novos da linguagem, para funcionar em navegadores antigos de TV.
(function () {
  'use strict';
  function el(id) { return document.getElementById(id); }
  var slug = decodeURIComponent(location.pathname.replace(/^\/tv\/?/, '').replace(/\/$/, ''));
  var cameras = [], assinatura = '', versao = '';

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

  function fecharCameras() { cameras.forEach(function (c) { c.fechar(); }); cameras = []; assinatura = ''; el('grade').textContent = ''; }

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

  function carregar() {
    pedir('GET', slug ? '/api/tv/tela/' + encodeURIComponent(slug) : '/api/tv/telas', null, function (status, d) {
      if (status === 401) { parear(); return; }
      if (status === 200 && slug) mostrar(d);
      else if (status === 200) listar(d);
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
      cameras.push(new Camera(caixa, c, d.hd));
      // Quem entrou com uma conta toca numa câmera para vê-la inteira em HD, e toca de novo para voltar.
      if (d.ampliar) {
        caixa.className += ' ampliavel';
        caixa.onclick = function () { if (slug.charAt(0) !== '~' || total > 1) location.href = '/tv/~' + c.device + '-' + c.channel; else if (history.length > 1) history.back(); else location.href = '/admin'; };
      }
    });
  }

  function Camera(caixa, dados, hd) {
    var video = document.createElement('video'), nome = document.createElement('div'), estado = document.createElement('div');
    video.muted = true; video.autoplay = true; video.setAttribute('muted', ''); video.setAttribute('playsinline', '');
    nome.className = 'nome'; nome.textContent = dados.name; estado.className = 'estado'; estado.textContent = 'Conectando…';
    caixa.appendChild(video); caixa.appendChild(estado); caixa.appendChild(nome);
    var socket = null, fonte = null, buffer = null, endereco = '', fila = [], fechado = false, espera = 0, falhas = 0;
    var ultimoTrecho = 0, ultimoTempo = -1, mudou = 0, incompativel = false;
    var MS = window.MediaSource || window.WebKitMediaSource;

    // Em destaque, o que quem assiste entende; embaixo, pequeno, o motivo para o T.I.
    function dizer(texto, motivo) {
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
      incompativel = !MS || !MS.isTypeSupported(mime);
      if (incompativel) {
        dizer(!MS ? 'O navegador desta TV não abre vídeo ao vivo. Use uma TV box com Chrome.'
          : /hev1|hvc1/.test(mime) ? 'Câmera em H.265, que esta TV não abre. No DVR, mude o fluxo para H.264.' : 'Esta TV não abre o vídeo desta câmera.');
        return;
      }
      var esta = fonte = new MS();
      endereco = URL.createObjectURL(fonte);
      fonte.addEventListener('sourceopen', function () {
        if (esta !== fonte || buffer) return;
        try { buffer = fonte.addSourceBuffer(mime); } catch (e) { reconectar(); return; }
        buffer.addEventListener('updateend', function () { if (esta === fonte) { acompanhar(); avancar(); } });
        avancar();
      });
      video.src = endereco;
      mudou = Date.now(); ultimoTempo = -1;
    }

    function avancar() {
      if (!buffer || buffer.updating || !fila.length) return;
      try { buffer.appendBuffer(fila[0]); fila.shift(); }
      catch (e) {
        if (e.name === 'QuotaExceededError' && limpar(2)) return;
        reconectar();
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
      var este = socket = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/api/video?device=' + dados.device + '&channel=' + dados.channel + '&hd=' + !!hd);
      este.binaryType = 'arraybuffer';
      este.onmessage = function (m) {
        if (este !== socket) return;
        ultimoTrecho = Date.now();
        if (typeof m.data === 'string') {
          var d = JSON.parse(m.data);
          if (d.mime) iniciar(d.mime); else if (d.estado) {
            if (/senha recusada/i.test(d.estado)) dizer('Usuário ou senha do DVR recusados', d.estado);
            else if (/Nova tentativa/.test(d.estado)) dizer('Sem imagem. Tentando de novo sozinho', d.estado);
            else dizer(d.estado);
          }
          return;
        }
        if (incompativel || !fonte) return;
        fila.push(m.data);
        if (fila.length > 300) { reconectar(); return; }
        avancar();
      };
      este.onclose = function () { if (este === socket) reconectar(); };
    }

    function reconectar() {
      if (fechado || espera) return;
      var antigo = socket; socket = null;
      if (antigo) { try { antigo.close(); } catch (e) { } }
      soltarVideo(); falhas++;
      dizer('Reconectando…');
      espera = setTimeout(conectar, Math.min(1000 * falhas, 10000));
    }

    video.addEventListener('playing', function () { dizer(''); });
    video.addEventListener('error', function () { if (endereco) reconectar(); });

    var vigia = setInterval(function () {
      if (espera || incompativel || !socket) return;
      var agora = Date.now();
      if (video.currentTime !== ultimoTempo) {
        ultimoTempo = video.currentTime; mudou = agora;
        if (fonte && ultimoTempo > 0) falhas = 0;
      }
      // Aba escondida não decodifica; a conferência volta quando ela aparecer.
      if (document.hidden) { mudou = agora; return; }
      if ((fonte && agora - mudou > 20000) || agora - ultimoTrecho > 90000) reconectar();
    }, 2000);

    this.fechar = function () {
      fechado = true; clearInterval(vigia); clearTimeout(espera);
      var antigo = socket; socket = null;
      if (antigo) antigo.close();
      soltarVideo();
    };
    conectar();
  }

  // Impede a TV de apagar, quando o navegador permite.
  function manterAcesa() { if (navigator.wakeLock && !document.hidden) navigator.wakeLock.request('screen').catch(function () { }); }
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
})();
