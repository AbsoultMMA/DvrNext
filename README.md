# DvrNext

**DvrNext** é um aplicativo desktop de videomonitoramento para DVRs e câmeras IP, com gravação local, reprodução, telas salvas e um servidor opcional para TV e navegador. É feito em **Avalonia 12 + C# / .NET 10**, com interface **FluentAvaloniaUI 3.1** (estilo WinUI), e tem pacotes para Windows e Linux/Proxmox.
É um porte independente e rebrand do [SIMNeo 0.26.2](https://github.com/malfacine/SIMNeo), de malfacine, mantendo a licença AGPL-3.0 e a atribuição ao upstream.

Feito por SD Fortuna de SD Soares, Setor de Tecnologia da Informação.

![Ao vivo](docs/screenshots/view-dark.png)

## Estado atual (0.56.0)

O que já ficou pronto e o que vem depois está no [ROADMAP.md](ROADMAP.md).

- **Interface**: visual de estúdio sobre o `FluentAvaloniaTheme`, com fundo Mica no Windows 11 (e um tom equivalente nos outros sistemas), camadas e ícones de dois tons, com menu lateral de cinco telas (Ao vivo, Gravações, Gravar, Câmeras e Ajustes), textos sem termos técnicos e o que é de T.I. separado na barra de status e em **Avançado (T.I.)**. A fonte usa fallback multiplataforma (`Segoe UI Variable Text`, `Segoe UI`, `Inter`, `Noto Sans`, `DejaVu Sans`). Tema Sistema, Claro, Escuro ou Sparxie em Ajustes (Sparxie usa base escura e destaque vermelho); `--theme` tem prioridade somente na execução.
- **Estrutura**: solução `DvrNext.slnx`, projetos `DvrNext.App`, `DvrNext.Core`, `DvrNext.Media`, `DvrNext.Server` e `DvrNext.Tests`, executável `DvrNext`, ícone próprio e banco padrão `%LOCALAPPDATA%\DvrNext\dvrnext.db` no Windows, `~/.local/share/dvrnext/dvrnext.db` no Linux (respeitando `XDG_DATA_HOME`) e `~/Library/Application Support/DvrNext` no macOS.
- **Cadastro de dispositivos**: IP/domínio (o serial Cloud/P2P só aparece em cadastro importado), Intelbras/Dahua, Jufeng/Xiongmai e servidor DvrNext, teste de conexão com contagem de canais, edição, exclusão, busca e keep-alive.
- **Ao vivo**: botões para 1, 4, 9 e 16 câmeras; em **Outros…**, 18 formatos (grade de 1 a 64, destaque e faixa inferior) e grade livre (1–8 colunas × 1–8 linhas). Abaixo do vídeo ficam as ações da câmera escolhida: Ampliar, Foto, Gravações, Fechar e Fechar todas. Arraste um vídeo sobre outro para trocar de lugar, ou uma câmera da lista para uma posição (Esc cancela). O botão direito (também Menu/Shift+F10) traz ainda a qualidade por câmera, Conectar de novo e Gravar no PC. Reconexão com backoff, fallback HD→SD e aceleração por GPU com fallback automático para CPU (D3D11VA no Windows; VAAPI/CUDA/QSV no Linux; VideoToolbox no macOS).
- **Telas, rodízio e zoom**: telas salvas com nome, rodízio automático das câmeras ou das telas e zoom digital com a roda do mouse, ao vivo e nas gravações.
- **Segunda tela**: com outro monitor ligado, mostra as mesmas câmeras nele em tela cheia, sem abrir mais vídeos, e deixa a janela principal livre.
- **Teste automático das câmeras**: ao conectar, todos os canais do DVR são testados (primeiro quadro RTSP em SD, até 4 em paralelo, até 12 s cada). Cada câmera na lista ganha um ponto: amarelo testando, verde funcionando, vermelho sem vídeo; a dica do mouse traz o detalhe técnico. Só as que funcionam entram na tela. **Testar câmeras** repete o teste e **Parar teste** interrompe.
- **Tela cheia / TV**: botão **Tela cheia**, atalho **F11** ou opção `--tv`; mostra só os vídeos, com textos maiores, e a dica e o cursor somem sozinhos. **F11/Esc** voltam.
- **Qualidade e barra de status**: Economia (SD, substream), Boa (HD, até 720p), Máxima (HD+, até 1080p) e Automática (HD+ para 1 câmera, HD até 4, SD acima), com exceção por câmera no botão direito. A **barra de status** no rodapé detalha a câmera escolhida: posição, DVR, canal, transporte, codec, resolução, perfil, decodificação (GPU/CPU), fps, taxa real medida na rede, quadros, tempo no ar e quedas; sem imagem, mostra o motivo técnico. A segunda linha soma tudo: câmeras ao vivo, fps, taxa, conexões, GPU/CPU e versão. A taxa vem do `RtspCountingProxy` local. A lista de câmeras pode ser redimensionada (160–460 px) ou escondida, e isso é lembrado.
- **Gravações**: busca de gravações por câmera, dia e período; linha do tempo desenhada; clique para buscar; Reproduzir/Pausar/Parar; velocidades 1×, 2×, 4×, 8× e 16× via proxy RTSP que injeta `Scale` no PLAY. Além do DVR, toca o que este computador gravou e as gravações de um servidor DvrNext; no caso de **Neste computador**, **Proteger/Desproteger** marca os arquivos do período pesquisado (`.keep`) para a limpeza automática não apagá-los. O botão **Gravações** de uma câmera ao vivo abre esta página na câmera e data de hoje, buscando o dia inteiro e começando 5 min antes da hora atual (ou perto do fim da última gravação do dia, com aviso). A foto usa a data do período pesquisado e o relógio exibido na tela; gravações que atravessam a meia-noite são recortadas a esse período antes de escolher o ponto de início.
- **Exportação MP4**: cópia direta sem recodificar, normalização de proporção para 16:9 (VUI/SAR via `h264_metadata`/`hevc_metadata` + `-aspect`), progresso, cancelamento e validação de conclusão.
- **Importação do SIM Next**: ZIP com exatamente um XML, senha legada AES-256-CBC, `EncryptedPassword`, limites de tamanho, DTD bloqueado e inserção atômica.
- **Persistência**: SQLite no esquema v5 (migrações v1→v5, WAL, chave `preferences`), que parte do v4 do SIMNeo e não abre no SIMNeo nem no DvrNext 0.51 ou anterior. A pasta `copias`, ao lado do banco, guarda uma cópia por dia (as 7 últimas) e uma cópia antes de cada mudança de formato; se o cadastro não abrir, o programa oferece restaurar. No Windows a senha usa DPAPI; fora dele, AES-256-GCM com arquivo de chave local `credential.key` com permissão `600` (reforçada na leitura). Instância única por banco (`SingleInstanceGuard`) e migração explícita de `simneo.db` com backup (`--migrate-db`).
- **Inicialização automática**: Registro no Windows, `~/.config/autostart/dvrnext.desktop` no Linux (respeitando `XDG_CONFIG_HOME`) e LaunchAgent no macOS.
- **Fake DVR para demonstração**: `tools/FakeDvr` sobe o protocolo legado Dahua + RTSP H.264 com imagens aleatórias suaves por canal/substream (formas translúcidas em movimento lento, sem piscar) e aceita `--fail-channels` para simular canais sem vídeo; `scripts/run-fake-dvr.sh` cria o banco local com 6 canais (os canais 3 e 5 sem vídeo), inicia o FakeDvr e abre o DvrNext apontado para ele.
- **Linux/macOS**: compila, testa e empacota em Linux (`scripts/fetch-ffmpeg.sh`, `scripts/publish.sh`, `scripts/build-deb.sh`); CI em `ubuntu-latest` e `windows-latest`.
- **Uso contínuo e PCs antigos (24/7)**: câmeras que nunca desistem de reconectar, vigia de imagem congelada, registros sem credenciais, reabertura opcional após erro, PC acordado enquanto houver câmera aberta e suspensão automática do vídeo que ninguém está vendo. O **modo leve** (Ajustes → Avançado) reduz quadros e tamanho das câmeras pequenas quando o processador sobrecarrega; o vídeo em **NV12**, a redução de escala na placa e os proxies de vídeo diminuem o custo por quadro. Com 16 câmeras simuladas em 704×480, as 16 abriram em até 3,1 s (medição neste PC).
- **Gravação no PC**: contínua, por agenda ou manual (menu do vídeo), em HD ou SD, sem recodificar e sem áudio. Gera arquivos MP4 de cerca de 5 minutos em `câmera/dia/hora.mp4`, com limpeza por dias, tamanho e espaço livre mínimo; a limpeza atualiza o índice em memória sem varrer a pasta de novo, e o início usa sondagem RTSP de 0,5 s. No Windows, fechar a janela mantém a gravação na bandeja.
- **Completar falhas com o DVR**: em **Gravar**, informe por quantos dias (0 desliga; limitado pela retenção) e clique em **Completar agora**. O programa consulta o DVR (Intelbras/Dahua por IP, na mesma qualidade HD/SD gravada aqui) e copia os períodos que faltam na pasta local, só nos horários em que a câmera deveria estar gravando aqui. Respeita a retenção, o tamanho máximo e o espaço livre mínimo; copia sem recodificar e na velocidade normal de reprodução (1×), então falhas longas demoram o mesmo tempo. Roda em segundo plano a cada 30 min, só consulta o DVR quando há falhas locais, e adia falhas por 24 h.
- **Proteção e compactação das gravações**: a compactação opcional guarda os trechos com movimento e reduz os parados a quadros-chave, sem recodificar. Arquivos protegidos ficam fora da limpeza. Se a data do computador pular mais de 3 dias para frente ou mais de 1 para trás, ou o HD de gravação sumir no Linux, a limpeza para e pede confirmação; o servidor aplica as mesmas proteções.
- **Aceleração em PCs antigos**: tenta D3D11VA e DXVA2 no Windows, e NVDEC e VAAPI (inclusive o driver `i965` das Intel antigas) no Linux; mostra "GPU" só quando o quadro realmente saiu da placa.
- **Acessibilidade e teclado**: nomes de automação nos principais controles, navegação por teclado na lista de câmeras (Tab, setas e Enter), no mosaico e na linha do tempo, fechamento de diálogos com Esc, `S` para salvar foto, Menu/Shift+F10 para abrir o menu do tile, Esc para cancelar o arrasto de canal e atalhos Ctrl+1–5 para as páginas. **F1** mostra a lista de atalhos. A situação das câmeras aparece em cor e em símbolo.
- **Servidor para Proxmox/Linux**: programa sem janela que grava e mostra as câmeras em páginas para TV e navegador, com uma conexão compartilhada por câmera e qualidade, linha do tempo, reprodução em 0,5× a 16×, corte de trechos, proteção, compactação, contas para quem só assiste, autorização de TVs por código, avisos por Telegram ou e-mail (inclusive de movimento, com foto e link para a gravação, e aviso 5 GB antes de o disco encher), movimento marcado na linha do tempo, rodízio automático de telas na TV, cópia completa num arquivo protegido por senha e manifest/ícones PWA para adicionar o servidor à tela inicial do celular. O app do Windows também pode assistir pelo servidor e avisa na tela quando o servidor cai ou volta. Veja [docs/servidor-proxmox.md](docs/servidor-proxmox.md).
- **Atualizações**: procura uma versão nova por dia no GitHub, confere o SHA-256 e avisa ou instala de madrugada; se a nova não abrir, a anterior volta. Vale para o aplicativo e para o servidor.
- **440 testes automatizados** passando no Linux x64, build com zero avisos e cenários de QA visual (`--scenario`, `--screenshot`, `--smoke-test`).

## Publicar uma versão

O atualizador só enxerga o que está em **Releases** no GitHub. Crie a versão com a tag `vX.Y.Z` e anexe os arquivos de `dist/` sem mudar os nomes, cada um com o seu `.sha256`:

- `DvrNext-X.Y.Z-win-x64.zip` (`scripts\publish.ps1`)
- `DvrNext-X.Y.Z-linux-x64.tar.gz` (`scripts/publish.sh`)
- `DvrNext-Server-X.Y.Z-linux-x64.tar.gz` (`scripts/publish-server.sh`)

Anexe tudo antes de publicar. Versões marcadas como rascunho ou pré-lançamento são ignoradas.

## Executar no Linux

Requisitos: .NET SDK 10 ou superior (o projeto tem como alvo `net10.0`) e `ffmpeg`/`ffprobe`. Neste ambiente o build e os testes foram validados com o SDK 11.0.101; como só havia o runtime 11 instalado, a execução usou `DOTNET_ROLL_FORWARD=Major`.

Instale o FFmpeg pela sua distribuição (Arch: `sudo pacman -S ffmpeg`; Debian/Ubuntu: `sudo apt install ffmpeg`; Fedora: `sudo dnf install ffmpeg`) ou baixe um build LGPL estático para `third_party/ffmpeg/linux-x64/bin`:

```bash
./scripts/fetch-ffmpeg.sh                 # baixa FFmpeg 8.1 LGPL (BtbN) e LICENSE.txt
dotnet build DvrNext.slnx -c Release
dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj -c Release
dotnet src/DvrNext.App/bin/Release/net10.0/DvrNext.dll --db /tmp/dvrnext-teste.db
```

O aplicativo procura o FFmpeg em `DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE`, na pasta `ffmpeg/` ao lado do executável e por último no `PATH`. A aceleração por GPU usa `DVRNEXT_HWACCEL=auto|vaapi|cuda|qsv|none` (padrão `auto`: VAAPI/CUDA quando o FFmpeg e o dispositivo existem; qualquer falha antes do primeiro quadro refaz a decodificação em CPU). Se as cores do vídeo aparecerem erradas, `DVRNEXT_NV12=0` volta ao formato anterior.

Para capturar telas ou rodar os cenários de QA sem abrir janela no desktop:

```bash
export DOTNET_ROLL_FORWARD=Major   # apenas se só houver runtime 11+ instalado
xvfb-run -a -s '-screen 0 1920x1080x24' dotnet src/DvrNext.App/bin/Release/net10.0/DvrNext.dll \
  --db /tmp/dvrnext-qa/demo.db --no-restore --theme dark --scenario view --screenshot /tmp/view.png --smoke-test
./scripts/publish.sh                # gera dist/DvrNext-0.56.0-linux-x64.tar.gz + .sha256 e o .deb
```

Para testar sem tocar no banco real, use `--db /caminho/teste.db`. Opções de linha de comando: `--db <arquivo>`, `--rtsp-port <porta>` (padrão 554), `--tv` (abre em modo TV/tela cheia), `--theme system|light|dark|sparxie`, `--window-size LARGURAxALTURA`, `--migrate-db <simneo.db>`, `--no-restore`, `--smoke-test`, `--screenshot <png>` e `--scenario <nome>` (`view`, `view-custom`, `panel-hidden`, `fake-live`, `tv`, `tv-live`, `tv-cycle`, `layout`, `layout-custom`, `layout-highlight`, `playback`, `calendar`, `devices`, `options`, `shortcuts`, `device-dialog`, `edit-dialog`, `device-dialog-both`, `import-dialog`, `delete-dialog`, `export-dialog`, `connect`, `photo-writer`, `names-8x8`). O tema do comando `--theme` vale para a execução; o padrão salvo em Opções prevalece nas execuções sem a flag. Atalhos: Esc fecha diálogos/overlays e sai do modo TV; F11 alterna o modo TV; Ctrl+1–5 alterna Ao vivo, Gravações, Gravar, Câmeras e Ajustes; F1 mostra os atalhos; setas navegam nos tiles e na linha do tempo; arrastar um tile sobre outro troca as câmeras de posição; botão direito no tile abre o menu (também Menu/Shift+F10); S salva foto; arrastar um canal da barra lateral para um tile substitui a câmera e Esc cancela.

Para instalar o aplicativo sem root e deixá-lo abrindo sozinho ao entrar na sessão gráfica, use o pacote publicado:

```bash
./scripts/publish.sh                                      # gera dist/DvrNext-0.56.0-linux-x64.tar.gz, .sha256 e .deb
./dist/DvrNext-0.56.0-linux-x64/install.sh               # instala em ~/.local/lib/dvrnext e ativa o autostart
./dist/DvrNext-0.56.0-linux-x64/install.sh --uninstall   # remove a instalação do usuário, mantendo o cadastro
```

O instalador copia o app para `~/.local/lib/dvrnext`, cria o atalho `~/.local/bin/dvrnext`, a entrada no menu e `~/.config/autostart/dvrnext.desktop`. Assim o DvrNext sobe junto com a sessão gráfica (com login automático, junto com o computador); em uma estação sem login gráfico, o serviço do DvrNext Server é que sobe no boot. Opções: `--no-autostart`, `--no-start`, `--restart` e `--uninstall`. O `.deb` do app (`sudo apt install ./dist/DvrNext-0.56.0-linux-x64.deb`) instala para todos os usuários; para iniciar com a sessão, marque **Iniciar com o sistema** em **Ajustes**.

Para ver o app ao vivo sem DVR real, rode `./scripts/run-fake-dvr.sh`: ele cria o banco de demonstração local (`127.0.0.1:37777`, 6 canais), compila e sobe o `FakeDvr` com RTSP em `127.0.0.1:8554` (imagens aleatórias H.264 por canal/substream; por padrão os canais 3 e 5 não têm vídeo) e abre o DvrNext com `--rtsp-port 8554`. Clique em **DVR Local (teste)** na barra lateral: a verificação roda sozinha, marca os canais que funcionam e preenche o mosaico com eles. Use `FAKE_DVR_CHANNELS` / `FAKE_DVR_FAIL_CHANNELS` para simular outra quantidade/falhas e `FAKE_DVR_RTSP_PORT` se a porta 8554 estiver ocupada (ajustando `--rtsp-port`); para DVRs reais o padrão continua 554.

## Executar no Windows

O pacote autocontido x64 (gerado por `scripts\publish.ps1`) fica em `dist\DvrNext-0.56.0-win-x64.zip`: extraia e execute `DvrNext.exe`. A pasta `ffmpeg\` deve continuar ao lado do executável.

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
.\scripts\publish.ps1               # gera dist\DvrNext-0.56.0-win-x64 e o ZIP
```

```bash
./scripts/fetch-ffmpeg.sh           # baixa FFmpeg 8.1 LGPL estático (BtbN) para third_party/ffmpeg/linux-x64
dotnet build DvrNext.slnx -c Release
dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj -c Release
./scripts/publish.sh                # gera dist/DvrNext-0.56.0-linux-x64.tar.gz, .sha256 e .deb
```

`DVRNEXT_FFMPEG` e `DVRNEXT_FFPROBE` podem apontar para binários próprios; sem eles o app procura `ffmpeg/` ao lado do executável (ou `ffmpeg\` no Windows) e depois no `PATH`.

## Aceleração de vídeo em PCs antigos

O app testa as opções em ordem e usa a primeira que decodificar o vídeo; se nenhuma servir, usa a CPU. **Ajustes → Avançado (T.I.)** mostra o que foi detectado.

| Placa no Linux | Pacote no Debian/Ubuntu | Observação |
|---|---|---|
| Intel HD 2000 a 5000 (2ª a 4ª geração) | `i965-va-driver` | Só H.264. O Mesa cuida do desenho da tela, mas não decodifica vídeo nessas placas |
| Intel mais nova (5ª geração em diante) | `intel-media-va-driver` | H.265 a partir da 6ª ou 7ª geração |
| AMD | `mesa-va-drivers` | H.265 conforme o modelo |

Confira com `vainfo` (pacote `vainfo`): deve aparecer `VAProfileH264Main` com `VAEntrypointVLD`. Se faltar permissão, adicione o usuário ao grupo `render`. Para forçar um método: `DVRNEXT_HWACCEL=vaapi`; para forçar o driver: `LIBVA_DRIVER_NAME=i965`. Em PC antigo, prefira SD e configure o substream do DVR em H.264.

Em HD, o app também reduz a imagem na placa quando o driver aceita. Os registros mostram “Reduzir a imagem na placa … funciona” ou o motivo da recusa. Se a barra de T.I. mostrar “Desenho: processador”, confira o driver OpenGL do Mesa (`libgl1-mesa-dri`). A lógica do Linux foi testada só no Windows; falta confirmar nessas placas.

## Uso rápido

1. **Câmeras → Adicionar**: nome, IP/domínio, porta (padrão 37777), tipo, usuário, senha, quantidade de câmeras e a lista de canais com um campo para renomear cada câmera. **Testar conexão** consulta o DVR e traz os nomes cadastrados nele (preenchendo os canais ainda genéricos sem apagar nomes escolhidos; num cadastro novo ajusta a quantidade ao DVR, e num existente preserva a quantidade local); **Salvar** grava no SQLite. Ao reconectar, o DVR não recria canais removidos do cadastro local nem desfaz renomeações. Em **Mais opções…** ficam a cópia do cadastro num arquivo com senha, que também leva os DVRs ao servidor, e a importação dela ou do SIM Next (ZIP).
2. **Ao vivo**: clique em **Abrir câmeras** ou no nome do DVR na lista. Clique numa câmera da lista para colocá-la na posição escolhida; dois cliques no vídeo ampliam. `S` salva uma foto.
3. **Tela cheia**: botão no alto, **F11** ou `--tv`. **Esc** volta.
4. **Gravações**: escolha onde foi gravado (no DVR ou neste computador), a câmera, o dia e o horário e clique em **Buscar gravações**. Clique na linha do tempo para pular. **Salvar vídeo…** guarda um trecho em MP4 e **Salvar foto** (ou `S`) guarda a imagem do horário exibido.
5. **Gravar**: escolha quais câmeras este computador grava, quando e em qual pasta.
6. **Ajustes**: tema, nome da câmera nos vídeos, abrir com as mesmas câmeras e iniciar com o sistema. Em **Avançado (T.I.)**: GPU, reabertura automática e registros. **Salvar ajustes** também guarda as câmeras abertas.
7. **Migração**: para trazer um banco antigo do SIMNeo com backup automático, rode `DvrNext --migrate-db /caminho/simneo.db` (no Windows as senhas DPAPI continuam válidas; fora dele precisam ser reconfiguradas).

## Interface e modo TV

A interface usa menu lateral com cinco telas (Ao vivo, Gravações, Gravar, Câmeras e Ajustes), tema claro/escuro/sistema, fundo Mica quando disponível, barra de status técnica e modo TV em tela cheia. O levantamento de layout, espaçamento e requisitos para espelhar na TV está em [docs/layout-review.md](docs/layout-review.md). Para o histórico de mudanças visuais e de usabilidade, veja o [CHANGELOG.md](CHANGELOG.md).

## Capturas

| Ao vivo | Formatos de tela |
| --- | --- |
| ![Ao vivo](docs/screenshots/view-dark.png) | ![Formatos de tela](docs/screenshots/layout.png) |
| **Primeiro uso** | **Câmeras** |
| ![Primeiro uso](docs/screenshots/view.png) | ![Câmeras](docs/screenshots/devices.png) |
| **Gravações** | **Calendário** |
| ![Gravações](docs/screenshots/playback.png) | ![Calendário](docs/screenshots/calendar.png) |
| **Adicionar DVR ou câmera** | **Ajustes** |
| ![Adicionar DVR ou câmera](docs/screenshots/device-dialog.png) | ![Ajustes](docs/screenshots/options-dark.png) |

## Limitações conhecidas

- **Cloud/P2P por serial não implementado**: o upstream usa a DLL proprietária `libt2u.dll`, que não é redistribuída aqui. Os campos Serial e a importação de dispositivos Cloud são aceitos, mas conectar por serial mostra uma mensagem pedindo IP/domínio.
- **Vídeo apenas para Intelbras/Dahua**, como no upstream; Jufeng/Xiongmai tem login, consulta de canais e keep-alive.
- Pipeline com processos filhos `ffmpeg`/`ffprobe` (LGPL, build BtbN compartilhada no Windows e estática no Linux) em vez de FFmpeg em processo.
- **Validação com DVR real é parcial**: login legado, descoberta de canais/keep-alive, RTSP ao vivo HD/SD (CPU e VAAPI) e a renderização de 4 canais simultâneos na interface foram confirmados em um DVR Dahua; o DVR sintético cobre o restante (buscas de gravação, fluxos), mas ainda faltam DHIP, playback/exportação/reconexão em DVR real e câmeras Jufeng.
- **Validado em Linux x64**: build sem avisos e 440 testes passando em 2026-12-30 (SDK 11.0.101, `DOTNET_ROLL_FORWARD=Major`); a validação Windows da 0.55.0 tinha registrado 338 testes e ainda não foi repetida após estas mudanças. Medições desta máquina (2 vCPU, Intel UHD 610, FFmpeg 9.1) em `TODO.md` seção 6: biblioteca de 64.512 arquivos varre em ~0,3–0,5 s e apaga 34.608 em ~0,87 s; 4 canais gravando em SD/HD ficaram em 10–22% de um núcleo (máquina de 2 vCPU) para o DvrNext+FFmpeg de gravação. O completar falhas foi validado com o FakeDvr (lacuna de 35 s copiada como MP4 de ~1,6 MB, com pasta e fim corretos) e com corte misturando arquivo fragmentado e MP4 comum; falta validar em DVR real. No servidor (2 vCPU, FakeDvr, após 15 s de aquecimento): 4 câmeras HD ao vivo ~9% de um núcleo (~4,5% da máquina) e ~340 MB; gravação de 4 HD ~4% de um núcleo; imagens em 4 câmeras ~11% de um núcleo e ~590 MB; movimento em 4 câmeras ~8,5% de um núcleo; linha do tempo caiu de ~26 para ~16 ms e o arquivo de cada trecho de ~4,8 para ~3,6 ms (23.040 arquivos sintéticos). Não verificado: Proxmox, monitores com escalas diferentes, leitor de tela e DVR real. Também faltam QA manual em Wayland nativo, teste interativo de seleção de arquivos em X11/Wayland/Flatpak e instaladores MSIX/Inno/AppImage assinados (o `.deb` é gerado por `scripts/build-deb.sh`).
- **Credenciais fora do Windows**: usam AES-256-GCM com chave local em `credential.key` (`chmod 600`), sem Secret Service/libsecret nem Keychain do macOS.
- **Completar falhas com o DVR**: só funciona com DVR Intelbras/Dahua por IP/domínio e na mesma qualidade (HD/SD) gravada no DVR; a cópia usa a reprodução RTSP em 1× (falhas longas levam o mesmo tempo para preencher) e ainda falta validar em DVR real. O servidor DvrNext não expõe essa opção; ela é da gravação local do programa.
- **Servidor em 1 GB**: os modos imagens e análise de movimento mantêm um FFmpeg decodificador extra por câmera; com 4 câmeras, o servidor mediu ~575–590 MB (com os FFmpeg filhos). Para muitas câmeras nesses modos, aumente a memória do contêiner.

## Arquitetura

| Projeto | Responsabilidade |
| --- | --- |
| `src/DvrNext.Core` | Modelos e validações, `Stamp`, layouts, preferências, SQLite, DPAPI/AES, importação ZIP/XML, clientes Dahua/DHIP e DVRIP, sessões e gateway de gravações. |
| `src/DvrNext.Media` | URLs RTSP, buffer de quadros BGRA/NV12, proxies `Scale` e `RtspCountingProxy`, player FFmpeg, aceleração por GPU, gravação local, compactação das gravações, exportador MP4 e servidor de vídeo ao vivo. |
| `src/DvrNext.App` | Aplicativo Avalonia: shell `FANavigationView`, páginas, diálogos, ViewModels, `MosaicPanel`, `TimelineControl`, `VideoSurface`, gravação local, telas salvas, segunda tela, bandeja, sessões de dispositivo e serviços de inicialização e seleção de arquivos. |
| `src/DvrNext.Server` | Servidor HTTP/WebSocket sem janela para Linux/Proxmox: administração, páginas de TV, contas de observadores, gravação, reprodução no navegador, compactação e alertas. |
| `tests/DvrNext.Tests` | Testes xUnit (domínio, storage e migrações v1→v5, importação, protocolos, mídia, servidor, fluxos de ViewModel e plataforma). |
| `tools/SeedDemo`, `tools/FakeDvr` | Banco de demonstração/cópia local (com quantidade configurável de canais) e DVR sintético para QA (protocolo legado + RTSP H.264 com imagens suaves e canais que podem falhar; `--full-hd` envia o vídeo principal em 1080p, para medir desempenho). |

Fluxo ao vivo: `DeviceSessionManager` abre a sessão de canais/keep-alive → `LiveSlotViewModel` gera a URL do RTSP e a passa pelo `RtspCountingProxy` local (que reescreve o DESCRIBE/SDP e mede os bytes RTP recebidos) → `RtspVideoPlayer` resolve a aceleração (`HardwareAcceleration.Resolve`), inicia o FFmpeg e publica em `VideoFrameBuffer` em BGRA ou NV12 → o timer da janela copia para o bitmap (ou entrega o NV12 direto à placa), atualiza a barra de status e redesenha `VideoSurface`.

Fluxo de reprodução: `ArchiveGateway` consulta `mediaFileFind` no DVR → `PlaybackViewModel` desenha os segmentos e chama `RtspVideoPlayer` na URL `/cam/playback?channel=...&starttime=...&endtime=...` (com `RtspSpeedProxy` local quando a velocidade é maior que 1×). O FFmpeg informa o progresso e o PTS de cada quadro; o relógio da Reprodução só avança quando o quadro correspondente é desenhado. A pausa interrompe a leitura do pipe e o backpressure pausa o processo.

## Testes e QA

- `tests/DvrNext.Tests`: **440 testes** xUnit cobrindo domínio, storage e migrações v1→v5, importação, protocolos com servidores TCP sintéticos, mídia com amostras H.264 reais e FFmpeg falso, servidor HTTP/WebSocket, contas, TV, gravações, compactação, reprodução, exportação, fluxos de ViewModel, acessibilidade, regressões de interface e robustez (migração, importação, servidor, proxies RTSP, bitmaps nativos, rodízio e cancelamentos). Execução no Linux em 2026-12-30: `dotnet test tests/DvrNext.Tests/DvrNext.Tests.csproj -c Release` → 440/440; no Windows, a 0.55.0 tinha registrado 338 testes.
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

- Desenvolvido por SD Fortuna de SD Soares, Setor de Tecnologia da Informação.
- Projeto original: [SIMNeo](https://github.com/malfacine/SIMNeo) de malfacine, AGPL-3.0-only. Este port é uma obra derivada e mantém a licença; veja [LICENSE](LICENSE), [NOTICE.md](NOTICE.md), [THIRD-PARTY.md](THIRD-PARTY.md) e [docs/security.md](docs/security.md).
- Interface: [FluentAvaloniaUI 3.1.0](https://github.com/amwx/FluentAvalonia) (MIT) e Avalonia 12 (MIT).
- FFmpeg 8.1 (LGPL) via BtbN; licença em `ffmpeg/LICENSE.txt` no pacote (build compartilhada win-x64 e estática linux64).
- O nome e a marca DvrNext foram adotados neste repositório; SIMNeo e SIM Next pertencem aos seus titulares.
