# DvrNext — Lista de TO-DO

Atualizado em 2026-12-22 (continuação Linux). Legenda: `[x]` concluído, `[ ]` pendente.

## 1. Linux (próximo passo)

- [x] Compilar e executar em Linux x64: `dotnet build DvrNext.slnx -c Release` (0 avisos) e 52 testes passando. Validação feita com .NET SDK 11.0.101 e alvo `net10.0`; como havia só o runtime 11, a execução usou `DOTNET_ROLL_FORWARD=Major`.
- [x] Fonte com fallback multiplataforma (`Inter`, `Noto Sans`, `DejaVu Sans`) e captura validada em X11/Xvfb.
- [ ] Validar a interface FluentAvaloniaUI em Wayland nativo e escalas DPI 100/125/150%, janela mínima 1000×660 e tela 1366×768 (a captura padrão 1240×740 foi conferida em Xvfb).
- [x] FFmpeg no Linux: `FfmpegLocator` testa `PATH` e `DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE`; `scripts/fetch-ffmpeg.sh` baixa o build BtbN 8.1 LGPL estático para `third_party/ffmpeg/linux-x64` (validado, com `LICENSE.txt`); `DvrNext.App.csproj` copia `ffmpeg/` para a saída; mesmos argumentos (`rawvideo bgra`, `-progress`, `h264_metadata`/`hevc_metadata`) cobertos pelos testes.
- [x] Aceleração por GPU: `HardwareAcceleration` resolve D3D11VA (Windows), VAAPI/CUDA/QSV (Linux) e VideoToolbox (macOS), com `DVRNEXT_HWACCEL=auto|vaapi|cuda|qsv|none`; `RtspVideoPlayer` refaz em CPU quando a GPU falha antes do primeiro quadro; decodificação VAAPI validada localmente e fallback coberto por teste.
- [x] Credenciais fora do Windows: `AesFileCredentialProtector` grava `credential.key` com `chmod 600` e reforça a permissão em chaves existentes; limitação da chave local documentada na interface, README e NOTICE. Integração com Secret Service/libsecret/Keychain fica para o futuro.
- [x] Caminhos: `DvrNextPaths` confirmado para Linux (`$XDG_DATA_HOME/dvrnext`, padrão `~/.local/share/dvrnext`) e macOS (`~/Library/Application Support/DvrNext`), com testes; `--db` relativo resolve pelo diretório atual.
- [ ] Migração assistida de banco SIMNeo legado (`simneo.db`): opção explícita de abrir/copiar com backup (o esquema v4 continua compatível; hoje só é possível apontar `--db` manualmente).
- [x] Inicialização automática: `~/.config/autostart/dvrnext.desktop` no Linux (respeitando `XDG_CONFIG_HOME`) e LaunchAgent `com.dvrnext.app` no macOS; texto da opção virou "Iniciar com o sistema"; testes incluídos.
- [ ] Testar `StorageProvider` (seleção de ZIP e salvamento MP4) interativamente em X11/Wayland; validar permissões Flatpak/sandbox. Arrastar/soltar continua fora do escopo.
- [x] Testar `--screenshot` (Skia em X11/Xvfb) e cenários de QA no Linux; capturas atualizadas em `docs/screenshots`.
- [ ] Empacotar: `scripts/publish.sh` gera `linux-x64` self-contained (`tar.gz` + `.sha256`, FFmpeg e licenças incluídos); falta testar em máquina limpa sem .NET e criar `.deb`/AppImage.

## 2. FluentAvaloniaUI e interface

- [x] Adicionar `FluentAvaloniaUI 3.1.0` com `FluentAvaloniaTheme` (acento verde) e `FANavigationView`.
- [x] Redesenhar páginas, cartões, diálogos, calendário, tiles e controles com estilos Fluent.
- [ ] Tema escuro adaptativo: hoje `RequestedThemeVariant="Light"` e várias cores hexadecimais fixas (`DvrTextBrush`, `DvrPaneBrush`, etc.); migrar para `ThemeDictionaries`/recursos do FluentAvalonia e testar tema do sistema.
- [ ] Avaliar substituir os overlays custom de diálogo por `FAContentDialog`/janelas de diálogo nativas, com foco preso, Esc para fechar, Tab e leitor de tela.
- [ ] Acessibilidade: `AutomationProperties.Name`, contraste, navegação por teclado na linha do tempo/mosaico/calendário, atalhos.
- [ ] Testar a janela em 1000×660, 1240×740, 1920×1080 e ultrawide; ajustar `FANavigationView` (pane compacto) em larguras menores.
- [ ] Refinar ícones e marca (logo atual é um "play" verde gerado); avaliar SVG/tema de bandeja e ícone Linux.
- [ ] Revisar textos em português e preparar localização (`pt-BR`, `en-US`) com recursos .resx/axaml.
- [ ] Testes de UI headless (`Avalonia.Headless.XUnit`) para navegação, foco e diálogos FluentAvalonia.

