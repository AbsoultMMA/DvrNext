# DvrNext — Lista de TO-DO

Atualizado em 2026-12-27 (versão 0.55.0). Legenda: `[x]` concluído, `[ ]` pendente.

## 1. Linux (próximo passo)

- [x] Repetir no Linux x64 o build e os testes da 0.55.0 (2026-12-26/27, SDK 11.0.101, `DOTNET_ROLL_FORWARD=Major`): build com 0 avisos e **436 testes passando** (eram 338 na 0.55.0; 13 falhavam no Linux antes das correções de FakeFfmpeg/testes).
- [ ] Conferir no Linux que o `systemd-inhibit` termina com o app, inclusive com `kill -9`, e que nenhum FFmpeg fica solto (só os argumentos foram testados, no Windows).
- [x] Fonte com fallback multiplataforma (`Inter`, `Noto Sans`, `DejaVu Sans`) e captura validada em X11/Xvfb.
- [x] Testar janela em 1000×660, 1240×740, 1366×768, 1920×1080 e ultrawide 2560×1080 via `--window-size`/Xvfb (ver `docs/screenshots/window-*`); `FANavigationView` em modo `Auto`: compacto (48 px) abaixo de 1120 px e expandido acima.
- [ ] Validar a interface FluentAvaloniaUI em Wayland nativo e escalas DPI 100/125/150% (as capturas e testes atuais usam X11/Xvfb em 96 DPI; o app roda no Wayland do usuário via `./DvrNext`).
- [x] FFmpeg no Linux: `FfmpegLocator` testa `PATH` e `DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE`; `scripts/fetch-ffmpeg.sh` baixa o build BtbN 8.1 LGPL estático para `third_party/ffmpeg/linux-x64` (validado, com `LICENSE.txt`); `DvrNext.App.csproj` copia `ffmpeg/` para a saída; mesmos argumentos (`rawvideo bgra`, `-progress`, `h264_metadata`/`hevc_metadata`) cobertos pelos testes.
- [x] Aceleração por GPU: `HardwareAcceleration` resolve D3D11VA (Windows), VAAPI/CUDA/QSV (Linux) e VideoToolbox (macOS), com `DVRNEXT_HWACCEL=auto|vaapi|cuda|qsv|none`; `RtspVideoPlayer` refaz em CPU quando a GPU falha antes do primeiro quadro; decodificação VAAPI validada localmente e fallback coberto por teste.
- [x] Credenciais fora do Windows: `AesFileCredentialProtector` grava `credential.key` com `chmod 600` e reforça a permissão em chaves existentes; limitação da chave local documentada na interface, README, NOTICE e `docs/security.md`. Integração com Secret Service/libsecret/Keychain fica para o futuro.
- [x] Caminhos: `DvrNextPaths` confirmado para Linux (`$XDG_DATA_HOME/dvrnext`, padrão `~/.local/share/dvrnext`) e macOS (`~/Library/Application Support/DvrNext`), com testes; `--db` relativo resolve pelo diretório atual.
- [x] Migração assistida de banco SIMNeo legado (`simneo.db`): `--migrate-db <arquivo>` copia com `BackupDatabase` do SQLite, valida esquema v1–v4, cria backup `.bak-<timestamp>` do destino e avisa sobre senhas DPAPI fora do Windows; testes incluídos.
- [x] Inicialização automática: `~/.config/autostart/dvrnext.desktop` no Linux (respeitando `XDG_CONFIG_HOME`) e LaunchAgent `com.dvrnext.app` no macOS; texto da opção virou "Iniciar com o sistema"; testes incluídos.
- [ ] Testar `StorageProvider` (seleção de ZIP e salvamento MP4) interativamente em X11/Wayland; validar permissões Flatpak/sandbox. Arrastar arquivos do sistema operacional continua fora do escopo (o arrasto interno de canais da barra lateral para tiles foi entregue na 0.33.0).
- [x] Testar `--screenshot` (Skia em X11/Xvfb) e cenários de QA no Linux; capturas atualizadas em `docs/screenshots`.
- [x] Empacotar: `scripts/publish.sh` gera `linux-x64` self-contained (`tar.gz` + `.sha256`, FFmpeg e licenças incluídos) e `scripts/build-deb.sh` gera `.deb`; pacote extraído validado sem `dotnet` no PATH.
- [ ] AppImage e assinatura de pacotes Linux.

## 2. FluentAvaloniaUI e interface

