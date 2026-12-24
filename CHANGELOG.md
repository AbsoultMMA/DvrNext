# Changelog

O DvrNext segue [SemVer](https://semver.org/lang/pt-BR/) (`MAJOR.MINOR.PATCH`). A versão fica em
`src/DvrNext.App/DvrNext.App.csproj` e em `MainWindowViewModel.Version`; cada release recebe uma tag `vX.Y.Z`.

## 0.34.0 — 2026-12-24

Estabilidade e consumo para um PC ligado 24 horas por dia.

### Novidades
- **A câmera sempre volta sozinha**: "não encontrado", formato não suportado e falhas gerais entram em tentativa lenta (1, 2, 4 e depois 5 minutos, sem fim) em vez de parar o tile. Só param o tile a recusa de senha, a remoção do cadastro e a ação do usuário. A contagem de falhas zera após 60 s com imagem, e cada espera ganha até 20% de variação aleatória.
- **Volta ao HD**: depois de cair para SD, uma nova conexão tenta de novo a qualidade pedida, no máximo a cada 10 minutos.
- **Imagem congelada**: sem quadro novo por 15 s, ou sem o primeiro quadro em 30 s, só o FFmpeg daquela câmera é encerrado e reconectado. Não vale para a Reprodução.
- **Registros em arquivo**: pasta `logs` ao lado do banco em uso, um arquivo por dia (10 MB por arquivo, 14 dias, 200 MB no total), sem usuário nem senha, com erros fatais e uma linha de saúde por hora. Botão "Abrir pasta de registros" em Opções.
- **Reabrir se fechar com erro**: opção desligada por padrão, até 5 vezes em 10 minutos. Encerrar o app pelo Gerenciador de Tarefas também conta como erro.
- **PC acordado**: opção ligada por padrão, válida enquanto houver câmera aberta na Visualização, mesmo reconectando. A tela só fica acesa no modo TV. No Linux usa `systemd-inhibit`, que termina junto com o app.
- **Janela minimizada**: após 60 s os vídeos ao vivo são suspensos, e voltam ao restaurar. Nesse período o PC pode dormir. Reprodução e exportação não são afetadas.
- **`scripts/soak.ps1`**: mede memória, handles, threads, CPU e processos FFmpeg por horas ou dias, sem alterar nada.

### Desempenho
- Cada quadro é copiado uma vez na thread da interface, e não duas, no ao vivo e na Reprodução.
- Só o vídeo com quadro novo é redesenhado, sem percorrer a árvore visual. Fora da Visualização ou com a janela minimizada, nenhum quadro ao vivo é copiado nem desenhado.
- A barra do tile selecionado é atualizada a cada 400 ms, e na hora ao trocar de tile.
- Medição no Windows com 4 câmeras sintéticas 640×360 a 15 fps, build Debug, mesmo computador: o processo do app passou de cerca de 640 para 580 milhões de ciclos por segundo com a janela aberta (-9%) e de 392 para 204 minimizada, antes da suspensão (-48%). A memória privada não mudou de forma perceptível (221–227 MB antes, 224–233 MB depois).

### Correções
- Tiles parados por senha recusada voltam quando um login do mesmo DVR dá certo, sem reiniciar os que já tocam.
- A barra de status mostra "Sem sinal" durante falhas, e não "Conectando".
- Os FFmpeg não ficam soltos se o app morrer (Job Object no Windows).
- `FakeDvr` usa `libopenh264` quando o FFmpeg não tem `libx264`, caso do FFmpeg que acompanha o projeto.

### Testes
- 153 testes passando no Windows, entre eles 100 ciclos de abrir, falhar e fechar vídeo sem sobrar processo nem acumular handles. Não verificado: Linux, DVR real e execução de 24 a 72 horas.

## 0.33.1 — 2026-12-23

### Correções
- **Data da foto na Reprodução**: `TryGetPhotoTimestamp` (usado por `CapturePhoto`) usa a data de `_search.Start` com `Clock`, não mais o campo `Date` do calendário, que pode mudar sem uma nova busca. A hora do computador continua valendo apenas para fotos ao vivo.
- **Gravações que atravessam a meia-noite**: `HandleFound` recorta cada gravação a `search.Start`–`search.End` — os mesmos limites usados nos segmentos — antes de comparar os segundos para abrir com `initialSecond`. A gravação de 25/10 23:30–26/10 00:30 abre em 00:15 às 00:20 e em 00:25 às 10:05 (aviso de última gravação); a de 26/10 23:30–27/10 00:30 abre em 23:45 às 23:50. A busca normal continua começando do início.
- **Etiqueta em grades densas**: com `IsCompact`, a etiqueta do tile mostra só o nome da câmera, sem o nome do DVR; nas demais grades mantém “DVR · Câmera”. A dica do mouse e a barra inferior continuam com o título completo.

### Testes
- 95 testes passando. O teste de timestamp da foto busca um dia de verdade, altera `Date` sem nova busca e confere que a foto mantém o dia pesquisado. Três casos novos cobrem as gravações que atravessam a meia-noite (início e aviso) e um teste novo cobre a etiqueta compacta e a preservação do título completo. Os testes novos falharam antes das correções.

## 0.33.0 — 2026-12-23

### Novidades
- **Foto da câmera**: botão na barra de ações do tile, botão na Reprodução e tecla `S` (na Visualização, usa o tile selecionado).
  Salva direto em `Imagens/DvrNext` com nome `dispositivo-camera-aaaa-MM-dd-HH-mm-ss.png` (nomes limpos por
  `ExportName.Component`); em caso de colisão acrescenta `-2`, `-3`… e nunca sobrescreve. Os pixels são copiados do
  `WriteableBitmap` na thread da interface e o PNG é codificado pelo Avalonia e gravado em segundo plano por uma
  interface pequena (`IPhotoWriter`/`PngPhotoWriter`). Ao vivo usa a hora do PC; na Reprodução usa `Date` e `Clock`
  da gravação. Mostra “Foto salva: …” ou o erro por cerca de 3 s, inclusive no modo TV; sem imagem mostra
  “Sem imagem para salvar.”. `S` é ignorado em TextBox/ComboBox, com diálogo aberto ou com Ctrl/Alt.
- **Nome da câmera sempre visível**: etiqueta translúcida no canto superior esquerdo do tile com `Title` e
  reticências, em uma grade própria que reserva o espaço do selo de estatísticas à direita; em grades densas
  (7+ colunas, como 8×8) o selo e a etiqueta ficam compactos, sem sobreposição, e no modo TV usam tipografia maior.
  A opção “Mostrar o nome da câmera nos vídeos” vem ligada por padrão, é persistida em `ViewPreferences.ShowCameraName`
  e respeitada em todo o app.
- **Menu do botão direito no tile**: Ampliar/Restaurar, Salvar foto, Qualidade (Igual ao geral, SD, HD, HD+),
  Reconectar, Ver gravação e Fechar canal, com itens desabilitados conforme o estado; abre também pela tecla de menu
  e por Shift+F10. O botão direito seleciona o tile sem arrastar nem ampliar. A qualidade por câmera fica em
  `MosaicSlot.QualityOverride` e num campo opcional novo (`SavedSlot.QualityOverride`/`quality_override`) — o campo
  `quality` legado continua sendo gravado para todos os tiles e não vira exceção. A exceção acompanha a câmera na
  troca de posição, é limpa ao substituir a câmera ou fechar o canal e não é reiniciada quando outra câmera muda de
  qualidade ou o seletor global muda. Reconectar reinicia só o tile e chama `DeviceSessionManager.Connect` com
  `userInitiated: true`, voltando a tentar após uma recusa de autenticação.
- **Ver gravação a partir do ao vivo**: o menu do tile abre a Reprodução com o dispositivo e a câmera atuais, data de
  hoje, busca 00:00:00–23:59:59 e início 5 min antes da hora atual (mínimo 00:00:00). `HandleFound` aceita a posição
  inicial opcional; a busca normal continua começando do início. Sem gravação no horário, abre a próxima do dia; se
  não houver nenhuma depois, abre 5 min antes do fim da última gravação do dia sem passar do início dela e avisa. Sem
  gravações, mantém “Nenhuma gravação neste período.”. O modo TV é encerrado antes de trocar de página e os streams ao
  vivo continuam como antes.
- **Arrastar canal da barra lateral para um tile**: o pressionar inicia captura de ponteiro e o soltar decide entre
  clique (até 7,9 px de movimento) e arrasto (a partir de 8 px). O tile de destino fica destacado, a câmera substitui
  a que estiver no tile e o destino é selecionado; soltar fora ou Esc cancela. O clique simples continua usando o
  tile selecionado e o arrasto entre tiles para trocar posições continua funcionando.
- **Limpeza da Visualização e tema**: a linha `LiveSummary` do topo foi removida (mantida na barra de status), assim
  como o botão lateral de Modo TV (ficam o botão TV do cabeçalho e F11). Opções ganhou Tema (Sistema, Claro, Escuro),
  aplicado ao clicar em Salvar opções e persistido em `Preferences.Theme`; `--theme` tem prioridade só na execução
  (o padrão de `AppOptions.Theme` passou a ser nulo quando não informado). O cartão de Opções ficou rolável para o
  botão Salvar continuar visível em 1000×660.

### Testes e QA
- 91 testes automatizados; novos testes cobrem o serviço de foto com gravador falso (nome, pasta, colisão, erro),
  timestamp da Reprodução, fanout de mensagens, nome de câmera, menu/qualidade por câmera, restauração, troca e
  reconexão, abertura de gravação (5 min antes, lacuna, última gravação, sem gravações, modo TV) e arrasto.
- Cenários de QA novos: `photo-writer` (confere o PNG real gerado pelo Avalonia) e `names-8x8` (etiquetas e selo em
  64 tiles). QA visual conferido com banco temporário nos temas claro e escuro, em 1000×660 e 1920×1080 (a janela
  normal do Windows ficou limitada à área de trabalho em 1920×1061; o modo TV ocupou 1920×1080).

## 0.32.1 — 2026-12-23

### Correções
- **Autenticação recusada**: uma recusa de autenticação (inclusive durante uma reconexão) encerra as tentativas
  automáticas do dispositivo e mantém o motivo real no tile (“Autenticação recusada pelo DVR…”). Vários tiles do
  mesmo DVR não multiplicam logins; apenas ação do usuário (clicar no dispositivo, verificar canais ou salvar o
  cadastro) volta a tentar. Falhas de rede e timeout continuam reconectando com backoff.
- **Player de vídeo**: se a leitura do stdout falhar (codec não suportado ou resolução inválida), o FFmpeg é encerrado
  em poucos segundos e a exceção original é propagada, em vez de esperar indefinidamente pelo processo.
- **Fallback para CPU**: `FfmpegCommands` só adiciona `-hwaccel` quando o método foi resolvido; `null` significa CPU
  também no Windows. `HardwareAcceleration.Resolve` respeita `DVRNEXT_HWACCEL` e o parâmetro `configured` antes do
  padrão do Windows (`none` = CPU; `auto`/vazio = `d3d11va`).
- **Streams fora do layout**: reduzir o layout (predefinido ou grade livre) suspende a decodificação das posições
  ocultas mantendo o vínculo; aumentar o layout retoma essas câmeras automaticamente. O modo Ampliar mantém os demais
  streams ativos. Preferências continuam guardando as câmeras ocultas e a restauração não as inicia.
- **Verificação de canais**: não reinicia tiles que já estão com o mesmo dispositivo, canal e qualidade; um canal
  tocando ao vivo conta como funcionando mesmo que a sondagem expire por timeout; mudanças feitas pelo usuário no
  mosaico durante a verificação são preservadas.
- **Teste de fallback GPU→CPU** agora roda no Windows e no Linux com um processo auxiliar de teste (`tests/FakeFfmpeg`).

### Testes
- 75 testes passando no Windows; novas regressões para bloqueio de autenticação (gerenciador e múltiplos tiles),
  encerramento do FFmpeg por codec/resolução inválida, fallback CPU, configuração de aceleração no Windows,
  suspensão/retomada de streams fora do layout, restauração de layout salvo e reconciliação não destrutiva da
  verificação de canais.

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
