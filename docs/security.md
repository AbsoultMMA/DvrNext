# Notas de segurança

Revisão feita na versão 0.27.0 (2026-12-22).

## Credenciais

- No Windows as senhas são protegidas com DPAPI (`DataProtectionScope.CurrentUser`), compatível com o banco do SIMNeo.
- Fora do Windows usa-se AES-256-GCM com chave local `credential.key` criada com permissão `600`; a permissão é
  reforçada ao abrir uma chave existente.
- A limitação da chave local (não usa Secret Service/libsecret/Keychain) é mostrada na tela de Dispositivos e no README.
- Mensagens de erro do pipeline de vídeo não incluem usuário/senha; as linhas do stderr do FFmpeg são sanitizadas
  (`rtsp://***@`) antes de classificar falhas.
- **Risco residual:** o pipeline chama o FFmpeg como processo filho com a URL RTSP completa nos argumentos; o
  usuário do sistema (ou um processo com o mesmo UID) consegue ver a senha em `ps`/gerenciador de processos. Uma
  evolução futura é usar autenticação via proxy local ou descritor de arquivo para não expor a URL em `argv`.

## Rede e mídia

- O demuxer RTSP usa `-rtsp_transport tcp`, `-allowed_media_types video` e timeout de E/S via `-timeout 8000000`
  (microssegundos); a antiga `-rw_timeout` foi removida por não existir no FFmpeg 8.
- Erros de autenticação, 404, timeout e conexão são mapeados para mensagens genéricas; erros de opção do FFmpeg são
  classificados separadamente para não serem confundidos com “Stream não encontrado”.
- O FFmpeg/ffprobe são localizados por caminho explícito (`DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE`), pasta `ffmpeg/` do
  app ou `PATH`; o pacote Linux inclui FFmpeg 8.1 LGPL verificado pelo SHA-256 do `tar.gz`.

## Importação SIM Next

- ZIP com exatamente um XML, limite de tamanho, DTD bloqueado, senha AES-256-CBC/ZipCrypto e inserção em transação
  única; coberto por testes em `tests/DvrNext.Tests/ImportTests.cs`.

## Banco local

- SQLite em modo WAL com `busy_timeout = 3000`; o DvrNext impede duas instâncias próprias no mesmo banco via
  `SingleInstanceGuard`. O SIMNeo original não usa esse lock; evitar abrir os dois simultaneamente no mesmo arquivo.
- `--migrate-db` valida o banco de origem (SQLite, `user_version` 1–4, tabelas `devices`/`channels`) e cria backup
  do destino antes de substituir. Fora do Windows, senhas DPAPI do SIMNeo não podem ser descriptografadas.

## Dados sensíveis em logs/capturas

- O app grava registros em `logs`, ao lado do banco em uso; usuários, senhas e URLs com credenciais são removidos num ponto único (`LogSanitizer`) antes da escrita. Nomes de dispositivos e câmeras aparecem; os cenários de QA usam banco de demonstração com dispositivos fictícios.
- Capturas em `docs/screenshots` foram geradas com o banco de demonstração (não contêm dados reais de DVR).