- [x] Adicionar `FluentAvaloniaUI 3.1.0` com `FluentAvaloniaTheme` (acento verde) e `FANavigationView`.
- [x] Redesenhar páginas, cartões, diálogos, calendário, tiles e controles com estilos Fluent.
- [x] Tema escuro adaptativo: `ThemeDictionaries` claro/escuro para todos os `Dvr*Brush`, controles customizados (`TimelineControl`, `LayoutPreviewControl`) com resolução dinâmica, `RequestedThemeVariant=Default` (segue o sistema) e `--theme system|light|dark`; capturas dos dois temas em `docs/screenshots`.
- [x] Avaliar overlays de diálogo: mantidos os overlays custom (FAContentDialog exigiria refazer o fluxo de foco/escopo), mas agora fecham com Esc, são focáveis por Tab e têm `AutomationProperties.Name`; migrar para `FAContentDialog` com foco preso fica como melhoria opcional.
- [x] Acessibilidade: `AutomationProperties.Name` nos principais controles, contraste conferido em claro/escuro, navegação por teclado no mosaico (Enter/Espaço/setas) e na linha do tempo (setas/Home/End), Esc para fechar overlays e atalhos Ctrl+1–4; falta validação com leitor de tela real.
- [x] Testar a janela em 1000×660, 1240×740, 1366×768, 1920×1080 e 2560×1080; layout conferido por capturas e `--window-size` (FANavigationView compacto em 1000×660; cabeçalho e botões sem corte).
- [x] Visualização ao vivo: perfis SD/HD/HD+/Auto, status em tempo real por tile (FPS/bitrate do FFmpeg, resolução e backend) e resumo no cabeçalho; painel contextual redimensionável com largura persistida.
- [x] Grade livre (1–8 colunas × 1–8 linhas, 1–64 câmeras) no seletor de layouts com pré-visualização e persistência; painel contextual recolhível pelo cabeçalho (160–460 px, visibilidade e largura persistidas); troca de câmeras arrastando um tile sobre outro; seletor de layouts reancorado à área de conteúdo e capturas atualizadas.
- [x] Barra de status da transmissão abaixo do mosaico com estado, canal selecionado, codec, resolução, perfil de qualidade, backend, FPS, bitrate real (`RtspCountingProxy`) e quadros decodificados; resumo agregado à direita.
- [x] Auto-detecção e verificação de todos os canais ao conectar (RTSP substream SD, até 4 em paralelo): estado por canal na barra lateral (verificando/funcionando/sem vídeo) com dica técnica, resumo e botão Verificar/Parar no rodapé, preenchimento automático do mosaico só com canais que funcionam e cancelamento seguro; `FakeDvr --fail-channels` e script com 6 canais (3 e 5 sem vídeo).
- [x] Levantamento de layout e modo TV em [docs/layout-review.md](docs/layout-review.md): modo TV em tela cheia (`--tv`/F11/botão **TV** do cabeçalho), ocultação de painéis e barra de status, tipografia maior nos tiles, cursor/dica auto-ocultos, espaçamentos revisados na barra lateral/tiles/navegação e FakeDvr com animação suave sem piscar.
- [x] **0.33.0 — foto da câmera**: botão na barra do tile, botão na Reprodução e tecla `S`; grava PNG do Avalonia em `Imagens/DvrNext` com nome sanitizado e sufixo `-2`/`-3` sem sobrescrever; usa hora do PC ao vivo e o relógio `Clock` com a data do período pesquisado na Reprodução (corrigido na 0.33.1); aviso de ~3 s visível no modo TV e “Sem imagem para salvar.”; `S` protegido contra foco em TextBox/ComboBox, diálogos e Ctrl/Alt.
- [x] **0.33.0 — nome da câmera sempre visível**: etiqueta translúcida com `Title` e reticências no canto superior esquerdo, sem sobrepor o selo de estatísticas; opção em Opções ligada por padrão e persistida; em grades densas (7+ colunas, como 8×8) selo e etiqueta ficam compactos, legíveis também no modo TV; a etiqueta compacta mostra só o nome da câmera, sem o DVR (corrigido na 0.33.1), e a dica do mouse e a barra inferior mantêm o título completo.
- [x] **0.33.0 — menu do tile e qualidade por câmera**: botão direito, Menu e Shift+F10; itens Ampliar/Restaurar, Salvar foto, Qualidade (Igual ao geral/SD/HD/HD+), Reconectar, Ver gravação e Fechar canal com estados habilitados; exceção em `MosaicSlot.QualityOverride` e novo `SavedSlot.QualityOverride` (`quality_override`) opcional, preservada na troca/restauração e limpa ao substituir/fechar; reconectar usa `Connect(..., userInitiated: true)` e reinicia só o tile.
- [x] **0.33.0 — ver gravação a partir do ao vivo**: abre a Reprodução na câmera e data de hoje, busca o dia inteiro e começa 5 min antes da hora atual (mínimo 00:00:00); cai para a próxima gravação, ou para até 5 min antes do fim da última do dia com aviso, e mantém a mensagem sem gravações; sai do modo TV antes de trocar de página. Gravações que atravessam a meia-noite são recortadas a `search.Start`–`search.End` antes de comparar os segundos para escolher o início (corrigido na 0.33.1).
- [x] **0.33.0 — arrastar canal para tile**: captura de ponteiro na barra lateral com limite de 8 px entre clique e arrasto, destaque do destino, substituição e seleção do tile; soltar fora ou Esc cancela; clique simples e arrasto entre tiles continuam funcionando.
- [x] **0.33.0 — limpeza e tema**: removidas a linha `LiveSummary` do topo e o botão lateral de Modo TV; Tema Sistema/Claro/Escuro em Opções aplicado ao salvar e persistido, com `--theme` valendo só na execução; cartão de Opções rolável para não esconder “Salvar opções” em 1000×660.
- [x] **0.33.1 — correções**: a foto da Reprodução usa a data do período pesquisado com `Clock` (não `Date`); `HandleFound` recorta cada gravação a `search.Start`–`search.End` antes de comparar os segundos, corrigindo gravações que atravessam a meia-noite sem alterar a busca normal; a etiqueta compacta mostra só o nome da câmera. Os testes novos falharam antes das correções e 95 testes passam no Windows.
- [ ] Refinar ícones e marca (logo atual é um "play" verde gerado); avaliar SVG/tema de bandeja e ícone Linux.
- [ ] Revisar textos em português e preparar localização (`pt-BR`, `en-US`) com recursos .resx/axaml.
- [ ] Testes de UI headless (`Avalonia.Headless.XUnit` 12.2 depende de xunit v3 e o projeto usa xunit 2.9; migrar o projeto de testes ou adicionar um projeto de UI separado).