## 3. Núcleo e funcionalidades

- [ ] **Cloud/P2P por serial**: não implementado (o upstream usa a DLL proprietária `libt2u.dll`). Avaliar implementação legal/alternativa ou remover os campos de serial da interface e documentar claramente.
- [ ] Validar com DVRs reais Intelbras/Dahua (legado e DHIP): canais, keep-alive, busca/gravação, playback, exportação, SD/HD, aceleração GPU e reconexão. **Parcial:** em DVR Dahua real foram confirmados login legado, 32 canais, keep-alive, RTSP ao vivo HD/SD com CPU e VAAPI e a renderização de 4 canais na interface; corrigidos `-rw_timeout` (opção removida no FFmpeg 8 que fazia o app reportar "Stream não encontrado") e o frame buffer errado no tile ao vivo (tela preta); faltam DHIP, busca/gravação, playback, exportação e reconexão.
- [ ] Vídeo Jufeng/Xiongmai: hoje só login/canais/keep-alive (como no upstream). Avaliar suporte a RTSP/reprodução.
- [ ] Exportação MP4: validar DAR 16:9 (VUI/SAR) em VLC/players, H.264 e H.265; áudio não faz parte do escopo atual; testar arquivos >4 GB e caminhos UNC.
- [ ] Reprodução: validar troca de canal, fim do trecho, pausa/seek e velocidades 1×–16× em DVR real; revisar sincronização da linha do tempo e eventos de erro.
- [ ] Importação SIM Next: testar arquivos reais (AES e ZipCrypto); DDNS/IP alternativa não são importados (como upstream); documentar.
- [ ] Migração de banco SIMNeo legado: opção explícita de abrir/copiar `simneo.db` antigo (esquema v4 e DPAPI são compatíveis no Windows); backup antes de migrar.
- [ ] Revisar proteção contra execução simultânea com o SIMNeo original no mesmo banco (WAL/escrita) e adicionar instância única do DvrNext.
- [ ] Atualização automática/versionamento próprio: hoje a versão é 0.26.2 herdada do SIMNeo; definir esquema de versões, changelog e tags.

## 4. Qualidade, CI e entrega

- [x] Rebrand completo para DvrNext: solução, projetos, namespaces, `DvrNext.exe`, caminhos, chave de inicialização, novo ícone/logo e banco padrão.
- [x] Build Release com zero avisos; 52 testes passando; smoke test do ZIP win-x64 publicado.
- [x] QA visual por cenários e capturas em `docs/screenshots` (atualizadas com o build Linux).
- [x] Repositório privado `AbsoultMMA/DvrNext` criado e código enviado.
- [x] CI GitHub Actions (`.github/workflows/ci.yml`): `ubuntu-latest` e `windows-latest` com cache NuGet, `dotnet build`/`dotnet test` e publicação de artefatos `linux-x64`/`win-x64`. Primeira execução no GitHub ainda a conferir.
- [x] Revisão de cobertura: testes adicionados para autostart Linux/macOS, permissões `credential.key`, caminhos XDG, aceleração por GPU, fallback CPU e opções do FFmpeg (52 no total).
- [ ] Análise de segurança: revisar logs sem credenciais, timeout de rede, validação XML/ZIP, permissões de `credential.key`, DPAPI vs AES.
- [ ] Instaladores: MSIX/Inno Setup no Windows; `.deb`/AppImage no Linux; assinatura de código.
- [x] README/TODO/NOTICE/THIRD-PARTY mantidos a cada mudança; política de releases e licenças (AGPL-3.0 do upstream, MIT de Avalonia/FluentAvaloniaUI, LGPL do FFmpeg).
- [ ] Verificar a compatibilidade de `FluentAvaloniaUI 3.1.0` (compilado contra Avalonia 12.1.0) com Avalonia 12.2.2 em Linux e Windows; alinhar versões se surgirem avisos/erros (Linux compilou e rodou sem avisos; falta revalidar o pacote Windows após as mudanças).
- [ ] Remover artefatos de build/debug antigos (`SimNeo.Avalonia.exe` em `bin` local não é versionado) e manter `.gitignore` para `dist/`, `artifacts/` e FFmpeg baixado.
