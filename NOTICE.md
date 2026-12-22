# Aviso de alterações e atribuição

**DvrNext** é um port/reescrita independente do **SIMNeo 0.26.2**, de malfacine:
https://github.com/malfacine/SIMNeo

O SIMNeo original é licenciado sob **AGPL-3.0-only**. Por ser uma obra derivada (reutiliza regras de negócio, protocolos e textos de interface), o DvrNext é distribuído sob a mesma licença. O texto integral está em [LICENSE](LICENSE).

## Alterações principais em relação ao upstream

- Rebrand para **DvrNext**: solução, projetos, namespaces, executável (`DvrNext.exe`), caminhos padrão (`DvrNext/dvrnext.db`), chave de inicialização do Windows, ícone e logotipo próprios (gerados para este projeto). Os nomes SIMNeo e SIM Next continuam citados apenas como atribuição ao upstream.
- Interface reescrita em **Avalonia 12 / C# (.NET 10)** com bindings compilados; o upstream usa Rust + Slint.
- Interface migrada para **FluentAvaloniaUI 3.1.0** (`FluentAvaloniaTheme` com acento verde próprio, `FANavigationView`, cartões, diálogos e botões de acento, calendário e linha do tempo redesenhados).
- Núcleo de domínio, persistência SQLite, importação do SIM Next, protocolos Dahua/DHIP/DVRIP e proxy RTSP Scale reimplementados em C#.
- O pipeline de vídeo usa **FFmpeg 8.1 (LGPL, build BtbN)** como processos filhos (`ffmpeg.exe`/`ffprobe.exe` no Windows, build compartilhada; `ffmpeg`/`ffprobe` estáticos no Linux). O upstream usa FFmpeg em processo via `ffmpeg-next`.
- A exportação MP4 normaliza a proporção para 16:9 sem recodificar usando `h264_metadata`/`hevc_metadata` e `-aspect`.
- O cadastro Cloud/P2P por serial e o túnel proprietário `libt2u.dll` **não foram portados**. A DLL proprietária do SIM Next não é redistribuída aqui.
- Em sistemas sem DPAPI, a proteção de senhas usa AES-256-GCM com chave local em arquivo restrito (`credential.key`, `chmod 600`; não é o Secret Service do Linux nem o Keychain do macOS usados pelo upstream).
- A inicialização automática usa o Registro do Windows, uma entrada XDG autostart no Linux (`~/.config/autostart/dvrnext.desktop`) e um LaunchAgent no macOS (`~/Library/LaunchAgents/com.dvrnext.app.plist`).
- O pipeline de mídia resolve a aceleração por GPU por plataforma (D3D11VA/VAAPI/CUDA/QSV/VideoToolbox) e refaz a decodificação em CPU quando ela falha antes do primeiro quadro.
- Foram adicionados utilitários de QA (`--scenario`, `--screenshot`, `--smoke-test`) e ferramentas em `tools/`.
- Há scripts de publicação para **win-x64** (`scripts/publish.ps1`) e **linux-x64** (`scripts/publish.sh`, self-contained com FFmpeg e licenças). O Linux foi compilado, testado (50 testes) e teve as capturas validadas em X11/Xvfb; o que falta está no [TODO.md](TODO.md) e no [README.md](README.md).

## Componentes de terceiros

- **FFmpeg 8.1**: bibliotecas e executáveis LGPL v2.1+ obtidos de https://github.com/BtbN/FFmpeg-Builds; o texto de licença acompanha `third_party/ffmpeg/win-x64/LICENSE.txt` e `third_party/ffmpeg/linux-x64/LICENSE.txt`, e é copiado para `ffmpeg/LICENSE.txt` no pacote.
- **FluentAvaloniaUI 3.1.0** (MIT), **Avalonia 12.2.2** (MIT), **CommunityToolkit.Mvvm 8.4.2**, **Microsoft.Data.Sqlite 10.0.16**, **SharpZipLib 1.4.2**: mantêm suas próprias licenças; consulte os pacotes NuGet e [THIRD-PARTY.md](THIRD-PARTY.md).
- Os textos de interface foram herdados do SIMNeo (AGPL-3.0) e adaptados para o novo nome; o ícone e o logotipo atuais são novos e não contêm a marca do projeto original.
- O nome SIMNeo e a marca do projeto original pertencem aos seus respectivos titulares.
