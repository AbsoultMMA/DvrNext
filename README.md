# SIMNeo em Avalonia

Port do **SIMNeo 0.26.2** (videomonitoramento para DVRs Intelbras/Dahua e Jufeng/Xiongmai) para
**Avalonia 12 + C# / .NET 10**, com núcleo de domínio, persistência, importação e protocolos reescritos em C#.
O projeto original, de [malfacine/SIMNeo](https://github.com/malfacine/SIMNeo), é AGPL-3.0; este port também é.

![Tela Visualização](docs/screenshots/view.png)

## O que funciona

- **Dispositivos**: cadastro por IP/domínio (e campos de serial Cloud/P2P), edição, exclusão, busca, teste de conexão
  e sincronização de canais com keep-alive. Intelbras/Dahua (login binário legado ou DHIP) e Jufeng (DVRIP/Sofia).
- **Visualização ao vivo**: 18 layouts (grade 1–64, destaque e faixa inferior), qualidade SD/HD, Ampliar/Mosaico,
  fechar canal, parar todos, até 64 posições. Fluxo real com RTSP por TCP, FFmpeg, quadros BGRA, reconexão com backoff,
  fallback HD→SD, GPU D3D11VA com fallback automático para CPU e o mesmo acompanhamento de estado do dispositivo.
- **Reprodução**: busca de gravações por câmera, dia e período; linha do tempo desenhada com segmentos (normal, alarme,
  movimento); clique para buscar; Reproduzir/Pausar/Parar; velocidades 1×, 2×, 4×, 8× e 16× via proxy RTSP que injeta
  `Scale` no PLAY (como o upstream); relógio e cursor acompanham o progresso do FFmpeg.
- **Exportação MP4**: pré-verificação da qualidade (HD principal / SD extra) no DVR, cópia direta sem recodificar,
  normalização da proporção para 16:9 (VUI/SAR via `h264_metadata`/`hevc_metadata` + `-aspect`), progresso, cancelamento,
  arquivo parcial removido em caso de falha e recusa de sobrescrita.
- **Importação do SIM Next**: ZIP com exatamente um XML, senha legada (AES-256-CBC), `EncryptedPassword` e
  `ExportEncryptedPassword`, limite de 100 MB/5000 entradas/20 MB de XML, DTD bloqueado, validações e inserção atômica.
- **Persistência**: SQLite no mesmo esquema v4 do SIMNeo, com migrações v1→v4, WAL e chaves `preferences`/`view` no
  mesmo formato JSON. No Windows a senha usa DPAPI (`CryptProtectData`, escopo do usuário) — a mesma abordagem do upstream.
  O caminho padrão também é o mesmo: `%LOCALAPPDATA%\SimNEO\simneo.db`.
- **Opções**: restaurar a última visualização, iniciar com o Windows (HKCU `...\Run`, valor `SimNEO` com `--db`),
  aceleração por GPU e mensagens de confirmação/erro.
- **44 testes automatizados** cobrindo domínio, persistência, importação, protocolos (com servidores TCP sintéticos),
  mídia (amostras H.264 geradas e exportadas de verdade) e fluxos de ViewModel.

## Limitações e diferenças em relação ao SIMNeo 0.26.2

- **Cloud/P2P por serial não implementado.** O upstream usa a DLL proprietária `libt2u.dll` para abrir túneis; ela não é
  redistribuída neste port. Os campos Serial e a importação de dispositivos Cloud são aceitos, mas conectar por serial
  mostra uma mensagem clara pedindo IP/domínio. O restante do fluxo Dahua/DVRIP por IP funciona.
- **Vídeo apenas para Intelbras/Dahua**, como no upstream. Jufeng/Xiongmai tem login, consulta de canais e keep-alive.
- O pipeline usa `ffmpeg.exe`/`ffprobe.exe` filhos (build LGPL compartilhada do BtbN) em vez de FFmpeg em processo.
- **Não foi testado com DVR/câmeras reais.** A validação foi feita com DVR sintético (login binário legado, canais,
  keep-alive, buscas de gravação), amostras H.264 sintéticas, cópia/remux real e capturas de tela geradas pelo app.
- Somente **Windows x64** foi compilado, publicado e testado neste ambiente. O código é .NET/Avalonia multiplataforma,
  mas não há pacote FFmpeg para Linux/macOS neste repositório, e fora do Windows a senha usa AES-GCM com chave local
  restrita (não é o Secret Service/Keychain do upstream).

## Como executar

Pacote pronto: `dist/SimNeo-Avalonia-0.26.2-win-x64.zip`. Extraia tudo para uma pasta e execute `SimNeo.Avalonia.exe`.
A pasta `ffmpeg\\` precisa continuar junto do executável.

Para testar sem tocar no banco real:

```powershell
.\SimNeo.Avalonia.exe --db C:\caminho\teste.db
```

Opções de linha de comando: `--db <arquivo>`, `--no-restore`, `--smoke-test`, `--screenshot <png>` e `--scenario <nome>`
(cenários de QA: `view`, `layout`, `layout-highlight`, `playback`, `calendar`, `devices`, `options`, `device-dialog`,
`edit-dialog`, `device-dialog-both`, `import-dialog`, `delete-dialog`, `export-dialog`, `connect`).

## Compilar, testar e publicar

Requisitos: .NET SDK 10 (testado com 10.0.405).

```powershell
# baixa FFmpeg 8.1 LGPL shared (BtbN) para third_party\ffmpeg\win-x64
.\scripts\fetch-ffmpeg.ps1

dotnet build SimNeoAvalonia.slnx -c Release
dotnet test tests\SimNeo.Tests\SimNeo.Tests.csproj -c Release

# gera dist\SimNeo-Avalonia-0.26.2-win-x64 e o ZIP
.\scripts\publish.ps1
```

`SIMNEO_FFMPEG` e `SIMNEO_FFPROBE` podem apontar para binários próprios; sem eles o app procura `ffmpeg\` ao lado do
executável e depois no `PATH`.

## Uso rápido

1. **Dispositivos → Novo dispositivo**: informe nome, IP/domínio, porta (padrão 37777), fabricante, usuário, senha e
   número de canais. **Testar conexão** consulta os canais no DVR e ajusta a quantidade; **Salvar** grava no SQLite.
2. **Visualização**: clique em um dispositivo para conectar e preencher as primeiras posições do layout; clique em um canal
   para colocá-lo na posição selecionada. O seletor inferior abre os 18 padrões. Qualidade SD/HD, Ampliar/Mosaico (duplo
   clique no tile), Fechar canal e Parar todos ficam no cabeçalho; a barra inferior de cada tile aparece ao passar o mouse.
3. **Reprodução**: escolha dispositivo, uma câmera, a data (calendário) e o período; **Buscar gravações**. Clique na linha
   do tempo para pular; use Reproduzir/Pausar, Parar e a velocidade. **Exportar Video…** escolhe o trecho, qualidade e
   destino `.mp4`.
4. **Importar ZIP…** na página Dispositivos ou na barra lateral.
5. **Opções**: restaurar visualização, iniciar com o Windows e GPU; **Salvar opções** também guarda o layout atual.

## Capturas

| Visualização | Seleção de layout |
| --- | --- |
| ![Visualização](docs/screenshots/view.png) | ![Layouts](docs/screenshots/layout.png) |
| **Reprodução** | **Calendário** |
| ![Reprodução](docs/screenshots/playback.png) | ![Calendário](docs/screenshots/calendar.png) |
| **Dispositivos** | **Novo dispositivo** |
| ![Dispositivos](docs/screenshots/devices.png) | ![Novo dispositivo](docs/screenshots/device-dialog.png) |
| **Exportar Video** | **Conexão com DVR sintético (sem RTSP disponível)** |
| ![Exportar](docs/screenshots/export-dialog.png) | ![Conexão](docs/screenshots/connect.png) |

## Arquitetura

| Projeto | Responsabilidade |
| --- | --- |
| `src/SimNeo.Core` | Modelos e validações, `Stamp`, layouts, preferências, SQLite, DPAPI/AES, importação ZIP/XML, clientes Dahua/DHIP e DVRIP, sessões e gateway de gravações. |
| `src/SimNeo.Media` | URLs RTSP, buffer de quadros, proxy `Scale`, player FFmpeg (processo filho), argumentos e exportador MP4. |
| `src/SimNeo.App` | Aplicativo Avalonia: janela, páginas, diálogos, ViewModels, `MosaicPanel`, `TimelineControl`, `VideoSurface`, sessões de dispositivo. |
| `tests/SimNeo.Tests` | Testes xUnit (domínio, storage, importação, protocolos, mídia e fluxos de ViewModel). |
| `tools/SeedDemo`, `tools/FakeDvr` | Banco de demonstração/cópia local e DVR sintético para QA. |

Fluxo ao vivo: `DeviceSessionManager` abre a sessão de canais/keep-alive → `LiveSlotViewModel` gera a URL
`rtsp://usuario:senha@ip:554/cam/realmonitor?channel=N&subtype=...` → `RtspVideoPlayer` inicia o FFmpeg com saída
`rawvideo bgra` e publica em `VideoFrameBuffer` → o timer da janela copia para `WriteableBitmap` e redesenha `VideoSurface`.

Fluxo de reprodução: `ArchiveGateway` consulta `mediaFileFind` no DVR → `PlaybackViewModel` desenha os segmentos e chama
`RtspVideoPlayer` na URL `/cam/playback?channel=...&starttime=...&endtime=...` (com `RtspSpeedProxy` local quando a
velocidade é maior que 1×). O FFmpeg informa o progresso em `-progress pipe:2`; pausa interrompe a leitura do pipe e o
backpressure pausa o processo. A exportação usa o FFmpeg para copiar o stream RTSP para MP4 e normaliza o aspecto.

## Testes e QA

- `tests/SimNeo.Tests` contém 44 testes; os testes de mídia usam o FFmpeg local para gerar/decodificar/remuxar amostras H.264.
- `--scenario <nome> --screenshot <arquivo.png> --smoke-test` executa cenários de interface sem precisar de DVR.
- Para o cenário `connect` (DVR sintético):

```powershell
dotnet run --project tools\SeedDemo\SeedDemo.csproj -- --local artifacts\demo\fake-dvr.db 37777
# em outra janela:
Start-Process tools\FakeDvr\bin\Debug\net10.0\FakeDvr.exe -ArgumentList "--port","37777"
# depois:
.\SimNeo.Avalonia.exe --db <caminho>\fake-dvr.db --no-restore --scenario connect --screenshot connect.png --smoke-test
```

Esse cenário valida login binário legado, consulta de canais, keep-alive, sincronização/expansão da barra lateral,
preenchimento dos tiles e a mensagem de reconexão quando o RTSP não está acessível. A decodificação real de vídeo é coberta
pelos testes de `RtspVideoPlayer` e pelo teste de remux/exportação com FFmpeg.

## Créditos, licença e marcas

- Projeto original e textos de interface: [SIMNeo](https://github.com/malfacine/SIMNeo) de malfacine (AGPL-3.0-only).
- Este port é derivado e distribuído sob **AGPL-3.0-only**; veja [LICENSE](LICENSE) e [NOTICE.md](NOTICE.md).
- FFmpeg 8.1 (LGPL) via BtbN; a licença vai em `ffmpeg/LICENSE.txt` no pacote.
- Ícone/logotipo herdados do projeto original; os nomes e marcas pertencem aos seus titulares.