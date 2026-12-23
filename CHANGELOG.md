# Changelog

O DvrNext segue [SemVer](https://semver.org/lang/pt-BR/) (`MAJOR.MINOR.PATCH`). A versão fica em
`src/DvrNext.App/DvrNext.App.csproj` e em `MainWindowViewModel.Version`; cada release recebe uma tag `vX.Y.Z`.

## 0.32.0 — 2026-12-23

### Canais
- Auto-detecção/verificação de todos os canais ao conectar: os canais informados pelo DVR são testados via RTSP
  substream SD (primeiro quadro decodificado pelo FFmpeg, timeout curto, até 4 em paralelo).
- Barra lateral: ponto de estado por canal (amarelo verificando, verde funcionando, vermelho sem vídeo) com dica
  técnica (codec, resolução, backend ou erro); rodapé com resumo (“4 de 6 canais funcionando · 2 sem vídeo”) e botão
  **Verificar canais** / **Parar verificação**.
- O mosaico é preenchido automaticamente apenas com os canais que funcionam (os sem vídeo são pulados). A verificação
  é cancelada ao desconectar/excluir/editar o dispositivo e ao fechar o app.
- `StreamProbe`/`RtspChannelProbe` para teste individual e `--fail-channels` no `FakeDvr`; `SeedDemo --local` aceita a
  quantidade de canais e o script de demonstração simula 6 canais com os canais 3 e 5 sem vídeo.

### Testes
- 66 testes (novos: auto-verificação marcando canais e preenchendo o mosaico só com os que funcionam, cancelamento
  da verificação e falha do `StreamProbe` em canal inacessível).

## 0.31.0 — 2026-12-22

### Modo TV, layout e espaçamento
- **Modo TV**: botão no cabeçalho, botão na barra lateral, atalho `F11` e opção `--tv`; coloca a janela em tela cheia,
  oculta navegação/painel/cabeçalho/resumo/barra de status e deixa o mosaico sem margens, bordas ou arredondamento;
  `F11`/`Esc` restauram janela, painel e navegação. Força a Visualização e sai do modo Ampliar ao entrar.
- Dica “Modo TV · F11 ou Esc para sair” surge ao entrar/mover o mouse e some após 4 s; o cursor fica oculto após 3 s
  de inatividade e reaparece ao mover.
- Tiles maiores no modo TV (números 34 px, status 18 px, selo técnico 14 px, barra de título 36 px) e espaçamentos
  revisados no modo normal (linhas da barra lateral 48/32 px, padding/colunas, selo de estatísticas, barra de título e
  ícone de fechar). Itens da navegação compacta ganharam `ToolTip` e nome de automação.
- Levantamento documentado em [docs/layout-review.md](docs/layout-review.md), incluindo recomendações futuras
  (monitor dedicado para TV, quiosque/autostart TV, escala 4K/DPI e wallboard).

### FakeDvr
- Imagens sintéticas suaves: paleta escura de baixo contraste por canal, fundo com deriva lenta, formas translúcidas
  persistentes em movimento lento e número de canal estático, sem piscar nem ruído aleatório por quadro (menos
  estímulo visual/epileptogênico).

### Testes
- 63 testes (novo: modo TV força Visualização, limpa Ampliar, propaga aos slots, sai com Esc e `--tv` inicia ativo).

## 0.30.0 — 2026-12-22

### Visualização
- Barra de status da transmissão abaixo do mosaico: estado (Ao vivo/Conectando/Sem sinal/Livre), canal selecionado,
  codec, resolução de origem, perfil de qualidade, backend (GPU/CPU), FPS, bitrate real e quadros decodificados,
  com o resumo agregado à direita; a seleção do tile atualiza a barra na hora.
- Bitrate real da transmissão: novo `RtspCountingProxy` local mede os bytes RTP recebidos (o FFmpeg reporta o
  bitrate do rawvideo de saída), reescrevendo `Content-Base`/SDP para o endereço local e contando após o `PLAY`.

### Fake DVR e QA
- `FakeDvr` agora também serve RTSP sobre TCP interleaved com H.264 gerado pelo FFmpeg a partir de imagens
  aleatórias animadas por canal/substream (SPS/PPS no SDP, empacotamento RTP single-NAL/FU-A e `SETUP` em nova
  conexão de controle).
- Nova opção `--rtsp-port` (padrão 554) aplicada ao ao vivo, reprodução e exportação; o script
  `scripts/run-fake-dvr.sh` sobe SeedDemo + FakeDvr (RTSP 8554) + DvrNext e o cenário `fake-live` valida a captura.

### Testes
- 62 testes (novos: reescrita de URLs e medição de bytes no `RtspCountingProxy`, parsing de `--rtsp-port` e estado da
  barra de status no ViewModel).

## 0.29.0 — 2026-12-22

### Visualização
- Grade livre personalizada de 1 a 8 colunas × 1 a 8 linhas (1–64 câmeras), escolhida no seletor de layouts
  (**Livre**) com ajuste de colunas/linhas, pré-visualização e persistência em `preferences`.
- Painel contextual recolhível pelo botão no cabeçalho, com visibilidade e largura (160–460 px) lembradas nas
  preferências; o divisor arrastável acompanha o novo limite e o `FANavigationView` passa ao modo compacto abaixo de
  1440 px.
- Troca de câmeras de posição arrastando um tile sobre outro; posições vazias também podem ser trocadas e os streams
  são reiniciados na nova posição.
- Seletor de layouts reancorado à área de conteúdo, dica de arraste na barra lateral e cenários de QA `view-custom`,
  `layout-custom` e `panel-hidden`.

### Testes
- 61 testes (novos: geometria da grade livre em todas as combinações 1–8 × 1–8, persistência de grade/painel/limites,
  notificações da grade e troca de posições no ViewModel).

## 0.28.0 — 2026-12-22

### Visualização ao vivo
- Perfis de qualidade **SD** (substream, até 960×540), **HD** (até 1280×720), **HD+** (até 1920×1080) e **Auto**
  (HD+ para 1 câmera, HD até 4, SD acima); o perfil Auto é reavaliado ao trocar de layout.
- Status em tempo real: FPS e bitrate reais do FFmpeg no selo de cada tile e resumo agregado no cabeçalho
  (canais ao vivo, fps, Mbps e canais sem imagem); estatísticas habilitadas com `-stats_period 0.5`.
- Painel contextual redimensionável com `GridSplitter` (200–480 px) e largura persistida em `preferences`.
- Layout mais limpo no cabeçalho (resumo em linha própria e seletor de qualidade compacto) e texto de ajuda na tela Opções.

### Testes
- 58 testes (novos: perfis de qualidade/Auto, parsing de estatísticas do FFmpeg, largura de painel e resumo).

## 0.27.0 — 2026-12-22

### Linux e mídia
- Build e testes em Linux x64 (`net10.0`), scripts `fetch-ffmpeg.sh` (FFmpeg 8.1 LGPL estático) e `publish.sh`
  (pacote self-contained `tar.gz` + `.sha256`), `build-deb.sh` (`.deb`) e CI GitHub Actions para Linux/Windows.
- Aceleração por GPU multiplataforma (`HardwareAcceleration`: D3D11VA, VAAPI, CUDA, QSV, VideoToolbox) com
  override `DVRNEXT_HWACCEL` e fallback automático para CPU.
- Correção do `-rw_timeout` (removido no FFmpeg 8) que fazia o app reportar “Stream não encontrado” antes de abrir o RTSP.
- Correção do frame buffer dos tiles ao vivo (tela preta), usando `player.Frames`.
- Inicialização automática multiplataforma (Registro, XDG autostart e LaunchAgent), permissões `600` na chave AES
  de credenciais e caminhos XDG/macOS testados.
- Validação real em DVR Dahua: login legado, 32 canais, keep-alive, RTSP HD/SD (CPU e VAAPI) e 4 canais renderizando na interface.

### Aplicativo
- Tema claro/escuro adaptativo com `ThemeDictionaries`, seguindo o sistema por padrão e opção `--theme system|light|dark`.
- Instância única por banco de dados (arquivo `.lock`) e migração explícita de banco SIMNeo com backup (`--migrate-db`).
- Acessibilidade: nomes de automação nos principais controles, navegação por teclado no mosaico e na linha do tempo,
  fechamento de diálogos com Esc e atalhos Ctrl+1–4 para as páginas.
- Capturas de tela do Linux e do tema escuro em `docs/screenshots`; testes ampliados de 44 para 56.

## 0.26.2 — baseline

- Porte inicial do SIMNeo 0.26.2 para Avalonia 12 / FluentAvaloniaUI 3.1, com interface, SQLite, importação do
  SIM Next, protocolos Dahua/DHIP/DVRIP, visualização, reprodução, exportação MP4 e pacote Windows x64.
