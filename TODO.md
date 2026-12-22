# DvrNext — Lista de TO-DO

Atualizado em 2026-12-22. Legenda: `[x]` concluído, `[ ]` pendente. O foco imediato é continuar no Linux.

## 1. Linux (próximo passo)

- [ ] Compilar e executar em Linux x64: `dotnet build DvrNext.slnx -c Release` e `dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj` (o código já usa `.NET 10`, Avalonia 12 e FluentAvaloniaUI 3.1; ainda não houve build Linux).
- [ ] Validar a interface FluentAvaloniaUI em X11 e Wayland: fontes (`Segoe UI Variable Text` não existe no Linux; cair para `Inter`/`Noto Sans`), ícones de `FANavigationView`, escala DPI (100/125/150%), janela mínima 1000×660 e tela 1366×768.
- [ ] FFmpeg no Linux: testar `ffmpeg`/`ffprobe` do `PATH`, `DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE` e criar `scripts/fetch-ffmpeg.sh` (build Linux) ou instruções por distro. Confirmar os mesmos argumentos (`rawvideo bgra`, `-progress`, `h264_metadata`/`hevc_metadata`) e gerar os `ffmpeg/LICENSE.txt` do pacote Linux.
- [ ] Aceleração por GPU: hoje o toggle passa `-hwaccel d3d11va` (só Windows). Implementar VAAPI/NVDEC/QSV no Linux (ou desabilitar o toggle/forçar CPU no Linux até existir) e validar fallback para CPU.
- [ ] Credenciais fora do Windows: `AesFileCredentialProtector` já funciona com `credential.key`, mas revisar permissão `chmod 600` e, para produção, integrar Secret Service/libsecret (ou avisar claramente que a chave é local). Testar leitura de banco existente.
- [ ] Caminhos: confirmar `DvrNextPaths` em Linux (`~/.local/share/dvrnext/dvrnext.db`, respeitando `XDG_DATA_HOME`) e macOS (`~/Library/Application Support/DvrNext`). Avaliar migração automática de um banco SIMNeo legado.
- [ ] Inicialização automática: `StartupService` usa o Registro do Windows. Implementar `~/.config/autostart/dvrnext.desktop` no Linux e LaunchAgent no macOS; trocar o texto "Iniciar com o Windows" por "Iniciar com o sistema" quando não estiver no Windows.
- [ ] Testar `StorageProvider` (seleção de ZIP e salvamento MP4) no Linux; validar arraste/solta futuro, permissões Flatpak/sandbox e `--db` relativo.
- [ ] Testar `--screenshot` (Skia em X11/Wayland) e todos os cenários de QA no Linux; atualizar capturas se a fonte/layout mudar.
- [ ] Empacotar `linux-x64` self-contained (`tar.gz`, `.deb`/AppImage futuramente) e testar em máquina limpa sem .NET instalado.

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
- [ ] Validar com DVRs reais Intelbras/Dahua (legado e DHIP): canais, keep-alive, busca/gravação, playback, exportação, SD/HD, aceleração GPU e reconexão.
- [ ] Vídeo Jufeng/Xiongmai: hoje só login/canais/keep-alive (como no upstream). Avaliar suporte a RTSP/reprodução.
- [ ] Exportação MP4: validar DAR 16:9 (VUI/SAR) em VLC/players, H.264 e H.265; áudio não faz parte do escopo atual; testar arquivos >4 GB e caminhos UNC.
- [ ] Reprodução: validar troca de canal, fim do trecho, pausa/seek e velocidades 1×–16× em DVR real; revisar sincronização da linha do tempo e eventos de erro.
- [ ] Importação SIM Next: testar arquivos reais (AES e ZipCrypto); DDNS/IP alternativa não são importados (como upstream); documentar.
- [ ] Migração de banco SIMNeo legado: opção explícita de abrir/copiar `simneo.db` antigo (esquema v4 e DPAPI são compatíveis no Windows); backup antes de migrar.
- [ ] Revisar proteção contra execução simultânea com o SIMNeo original no mesmo banco (WAL/escrita) e adicionar instância única do DvrNext.
- [ ] Atualização automática/versionamento próprio: hoje a versão é 0.26.2 herdada do SIMNeo; definir esquema de versões, changelog e tags.

## 4. Qualidade, CI e entrega

- [x] Rebrand completo para DvrNext: solução, projetos, namespaces, `DvrNext.exe`, caminhos, chave de inicialização, novo ícone/logo e banco padrão.
- [x] Build Release com zero avisos; 44 testes passando; smoke test do ZIP win-x64 publicado.
- [x] QA visual por cenários e capturas em `docs/screenshots`.
- [x] Repositório privado `AbsoultMMA/DvrNext` criado e código enviado.
- [ ] CI GitHub Actions: `windows-latest` e `ubuntu-latest` com `dotnet test`, build Release e upload de artefatos; cache NuGet; publicar screenshots.
- [ ] Revisar cobertura de testes e adicionar testes para caminhos novos de Linux (autostart, credenciais, paths).
- [ ] Análise de segurança: revisar logs sem credenciais, timeout de rede, validação XML/ZIP, permissões de `credential.key`, DPAPI vs AES.
- [ ] Instaladores: MSIX/Inno Setup no Windows; `.deb`/AppImage no Linux; assinatura de código.
- [ ] README/TODO mantidos a cada mudança; política de releases e licenças (AGPL-3.0 do upstream, MIT de Avalonia/FluentAvaloniaUI, LGPL do FFmpeg).
- [ ] Verificar a compatibilidade de `FluentAvaloniaUI 3.1.0` (compilado contra Avalonia 12.1.0) com Avalonia 12.2.2 em Linux e Windows; alinhar versões se surgirem avisos/erros.
- [ ] Remover artefatos de build/debug antigos (`SimNeo.Avalonia.exe` em `bin` local não é versionado) e manter `.gitignore` para `dist/`, `artifacts/` e FFmpeg baixado.