## 3. Núcleo e funcionalidades

- [ ] **Cloud/P2P por serial**: não implementado (o upstream usa a DLL proprietária `libt2u.dll`). Avaliar implementação legal/alternativa ou remover os campos de serial da interface e documentar claramente.
- [ ] Validar com DVRs reais Intelbras/Dahua (legado e DHIP): canais, keep-alive, busca/gravação, playback, exportação, SD/HD, aceleração GPU e reconexão. **Parcial:** em DVR Dahua real foram confirmados login legado, 32 canais, keep-alive, RTSP ao vivo HD/SD com CPU e VAAPI e a renderização de 4 canais na interface; corrigidos `-rw_timeout` (opção removida no FFmpeg 8 que fazia o app reportar "Stream não encontrado") e o frame buffer errado no tile ao vivo (tela preta); faltam DHIP, busca/gravação, playback, exportação e reconexão.
- [ ] Vídeo Jufeng/Xiongmai: hoje só login/canais/keep-alive (como no upstream). Avaliar suporte a RTSP/reprodução.
- [ ] Exportação MP4: validar DAR 16:9 (VUI/SAR) em VLC/players, H.264 e H.265; áudio não faz parte do escopo atual; testar arquivos >4 GB e caminhos UNC.
- [ ] Reprodução: validar troca de canal, fim do trecho, pausa/seek e velocidades 1×–16× em DVR real; revisar sincronização da linha do tempo e eventos de erro.
- [ ] Importação SIM Next: testar arquivos reais (AES e ZipCrypto); DDNS/IP alternativa não são importados (como upstream); documentar.
- [x] Migração de banco SIMNeo legado: `--migrate-db` com validação, backup e aviso de DPAPI (ver seção 1).
- [x] Instância única do DvrNext por banco (`SingleInstanceGuard` com `.lock`) e revisão da concorrência: SQLite WAL/busy_timeout já existentes; documento (`docs/security.md`) alerta para não abrir o SIMNeo original e o DvrNext juntos no mesmo arquivo (o SIMNeo não usa o lock).
- [x] Versionamento próprio: SemVer com versão 0.55.0 em `DvrNext.App.csproj`/`MainWindowViewModel`, [CHANGELOG.md](CHANGELOG.md) e política descrita no changelog.
- [ ] Tag e publicação remota: `v0.33.0`, `v0.33.1` e `v0.34.0` não foram criadas; o trabalho está no ramo local `versao-0.34.0`, sem push (aguardando autorização).
- [x] **0.35.0 — gravação local e aceleração em PCs antigos**: ver o changelog. Trabalho no ramo local `versao-0.35.0`, sem push.
- [ ] Gravação: testar com DVR real (limite de conexões, H.265) e por vários dias; confirmar no Linux; bandeja no Linux.
- [ ] Aceleração: confirmar em Intel de 2ª e 3ª geração no Linux (`i965`) e no Windows (DXVA2).
- [x] **0.55.0 — restauração sem perder gravações, avisos guardados, acesso que continua e movimento na linha do tempo**: ver o changelog.
- [ ] 0.55: receber um aviso no celular, tocar no link e conferir se abre a gravação certa; confirmar que o celular continua conectado no dia seguinte.
- [ ] 0.55: marcar movimento o dia todo por alguns dias com câmeras reais e ver o uso do processador no i5-3320M.
- [x] **0.54.0 — gravações do PC e do servidor no programa, movimento com foto, cópia do servidor e TV que volta ao vídeo**: ver o changelog.
- [ ] 0.54: na TV Android, conferir se ela não entra em descanso só com imagens e se as câmeras voltam ao vídeo.
- [ ] 0.54: avisos de movimento com câmera real, de dia e de noite, por alguns dias (avisos à toa, uso do processador no i5-3320M) e com o Telegram de verdade.
- [x] Proteger gravações do PC pela página Gravações (feito) e completar falhas a partir do DVR (implementado em 2026-12-27; validado com o FakeDvr; falta DVR real).
- [x] **0.52.0 — proteção do cadastro e das gravações**: ver o changelog.
- [x] **0.53.0 — TV simples, painel personalizável e atualizador**: ver o changelog.
- [ ] 0.53: abrir a tela com 4 câmeras na TV Android e conferir Pátio e Recepção; medir a conversão em imagens no i5-3320M.
- [ ] 0.53: publicar uma versão no GitHub com os pacotes e os `.sha256`; depois conferir a atualização real no Windows, no Linux e no Proxmox. O script do servidor só foi testado com comandos simulados.
- [ ] Assinar os pacotes com uma chave guardada fora do GitHub. Hoje o SHA-256 vem do mesmo lugar que o pacote.
- [ ] 0.52: no Linux, desmontar o HD das gravações com o programa aberto e conferir o aviso e a volta; no Proxmox, conferir a restauração automática.
- [x] **0.51.0 — contraste, símbolos, textos e atalhos**: ver o changelog.
- [x] **0.50.0 — teclado, avisos claros e linha do tempo**: ver o changelog.
- [x] Avisar mudanças não salvas também na página Gravar (aviso na página e toast com **Salvar agora** ao sair).
- [x] **0.49.0 — espaçamento da interface**: ver o changelog.
- [ ] 0.49: conferir a interface no Linux e com a escala da tela em 125% e 150%.
- [x] **0.48.0 — muitas câmeras**: ver o changelog.
- [ ] 0.48: medir a memória do FFmpeg no PC antigo, com e sem a placa; no Windows, 16 câmeras pequenas usaram cerca de 1,1 GB com ela e 0,45 GB sem.
- [x] **0.47.0 — vídeo compacto e abertura mais rápida**: ver o changelog.
- [ ] 0.47: conferir no i5-3320M as cores do vídeo e a linha "Vídeo em NV12" nos registros. Aumentar a memória de vídeo da interface só se 16 câmeras engasgarem: com NV12, uma rodada de 16 imagens de 640×360 ocupa cerca de 5,5 MB dos 28 MB padrão (conta, não medição).
- [x] Pacote Linux pré-compilado (ReadyToRun), ligado em `DvrNext.App.csproj` para qualquer RID `linux-*`.
- [ ] Abrir o pacote Linux 0.55.0 no i5-3320M e comparar o tempo de abertura com o anterior.
- [x] **0.46.0 — mais leve em PC antigo**: ver o changelog.
- [ ] 0.46: conferir no i5-3320M com `i965` a redução na placa, a escolha do vídeo secundário e o desenho pela placa.
- [x] **0.45.0 — menos uso do processador**: ver o changelog.
- [ ] 0.45: medir no i5-3320M, com DVR real e câmera H.265; medir se reduzir a imagem na própria placa de vídeo compensa; encurtar a volta dos vídeos parados.
- [x] **0.44.0 — segunda tela**: ver o changelog.
- [ ] Segunda tela: testar com dois monitores de verdade, com escalas diferentes e no Linux; avaliar câmeras diferentes em cada monitor e escolha do monitor quando houver três.
- [x] **0.43.0 — telas salvas, rodízio e zoom digital**: ver o changelog.
- [ ] Rodízio: medir num i5-3320M e com DVR real; avaliar abrir o próximo grupo antes da troca, para não mostrar “Conectando…”.
- [x] **0.42.0 — Mica, camadas e ícones no app, na página do servidor e na TV**: ver o changelog.
- [x] **0.41.0 — interface simplificada e barra de status do T.I.**: ver o changelog.
- [x] **0.40.0 — contas no servidor e app do Windows assistindo por ele**: ver o changelog.
- [ ] App pelo servidor: reproduzir no próprio app as gravações do servidor (hoje, só pela página) e testar em rede real, entre dois computadores.
- [ ] Investigar se voltar: um erro interno (500) apareceu uma única vez ao abrir vídeo nos testes da 0.40 e não se repetiu em mais de 1.000 aberturas. Os testes agora falham mostrando a causa.
- [x] **0.39.0 — compactação das gravações antigas**: ver o changelog.
- [ ] Compactação: confirmar com DVR real se `global.getCurrentTime` responde e se as marcas são `Timing`/`Motion`; conferir a detecção com câmera real, de dia e de noite; medir num i5-3320M.
- [x] **0.38.0 — linha do tempo no navegador, corte e proteção**: ver o changelog. No mesmo diretório de trabalho, sem commit.
- [ ] Linha do tempo do servidor: testar com gravações de DVR real, H.265 e celular real.
- [x] **0.37.0 — avisos no celular e ajustes do servidor**: ver o changelog. No mesmo ramo local, sem commit.
- [ ] Avisos: testar com Telegram e e-mail reais.
- [x] **0.36.0 — servidor para Proxmox com página para a TV**: ver o changelog. No mesmo ramo local, sem commit.
- [ ] Servidor: instalar num contêiner Debian do Proxmox pelo `install.sh` e testar com DVR e TV reais.
- [ ] Servidor: tornar o código-fonte acessível a quem usa a página (o repositório está público; falta enviar a versão atual. `--source` muda o link).
- [x] **0.34.0 — estabilidade 24/7**: reconexão sem desistência, vigia de imagem congelada, registros, supervisor opcional, Job Object, PC acordado, menos cópia e desenho por quadro, suspensão com a janela minimizada e `scripts/soak.ps1`.
- [ ] Rodar `scripts/soak.ps1` por 24 a 72 h com um DVR real e registrar o resultado.
- [x] Bolinha do canal na barra lateral: câmera que toca depois de uma verificação falha fica verde na hora (`MarkChannelLive`, coberto por teste).

