# Notas de segurança

Revisão feita na versão 0.27.0 (2026-12-22).

## Credenciais

- No Windows as senhas são protegidas com DPAPI (`DataProtectionScope.CurrentUser`), compatível com o banco do SIMNeo.
- Fora do Windows usa-se AES-256-GCM com chave local `credential.key` criada com permissão `600`; a permissão é
  reforçada ao abrir uma chave existente.
- A limitação da chave local (não usa Secret Service/libsecret/Keychain) é mostrada na tela Câmeras e no README.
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
- `--migrate-db` valida o banco de origem (SQLite, `user_version` 1–5, tabelas `devices`/`channels`) e cria backup
  do destino antes de substituir.
- A pasta `copias`, ao lado do banco, guarda as 7 últimas cópias diárias e uma de cada formato anterior. As senhas continuam cifradas
  nelas, com a mesma proteção do banco: a cópia só abre com o mesmo usuário do Windows ou com o mesmo `credential.key`, e um equipamento
  excluído ainda aparece nas cópias antigas até elas serem trocadas.
- Um cadastro com defeito nunca é apagado: ele ganha o final `.defeito-<data>` e fica na mesma pasta.
- Fora do Windows, senhas DPAPI do SIMNeo não podem ser descriptografadas.

## Dados sensíveis em logs/capturas

- O app grava registros em `logs`, ao lado do banco em uso; usuários, senhas e URLs com credenciais são removidos num ponto único (`LogSanitizer`) antes da escrita. Nomes de dispositivos e câmeras aparecem; os cenários de QA usam banco de demonstração com dispositivos fictícios.
- Capturas em `docs/screenshots` foram geradas com o banco de demonstração (não contêm dados reais de DVR).

## DvrNext Server

- HTTP sem criptografia, para uso só na rede local. Não abra a porta para a internet; use uma VPN.
- Senha do administrador guardada como PBKDF2-SHA256 (210 mil rodadas). Sessões e chaves de TV guardadas só como SHA-256.
- O primeiro acesso exige um código impresso no registro do servidor. Cinco erros seguidos bloqueiam o endereço por um minuto.
- Pedidos que mudam algo e o vídeo só são aceitos vindos da própria página (cabeçalho `Origin`).
- A senha do DVR nunca é enviada ao navegador, e precisa ser digitada de novo ao mudar o IP, a porta ou o usuário.
- O serviço roda com um usuário próprio, sem privilégios.
- A chave do robô do Telegram e a senha do e-mail ficam cifradas com a chave local do servidor e nunca voltam para a página. A chave do robô não aparece nos registros.
- Contas de quem só assiste: senha guardada como a do administrador, câmeras conferidas a cada pedido e durante o vídeo. Câmera proibida e inexistente recebem a mesma resposta. O limite de tentativas é por endereço e por conta.
- O app do Windows guarda a senha do servidor como a de um DVR e a envia só ao endereço digitado, sem seguir redirecionamento. Sem HTTPS, ela passa aberta na rede local, como no navegador; use-a só na sua rede ou por VPN. Na porta 443, o app usa HTTPS.
- O FFmpeg do app recebe um endereço local sorteado, e não a chave de acesso ao servidor.
- Proteger gravações exige o administrador. Assistir e cortar exige o administrador ou uma conta com essa permissão; uma TV autorizada não consegue. O trecho baixado não é cifrado, e a cópia temporária no servidor é apagada em cerca de 30 minutos.
- O e-mail só é enviado com TLS. A senha salva não é usada com outro servidor ou usuário sem ser digitada de novo.
- O arquivo exportado pelo app contém as senhas dos DVRs, cifradas com AES-256-GCM e uma chave derivada da senha escolhida (PBKDF2, 600 mil rodadas). Apague-o depois de importar.
