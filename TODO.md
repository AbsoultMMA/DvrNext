# DvrNext — Lista de TO-DO

Atualizado em 2026-12-23 (versão 0.32.0). Legenda: `[x]` concluído, `[ ]` pendente.

## 1. Linux (próximo passo)

- [x] Compilar e executar em Linux x64: `dotnet build DvrNext.slnx -c Release` (0 avisos) e 66 testes passando. Validação feita com .NET SDK 11.0.101 e alvo `net10.0`; como havia só o runtime 11, a execução usou `DOTNET_ROLL_FORWARD=Major`.
- [x] Fonte com fallback multiplataforma (`Inter`, `Noto Sans`, `DejaVu Sans`) e captura validada em X11/Xvfb.
- [x] Testar janela em 1000×660, 1240×740, 1366×768, 1920×1080 e ultrawide 2560×1080 via `--window-size`/Xvfb (ver `docs/screenshots/window-*`); `FANavigationView` em modo `Auto`: compacto (48 px) abaixo de 1120 px e expandido acima.
- [ ] Validar a interface FluentAvaloniaUI em Wayland nativo e escalas DPI 100/125/150% (as capturas e testes atuais usam X11/Xvfb em 96 DPI; o app roda no Wayland do usuário via `./DvrNext`).
- [x] FFmpeg no Linux: `FfmpegLocator` testa `PATH` e `DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE`; `scripts/fetch-ffmpeg.sh` baixa o build BtbN 8.1 LGPL estático para `third_party/ffmpeg/linux-x64` (validado, com `LICENSE.txt`); `DvrNext.App.csproj` copia `ffmpeg/` para a saída; mesmos argumentos (`rawvideo bgra`, `-progress`, `h264_metadata`/`hevc_metadata`) cobertos pelos testes.
- [x] Aceleração por GPU: `HardwareAcceleration` resolve D3D11VA (Windows), VAAPI/CUDA/QSV (Linux) e VideoToolbox (macOS), com `DVRNEXT_HWACCEL=auto|vaapi|cuda|qsv|none`; `RtspVideoPlayer` refaz em CPU quando a GPU falha antes do primeiro quadro; decodificação VAAPI validada localmente e fallback coberto por teste.
- [x] Credenciais fora do Windows: `AesFileCredentialProtector` grava `credential.key` com `chmod 600` e reforça a permissão em chaves existentes; limitação da chave local documentada na interface, README, NOTICE e `docs/security.md`. Integração com Secret Service/libsecret/Keychain fica para o futuro.
- [x] Caminhos: `DvrNextPaths` confirmado para Linux (`$XDG_DATA_HOME/dvrnext`, padrão `~/.local/share/dvrnext`) e macOS (`~/Library/Application Support/DvrNext`), com testes; `--db` relativo resolve pelo diretório atual.
- [x] Migração assistida de banco SIMNeo legado (`simneo.db`): `--migrate-db <arquivo>` copia com `BackupDatabase` do SQLite, valida esquema v1–v4, cria backup `.bak-<timestamp>` do destino e avisa sobre senhas DPAPI fora do Windows; testes incluídos.
- [x] Inicialização automática: `~/.config/autostart/dvrnext.desktop` no Linux (respeitando `XDG_CONFIG_HOME`) e LaunchAgent `com.dvrnext.app` no macOS; texto da opção virou "Iniciar com o sistema"; testes incluídos.
- [ ] Testar `StorageProvider` (seleção de ZIP e salvamento MP4) interativamente em X11/Wayland; validar permissões Flatpak/sandbox. Arrastar/soltar continua fora do escopo.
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
- [x] Levantamento de layout e modo TV em [docs/layout-review.md](docs/layout-review.md): modo TV em tela cheia (`--tv`/F11/botões), ocultação de painéis e barra de status, tipografia maior nos tiles, cursor/dica auto-ocultos, espaçamentos revisados na barra lateral/tiles/navegação e FakeDvr com animação suave sem piscar.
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
- [x] Versionamento próprio: SemVer com versão 0.32.0 em `DvrNext.App.csproj`/`MainWindowViewModel`, [CHANGELOG.md](CHANGELOG.md), tag `v0.32.0` e política descrita no changelog.

## 4. Qualidade, CI e entrega

- [x] Rebrand completo para DvrNext: solução, projetos, namespaces, `DvrNext.exe`, caminhos, chave de inicialização, novo ícone/logo e banco padrão.
- [x] Build Release com zero avisos; 66 testes passando; smoke test do ZIP win-x64 publicado.
- [x] Fake DVR para demonstração: RTSP H.264 com imagens aleatórias por canal/substream (TCP interleaved), opção `--rtsp-port`, script `scripts/run-fake-dvr.sh` e cenário de QA `fake-live`.
- [x] QA visual por cenários e capturas em `docs/screenshots` (build Linux, temas claro/escuro e tamanhos de janela).
- [x] Repositório privado `AbsoultMMA/DvrNext` criado e código enviado.
- [x] CI GitHub Actions (`.github/workflows/ci.yml`): `ubuntu-latest` e `windows-latest` com cache NuGet, `dotnet build`/`dotnet test` e publicação de artefatos `linux-x64`/`win-x64`. Primeira execução no GitHub ainda a conferir.
- [x] Revisão de cobertura: testes adicionados para autostart Linux/macOS, permissões `credential.key`, caminhos XDG, aceleração por GPU, fallback CPU, opções do FFmpeg, instância única, migração de banco, opções de tema/janela, perfis de qualidade, estatísticas em tempo real, grade livre, painel recolhível, troca de posições, barra de status, modo TV/`--tv`, auto-detecção/verificação/cancelamento de canais, `StreamProbe`, `RtspCountingProxy`, `--rtsp-port` e fechamento com Esc (66 no total).
- [x] Análise de segurança documentada em [docs/security.md](docs/security.md): logs sem credenciais (com ressalva da URL RTSP em `argv` do FFmpeg), timeout de rede, validação XML/ZIP, permissões de `credential.key`, DPAPI vs AES e lock de instância.
- [x] Instaladores Linux: `.deb` gerado por `scripts/build-deb.sh` (a partir do pacote publicado). Pendentes: MSIX/Inno Setup no Windows, AppImage e assinatura de código.
- [x] README/TODO/NOTICE/THIRD-PARTY/CHANGELOG mantidos a cada mudança; política de releases e licenças (AGPL-3.0 do upstream, MIT de Avalonia/FluentAvaloniaUI, LGPL do FFmpeg).
- [ ] Verificar a compatibilidade de `FluentAvaloniaUI 3.1.0` (compilado contra Avalonia 12.1.0) com Avalonia 12.2.2 em Windows; Linux compilou e rodou sem avisos; falta revalidar o pacote Windows após as mudanças.
- [ ] Remover artefatos de build/debug antigos (`SimNeo.Avalonia.exe` em `bin` local não é versionado) e manter `.gitignore` para `dist/`, `artifacts/` e FFmpeg baixado.