## 4. Qualidade, CI e entrega

- [x] Rebrand completo para DvrNext: solução, projetos, namespaces, `DvrNext.exe`, caminhos, chave de inicialização, novo ícone/logo e banco padrão.
- [x] Build local com zero avisos e 436 testes passando (Linux x64, 2026-12-27; Windows tinha 338 na 0.55.0); a release anterior teve smoke test do ZIP win-x64 publicado.
- [x] Fake DVR para demonstração: RTSP H.264 com imagens aleatórias por canal/substream (TCP interleaved), opção `--rtsp-port`, script `scripts/run-fake-dvr.sh` e cenário de QA `fake-live`.
- [x] QA visual por cenários e capturas em `docs/screenshots` (histórico, build Linux, temas claro/escuro e tamanhos de janela). Em 0.33.0, no Windows, foram conferidos Visualização/Opções em 1000×660 e 1920×1080 (janela normal limitada à área útil de 1920×1061), modo TV em 1920×1080, temas claro/escuro, PNG real (`photo-writer`) e etiquetas em 8×8 (`names-8x8`), com capturas em diretório temporário. Em 0.33.1, a etiqueta compacta sem o nome do DVR foi conferida visualmente em `names-8x8` (captura temporária).
- [x] Repositório `AbsoultMMA/DvrNext` criado (hoje público) e código enviado.
- [x] CI GitHub Actions (`.github/workflows/ci.yml`): `ubuntu-latest` e `windows-latest` com cache NuGet, `dotnet build`/`dotnet test` e publicação de artefatos `linux-x64`/`win-x64`. **Execução automática (push/pull_request) desligada a pedido em 2026-12-27** para não gastar minutos do GitHub Actions; o workflow só roda manualmente (`workflow_dispatch`).
- [x] Revisão de cobertura: testes adicionados para autostart Linux/macOS, permissões `credential.key`, caminhos XDG, aceleração por GPU, fallback CPU, opções do FFmpeg, instância única, migração de banco, opções de tema/janela, perfis de qualidade, estatísticas em tempo real, grade livre, painel recolhível, troca de posições, barra de status, modo TV/`--tv`, auto-detecção/verificação/cancelamento de canais, `StreamProbe`, `RtspCountingProxy`, `--rtsp-port` e fechamento com Esc (95 no total; 0.33.0 incluiu foto, nome de câmera, menu/qualidade por câmera, ver gravação, arrasto de canal e tema; 0.33.1 adaptou o teste da foto e adicionou três casos de meia-noite e a etiqueta compacta).
- [x] Análise de segurança documentada em [docs/security.md](docs/security.md): logs sem credenciais (com ressalva da URL RTSP em `argv` do FFmpeg), timeout de rede, validação XML/ZIP, permissões de `credential.key`, DPAPI vs AES e lock de instância.
- [x] Instaladores Linux: `.deb` gerado por `scripts/build-deb.sh` (a partir do pacote publicado). Pendentes: MSIX/Inno Setup no Windows, AppImage e assinatura de código.
- [x] README/TODO/NOTICE/THIRD-PARTY/CHANGELOG mantidos a cada mudança; política de releases e licenças (AGPL-3.0 do upstream, MIT de Avalonia/FluentAvaloniaUI, LGPL do FFmpeg).
- [ ] Verificar a compatibilidade de `FluentAvaloniaUI 3.1.0` (compilado contra Avalonia 12.1.0) com Avalonia 12.2.2 em Windows; Linux compilou e rodou sem avisos; falta revalidar o pacote Windows após as mudanças.
- [ ] Remover artefatos de build/debug antigos (`SimNeo.Avalonia.exe` em `bin` local não é versionado) e manter `.gitignore` para `dist/`, `artifacts/` e FFmpeg baixado.

