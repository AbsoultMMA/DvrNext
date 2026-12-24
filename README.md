# DvrNext

**DvrNext** é um aplicativo desktop de videomonitoramento para DVRs e câmeras IP, em **Avalonia 12 + C# / .NET 10**, com interface **FluentAvaloniaUI 3.1** (estilo WinUI).
É um porte independente e rebrand do [SIMNeo 0.26.2](https://github.com/malfacine/SIMNeo), de malfacine, mantendo a licença AGPL-3.0 e a atribuição ao upstream.

![Visualização](docs/screenshots/view.png)

## Estado atual

- **Interface FluentAvaloniaUI**: `FluentAvaloniaTheme` com acento verde próprio, `FANavigationView` com quatro seções (Visualização, Reprodução, Dispositivos, Opções), cartões, diálogos e botões de acento, calendário e linha do tempo redesenhados. A fonte usa fallback multiplataforma (`Segoe UI Variable Text`, `Segoe UI`, `Inter`, `Noto Sans`, `DejaVu Sans`). Tema claro/escuro adaptativo (`ThemeDictionaries`); a página Opções permite escolher Sistema, Claro ou Escuro (aplicado ao salvar e persistido), e `--theme` tem prioridade somente na execução. Capturas dos dois temas em `docs/screenshots`.
- **Renomeação completa**: solução `DvrNext.slnx`, projetos `DvrNext.App`, `DvrNext.Core`, `DvrNext.Media` e `DvrNext.Tests`, executável `DvrNext`, novo ícone/logo, banco padrão `%LOCALAPPDATA%\DvrNext\dvrnext.db` no Windows, `~/.local/share/dvrnext/dvrnext.db` no Linux (respeitando `XDG_DATA_HOME`) e `~/Library/Application Support/DvrNext` no macOS.
- **Cadastro de dispositivos**: IP/domínio, campos de serial Cloud/P2P, Intelbras/Dahua e Jufeng/Xiongmai, teste de conexão com contagem de canais, edição, exclusão, busca e keep-alive.
- **Visualização ao vivo**: 18 layouts (grade de 1 a 64, destaque e faixa inferior) mais grade livre personalizável (1–8 colunas × 1–8 linhas), troca de câmeras arrastando um tile sobre outro ou um canal da barra lateral para um tile (o destino fica destacado; Esc ou soltar fora cancela), menu do botão direito (também Menu/Shift+F10) com Ampliar/Restaurar, Salvar foto, Qualidade por câmera, Reconectar, Ver gravação e Fechar canal, nomes das câmeras sempre visíveis (etiqueta opcional; em grades densas mostra só o nome da câmera, enquanto a dica do mouse e a barra inferior mantêm o título completo), SD/HD, Ampliar/Mosaico, fechar canal, parar todos, reconexão com backoff, fallback HD→SD e aceleração por GPU com fallback automático para CPU (D3D11VA no Windows; VAAPI/CUDA/QSV no Linux; VideoToolbox no macOS).
- **Auto-detecção e verificação de canais**: ao conectar em um dispositivo, todos os canais informados pelo DVR são detectados e testados automaticamente (primeiro quadro RTSP em substream SD, até 4 em paralelo, timeout curto). Cada canal na barra lateral ganha um ponto de estado (verificando/amarelo, funcionando/verde, sem vídeo/vermelho) com dica técnica (codec, resolução, backend ou erro); o rodapé mostra o resumo (“4 de 6 canais funcionando · 2 sem vídeo”) e o botão **Verificar canais** / **Parar verificação**. O mosaico é preenchido automaticamente só com os canais que funcionam.
- **Modo TV / espelhamento**: botão **TV** no cabeçalho, atalho **F11** ou opção `--tv`; abre em tela cheia só com o mosaico (sem navegação, painel, cabeçalho ou barra de status), com textos maiores nos tiles, margens zero, dica e cursor que se ocultam sozinhos; **F11/Esc** saem e restauram a janela.
- **Qualidade e status em tempo real**: perfis de qualidade **SD** (substream), **HD** (até 720p), **HD+** (até 1080p) e **Auto** (HD+ para 1 câmera, HD até 4, SD acima); cada câmera pode ter uma exceção de qualidade salva no menu do tile (Igual ao geral, SD, HD ou HD+). O nome da câmera aparece em uma etiqueta translúcida no canto superior esquerdo e o selo com FPS e bitrate fica no canto superior direito sem sobreposição (ambos compactos em grades densas; nelas, a etiqueta mostra só o nome da câmera, enquanto a dica do mouse e a barra inferior mantêm “DVR · Câmera”). Abaixo do mosaico, a **barra de status da transmissão** mostra estado (Ao vivo/Conectando/Sem sinal/Livre), canal selecionado, codec, resolução de origem, perfil de qualidade, backend (GPU/CPU), FPS, **bitrate real medido na rede** e quadros decodificados, além do resumo agregado. O bitrate vem do `RtspCountingProxy` local (o FFmpeg reporta o bitrate do rawvideo de saída, não o do stream). O painel lateral é redimensionável (divisor arrastável, 160–460 px), pode ser recolhido pelo botão no cabeçalho e tem largura e visibilidade lembradas nas preferências.
- **Reprodução**: busca de gravações por câmera, dia e período; linha do tempo desenhada; clique para buscar; Reproduzir/Pausar/Parar; velocidades 1×, 2×, 4×, 8× e 16× via proxy RTSP que injeta `Scale` no PLAY. O menu **Ver gravação** de um tile ao vivo abre esta página na câmera e data de hoje, buscando o dia inteiro e começando 5 min antes da hora atual (ou perto do fim da última gravação do dia, com aviso). A foto usa a data do período pesquisado e o relógio exibido na Reprodução; gravações que atravessam a meia-noite são recortadas a esse período antes de escolher o ponto de início.
- **Exportação MP4**: cópia direta sem recodificar, normalização de proporção para 16:9 (VUI/SAR via `h264_metadata`/`hevc_metadata` + `-aspect`), progresso, cancelamento e validação de conclusão.
- **Importação do SIM Next**: ZIP com exatamente um XML, senha legada AES-256-CBC, `EncryptedPassword`, limites de tamanho, DTD bloqueado e inserção atômica.
- **Persistência**: SQLite no mesmo esquema v4 do SIMNeo (migrações v1→v4, WAL, chave `preferences`). No Windows a senha usa DPAPI; fora dele, AES-256-GCM com arquivo de chave local `credential.key` com permissão `600` (reforçada na leitura). Instância única por banco (`SingleInstanceGuard`) e migração explícita de `simneo.db` com backup (`--migrate-db`).
- **Inicialização automática**: Registro no Windows, `~/.config/autostart/dvrnext.desktop` no Linux (respeitando `XDG_CONFIG_HOME`) e LaunchAgent no macOS.
- **Fake DVR para demonstração**: `tools/FakeDvr` sobe o protocolo legado Dahua + RTSP H.264 com imagens aleatórias suaves por canal/substream (formas translúcidas em movimento lento, sem piscar) e aceita `--fail-channels` para simular canais sem vídeo; `scripts/run-fake-dvr.sh` cria o banco local com 6 canais (os canais 3 e 5 sem vídeo), inicia o FakeDvr e abre o DvrNext apontado para ele.
- **Linux/macOS**: compila, testa e empacota em Linux (`scripts/fetch-ffmpeg.sh`, `scripts/publish.sh`, `scripts/build-deb.sh`); CI em `ubuntu-latest` e `windows-latest`.
- **Uso contínuo (24/7)**: câmeras que nunca desistem de reconectar, vigia de imagem congelada, registros em arquivo sem credenciais, reabertura opcional após erro, PC acordado enquanto houver câmera aberta e suspensão do ao vivo com a janela minimizada por mais de 60 s.
- **Acessibilidade e teclado**: nomes de automação nos principais controles, navegação por teclado no mosaico e na linha do tempo, fechamento de diálogos com Esc, `S` para salvar foto, Menu/Shift+F10 para abrir o menu do tile, Esc para cancelar o arrasto de canal e atalhos Ctrl+1–4 para as páginas.
- **153 testes automatizados** passando, build com zero avisos e cenários de QA visual (`--scenario`, `--screenshot`, `--smoke-test`).

## Executar no Linux

Requisitos: .NET SDK 10 ou superior (o projeto tem como alvo `net10.0`) e `ffmpeg`/`ffprobe`. Neste ambiente o build e os testes foram validados com o SDK 11.0.101; como só havia o runtime 11 instalado, a execução usou `DOTNET_ROLL_FORWARD=Major`.

Instale o FFmpeg pela sua distribuição (Arch: `sudo pacman -S ffmpeg`; Debian/Ubuntu: `sudo apt install ffmpeg`; Fedora: `sudo dnf install ffmpeg`) ou baixe um build LGPL estático para `third_party/ffmpeg/linux-x64/bin`:

```bash
./scripts/fetch-ffmpeg.sh                 # baixa FFmpeg 8.1 LGPL (BtbN) e LICENSE.txt
dotnet build DvrNext.slnx -c Release
dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj -c Release
dotnet src/DvrNext.App/bin/Release/net10.0/DvrNext.dll --db /tmp/dvrnext-teste.db
```

O aplicativo procura o FFmpeg em `DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE`, na pasta `ffmpeg/` ao lado do executável e por último no `PATH`. A aceleração por GPU usa `DVRNEXT_HWACCEL=auto|vaapi|cuda|qsv|none` (padrão `auto`: VAAPI/CUDA quando o FFmpeg e o dispositivo existem; qualquer falha antes do primeiro quadro refaz a decodificação em CPU).

Para capturar telas ou rodar os cenários de QA sem abrir janela no desktop:

```bash
export DOTNET_ROLL_FORWARD=Major   # apenas se só houver runtime 11+ instalado
xvfb-run -a -s '-screen 0 1920x1080x24' dotnet src/DvrNext.App/bin/Release/net10.0/DvrNext.dll \
  --db /tmp/dvrnext-qa/demo.db --no-restore --theme dark --scenario view --screenshot /tmp/view.png --smoke-test
./scripts/publish.sh                # gera dist/DvrNext-0.34.0-linux-x64.tar.gz + .sha256 e o .deb
```

Para testar sem tocar no banco real, use `--db /caminho/teste.db`. Opções de linha de comando: `--db <arquivo>`, `--rtsp-port <porta>` (padrão 554), `--tv` (abre em modo TV/tela cheia), `--theme system|light|dark`, `--window-size LARGURAxALTURA`, `--migrate-db <simneo.db>`, `--no-restore`, `--smoke-test`, `--screenshot <png>` e `--scenario <nome>` (`view`, `view-custom`, `panel-hidden`, `fake-live`, `tv`, `tv-live`, `tv-cycle`, `layout`, `layout-custom`, `layout-highlight`, `playback`, `calendar`, `devices`, `options`, `device-dialog`, `edit-dialog`, `device-dialog-both`, `import-dialog`, `delete-dialog`, `export-dialog`, `connect`, `photo-writer`, `names-8x8`). O tema do comando `--theme` vale para a execução; o padrão salvo em Opções prevalece nas execuções sem a flag. Atalhos: Esc fecha diálogos/overlays e sai do modo TV; F11 alterna o modo TV; Ctrl+1–4 alterna Visualização, Reprodução, Dispositivos e Opções; setas navegam nos tiles e na linha do tempo; arrastar um tile sobre outro troca as câmeras de posição; botão direito no tile abre o menu (também Menu/Shift+F10); S salva foto; arrastar um canal da barra lateral para um tile substitui a câmera e Esc cancela.

Para ver o app ao vivo sem DVR real, rode `./scripts/run-fake-dvr.sh`: ele cria o banco de demonstração local (`127.0.0.1:37777`, 6 canais), compila e sobe o `FakeDvr` com RTSP em `127.0.0.1:8554` (imagens aleatórias H.264 por canal/substream; por padrão os canais 3 e 5 não têm vídeo) e abre o DvrNext com `--rtsp-port 8554`. Clique em **DVR Local (teste)** na barra lateral: a verificação roda sozinha, marca os canais que funcionam e preenche o mosaico com eles. Use `FAKE_DVR_CHANNELS` / `FAKE_DVR_FAIL_CHANNELS` para simular outra quantidade/falhas e `FAKE_DVR_RTSP_PORT` se a porta 8554 estiver ocupada (ajustando `--rtsp-port`); para DVRs reais o padrão continua 554.

## Executar no Windows

O pacote autocontido x64 (gerado por `scripts\publish.ps1`) fica em `dist\DvrNext-0.34.0-win-x64.zip`: extraia e execute `DvrNext.exe`. A pasta `ffmpeg\` deve continuar ao lado do executável.

Para testar sem tocar no banco real:

```powershell
.\DvrNext.exe --db C:\caminho\teste.db
```

## Compilar, testar e publicar

Requisitos: .NET SDK 10 (testado com 10.0.405 no Windows e 11.0.101 no Linux).

```powershell
.\scripts\fetch-ffmpeg.ps1          # baixa FFmpeg 8.1 LGPL shared (BtbN) para third_party\ffmpeg\win-x64
dotnet build DvrNext.slnx -c Release
dotnet test tests\DvrNext.Tests\DvrNext.Tests.csproj -c Release
.\scripts\publish.ps1               # gera dist\DvrNext-0.34.0-win-x64 e o ZIP
```

```bash
./scripts/fetch-ffmpeg.sh           # baixa FFmpeg 8.1 LGPL estático (BtbN) para third_party/ffmpeg/linux-x64
dotnet build DvrNext.slnx -c Release
dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj -c Release
./scripts/publish.sh                # gera dist/DvrNext-0.34.0-linux-x64.tar.gz, .sha256 e .deb
```

`DVRNEXT_FFMPEG` e `DVRNEXT_FFPROBE` podem apontar para binários próprios; sem eles o app procura `ffmpeg/` ao lado do executável (ou `ffmpeg\` no Windows) e depois no `PATH`.

## Uso rápido

1. **Dispositivos → Novo dispositivo**: nome, IP/domínio, porta (padrão 37777), fabricante, usuário, senha e nº de canais. **Testar conexão** consulta os canais no DVR; **Salvar** grava no SQLite.
2. **Visualização**: clique em um dispositivo para conectar; todos os canais são detectados e verificados automaticamente, os que funcionam entram no mosaico e os demais ficam marcados em vermelho na barra lateral (o botão **Verificar canais** refaz o teste e pode ser interrompido com **Parar verificação**). Clique em um canal para colocá-lo na posição selecionada. O seletor de layout abre os 18 padrões e a grade **Livre** (1–8 colunas × 1–8 linhas). Qualidade SD/HD/HD+/Auto, Ampliar/Mosaico (duplo clique), Fechar canal e Parar todos ficam no cabeçalho. O botão direito do mouse (ou Menu/Shift+F10) abre o menu do tile; `S` salva uma foto; arrastar um canal da barra lateral para um tile abre a câmera ali.
   Use o seletor **SD/HD/HD+/Auto** no cabeçalho para mudar a qualidade de todos os streams na hora; o status ao vivo aparece no selo de cada tile e na barra de status inferior (clique em um tile para ver codec, resolução, perfil, backend, fps, bitrate real e quadros decodificados). Arraste a divisória à direita da lista de dispositivos para redimensionar o painel lateral, use o botão ◧/◨ no cabeçalho para recolher ou reexibir o painel e arraste um tile sobre outro para trocar as câmeras de posição.
3. **Modo TV**: use o botão **TV** no cabeçalho, a tecla **F11** ou `--tv`; o mosaico ocupa toda a tela sem interface e a dica/cursor somem sozinhos. Pressione **F11** ou **Esc** para sair.
4. **Reprodução**: escolha dispositivo, câmera, data e período; **Buscar gravações**. Clique na linha do tempo para pular; use Reproduzir/Pausar, Parar, velocidade e **Exportar Video…**. No menu de um tile ao vivo, **Ver gravação** abre esta página e busca o dia de hoje; o botão **Salvar foto** (ou `S`) salva a imagem com a data do período pesquisado e o horário exibido.
5. **Importar ZIP…** na página Dispositivos ou na barra lateral.
6. **Opções**: tema (Sistema/Claro/Escuro), nome da câmera nos vídeos, restaurar visualização, iniciar com o sistema e GPU; **Salvar opções** também guarda o layout atual.
7. **Tema e migração**: escolha o tema em Opções (persistido) ou use `--theme light|dark|system` (prioridade naquela execução); para trazer um banco antigo do SIMNeo com backup automático, rode `DvrNext --migrate-db /caminho/simneo.db` (no Windows as senhas DPAPI continuam válidas; fora dele precisam ser reconfiguradas).

## Layout e modo TV

O levantamento de layout, espaçamento de nomes/ícones e requisitos para espelhar na TV está em [docs/layout-review.md](docs/layout-review.md). Resumo das mudanças da 0.31.0: modo TV em tela cheia (F11/`--tv`), tipografia maior nos tiles em modo TV, espaçamentos revisados na barra lateral, navegação com dicas e FakeDvr com padrões suaves sem piscar. Na 0.32.0 a barra lateral ganhou os pontos de estado e o resumo/verificação de canais. Na 0.33.0: nomes de câmera sempre visíveis, menu do tile com qualidade por câmera, foto, “Ver gravação” a partir do ao vivo, arrasto de canais para tiles, limpeza da Visualização e tema configurável. Na 0.33.1: a foto da Reprodução usa a data da busca, gravações que atravessam a meia-noite são recortadas ao período pesquisado e a etiqueta compacta mostra só o nome da câmera.

## Capturas

| Visualização | Layouts Fluent |
| --- | --- |
| ![Visualização](docs/screenshots/view.png) | ![Layouts](docs/screenshots/layout.png) |
| **Grade livre (4×2)** | **Seletor com grade livre** |
| ![Grade livre](docs/screenshots/view-custom.png) | ![Seletor com grade livre](docs/screenshots/layout-custom.png) |
| **Modo TV (tela cheia, F11)** | **Fake DVR (imagens suaves)** |
| ![Modo TV](docs/screenshots/tv-mode.png) | ![Fake DVR](docs/screenshots/fake-live.png) |
| **Reprodução** | **Calendário** |
| ![Reprodução](docs/screenshots/playback.png) | ![Calendário](docs/screenshots/calendar.png) |
| **Dispositivos** | **Novo dispositivo** |
| ![Dispositivos](docs/screenshots/devices.png) | ![Novo dispositivo](docs/screenshots/device-dialog.png) |
| **Exportar Video** | **Conexão com DVR sintético (sem RTSP disponível)** |
| ![Exportar](docs/screenshots/export-dialog.png) | ![Conexão](docs/screenshots/connect.png) |
| **Tema escuro — Visualização** | **Tema escuro — Opções** |
| ![Visualização escura](docs/screenshots/view-dark.png) | ![Opções escuras](docs/screenshots/options-dark.png) |

## Limitações conhecidas

- **Cloud/P2P por serial não implementado**: o upstream usa a DLL proprietária `libt2u.dll`, que não é redistribuída aqui. Os campos Serial e a importação de dispositivos Cloud são aceitos, mas conectar por serial mostra uma mensagem pedindo IP/domínio.
- **Vídeo apenas para Intelbras/Dahua**, como no upstream; Jufeng/Xiongmai tem login, consulta de canais e keep-alive.
- Pipeline com processos filhos `ffmpeg`/`ffprobe` (LGPL, build BtbN compartilhada no Windows e estática no Linux) em vez de FFmpeg em processo.
- **Validação com DVR real é parcial**: login legado, descoberta de canais/keep-alive, RTSP ao vivo HD/SD (CPU e VAAPI) e a renderização de 4 canais simultâneos na interface foram confirmados em um DVR Dahua; o DVR sintético cobre o restante (buscas de gravação, fluxos), mas ainda faltam DHIP, playback/exportação/reconexão em DVR real e câmeras Jufeng.
- **Validado em Windows x64** (0.34.0: build com zero avisos e 153 testes; a QA visual da 0.33.0 cobriu Visualização, Opções, modo TV e etiquetas 8×8, e na 0.33.1 a etiqueta compacta foi conferida no cenário `names-8x8`; o modo TV usa a tela cheia do monitor). A última validação Linux x64 registrada anteriormente foi com 66 testes; falta repetir build/testes e QA da 0.34.0 no Linux. Ainda faltam: QA manual da interface em Wayland nativo e escalas DPI 125/150%, seleção de monitor dedicado para o modo TV (hoje usa tela cheia na janela/espelhamento do sistema), teste interativo de seleção de arquivos (`StorageProvider`) em X11/Wayland/Flatpak, validação completa em DVR real e instaladores MSIX/Inno/AppImage assinados (o `.deb` é gerado por `scripts/build-deb.sh`).
- **Credenciais fora do Windows**: usam AES-256-GCM com chave local em `credential.key` (`chmod 600`), sem Secret Service/libsecret nem Keychain do macOS.

## Arquitetura

| Projeto | Responsabilidade |
| --- | --- |
| `src/DvrNext.Core` | Modelos e validações, `Stamp`, layouts, preferências, SQLite, DPAPI/AES, importação ZIP/XML, clientes Dahua/DHIP e DVRIP, sessões e gateway de gravações. |
| `src/DvrNext.Media` | URLs RTSP, buffer de quadros, proxies `Scale` e `RtspCountingProxy` (bitrate real), player FFmpeg (processo filho), localização do FFmpeg, aceleração por GPU (`HardwareAcceleration`) e exportador MP4. |
| `src/DvrNext.App` | Aplicativo Avalonia: shell `FANavigationView`, páginas, diálogos, ViewModels, `MosaicPanel`, `TimelineControl`, `VideoSurface`, sessões de dispositivo e serviços de inicialização automática e seleção de arquivos. |
| `tests/DvrNext.Tests` | Testes xUnit (domínio, storage, importação, protocolos, mídia, fluxos de ViewModel e plataforma: autostart, paths, permissões). |
| `tools/SeedDemo`, `tools/FakeDvr` | Banco de demonstração/cópia local (com quantidade configurável de canais) e DVR sintético para QA (protocolo legado + RTSP H.264 com imagens suaves e canais que podem falhar). |

Fluxo ao vivo: `DeviceSessionManager` abre a sessão de canais/keep-alive → `LiveSlotViewModel` gera a URL `rtsp://usuario:senha@ip:554/cam/realmonitor?channel=N&subtype=...` e a passa pelo `RtspCountingProxy` local (que reescreve o endereço do servidor no DESCRIBE/SDP e mede os bytes RTP recebidos) → `RtspVideoPlayer` resolve a aceleração (`HardwareAcceleration.Resolve`), inicia o FFmpeg com saída `rawvideo bgra` e publica em `VideoFrameBuffer` → o timer da janela copia para `WriteableBitmap`, atualiza a barra de status e redesenha `VideoSurface`.

Fluxo de reprodução: `ArchiveGateway` consulta `mediaFileFind` no DVR → `PlaybackViewModel` desenha os segmentos e chama `RtspVideoPlayer` na URL `/cam/playback?channel=...&starttime=...&endtime=...` (com `RtspSpeedProxy` local quando a velocidade é maior que 1×). O FFmpeg informa o progresso em `-progress`; pausa interrompe a leitura do pipe e o backpressure pausa o processo. A exportação usa o FFmpeg para copiar o stream RTSP para MP4 e normaliza o aspecto.

## Testes e QA

- `tests/DvrNext.Tests`: 153 testes (domínio, storage, importação, protocolos com servidores TCP sintéticos, mídia com amostras H.264 geradas via FFmpeg local — incluindo fallback GPU→CPU, estatísticas de fps/bitrate, `RtspCountingProxy`, `StreamProbe` e aceitação das opções de linha de comando pelo FFmpeg —, fluxos de ViewModel, perfis de qualidade, grade livre, painel recolhível, troca de posições, barra de status, modo TV/`--tv`, auto-detecção/verificação de canais e cancelamento, opção `--rtsp-port`, DVR sintético e plataforma: autostart XDG, permissões da chave AES, caminhos XDG, instância única, migração de banco, opções de tema/janela e Esc). A 0.33.0 acrescentou cobertura do serviço de foto com gravador falso, nome de câmera/grade densa, menu e qualidade por câmera, reconexão, abertura de gravação a partir do ao vivo e arrasto de canal. A 0.33.1 adaptou o teste de timestamp da foto para uma busca real com alteração de `Date`, adicionou três casos de gravação atravessando a meia-noite e cobriu a etiqueta compacta sem o nome do DVR.
- **Medição de longa duração (Windows)**: abra o DvrNext, veja o PID no Gerenciador de Tarefas (aba Detalhes) e rode o comando abaixo em outra janela do PowerShell. Ele grava um CSV por minuto e só lê; Ctrl+C encerra apenas a medição. Se "Reabrir automaticamente" estiver ligado, qualquer um dos dois PIDs serve.

```powershell
.\scripts\soak.ps1 -ProcessId 1234 -Hours 24     # use de 24 a 72 horas
```

  Deixe as câmeras abertas e a janela visível, porque minimizada por mais de 60 s ela suspende os vídeos. Meta: após a primeira hora, memória privada com variação menor que 10% e número de handles e de processos FFmpeg estável. Essa medição ainda não foi feita por 24 horas.
- Cenários de QA: `--scenario <nome> --screenshot <arquivo.png> --smoke-test`.
- Para o cenário `connect` (DVR sintético), no Windows:

```powershell
dotnet run --project tools\SeedDemo\SeedDemo.csproj -- --local artifacts\demo\fake-dvr.db 37777
Start-Process tools\FakeDvr\bin\Debug\net10.0\FakeDvr.exe -ArgumentList "--port","37777"
.\DvrNext.exe --db artifacts\demo\fake-dvr.db --no-restore --scenario connect --screenshot connect.png --smoke-test
```

No Linux (Xvfb): use `dotnet run --project tools/SeedDemo/SeedDemo.csproj -- --local artifacts/demo/fake-dvr.db 37777`, inicie `tools/FakeDvr` em segundo plano e execute o app com `xvfb-run -a ... --scenario connect`.

Esse cenário valida login binário legado, canais, keep-alive, preenchimento dos tiles e a mensagem de reconexão sem RTSP; a decodificação é coberta pelos testes de mídia.

## Créditos e licença

- Projeto original: [SIMNeo](https://github.com/malfacine/SIMNeo) de malfacine, AGPL-3.0-only. Este port é uma obra derivada e mantém a licença; veja [LICENSE](LICENSE), [NOTICE.md](NOTICE.md), [THIRD-PARTY.md](THIRD-PARTY.md) e [docs/security.md](docs/security.md).
- Interface: [FluentAvaloniaUI 3.1.0](https://github.com/amwx/FluentAvalonia) (MIT) e Avalonia 12 (MIT).
- FFmpeg 8.1 (LGPL) via BtbN; licença em `ffmpeg/LICENSE.txt` no pacote (build compartilhada win-x64 e estática linux64).
- O nome e a marca DvrNext foram adotados neste repositório; SIMNeo e SIM Next pertencem aos seus titulares.
