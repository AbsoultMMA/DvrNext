# Componentes de terceiros

Este projeto é um port derivado do SIMNeo 0.26.2 (AGPL-3.0-only) e mantém a mesma licença para o conjunto.

## SIMNeo (upstream)

- Código e textos de interface: https://github.com/malfacine/SIMNeo — AGPL-3.0-only.
- Textos de interface e regras de negócio herdados do projeto original (AGPL-3.0); o ícone e o logotipo atuais são novos (consulte o NOTICE.md).

## FFmpeg 8.1 (LGPL)

- Builds: `ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip` (Windows) e `ffmpeg-n8.1-latest-linux64-lgpl-8.1.tar.xz` (Linux, estático), distribuição BtbN/FFmpeg-Builds.
- Origem: https://github.com/BtbN/FFmpeg-Builds e https://ffmpeg.org/download.html
- Os binários `ffmpeg.exe`/`ffprobe.exe` (com DLLs) no Windows e `ffmpeg`/`ffprobe` no Linux são carregados como processos
  separados e podem ser substituídos por versões compatíveis. A licença acompanha `third_party/ffmpeg/win-x64/LICENSE.txt`
  e `third_party/ffmpeg/linux-x64/LICENSE.txt`, sendo copiada para `ffmpeg/LICENSE.txt` no pacote.

## Pacotes NuGet

- **FluentAvaloniaUI 3.1.0** — MIT (https://github.com/amwx/FluentAvalonia), com FluentAvaloniaTheme, FANavigationView e demais controles Fluent.
- Avalonia 12.2.2, Avalonia.Desktop, Avalonia.Controls.ColorPicker 12.1.0, Avalonia.Controls.DataGrid 12.1.0 (dependências transitivas do FluentAvaloniaUI) — MIT.
- MicroCom.Runtime 0.11.6 (transitiva) — MIT.
- CommunityToolkit.Mvvm 8.4.2 — MIT.
- Microsoft.Data.Sqlite 10.0.16 e SQLitePCLRaw — MIT / domínio público (SQLite).
- SharpZipLib 1.4.2 — MIT.
- System.Security.Cryptography.ProtectedData 10.0.16 — MIT.
- xUnit, Microsoft.NET.Test.Sdk e xunit.runner.visualstudio (apenas testes) — Apache-2.0 / MIT.

Os textos completos das licenças dos pacotes estão disponíveis nos respectivos pacotes NuGet e no runtime publicado.

## curl estático (MIT)

- O DvrNext Server leva o `curl` estático da distribuição [stunnel/static-curl](https://github.com/stunnel/static-curl), versão 8.24.0, para o atualizador automático funcionar sem depender do `curl` do sistema. O binário é baixado durante a publicação por `scripts/fetch-curl.sh`, com hash SHA-256 fixado, e a licença do curl acompanha os créditos do pacote.

## Marca e DLL proprietária do SIM Next

O SIMNeo original usa `libt2u.dll`, DLL proprietária do SIM Next, para conexões Cloud/P2P. **Este port não a inclui,
não a redistribui e não implementa o túnel P2P correspondente.** O nome SIMNeo/SIM Next e suas marcas pertencem aos
seus respectivos titulares.
