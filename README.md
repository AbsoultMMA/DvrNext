# DvrNext

**DvrNext** é um aplicativo desktop de videomonitoramento para DVRs e câmeras IP, em **Avalonia 12 + C# / .NET 10**, com interface **FluentAvaloniaUI 3.1** (estilo WinUI).
É um porte independente e rebrand do [SIMNeo 0.26.2](https://github.com/malfacine/SIMNeo), de malfacine, mantendo a licença AGPL-3.0 e a atribuição ao upstream.

![Visualização](docs/screenshots/view.png)

## Estado atual

- **Interface FluentAvaloniaUI**: `FluentAvaloniaTheme` com acento verde próprio, `FANavigationView` com quatro seções (Visualização, Reprodução, Dispositivos, Opções), cartões, diálogos e botões de acento, calendário e linha do tempo redesenhados.
- **Renomeação completa**: solução `DvrNext.slnx`, projetos `DvrNext.App`, `DvrNext.Core`, `DvrNext.Media` e `DvrNext.Tests`, executável `DvrNext.exe`, novo ícone/logo, banco padrão `%LOCALAPPDATA%\DvrNext\dvrnext.db` no Windows e `~/.local/share/dvrnext/dvrnext.db` em Linux.
- **Cadastro de dispositivos**: IP/domínio, campos de serial Cloud/P2P, Intelbras/Dahua e Jufeng/Xiongmai, teste de conexão com contagem de canais, edição, exclusão, busca e keep-alive.
- **Visualização ao vivo**: 18 layouts (grade de 1 a 64, destaque e faixa inferior), SD/HD, Ampliar/Mosaico, fechar canal, parar todos, reconexão com backoff, fallback HD→SD e GPU D3D11VA com fallback para CPU.
- **Reprodução**: busca de gravações por câmera, dia e período; linha do tempo desenhada; clique para buscar; Reproduzir/Pausar/Parar; velocidades 1×, 2×, 4×, 8× e 16× via proxy RTSP que injeta `Scale` no PLAY.
- **Exportação MP4**: cópia direta sem recodificar, normalização de proporção para 16:9 (VUI/SAR via `h264_metadata`/`hevc_metadata` + `-aspect`), progresso, cancelamento e validação de conclusão.
- **Importação do SIM Next**: ZIP com exatamente um XML, senha legada AES-256-CBC, `EncryptedPassword`, limites de tamanho, DTD bloqueado e inserção atômica.
- **Persistência**: SQLite no mesmo esquema v4 do SIMNeo (migrações v1→v4, WAL, chave `preferences`). No Windows a senha usa DPAPI; fora do Windows, AES-256-GCM com arquivo de chave local.
- **44 testes automatizados** passando, build com zero avisos e cenários de QA visual (`--scenario`, `--screenshot`, `--smoke-test`).

## Continuando no Linux

Veja a lista completa em **[TODO.md](TODO.md)**. Resumo do que falta para o Linux:

- Compilar e rodar `dotnet build DvrNext.slnx` / `dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj` em Linux x64 e validar a interface FluentAvaloniaUI em X11/Wayland (fontes, ícones, escala).
- FFmpeg do sistema: o `FfmpegLocator` já procura `ffmpeg`/`ffprobe` no `PATH` ou nas variáveis `DVRNEXT_FFMPEG` / `DVRNEXT_FFPROBE`. O pacote publicado até agora é **win-x64** e traz FFmpeg do Windows; não use essa pasta no Linux.
- Aceleração de vídeo: a opção GPU hoje passa `-hwaccel d3d11va` (Windows). No Linux será necessário suportar VAAPI/NVDEC/QSV ou deixar o toggle fixo em CPU até implementar.
- Credenciais: fora do Windows o código já usa `AesFileCredentialProtector` (chave local `credential.key`). Para produção, integrar Secret Service/libsecret ou qualificar a limitação de segurança.
- Inicialização automática: `StartupService` usa o Registro do Windows. Implementar `~/.config/autostart/dvrnext.desktop` no Linux e LaunchAgent no macOS, ajustando o texto da opção.
- Diálogos nativos de arquivo (`StorageProvider`), empacotamento `linux-x64` (tar.gz/AppImage) e CI em `ubuntu-latest`.

## Executar no Windows

O pacote autocontido x64 (gerado por `scripts\publish.ps1`) fica em `dist\DvrNext-0.26.2-win-x64.zip`: extraia e execute `DvrNext.exe`. A pasta `ffmpeg\` deve continuar ao lado do executável.

Para testar sem tocar no banco real:

```powershell
.\DvrNext.exe --db C:\caminho\teste.db
```

Opções de linha de comando: `--db <arquivo>`, `--no-restore`, `--smoke-test`, `--screenshot <png>` e `--scenario <nome>` (QA: `view`, `layout`, `layout-highlight`, `playback`, `calendar`, `devices`, `options`, `device-dialog`, `edit-dialog`, `device-dialog-both`, `import-dialog`, `delete-dialog`, `export-dialog`, `connect`).

## Compilar, testar e publicar

Requisitos: .NET SDK 10 (testado com 10.0.405).

```powershell
.\scripts\fetch-ffmpeg.ps1          # baixa FFmpeg 8.1 LGPL shared (BtbN) para third_party\ffmpeg\win-x64
dotnet build DvrNext.slnx -c Release
dotnet test tests\DvrNext.Tests\DvrNext.Tests.csproj -c Release
.\scripts\publish.ps1               # gera dist\DvrNext-0.26.2-win-x64 e o ZIP
```

`DVRNEXT_FFMPEG` e `DVRNEXT_FFPROBE` podem apontar para binários próprios; sem eles o app procura `ffmpeg\` ao lado do executável e depois no `PATH`.

## Uso rápido

1. **Dispositivos → Novo dispositivo**: nome, IP/domínio, porta (padrão 37777), fabricante, usuário, senha e nº de canais. **Testar conexão** consulta os canais no DVR; **Salvar** grava no SQLite.
2. **Visualização**: clique em um dispositivo para conectar e preencher o layout; clique em um canal para colocá-lo na posição selecionada. O seletor inferior abre os 18 padrões. Qualidade SD/HD, Ampliar/Mosaico (duplo clique), Fechar canal e Parar todos ficam no cabeçalho.
3. **Reprodução**: escolha dispositivo, câmera, data e período; **Buscar gravações**. Clique na linha do tempo para pular; use Reproduzir/Pausar, Parar, velocidade e **Exportar Video…**.
4. **Importar ZIP…** na página Dispositivos ou na barra lateral.
5. **Opções**: restaurar visualização, iniciar com o sistema e GPU; **Salvar opções** também guarda o layout atual.

## Capturas

| Visualização | Layouts Fluent |
| --- | --- |
| ![Visualização](docs/screenshots/view.png) | ![Layouts](docs/screenshots/layout.png) |
| **Reprodução** | **Calendário** |
| ![Reprodução](docs/screenshots/playback.png) | ![Calendário](docs/screenshots/calendar.png) |
| **Dispositivos** | **Novo dispositivo** |
| ![Dispositivos](docs/screenshots/devices.png) | ![Novo dispositivo](docs/screenshots/device-dialog.png) |
| **Exportar Video** | **Conexão com DVR sintético (sem RTSP disponível)** |
| ![Exportar](docs/screenshots/export-dialog.png) | ![Conexão](docs/screenshots/connect.png) |

## Limitações conhecidas

- **Cloud/P2P por serial não implementado**: o upstream usa a DLL proprietária `libt2u.dll`, que não é redistribuída aqui. Os campos Serial e a importação de dispositivos Cloud são aceitos, mas conectar por serial mostra uma mensagem pedindo IP/domínio.
- **Vídeo apenas para Intelbras/Dahua**, como no upstream; Jufeng/Xiongmai tem login, consulta de canais e keep-alive.
- Pipeline com processos filhos `ffmpeg.exe`/`ffprobe.exe` (LGPL, build BtbN compartilhada) em vez de FFmpeg em processo.
- **Não foi testado com DVR/câmeras reais**; a validação usa DVR sintético (login binário legado, canais, keep-alive, buscas de gravação), amostras H.264 sintéticas, remux real e capturas do app.
- **Somente Windows x64 foi compilado, publicado e testado** até agora. O código usa Avalonia/FluentAvaloniaUI multiplataforma, mas faltam os itens de Linux listados no [TODO.md](TODO.md).

## Arquitetura

| Projeto | Responsabilidade |
| --- | --- |
| `src/DvrNext.Core` | Modelos e validações, `Stamp`, layouts, preferências, SQLite, DPAPI/AES, importação ZIP/XML, clientes Dahua/DHIP e DVRIP, sessões e gateway de gravações. |
| `src/DvrNext.Media` | URLs RTSP, buffer de quadros, proxy `Scale`, player FFmpeg (processo filho), argumentos e exportador MP4. |
| `src/DvrNext.App` | Aplicativo Avalonia: shell `FANavigationView`, páginas, diálogos, ViewModels, `MosaicPanel`, `TimelineControl`, `VideoSurface`, sessões de dispositivo. |
| `tests/DvrNext.Tests` | Testes xUnit (domínio, storage, importação, protocolos, mídia e fluxos de ViewModel). |
| `tools/SeedDemo`, `tools/FakeDvr` | Banco de demonstração/cópia local e DVR sintético para QA. |

Fluxo ao vivo: `DeviceSessionManager` abre a sessão de canais/keep-alive → `LiveSlotViewModel` gera a URL `rtsp://usuario:senha@ip:554/cam/realmonitor?channel=N&subtype=...` → `RtspVideoPlayer` inicia o FFmpeg com saída `rawvideo bgra` e publica em `VideoFrameBuffer` → o timer da janela copia para `WriteableBitmap` e redesenha `VideoSurface`.

Fluxo de reprodução: `ArchiveGateway` consulta `mediaFileFind` no DVR → `PlaybackViewModel` desenha os segmentos e chama `RtspVideoPlayer` na URL `/cam/playback?channel=...&starttime=...&endtime=...` (com `RtspSpeedProxy` local quando a velocidade é maior que 1×). O FFmpeg informa o progresso em `-progress`; pausa interrompe a leitura do pipe e o backpressure pausa o processo. A exportação usa o FFmpeg para copiar o stream RTSP para MP4 e normaliza o aspecto.

## Testes e QA

- `tests/DvrNext.Tests`: 44 testes (domínio, storage, importação, protocolos com servidores TCP sintéticos, mídia com amostras H.264 geradas via FFmpeg local, fluxos de ViewModel e DVR sintético).
- Cenários de QA: `--scenario <nome> --screenshot <arquivo.png> --smoke-test`.
- Para o cenário `connect` (DVR sintético):

```powershell
dotnet run --project tools\SeedDemo\SeedDemo.csproj -- --local artifacts\demo\fake-dvr.db 37777
Start-Process tools\FakeDvr\bin\Debug\net10.0\FakeDvr.exe -ArgumentList "--port","37777"
.\DvrNext.exe --db artifacts\demo\fake-dvr.db --no-restore --scenario connect --screenshot connect.png --smoke-test
```

Esse cenário valida login binário legado, canais, keep-alive, preenchimento dos tiles e a mensagem de reconexão sem RTSP; a decodificação é coberta pelos testes de mídia.

## Créditos e licença

- Projeto original: [SIMNeo](https://github.com/malfacine/SIMNeo) de malfacine, AGPL-3.0-only. Este port é uma obra derivada e mantém a licença; veja [LICENSE](LICENSE), [NOTICE.md](NOTICE.md) e [THIRD-PARTY.md](THIRD-PARTY.md).
- Interface: [FluentAvaloniaUI 3.1.0](https://github.com/amwx/FluentAvalonia) (MIT) e Avalonia 12 (MIT).
- FFmpeg 8.1 (LGPL) via BtbN; licença em `ffmpeg/LICENSE.txt` no pacote.
- O nome e a marca DvrNext foram adotados neste repositório; SIMNeo e SIM Next pertencem aos seus titulares.
