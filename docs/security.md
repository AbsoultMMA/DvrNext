# Notas de segurança

Revisão feita na versão 0.27.0 (2026-12-22).

## Credenciais

- No Windows as senhas são protegidas com DPAPI (`DataProtectionScope.CurrentUser`), compatível com o banco do SIMNeo.
- Fora do Windows usa-se AES-256-GCM com chave local `credential.key` criada com permissão `600`; a permissão é
  reforçada ao abrir uma chave existente. A chave é escrita num arquivo temporário e promovida de forma atômica;
  uma queda no meio da criação não deixa chave parcial.
- A limitação da chave local (não usa Secret Service/libsecret/Keychain) é mostrada na tela Câmeras e no README.
- Mensagens de erro do pipeline de vídeo não incluem usuário/senha; as linhas do stderr do FFmpeg são sanitizadas
  (`rtsp://***@`) antes de classificar falhas.
- O FFmpeg recebe apenas a URL de um proxy RTSP local (`rtsp://127.0.0.1:<porta>/...`, sem usuário e senha). O proxy
  guarda as credenciais em memória e responde ao desafio do DVR (Basic ou Digest MD5/MD5-sess e SHA-256/SHA-256-sess, com ou sem `qop=auth`)
  nas conexões ao vivo, reprodução, exportação, teste de canais, gravação local e transmissão do servidor. A senha não
  aparece mais em `argv`/`ps`; quem tem o mesmo UID ainda poderia ler a memória do processo, como em qualquer cliente.

## Rede e mídia

- O demuxer RTSP usa `-rtsp_transport tcp`, `-allowed_media_types video` e timeout de E/S via `-timeout 8000000`
  (microssegundos); a antiga `-rw_timeout` foi removida por não existir no FFmpeg 8.
- Erros de autenticação, 404, timeout e conexão são mapeados para mensagens genéricas; erros de opção do FFmpeg são
  classificados separadamente para não serem confundidos com “Stream não encontrado”.
- O FFmpeg/ffprobe são localizados por caminho explícito (`DVRNEXT_FFMPEG`/`DVRNEXT_FFPROBE`), pasta `ffmpeg/` do
  app ou `PATH`; o pacote Linux inclui FFmpeg 8.1 LGPL verificado pelo SHA-256 do `tar.gz`.
- O `ServerClient` aplica prazo também à leitura do corpo das respostas curtas e mantém no máximo 64 sessões em cache;
  senhas recusadas pelo servidor saem do cache.
- Os proxies RTSP locais não autenticam sem desafio: repassam a resposta `401` ao FFmpeg quando não há credenciais, o
  desafio não é suportado ou as tentativas acabam, e usam Digest quando o DVR oferece os dois métodos.

## Importação SIM Next

- ZIP com exatamente um XML, limite de tamanho, DTD bloqueado, senha AES-256-CBC/ZipCrypto e inserção em transação
  única; coberto por testes em `tests/DvrNext.Tests/ImportTests.cs`.

## Banco local

- SQLite em modo WAL com `busy_timeout = 3000`; o DvrNext impede duas instâncias próprias no mesmo banco via
  `SingleInstanceGuard`. O SIMNeo original não usa esse lock; evitar abrir os dois simultaneamente no mesmo arquivo.
- `--migrate-db` valida o banco de origem (SQLite, `user_version` 1–5, tabelas `devices`/`channels`) e cria backup
  do destino antes de substituir. A cópia nova e o backup são feitos em arquivos temporários e promovidos só depois
  de completos; falha antes da troca deixa o destino original intacto.
- A pasta `copias`, ao lado do banco, guarda as 7 últimas cópias diárias e uma de cada formato anterior. As senhas continuam cifradas
  nelas, com a mesma proteção do banco: a cópia só abre com o mesmo usuário do Windows ou com o mesmo `credential.key`, e um equipamento
  excluído ainda aparece nas cópias antigas até elas serem trocadas.
- Um cadastro com defeito nunca é apagado: ele ganha o final `.defeito-<data>` e fica na mesma pasta.
- Fora do Windows, senhas DPAPI do SIMNeo não podem ser descriptografadas.

## Dados sensíveis em logs/capturas

- O app grava registros em `logs`, ao lado do banco em uso; usuários, senhas e URLs com credenciais são removidos num ponto único (`LogSanitizer`) antes da escrita. Nomes de dispositivos e câmeras aparecem; os cenários de QA usam banco de demonstração com dispositivos fictícios.
- Capturas em `docs/screenshots` foram geradas com o banco de demonstração (não contêm dados reais de DVR).

## Atualizações

