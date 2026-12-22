# Changelog

O DvrNext segue [SemVer](https://semver.org/lang/pt-BR/) (`MAJOR.MINOR.PATCH`). A versão fica em
`src/DvrNext.App/DvrNext.App.csproj` e em `MainWindowViewModel.Version`; cada release recebe uma tag `vX.Y.Z`.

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