## 5. Revisão de código sobre a 0.55.0 (não lançado)

- [x] **Core**: migração atômica (temporários + promoção), importação e preferências tolerantes a JSON nulo com limpeza de segredos em memória, chave local de credenciais atômica, XML SIM Next com último elemento autocontido, limite por bytes UTF-8 em nomes de exportação, timeout de corpo e cache limitado no `ServerClient`, rollback de atualização sem mascarar o erro original, contagem de falhas no log e `close`/`destroy` independentes no Dahua.
- [x] **Mídia**: estatísticas do FFmpeg não viram 401/404 na classificação de falhas, descarte determinístico do processo do player, `RtspCountingProxy` com query sem caminho, proteção/compactação/limpeza serializadas, continuação única por conversão e prioridade reduzida na análise ao vivo, timeout drenando saída e relay sem falha antiga.
- [x] **Servidor**: saneamento do cadastro carregado/restaurado (listas, câmeras, hash PBKDF2 e iterações), atualizações com retry e 409 em procura concorrente, importação/edição de DVR consistentes, `ServerState` descartado pelo DI aguardando Hub/Images, nomes de tela/TV sem caracteres de controle, página da TV robusta a JSON/URI inválidos e `DVR_NEXT_TRUST_PROXY=1` opcional.
- [x] **App**: Calendário → Hoje usa a data real, diálogo de equipamento permanece aberto em falha de salvamento, linha do tempo só com botão esquerdo e foco, aviso de mudanças não salvas em Gravar, erros mais duradouros e acessíveis, descarte de `CancellationTokenSource` em `DeviceSessionManager` e `PlaybackViewModel`.
- [x] **Linux/Testes**: `FakeFfmpeg` responde a `-hwaccels` sem log falso nem travar; 436 testes passando em Linux x64.
- [x] **Rodízio na TV (0.56)**: administração em **Telas** liga a troca automática (10 s–5 min) na página `/tv` sem tela fixa; `/tv/<tela>` continua fixo. Endpoints `/api/admin/rodizio` e `/api/tv/rodizio`, persistido no cadastro e saneado no carregamento/restauração.
- [x] **Proteção das gravações do PC pela página Gravações (0.56)**: botão **Proteger/Desproteger** grava/remove `.keep` dos arquivos do período pesquisado quando a origem é **Neste computador**, com a limpeza automática respeitando a marcação.
- [x] **Credenciais do DVR fora do FFmpeg**: proxies RTSP locais (`RtspCountingProxy`/`RtspSpeedProxy`) autenticam por desafio Basic/Digest MD5/MD5-sess/SHA-256/SHA-256-sess e o FFmpeg recebe só a URL local sem usuário/senha em ao vivo, reprodução, exportação, teste de canais, gravação local e servidor (`LiveHub`); coberto em `MediaHardeningTests`.
- [x] **Fila de avisos do servidor por canal**: Telegram e e-mail têm pendentes, recuo e contagem de falhas independentes; um canal quebrado não bloqueia o outro nem avisos novos, e o estado parcial sobrevive a reinício.
- [x] **I/O fora da thread de UI**: `SaveOptions` agora é comando realmente assíncrono; teste de conexão lê a senha dentro do `Task.Run`; `DeviceDeleted`, telas salvas e segundo monitor gravam em segundo plano com fila e espera no fechamento.
- [x] **Memória nativa**: `Nv12Image` e `FrameBitmap` implementam `IDisposable`, descartam `SKImage`/`WriteableBitmap` antigos em troca de resolução/fonte/reset e são liberados no encerramento de slots e reprodução.
- [x] **Proxy reverso confiável**: teste cobre `DVR_NEXT_TRUST_PROXY=1` (IP encaminhado no limite de tentativas e cookie `Secure`), e sem a variável o comportamento não muda.
- [x] **Aviso de servidor fora do ar no app**: ao cair ou voltar um equipamento do tipo Servidor DvrNext, o programa mostra o alerta na tela; DVR comum e desconexão manual não disparam.
- [x] **Aviso prévio de disco no servidor**: Telegram/e-mail avisam quando o espaço livre chega a 5 GB do mínimo configurado, antes de a gravação parar.
- [x] **Ícone do servidor na tela inicial do celular (0.56/Depois)**: `manifest.webmanifest`, ícones 180/192/512/maskable a partir do logo, service worker mínimo, CSP com `manifest-src`/`worker-src` e vínculo em `/admin` e `/tv`.
- [x] **Completar falhas da gravação local a partir do DVR (0.56)**: página Gravar com campo de dias (0 desliga, limitado pela retenção) e botão **Completar agora**; consulta as gravações do DVR (Intelbras/Dahua por IP) e copia os trechos que faltam, respeitando agenda (contínua/agenda), qualidade HD/SD, retenção, tamanho máximo e espaço livre mínimo; cópia sem recodificar, sem normalizar proporção e em pedaços do tamanho do segmento; relógio do DVR corrigido pelo horário informado por ele; laço a cada 30 min (sem consultar o DVR quando a pasta local já cobre o período), adiamento de falhas por 24 h, nova tentativa manual e status na página. Testes em `RecordingBackfillTests`, `RecordingBackfillUiTests` e `RecordingTests`; fluxo real validado com FakeDvr (falha de 35 s → MP4 de ~1,6 MB com pasta e fim corretos) e cabeçalho compatível com gravação local. Também: corte local aceita MP4 comum e ignora `btrt`; FakeDvr responde a `global.getCurrentTime` e usa o vídeo principal no playback.
- [ ] Validar o completar falhas em DVR real (Intelbras/Dahua): gravação em HD e SD, relógio do DVR atrasado/adiantado, falha de algumas horas, DVR desligado no meio, muitas câmeras/limite de conexões e retomada após reiniciar o programa. A cópia usa a reprodução RTSP em 1×, então falhas longas demoram o mesmo tempo; confirmar se o DVR real acelera ou limita essa reprodução.
- [ ] Revalidar o pacote Windows após estas mudanças (o CI automático está desligado a pedido; sem gasto em Actions).

