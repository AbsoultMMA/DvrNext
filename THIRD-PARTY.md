# Componentes de terceiros

Este projeto é um port derivado do SIMNeo 0.26.2 (AGPL-3.0-only) e mantém a mesma licença para o conjunto.

## SIMNeo (upstream)

- Código e textos de interface: https://github.com/malfacine/SIMNeo — AGPL-3.0-only.
- Ícone, logotipo e capturas de marca do projeto original; consulte o NOTICE.md.

## FFmpeg 8.1 (LGPL)

- Build: `ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip`, distribuição BtbN/FFmpeg-Builds.
- Origem: https://github.com/BtbN/FFmpeg-Builds e https://ffmpeg.org/download.html
- Os binários `ffmpeg.exe`, `ffprobe.exe` e DLLs são carregados como processos separados e podem ser substituídos por
  versões compatíveis. A licença acompanha `third_party/ffmpeg/win-x64/LICENSE.txt` e é copiada para `ffmpeg/LICENSE.txt`.

## Pacotes NuGet

- Avalonia 12.2.2, Avalonia.Desktop, Avalonia.Themes.Fluent2 — MIT.
- CommunityToolkit.Mvvm 8.4.2 — MIT.
- Microsoft.Data.Sqlite 10.0.16 e SQLitePCLRaw — MIT / domínio público (SQLite).
- SharpZipLib 1.4.2 — MIT.
- System.Security.Cryptography.ProtectedData 10.0.16 — MIT.
- xUnit, Microsoft.NET.Test.Sdk e xunit.runner.visualstudio (apenas testes) — Apache-2.0 / MIT.

Os textos completos das licenças dos pacotes estão disponíveis nos respectivos pacotes NuGet e no runtime publicado.

## Marca e DLL proprietária do SIM Next

O SIMNeo original usa `libt2u.dll`, DLL proprietária do SIM Next, para conexões Cloud/P2P. **Este port não a inclui,
não a redistribui e não implementa o túnel P2P correspondente.** O nome SIMNeo/SIM Next e suas marcas pertencem aos
seus respectivos titulares.