- O endereço é fixo no programa (repositório oficial, só HTTPS). O pedido ao GitHub leva só o nome `DvrNext-Updater`; como em qualquer acesso, o GitHub vê o IP. Dá para desligar em Ajustes ou em Saúde.
- O pacote só é aberto depois de o SHA-256 conferir. **Risco residual:** a soma vem do mesmo lugar que o pacote, então protege contra download com defeito, e não contra alguém que tome a conta do GitHub. Use verificação em duas etapas nela.
- O aplicativo troca os arquivos com a permissão da própria pessoa e nunca pede administrador.
- No servidor, o programa sem privilégios só deixa um pedido vazio. Quem baixa e instala é um script do root, que ignora o conteúdo do pedido e lê o cadastro como o usuário `dvrnext`, para um atalho plantado na pasta não alcançar outros arquivos.

## DvrNext Server

- HTTP sem criptografia, para uso só na rede local. Não abra a porta para a internet; use uma VPN.
- Senha do administrador guardada como PBKDF2-SHA256 (210 mil rodadas). Sessões e chaves de TV guardadas só como SHA-256.
- O acesso dura 12 horas. Com **Continuar conectado neste aparelho**, dura até 30 dias sem uso e sobrevive a um reinício. Trocar a senha, excluir a conta, sair ou restaurar uma cópia encerra esse acesso, e o administrador pode desconectar todos os outros. **Risco residual:** quem pegar o aparelho desbloqueado entra sem senha.
- No primeiro acesso, quem abrir a página cria a senha do administrador, sem código e sem tamanho mínimo. **Risco residual:** até a senha existir, qualquer pessoa na rede local pode criá-la; crie logo depois de instalar. Uma senha muito curta pode ser adivinhada, mesmo com o bloqueio de um minuto depois de cinco erros seguidos.
- Pedidos que mudam algo e o vídeo só são aceitos vindos da própria página (cabeçalho `Origin`).
- A senha do DVR nunca é enviada ao navegador, e precisa ser digitada de novo ao mudar o IP, a porta ou o usuário.
- O serviço roda com um usuário próprio, sem privilégios.
- O cadastro carregado do banco e o de uma cópia restaurada passam por saneamento antes de valer: listas e câmeras
  nulas são descartadas, hashes PBKDF2 precisam ter formato válido e no máximo 1 milhão de iterações, e nomes de tela/TV
  com caracteres de controle são recusados. Cópia com hash de administrador inválido é recusada antes de trocar o banco.
  Câmeras de tela/conta/avisos referentes a canais inexistentes deixam de valer.
  **Proxy reverso:** por padrão o servidor só confia em cabeçalhos `Forwarded` de proxies no loopback (nada muda em LAN direta).
  Para nginx/Caddy no mesmo computador, defina `DVR_NEXT_TRUST_PROXY=1`; não habilite com proxy em outra máquina sem
  configurar os proxies confiáveis do ASP.NET, porque o IP real deixaria de ser usado para limites de tentativas.
- A chave do robô do Telegram e a senha do e-mail ficam cifradas com a chave local do servidor e nunca voltam para a página. A chave do robô não aparece nos registros.
- O aviso de movimento com foto manda a imagem da câmera ao Telegram ou ao e-mail escolhido. Vem desligado, e a foto pode ser desligada à parte. O servidor não a grava no disco. O texto dos últimos 100 avisos fica no banco do servidor.
- O link no aviso leva o endereço do servidor na rede local, o número da câmera e o horário, sem nenhuma chave: quem o abrir ainda precisa entrar. Deixar o endereço vazio desliga o link.
- Os horários de movimento ficam em texto simples na pasta das gravações e são apagados junto com elas.
- A cópia do servidor contém todas as senhas, cifradas com AES-256-GCM e uma chave derivada da senha do arquivo (PBKDF2, 600 mil rodadas). Baixar pede de novo a senha do administrador, com o mesmo limite de tentativas. Ela não leva os aparelhos conectados. Restaurar encerra todas as sessões, protege os segredos com a chave local e guarda antes o cadastro atual. **Risco residual:** como a página usa HTTP, a cópia e a senha dela passam abertas na rede local.
- Contas de quem só assiste: senha guardada como a do administrador, câmeras conferidas a cada pedido e durante o vídeo. Câmera proibida e inexistente recebem a mesma resposta. O limite de tentativas é por endereço e por conta.
- O app do Windows guarda a senha do servidor como a de um DVR e a envia só ao endereço digitado, sem seguir redirecionamento. Sem HTTPS, ela passa aberta na rede local, como no navegador; use-a só na sua rede ou por VPN. Na porta 443, o app usa HTTPS.
- O FFmpeg do app recebe um endereço local sorteado, e não a chave de acesso ao servidor.
- Proteger gravações exige o administrador. Assistir e cortar, na página ou no app, exige o administrador ou uma conta com essa permissão; uma TV autorizada não consegue. O trecho baixado não é cifrado, e a cópia temporária no servidor é apagada em cerca de 30 minutos.
- O e-mail só é enviado com TLS. A senha salva não é usada com outro servidor ou usuário sem ser digitada de novo.
- O arquivo exportado pelo app contém as senhas dos DVRs, cifradas com AES-256-GCM e uma chave derivada da senha escolhida (PBKDF2, 600 mil rodadas). Guarde-o fora do computador ou apague-o depois de importar.
