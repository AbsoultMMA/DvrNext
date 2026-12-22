# Aviso de alterações e atribuição

Este projeto é um port/reescrita independente do **SIMNeo 0.26.2**, de malfacine:
https://github.com/malfacine/SIMNeo

O SIMNeo original é licenciado sob **AGPL-3.0-only**. Por ser uma obra derivada (inclui o mesmo nome,
marca visual, textos de interface e regras de negócio), este port também é distribuído sob AGPL-3.0-only.
O texto integral está em [LICENSE](LICENSE).

## Alterações principais em relação ao upstream

- Interface reescrita em **Avalonia 12 / C# (.NET 10)** com bindings compilados; o upstream usa Rust + Slint.
- Núcleo de domínio, persistência SQLite, importação do SIM Next, protocolos Dahua/DHIP/DVRIP e proxy RTSP Scale
  reimplementados em C#.
- O pipeline de vídeo usa **FFmpeg 8.1 (LGPL, build BtbN compartilhada)** como processos filhos (`ffmpeg.exe` e
  `ffprobe.exe`). O upstream usa FFmpeg em processo via `ffmpeg-next`.
- A exportação MP4 normaliza a proporção para 16:9 sem recodificar usando `h264_metadata`/`hevc_metadata` e `-aspect`.
- O cadastro Cloud/P2P por serial e o túnel proprietário `libt2u.dll` **não foram portados**. A DLL proprietária
  do SIM Next não é redistribuída aqui.
- Em sistemas sem DPAPI, a proteção de senhas usa AES-256-GCM com chave local em arquivo restrito
  (não é o Secret Service do Linux nem o Keychain do macOS usados pelo upstream).
- Foram adicionados utilitários de QA (`--scenario`, `--screenshot`, `--smoke-test`) e ferramentas em `tools/`.

## Componentes de terceiros

- **FFmpeg 8.1**: bibliotecas e executáveis LGPL v2.1+ obtidos de https://github.com/BtbN/FFmpeg-Builds ;
  o texto de licença acompanha `third_party/ffmpeg/win-x64/LICENSE.txt` e é copiado para `ffmpeg/LICENSE.txt` no pacote.
- **Avalonia 12.2.2**, **CommunityToolkit.Mvvm 8.4.2**, **Microsoft.Data.Sqlite 10.0.16**, **SharpZipLib 1.4.2**:
  mantêm suas próprias licenças; consulte os pacotes NuGet.
- **Ícone, logotipo e textos de interface** vieram do repositório SIMNeo (AGPL-3.0), salvo indicação em contrário.
- O nome SIMNeo e a marca do projeto original pertencem aos seus respectivos titulares.