## 6. Desempenho e gravação (medição local, 2026-12-27)

Máquina: Linux x64, 2 vCPU (1,8 GHz), 7,6 GiB RAM, Intel UHD 610 (`/dev/dri/renderD128`), FFmpeg 9.1. A carga oscilou entre ~1 e ~2 durante as medições; os números abaixo são A/B repetidos, sem `perf`/`hyperfine` disponíveis.

- [x] **Biblioteca de gravações (64.512 arquivos, 16 câmeras × 14 dias)**: `Scan` 288–508 ms (a frio ~1,15 s), `PlanCleanup` ~141–151 ms, `Delete` de 34.608 arquivos ~0,87–0,88 s. A limpeza não faz mais uma segunda varredura completa: o índice em memória é atualizado só com os arquivos apagados (~0,3–0,5 s a menos por limpeza).
- [x] **Disco abaixo do mínimo**: varredura/limpeza imediata ao cruzar o limite e depois a cada `CleanupInterval` (5 min), em vez de a cada `SpaceCheckInterval` (1 min); o espaço livre continua sendo conferido a cada minuto e a gravação retoma assim que volta. Teste novo em `RecordingTests`.
- [x] **Início da gravação**: sondagem RTSP 2 s/1 MB → 0,5 s/500 KB e progresso a cada 0,25 s com verificação a cada 250 ms. Em A/B limpo, primeiro andamento do FFmpeg: 3,53–3,73 s → 1,97–2,10 s; estado “Gravando” no FakeDvr: 1 canal 5,65 → 4,60 s, 4 canais 6,87 → 6,12 s (o restante é o próprio encoder do FakeDvr/FFmpeg).
- [x] **Custo de gravação no FakeDvr**: 4 canais SD/HD, 12–15 s, CPU de bench+FFmpeg de gravação 10–22% de um núcleo (~5–11% da máquina de 2 vCPU; 100% = 1 núcleo), FakeDvr+encoders 12–26% (SD) e 26–47% (HD) de um núcleo, RSS do serviço de gravação+FFmpeg ~330 MB com 4 canais (~145 MB com 1); saída 4 SD 12 s ~1,0–1,4 MB e 4 HD 12 s ~1,9–2,8 MB. A gravação copia o fluxo, sem recodificar; o custo dominante é o DVR/encoder.
- [x] **Abertura do app**: 64 `LiveTileView` criados na abertura custavam ~1,47 s; agora só os do layout em uso (4 no padrão) são criados, e os demais sob demanda ao trocar de layout (inclusive personalizado e segunda tela). Sob Xvfb, a janela ainda leva ~1,4–2,2 s para carregar o XAML e ~1 s para aparecer, e o renderer de teste usa software (`Desenho: processador`); a abertura completa medida ficou ~8–9 s até inicializar (o tempo total do processo, com Xvfb e o atraso de 900 ms da automação, ficou em ~12–13 s, com ruído de ~1–2 s entre execuções; a diferença direta medida foi a criação dos tiles, 64 vs. 4). Validar em Wayland/desktop real para separar o custo do Xvfb.
- [x] **Aceleração**: opções sem driver forçado são testadas primeiro; se o VAAPI padrão inicia bem na placa, `i965`/`iHD` não são testados (nesta máquina, ~0,2–0,3 s e um FFmpeg a menos por abertura). Em Intel antiga, onde o padrão falha, os drivers forçados continuam sendo tentados.
- [ ] Repetir estas medições em DVR real e em Wayland nativo (Xvfb usa desenho por software e o FakeDvr encoda o vídeo sintético, o que infla a abertura e o início da gravação); considerar reduzir o XAML da janela (~1,4–2,2 s) se a abertura real incomodar.

## 7. Servidor — desempenho (medição local, 2026-12-27)

O servidor usa o mesmo `DvrNext.Media` do app, então herda as otimizações de gravação: sondagem RTSP de 0,5 s, `-stats_period` de 0,25 s, limpeza sem segunda varredura e controle de varredura com disco baixo. O backfill não é exposto na interface do servidor; a compactação continua opt-in. A auditoria estática e as medições abaixo foram feitas com o servidor real + FakeDvr (2 vCPU, 1,8 GHz, 7,6 GiB) e uma biblioteca sintética de 23.040 arquivos (8 câmeras × 10 dias × 288/dia).

- [x] **Linha do tempo e arquivos**: `RecordingLibrary.ScanDay`/`Days`/`Find` usam a pasta da câmera pelo sufixo `(dispositivo-canal)`, com queda para a leitura de todos os marcadores só quando a pasta foi renomeada; `Find` resolve um arquivo pelo horário exato sem varrer o dia; `SpansBetween` não varre o dia seguinte quando o fim é meia-noite. `ServerHost.RecordingFile` passou a usar `Find` (antes escaneava o dia inteiro a cada trecho de vídeo). Com aquecimento, `/api/admin/linha` caiu de ~26 ms para ~16 ms de mediana (~34 → ~19 ms de CPU por pedido), `/api/admin/arquivo` de ~4,8 ms para ~3,6 ms (~7,3 → ~5,0 ms de CPU) e `/api/admin/protegidos` de ~164 ms na primeira chamada para ~2,5 ms em cache de 5 s (invalidado ao proteger/desproteger).
- [x] **Imagens ao vivo no rodízio**: `LiveImages` agora mantém o conversor por 3 s após a última tela sair, como o `LiveHub` já fazia com o vídeo; a troca de tela do rodízio não recria o FFmpeg de JPEG. O teste `Server_sends_pictures_only...` confirma que a conversão continua por um instante e depois para.
- [x] **Polls do servidor**: `MotionLog.Read` não abre arquivo nem paga `FileNotFoundException` em dia sem movimento; `ServerUpdates.Read` usa opções estáticas e evita exceção quando `estado.json` não existe. `ServerUpdates.Read` e `MotionLog.Read` não mudam o formato público.
- [x] **Medição do servidor (15 s de aquecimento, 15 s de janela)**: ocioso ~0,8% de um núcleo; 4 câmeras HD ao vivo ~9,0% de um núcleo (~4,5% da máquina de 2 vCPU), ~340 MB e 4 FFmpeg de cópia; gravação contínua de 4 HD ~4,0% de um núcleo e ~340 MB; gravação + 4 HD ao vivo compartilham a mesma conexão (4 FFmpeg em vez de 8) e ficam em ~4,9% de um núcleo; imagens em 4 câmeras ~11,4% de um núcleo, ~590 MB e 8 FFmpeg; análise de movimento em 4 câmeras ~8,5% de um núcleo, ~575 MB e 8 FFmpeg. O custo dos encoders do FakeDvr/FFmpeg fica fora desses números do servidor.
- [ ] Validar no contêiner Proxmox com 1 GB de memória (especialmente imagens/movimento com 4+ câmeras, que ficaram em ~575–590 MB com os FFmpeg filhos) e em DVR real; considerar fundir as conversões de imagens/movimento ou usar a qualidade gravada quando o servidor gravar em SD, para reduzir conexões/processos.
