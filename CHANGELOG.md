# Changelog

O DvrNext segue [SemVer](https://semver.org/lang/pt-BR/) (`MAJOR.MINOR.PATCH`). A versão fica em
`src/DvrNext.App/DvrNext.App.csproj` e em `MainWindowViewModel.Version`; cada release recebe uma tag `vX.Y.Z`.

## 0.56.0 — 2027-01-02

Revisão de código, interface renovada e correções de decodificação sobre a 0.55.0; o formato do banco não mudou.

### Interface e desempenho no app
- **Menu lateral em FluentAvalonia**: a navegação passou a usar `NavigationView` com ícones, painel expansível (56/280 px), recolhimento automático de painéis laterais e conteúdo que acompanha a abertura do menu. Removidos o botão de configurações duplicado e a versão cortada no rodapé do menu.
- **Marca Sparxie vetorial**: novo controle `BrandMark` desenha a marca (anel vermelho, losangos rosa e trevo dourado) em qualquer tamanho, nítido em qualquer escala.
- **Tokens de design e animações**: `DesignTokens.axaml` centraliza espaçamentos, tipografia, raios, alturas de controle, sombras e durações; `SparxieTheme.axaml` ganhou variante clara e cores próprias para o menu FluentAvalonia. Painéis (conteúdo, escolha de layout, telas salvas, confirmação de exclusão e aviso) aparecem com transição suave de opacidade.
- **Ajustes de posição**: overlays e linha do tempo alinhados ao trilho compacto de 56 px; diálogos de layout e telas salvas abrem visíveis e centralizados; correções de espaçamento com zoom e fontes do Windows em várias telas e diálogos.
- **Decodificador lembrado por câmera**: a escolha entre GPU e CPU (e o modo de quadros) fica em cache por aparelho, resolução e perfil; a primeira imagem não espera mais o teste comparativo de CPU.
- **Testes**: 440/440 no Windows (Release), incluindo os fluxos de interface, reprodução, gravação e atualização.

### Núcleo e dados
- **Migração de banco atômica**: a cópia da origem e o backup do destino vão para arquivos temporários e só são promovidos depois de completos; uma falha no meio não apaga mais o cadastro existente.
- **Importação e cópias protegidas**: JSON com campos nulos em arquivo exportado ou cópia do servidor vira mensagem de arquivo inválido em vez de erro interno, e o texto em memória é apagado mesmo em erro. Preferências e telas salvas com `view`/`slots` nulos não impedem mais o app de abrir.
- **Chave local de credenciais** criada de forma atômica (arquivo temporário + `chmod 600`), sem risco de ficar pela metade.
- **Atualização**: falha no desfazer da troca de arquivos não mascara mais o erro original; o rollback tenta todos os arquivos.
- **Importação SIM Next**: XML com último elemento autocontido voltou a ser aceito e erros de validação viram aviso de importação.
- **Nomes de exportação** limitados por bytes UTF-8, evitando falha com emojis e acentos.
- **Logs**: escritas que falharam contam como descartadas em vez de processadas em silêncio.
- **Cliente do servidor DvrNext**: o prazo cobre também a leitura do corpo da resposta; o cache de sessões é limitado a 64 e senhas recusadas saem da memória.
- **Dahua**: `close` e `destroy` do `mediaFileFind` são tentados de forma independente, sem deixar identificador aberto no DVR.

### Mídia
- **Player RTSP**: linhas de estatística (`frame= 401`, `out_time_us=404000`) não viram mais “401 Unauthorized”/“404 Not Found”; o processo FFmpeg é descartado de forma determinística e os campos de GPU são sincronizados.
- **Proxy de medição**: URL sem caminho e com query (`rtsp://host?channel=1`) é reescrita corretamente.
- **Proxy de medição (dados RTCP)**: o corpo intercalado vindo do FFmpeg era lido e repassado pelo buffer inteiro alugado do pool (maior que o tamanho real), podendo enviar lixo ou quebrar a sessão RTSP; agora usa exatamente a quantidade de bytes declarada no cabeçalho.
- **Progresso da exportação**: o FFmpeg volta a ser lido linha a linha, reportando o andamento durante a exportação em vez de só ao final.
- **Gravações**: proteção, compactação e limpeza são serializadas, evitando apagar ou substituir um arquivo recém-protegido.
- **Análise ao vivo** (`LiveImages`/`MotionWatch`): uma continuação por conversão e FFmpeg com prioridade abaixo do normal; timeouts de sondagem/exportação drenam a saída antes de descartar.
- **Relay de arquivo do servidor** limpa a falha antiga em uma nova tentativa.
- **Credenciais do DVR fora do FFmpeg**: ao vivo, reprodução, exportação, teste de canais, gravação local e transmissão do servidor passam por um proxy RTSP local que responde ao desafio do DVR (Basic ou Digest MD5/MD5-sess/SHA-256/SHA-256-sess); o FFmpeg recebe só `rtsp://127.0.0.1:<porta>/...`, sem usuário e senha.
- **Gravação mais rápida para começar**: a sondagem RTSP caiu de 2 s/1 MB para 0,5 s/500 KB, o andamento do FFmpeg passou a ser lido a cada 0,25 s (era 1 s) e a gravação verifica o progresso a cada 250 ms (era até 1 s). Em A/B no DVR sintético desta máquina, o primeiro andamento do FFmpeg caiu de 3,5–3,7 s para 2,0–2,1 s, e o estado “Gravando” apareceu ~1 s antes (1 canal: 5,65 → 4,60 s; 4 canais: 6,87 → 6,12 s); o restante é o tempo do encoder do DVR sintético.
- **Limpeza sem varrer a biblioteca duas vezes**: depois de apagar, a gravação remove só os arquivos apagados do índice em memória, sem uma segunda varredura completa (com 64.512 arquivos, uma varredura leva ~0,3–0,5 s; apagar 34.608 arquivos leva ~0,87 s). A leitura do índice também ignora arquivo que sumiu no meio da varredura, sem repetir a consulta de tamanho.
- **Disco abaixo do mínimo não relê tudo a cada minuto**: a varredura e a limpeza rodam na hora ao cruzar o limite e depois a cada 5 min, mantendo a conferência barata de espaço livre a cada minuto; a gravação retoma assim que o espaço volta, sem esperar nova varredura.
- **Completar falhas da gravação local a partir do DVR (0.56)**: em **Gravar**, o campo **Completar falhas do DVR (dias)** (0 desliga; limitado pela retenção) e o botão **Completar agora** consultam o DVR (Intelbras/Dahua por IP) e copiam os trechos que faltam na pasta local nos últimos N dias, só nos horários em que a câmera deveria estar gravando (contínua ou agenda) e na mesma qualidade (HD/SD). A cópia é feita sem recodificar e sem normalizar a proporção, em pedaços do tamanho do segmento, para o cabeçalho do vídeo ficar igual ao das gravações locais; o relógio do DVR é corrigido pelo horário informado por ele. Respeita retenção, tamanho máximo e espaço livre mínimo (um trecho que deixaria o disco abaixo do mínimo é descartado), espera a data do computador ser confirmada e o disco estar conectado, roda em segundo plano a cada 30 min (sem consultar o DVR quando a pasta local já cobre o período), adia falhas por 24 h e permite nova tentativa manual. A cópia acontece na velocidade de reprodução (1×), então falhas longas levam o mesmo tempo; o andamento aparece na página Gravar. Validado no FakeDvr com uma falha de 35 s (arquivo de ~1,6 MB, pasta e fim corretos); falta validar em DVR real.
- **Cortes locais aceitam MP4 comum**: o exportador de trechos lê o cabeçalho de MP4 comuns (`moov` antes do `mdat`, como os trechos copiados do DVR) e ignora a caixa `btrt` (taxa de bits) ao comparar formatos; assim dá para exportar um período que mistura gravação normal e falha completada, continuando a recusar resolução ou codec diferentes.
- **FakeDvr**: responde a `global.getCurrentTime` e usa o vídeo principal em `/cam/playback` sem `subtype`, como o DVR, para exercitar o preenchimento de falhas.

### Servidor
- **Configuração carregada ou restaurada é saneada** (listas e câmeras nulas, hashes de senha inválidos, iterações PBKDF2 abusivas, painel/avisos/atualizações): cadastro danificado não derruba o servidor e a restauração recusa hash de administrador inválido antes de trocar o banco.
- **Atualizações**: falha de rede não bloqueia nova tentativa por 24 h; erro inesperado no laço é registrado; procura concorrente responde 409; pedidos de instalação protegidos contra corrida.
- **Cadastro de DVR**: importação ressincroniza a lista mesmo em falha; edição de DVR ausente responde 404.
- **Desligamento**: o `ServerState` é criado pelo DI e descartado com `await`, aguardando `LiveHub`/`LiveImages` (corrige processos FFmpeg órfãos).
- **Nomes de tela e de TV** rejeitam caracteres de controle.
- **Página da TV**: `decodeURIComponent`/JSON malformado não derrubam o script; foto em erro libera o blob; a linha do tempo usa o “hoje” do servidor; proxy reverso confiável opcional com `DVR_NEXT_TRUST_PROXY=1`.
- **Rodízio de telas na TV**: em **Telas**, a administração pode ligar a troca automática de tela a cada 10 s a 5 min. Na página `/tv` sem tela fixa, a TV passa sozinha pelas telas liberadas; abrir `/tv/nome-da-tela` continua fixando uma tela.
- **Avisos por canal**: Telegram e e-mail têm pendentes, recuo e contagem de falhas independentes; um canal quebrado não atrasa o outro nem avisos novos, e o estado parcial sobrevive a reinício.
- **Aviso de disco ficando sem espaço**: o servidor avisa por Telegram/e-mail quando o espaço livre chega a 5 GB do mínimo configurado, antes de a gravação parar, e avisa quando normaliza.
- `GET /api/app/cameras` deixa de gerar backup a cada registro das câmeras do app.
- **Ícone na tela inicial do celular (PWA)**: `/admin` e `/tv` trazem manifest, ícones (180, 192, 512 e maskable) e service worker mínimo para adicionar o servidor à tela inicial; instalação como app em modo standalone depende de HTTPS ou localhost no navegador.
- **Desempenho do servidor**: a linha do tempo e o arquivo de cada trecho usam busca direta pela pasta/horário (sem varrer o dia inteiro nem ler todos os marcadores); `SpansBetween` não varre mais o dia seguinte quando o fim é meia-noite; faixas protegidas ficam em cache por 5 s (invalidado ao proteger); a conversão em imagens mantém o FFmpeg por 3 s depois da última tela (o rodízio da TV não recria o conversor); `MotionLog.Read` e `ServerUpdates.Read` não abrem arquivo/exceção nem criam `JsonSerializerOptions` novo a cada poll. Numa biblioteca sintética de 23.040 arquivos, `/api/admin/linha` caiu de ~26 ms para ~16 ms (~34 → ~19 ms de CPU por pedido), `/api/admin/arquivo` de ~4,8 ms para ~3,6 ms e `/api/admin/protegidos` de ~164 ms (primeira chamada) para ~2,5 ms em cache. O servidor também herda do Media a sondagem RTSP de 0,5 s, o índice de limpeza sem segunda varredura e o controle de varredura com disco baixo.

### Aplicativo
- **Editor de canais**: o diálogo de DVR ganhou a lista de câmeras, com um campo para renomear cada canal; a quantidade de câmeras agora vale como lista local (reduzir de 32 para 16 não é mais desfeito na reconexão, quando o DVR volta a informar todos os canais). O teste de conexão preenche os nomes ainda genéricos com os nomes do DVR sem apagar renomeações locais; num cadastro novo ele ajusta a quantidade ao DVR, mas num cadastro existente preserva a quantidade escolhida. Nomes de canais vindos de Dahua, DVRIP ou servidor passam por limpeza (espaços/controles, fallback `Canal NN` em nome vazio em vez de erro) e nomes de fábrica (`Canal16`, `Câmera 16` etc.) são reconhecidos como genéricos. O servidor continua sincronizando a lista dele, preservando nomes locais.
- **Tema Sparxie**: nova opção em **Ajustes** (e `--theme sparxie`), com base escura e destaque vermelho. A paleta substitui o dicionário escuro e a cor de destaque só enquanto Sparxie está ativo (mesclar o dicionário não sobrepunha as cores do app); Sistema, Claro e Escuro mantêm o verde padrão. Corrigidos o `--theme sparxie` recusado na linha de comando, a seleção do tema e os contrastes do marcador de status e do estado desligado.
- **Sobre**: a página **Ajustes** ganhou a seção **Sobre** com a versão e o crédito “Feito por SD Fortuna de SD Soares, Setor de Tecnologia da Informação”; o mesmo crédito aparece no rodapé das páginas do servidor e na abertura do README.
- **Calendário → Hoje** escolhe a data real de hoje, mesmo exibindo outro mês.
- **Diálogo de equipamento**: erro ao salvar mantém o diálogo aberto com os campos e a senha, e só desconecta os vídeos depois de salvar de fato.
- **Linha do tempo**: só o botão esquerdo seleciona horário e o clique dá foco ao controle (setas/Home/End).
- **Página Gravar** avisa mudanças não salvas ao sair, com botão **Salvar agora**, e mostra o aviso na própria página.
- **Proteger gravações do PC pela página Gravações**: quando a origem é **Neste computador**, o botão **Proteger/Desproteger** grava ou remove a marcação `.keep` dos arquivos do período pesquisado, para a limpeza automática não apagá-los.
- **Avisos de erro** ficam mais tempo na tela e são anunciados por leitor de tela (`LiveSetting`).
- **Cancelamentos**: `DeviceSessionManager` e `PlaybackViewModel` descartam `CancellationTokenSource` ao final de cada ciclo, e `FrameBitmap`/`Nv12Image` liberam bitmaps e imagens nativas antigos ao trocar de fonte, resolução ou encerrar o vídeo.
- **I/O fora da interface**: salvar ajustes, testar conexão, excluir câmera da gravação, salvar telas e lembrar o segundo monitor não bloqueiam mais a janela; ao fechar, as gravações pendentes são aguardadas.
- **Aviso de servidor fora do ar**: quando um equipamento do tipo Servidor DvrNext cai ou volta, o programa mostra o aviso na tela; DVR comum e desconexão manual não disparam.
- **Abertura mais leve**: a janela cria só os tiles do layout em uso (4 no formato padrão) e os demais sob demanda ao trocar de layout; criar os 64 tiles na abertura custava ~1,47 s e os outros 60 nunca apareciam com 4 câmeras.
- **Teste de aceleração sem processos extras**: as opções sem driver forçado são testadas primeiro; se o VAAPI padrão funciona na placa, os testes com `i965`/`iHD` são dispensados (nesta máquina, cada um gerava um FFmpeg e ~0,2–0,3 s). Em placas Intel antigas em que o padrão falha, os drivers forçados continuam sendo tentados.

### Testes e Linux
- **Dependências embutidas nos pacotes Linux**: o servidor agora leva o runtime .NET, o FFmpeg estático (LGPL) e o curl estático (MIT) dentro do `.deb`/`.tar.gz`, ficando dependente só de bibliotecas básicas do sistema (`ca-certificates`, `tzdata`, libc/libstdc++/libssl); o instalador e o atualizador usam os binários embutidos. O `.deb` do aplicativo já levava .NET e FFmpeg e passou a aceitar `libglib2.0-0t64 | libglib2.0-0` e `libssl3t64 | libssl3 | libssl1.1`, funcionando também em Debian 13, Ubuntu 24.04+ e Linux Mint recentes.
- **Instalador Linux do app**: `packaging/app/install.sh` (incluído no pacote publicado) instala por usuário em `~/.local/lib/dvrnext`, cria atalho/menu e ativa `~/.config/autostart/dvrnext.desktop` com o mesmo `Exec` reconhecido por **Iniciar com o sistema**; aceita `--no-autostart`, `--no-start`, `--restart` e `--uninstall`.
- **Pacote `.deb` do servidor**: `scripts/build-server-deb.sh` gera o `.deb` com `/opt/dvrnext-server`, units systemd, atualizador e `/etc/default/dvrnext-server`; o `postinst` cria o usuário `dvrnext`, habilita e inicia o serviço (`WantedBy=multi-user.target`), para subir sozinho no boot. O binário publicado foi iniciado em teste real e o unit passou em `systemd-analyze verify`.
- **FakeFfmpeg** responde a `-hwaccels` sem gerar log falso nem ficar preso, estabilizando os testes no Linux (eram 13 falhas em 338).
- Testes novos de robustez em `CoreHardeningTests`, `MediaHardeningTests`, `AppHardeningTests`, `AppMemoryTests`, `AppProtectionTests`, `ServerHardeningTests` e `ServerTvRotationTests`.
- **CI automático desligado a pedido**: o workflow em `.github/workflows/ci.yml` só roda manualmente (`workflow_dispatch`), para não gastar minutos do GitHub Actions.
- Testes novos de limpeza (índice atualizado pelos arquivos apagados), de disco abaixo do mínimo (não relê a biblioteca a cada minuto) e de completar falhas (planejamento, execução em segundo plano, limites de disco/tamanho, retentativa, página Gravar, economia de conexão quando não há falhas, corte misturando MP4 comum e a compatibilidade do cabeçalho de vídeo). Medições de desempenho e gravação registradas na seção 6 do `TODO.md`.
- Validado no Linux x64 (SDK 11.0.101, `DOTNET_ROLL_FORWARD=Major`): build com 0 avisos e **440 testes passando** em 2026-12-30.

## 0.55.0 — 2026-12-26

### Correção importante
- **Restaurar a cópia do servidor não apaga mais gravações sem perguntar.** Os limites guardados na cópia, como "manter por 15 dias", valiam na hora e podiam apagar vídeos antigos. Agora a página diz quantos arquivos seriam perdidos, e dá para restaurar o resto e manter os limites do servidor.
- **Instalação nova numa pasta que já tem gravações**: nada mais é apagado por ser antigo antes de alguém escolher os limites. Vale para o servidor e para o programa. A falta de espaço continua apagando as mais antigas.
- **Limites de gravação que demoravam a valer**: mudar os dias ou o espaço no exato momento em que o disco era conferido podia levar alguns minutos para fazer efeito. Agora vale logo em seguida, no servidor e no programa.

### Avisos do servidor
- **A fila e os últimos avisos sobrevivem a um reinício.** O que não tinha sido enviado sai quando o servidor volta; só a foto se perde.
- **Do aviso para a gravação**: se a câmera estiver gravando, o aviso de movimento leva um link que abre o vídeo daquele horário. **Ver gravação**, em Últimos avisos, faz o mesmo.

### Movimento na linha do tempo
- Os horários com movimento aparecem na linha do tempo da página, com os botões **Movimento anterior** e **Próximo movimento**, e também no programa, nas gravações do servidor.
- Dá para marcar o dia todo, mesmo fora do horário dos avisos ou sem Telegram e e-mail.

### Acesso
- **Continuar conectado neste aparelho**: o celular não pede mais a senha a cada 12 horas nem quando o servidor reinicia. Vale até ficar 30 dias sem usar.
- **Desconectar os outros aparelhos**, em Acesso, para quando um celular se perder.

## 0.54.0 — 2026-12-26

### Gravações
- **O que este computador gravou agora toca na página Gravações.** Escolha **Neste computador** em "Onde foi gravado", com a mesma linha do tempo, velocidades, foto e **Salvar vídeo…**. Vale para qualquer marca de DVR, até com o DVR desligado.
- **As gravações do servidor DvrNext também abrem no programa**, com as permissões da conta usada. O servidor precisa ser 0.54 ou mais novo.

### Avisos do servidor
- **Movimento com foto**: em **Avisos > Movimento**, escolha as câmeras, o horário, a sensibilidade e o intervalo entre avisos. O próprio servidor percebe o movimento, com qualquer DVR. Ele ignora o relógio na imagem, o que se mexe sem parar e a troca de luz da cena inteira.
- No Telegram a foto chega com o texto; no e-mail, como anexo. **Enviar teste** também manda uma foto.

### Cópia do cadastro
- **Cópia do servidor num arquivo**, em **Saúde**: DVRs, telas, TVs, contas, avisos e senhas, protegidos por senha, para guardar fora do computador. Restaurar noutro servidor mantém os números dos DVRs, que ligam o cadastro às gravações.
- No programa, **Câmeras > Mais opções… > Salvar cópia ou levar ao servidor** guarda o cadastro, inclusive servidores, e **Importar** traz a cópia de volta sem repetir o que já existe.

### Página da TV
- A câmera que passou para imagens **tenta voltar ao vídeo sozinha**, sem apagar a imagem durante a tentativa. A TV lembra quais câmeras não abrem em vídeo e não falha de novo a cada vez que liga.
- A tela não deve mais entrar em descanso quando todas as câmeras estão em imagens.

### Correção
- **Câmera sem HD num computador lento**: depois de uma falha do HD, o programa agora sempre abre o SD antes de tentar o HD de novo.

## 0.53.0 — 2026-12-26

### Página da TV
- **TV que não abre todos os vídeos de uma vez**: muitas TVs só conseguem abrir dois ou três. A câmera que falhar duas vezes passa sozinha para imagens em sequência, de até 10 por segundo, e as outras continuam em vídeo. O mesmo vale para TV sem H.265 ou sem suporte a vídeo ao vivo.
- Uma tela pode usar sempre imagens: **Telas > Enviar imagens no lugar do vídeo**. Várias TVs na mesma câmera dividem uma conversão só.

### Página do servidor
- **Saúde personalizável**: escolha entre 25 números e 5 quadros (gravado por dia, espaço por câmera, situação das câmeras, vídeos ao vivo e últimos avisos), a ordem deles e o que aparece na barra de baixo.
- Nome do painel, tema claro ou escuro, cinco cores e a página que abre primeiro. Vale para todos que entram no servidor.
- Números novos: processador, vídeo enviado pela rede, telas abertas, câmeras em imagens, gravação mais antiga e avisos das últimas 24 horas, entre outros.

### Primeiro acesso ao servidor
- Basta criar a senha: não há mais código nem tamanho mínimo. Crie a senha logo depois de instalar, porque quem abrir a página primeiro é quem a cria.

### Atualizações
- **O programa procura versões novas uma vez por dia** na página oficial do GitHub, baixa, confere o SHA-256 e avisa. Em Ajustes dá para escolher entre avisar, instalar sozinho de madrugada (entre 3h e 5h) ou não procurar.
- Se a versão nova fechar com erro ao abrir, a anterior volta sozinha, com o cadastro que tinha antes.
- **O servidor também se atualiza**, por um serviço separado do sistema, com a mesma volta automática. Quem está na 0.52 ou anterior precisa instalar a 0.53 à mão uma vez.
- O pacote .deb e pastas sem permissão de escrita só avisam e abrem a página.

## 0.52.0 — 2026-12-26

**Atenção:** o cadastro muda de formato e não abre mais na 0.51 ou anterior. Antes da mudança, o programa guarda uma cópia no formato antigo na pasta `copias`, ao lado do cadastro.

### Gravações protegidas
- **Data errada não apaga mais gravações.** Se a data do computador pular mais de 3 dias ou voltar mais de 1, nenhuma gravação é apagada por ser antiga até alguém clicar em "A data está certa" ou a data voltar ao normal. A falta de espaço continua apagando as mais antigas. Quem deixa o computador desligado por mais de 3 dias também verá a pergunta.
- **HD desconectado no Linux**: a gravação para e avisa, em vez de encher o disco do sistema. Ela volta sozinha com o HD, ou a pessoa aceita gravar ali mesmo.
- **Aviso no canto da tela** quando a gravação falha com o DvrNext minimizado ou na bandeja. Fica até alguém fechar e não atrapalha o que está sendo digitado.
- A compactação e a leitura de MP4 aguentam arquivos cortados, e o corte de trechos pula arquivos sem descrição de vídeo.

### Cadastro protegido
- **Cópia diária** do cadastro, com as 7 últimas guardadas, refeita quando um equipamento é incluído, alterado ou excluído.
- **Cadastro com defeito** não parece mais uma lista vazia: o programa explica e oferece restaurar a cópia ou começar do zero. O arquivo com defeito nunca é apagado.
- O número de um equipamento excluído não é mais reaproveitado por outro.

### Reprodução e câmeras
- **O relógio segue a imagem na tela.** O FFmpeg podia repetir quadros e adiantar o relógio; agora cada quadro sai uma vez. A leitura do horário também ficou mais leve.
- Editar ou excluir um DVR encerra a reprodução, a busca e a exportação dele.
- A foto é a imagem que está na tela. "Ampliar" não prende mais numa posição vazia, e câmeras não ficam paradas em "Testando".
- A porta sugerida acompanha a troca de fabricante.

### Servidor
- As mesmas proteções de data e disco, com botões em Saúde e aviso no celular. Um cadastro com defeito volta sozinho da cópia mais nova, e o servidor avisa.
- Pareamento de TV com limite por endereço, sem que pedidos antigos impeçam uma TV nova. Câmeras inválidas são recusadas.
- Quando o servidor recusa por excesso de pedidos, o programa espera em vez de insistir.

### Testes
- 304 testes passando no Windows.
- Não verificado: Linux (incluindo desmontar um HD de verdade), Proxmox, i5-3320M, escala de tela em 125% ou 150% e DVR real.

## 0.51.0 — 2026-12-25

### Leitura
- **Contraste**: o relógio das gravações, o dia escolhido no calendário, o ícone da página atual e os números das posições vazias estavam claros demais. No tema escuro, o texto secundário também ficou mais claro.
- **Símbolo junto da cor**: visto para funcionando, X para falha, três pontos para testando ou conectando e anel vazio para desconectado ou não testado. Vale para a lista de câmeras e para a gravação neste computador.
- Passar o mouse na linha do tempo também diz se o trecho é movimento ou alarme.

### Textos
- "Dispositivo" virou "equipamento" em toda a interface, com singular e plural certos. O registro e os nomes de arquivo não mudaram.
- A página Câmeras diz só que os cadastros ficam neste computador, com as senhas protegidas. SQLite e DPAPI foram para Ajustes, em Avançado (T.I.).
- Saiu o aviso "Cadastro local pronto.", que não dizia nada.

### Atalhos
- **Ctrl+1 a 5 seguem a ordem do menu**. Gravar tinha ficado de fora: agora é Ctrl+3, Câmeras passou a Ctrl+4 e Ajustes a Ctrl+5. O teclado numérico também vale, e AltGr não troca mais de página.
- **F1 mostra a lista de atalhos**, que também abre em Ajustes. As dicas do menu mostram o atalho de cada página.

### Testes
- 274 testes passando no Windows; os novos medem o contraste das cores nos dois temas.
- Não verificado: Linux, escala de tela em 125% ou 150%, leitor de tela e DVR real.

## 0.50.0 — 2026-12-25

### Gravações
- **Horas certas na linha do tempo**: as marcas seguem o período buscado. Antes, uma busca das 8h às 10h continuava dividida em 24 partes.
- Passar o mouse na linha do tempo mostra a hora e avisa quando não há gravação ali. Há legenda das cores: normal, movimento e alarme.
- Botões **−10 s** e **+10 s**. Cliques seguidos somam e abrem uma conexão só; num intervalo sem vídeo, o pulo vai para o trecho gravado mais próximo.
- Durante o pulo a imagem anterior continua na tela, e a foto espera o vídeo novo chegar, para nunca sair com o horário errado. Pular em pausa mostra a imagem do novo ponto.

### Lista de câmeras
- **Pelo teclado**: Tab entra na lista, as setas andam, Enter abre, e esquerda/direita fecham e abrem o equipamento. O lugar é mantido quando a lista é atualizada.
- **Botão direito**: abrir, ver gravações, conectar de novo e editar o cadastro.

### Avisos e janelas
- **Erros de conexão em linguagem simples**, dizendo o que conferir, com o botão "Editar cadastro". O motivo técnico fica na barra do T.I. e no registro.
- **Ajustes**: avisa que há mudanças não salvas, com "Desfazer", e ao sair da página oferece "Salvar agora". "Mostrar o nome da câmera" também só muda ao salvar.
- **Foto salva**: o aviso tem o botão "Abrir pasta". Os avisos têm fundo cheio, e os de erro ficam vermelhos; a cor de erro não aparecia.
- **Excluir equipamento**: botão vermelho, texto que explica o que acontece com as gravações, e o Cancelar já selecionado. Com uma janela aberta, o teclado não alcança mais o que está atrás.

### Testes
- 269 testes passando no Windows. Teclas e cliques conferidos na janela real, com DVR simulado.
- Não verificado: Linux, escala de tela em 125% ou 150%, leitor de tela e DVR real.

## 0.49.0 — 2026-12-25

### Espaçamento da interface
- **Uma medida só**: os espaços das telas são 4, 8, 12, 16 ou 24, e campos, botões e listas têm 36 de altura. As poucas exceções têm nome em `App.axaml`.
- **Listas**: o texto ficava 2 px acima do texto dos botões ao lado; agora fica no centro.
- **Barra de rolagem**: fica na margem, sem encostar nas bolinhas de situação nem nos cartões.
- **Calendário**: abre junto do botão da data, sem cobrir o menu nem os horários, e fecha ao clicar fora.
- **Gravações**: a lista de câmeras usa a altura que sobra; antes mostrava só 4.
- **Ajustes**: cada explicação fica junto da própria opção. O Salvar acompanha o conteúdo, também em Gravar, e as páginas têm largura máxima de 1080.
- **Janela estreita**: a barra técnica reserva o lugar das duas linhas, e o vídeo não encolhe ao abrir a câmera. Foto, Gravações e Fechar ficam só com o ícone, para o nome e a dica caberem.
- **Janela baixa**: a altura mínima passa de 660 para 560. O cadastro de DVR rola quando falta altura, com os botões sempre à vista.
- Textos: "1 equipamento" no singular, e a janela de salvar gravação se chama "Salvar vídeo", como o botão que a abre.

### Página do servidor
- No celular, todas as abas ficam à vista. A tela de senha não tem mais rolagem à toa, e o campo de arquivo tem a altura dos outros.

### Testes
- 260 testes passando no Windows; os 2 novos recusam medida fora da escala no app e na página do servidor.
- Não verificado: Linux, escala de tela em 125% ou 150%, segundo monitor e DVR real.

## 0.48.0 — 2026-12-25

### Muitas câmeras
- **As câmeras não caem mais juntas ao abrir**: com 16 câmeras, faltavam threads para repassar o vídeo ao FFmpeg, que desistia depois de 8 segundos. O app e o servidor agora reservam as threads na partida.
- **Câmera na tela não é aberta de novo só para o teste**: ao conectar, a imagem ao vivo já prova que ela funciona. Só as câmeras fora da tela, ou sem imagem, passam pelo teste separado.
- **Modo leve**: o mosaico é redesenhado a cada 80 ms, e não a cada 40 ms. A câmera ampliada ou com zoom não muda.
- **Sem o `ffprobe`, as câmeras continuam funcionando**: ele só é usado para salvar vídeo. Antes, sem ele nenhuma câmera abria.

### Medição
- 16 câmeras simuladas em 704×480, com o app limitado a 4 núcleos deste PC, 4 aberturas por versão e 20 a 24 segundos de espera: na 0.47, no máximo 6 câmeras tinham imagem; na 0.48, as 16 abriram em até 3,1 segundos, sem falhas. As conexões de vídeo caíram de 20–24 para 16.
- Modo leve com as mesmas 16 câmeras, sem a placa: a parte de desenho da janela caiu de 11–15% para 2–5% de um núcleo (3 e 4 medições). O computador estava em uso, então o valor é aproximado.

### Testes
- 258 testes passando no Windows. Não verificado: Linux, i5-3320M, DVR real e o servidor com muitas câmeras.

## 0.47.0 — 2026-12-24

### Mais leve em PC antigo
- **Vídeo em formato compacto (NV12)**: quando a placa desenha a interface, cada imagem ocupa 62% menos ao passar do FFmpeg para o app, e a placa converte as cores. Vale ao vivo e em Gravações. Antes de usar, o app desenha um padrão conhecido na placa e confere as cores; se errar, ou se o desenho for pelo processador, continua no formato anterior (BGRA). `DVRNEXT_NV12=0` desliga.
- **Modo leve sem aceleração**: quando o processador decodifica o vídeo, o app pula o filtro de suavização do H.264. A imagem pequena fica um pouco menos lisa. A câmera ampliada não muda.

### Abertura das câmeras
- O FFmpeg não espera mais para medir a taxa de quadros antes de mostrar a imagem.
- Os testes da placa de vídeo rodam ao mesmo tempo e começam assim que o cadastro é lido.
- O que resta de espera é, em boa parte, o próximo quadro completo da câmera (a cada 2 segundos no simulador).

### Pacote Linux
- O app vem **pré-compilado (ReadyToRun)**, para abrir mais rápido. O programa, sem o FFmpeg, passa de 108 para 132 MB no disco.
- O pacote Linux gerado no Windows não leva mais o FFmpeg do Windows, que ocupava 162 MB sem servir para nada.

### Medição
- Pré-compilação, medida com o pacote equivalente do Windows: a janela aparece em 1,1 s, contra 2,0 s (mediana de 7 aberturas), com 36% menos processador na partida. No Linux ainda não foi medida.
- 4 câmeras simuladas em 1080p, qualidade HD, app e FFmpeg somados, médias em % de um núcleo: 68 na 0.46 e 55 na 0.47 (3 medições cada). Reduzindo na placa NVIDIA: 41 (1 medição).
- Sem o filtro de suavização, decodificar o vídeo de amostra em 1080p custou de 29% a 37% menos. No app, em modo leve e sem placa: 45 na 0.46 e 38 na 0.47, com 2 medições cada e muita variação.
- Primeira imagem em 1080p só com o FFmpeg, média de 8 aberturas: de 4,0 para 1,5 s no processador e de 3,3 para 1,9 s com a placa. No app com a placa, da conexão até a imagem, o ganho foi menor: de 4,1 para 3,9 s, sem contar a primeira rodada.

### Testes
- 255 testes passando no Windows, com as cores do formato novo comparadas às do FFmpeg. Não verificado: Mesa, VAAPI ou `i965`, i5-3320M, DVR real e Linux.

## 0.46.0 — 2026-12-24

### Mais leve em PC antigo
- **Repasse do vídeo**: o trecho do app que mede a taxa agora envia ao FFmpeg tudo o que chegou de uma vez, e não pacote por pacote. Com 16 câmeras de 4 Mbps simuladas, caiu de 46–72% para menos de 10% de um núcleo.
- **Reduzir a imagem na placa (VAAPI e NVIDIA)**: em HD, o quadro é reduzido na própria placa, e só a imagem pequena volta para a memória. Antes de usar, o app reduz uma imagem conhecida e confere o resultado; se a placa ou o driver falhar, continua do jeito anterior.
- **Modo leve**: com VAAPI ou D3D11VA, os quadros a mais são descartados antes de sair da placa.
- **Vídeo secundário na placa ou no processador**: na primeira vez, 45 segundos depois de abrir, o app compara os dois e passa a usar o mais leve. Guarda o resultado e mede de novo se a placa ou o FFmpeg mudar. Não vale para H.265 nem quando `DVRNEXT_HWACCEL` força um método.
- A redução no processador usa um cálculo mais barato (média de área), sem serrilhar as letras.
- A barra de T.I. e **Ajustes → Avançado** mostram quem desenha a interface: placa ou processador. No Linux, se for o processador, o texto diz qual pacote do Mesa conferir.

### Medição
- 4 câmeras simuladas em 1080p, qualidade HD, app e FFmpeg somados, médias em % de um núcleo: 76 na 0.45 e 62 na 0.46 (2 medições cada). No modo leve, 48 e 36 (4 medições cada). Reduzindo na placa NVIDIA: 39 (1 medição).

### Testes
- 245 testes passando no Windows. A redução na placa foi conferida com vídeo simulado e placa NVIDIA. Não verificado: VAAPI com Mesa ou `i965`, i5-3320M, DVR real e Linux.

## 0.45.0 — 2026-12-24

### Menos uso do processador
- **Vídeo que ninguém vê para**: 30 segundos em outra página, ou com uma câmera ampliada, encerram os vídeos que não aparecem. Eles voltam sozinhos quando reaparecem. Com a segunda tela aberta nada para, e a gravação no PC não muda.
- **Imagem no tamanho do quadradinho**: em HD, cada câmera é gerada no tamanho em que aparece (mínimo de 360 linhas), e não sempre em 720p. Ao ampliar ou dar zoom, o app abre a imagem maior e só troca quando ela está pronta. A foto de uma câmera pequena sai no tamanho gerado; para mais detalhe, amplie antes.
- **Modo leve** (Ajustes → Avançado): automático, sempre ligado ou desligado. No automático, com o processador acima de 88% por 20 segundos, as câmeras pequenas passam a 12 quadros por segundo e imagem menor; se continuar, 6 quadros e vídeo secundário. Volta ao normal depois de 5 minutos de folga, ou mais se a sobrecarga se repetir. A câmera ampliada não muda.
- **Aviso de H.265**: quando a placa de vídeo não acelera esse formato, o app avisa uma vez e mostra na câmera o que fazer.

### Medição
- 4 câmeras simuladas em 1080p, qualidade HD, com GPU, duas medições de 10 segundos por versão, app e FFmpeg somados: 102–114% de um núcleo na 0.44 e 54–58% na 0.45; 50% com o modo leve. Em Gravações, depois de os vídeos pararem: 2% (na 0.44 eles continuavam, com 82%).
- Neste teste, as câmeras paradas levaram cerca de 4 segundos para voltar com imagem.

### Testes
- 240 testes passando no Windows. O modo leve automático foi testado com cargas simuladas e o aviso de H.265 com um FFmpeg de mentira. Não verificado: DVR real, câmera H.265 real, i5-3320M e Linux.

## 0.44.0 — 2026-12-24

### Segunda tela
- O app percebe quando há outro monitor e mostra o botão **Segunda tela**. Com ele, as câmeras ficam em tela cheia no outro monitor e a janela principal fica livre para gravações e ajustes. Se o monitor for ligado com o app aberto, aparece um aviso.
- A segunda tela mostra as mesmas câmeras, com os mesmos quadros: não abre outro vídeo nem outra conexão no DVR. Ampliar ou dar zoom na janela principal não muda a segunda tela; o rodízio e as telas salvas valem para as duas.
- Se o monitor for desligado, ela fecha; ao voltar, reabre sozinha. Também é lembrada ao reabrir o app. Dois cliques ou Esc nela fecham.
- Com ela aberta, minimizar a janela principal não para os vídeos, e o Windows não apaga a tela enquanto houver câmera aberta.

### Corrigido
- Os botões da barra de cima eram cortados na largura mínima da janela; agora a barra encolhe.

### Testes
- 226 testes passando no Windows. A segunda tela foi conferida com vídeo simulado em uma janela comum, porque este computador tem um monitor só. Não verificado: tela cheia num segundo monitor de verdade, escalas diferentes entre monitores e Linux.

## 0.43.0 — 2026-12-24

### Telas salvas e rodízio
- Botão **Telas** na barra de cima: dê um nome ao que está na tela (“Caixas”, “Entrada”) e abra de novo com um clique. Guarda formato, câmeras e qualidade; até 30 telas.
- **Rodízio**: troca as câmeras sozinho a cada 10, 15, 30, 60 ou 120 segundos, passando por todas as câmeras ou pelas telas salvas. Funciona em tela cheia e volta ligado ao reabrir o app, quando ele lembra as câmeras abertas.
- O rodízio espera com câmera ampliada, com zoom, com uma janela aberta por cima ou com o app minimizado. Câmera que passa duas vezes sem imagem fica de fora por 5 minutos. Abrir uma câmera na lista encerra o rodízio; parar pelo botão devolve a tela de antes.

### Zoom digital
- Roda do mouse aproxima até 8×, ao vivo e nas gravações. Arrastar move a imagem; dois cliques ou Esc voltam ao normal. Só recorta o quadro já aberto, sem outro vídeo. A foto continua saindo inteira.

### Corrigido
- O ponto da câmera na lista fica verde assim que a imagem chega, mesmo que o último teste tenha falhado.
- Ao adicionar um DVR, o cadastro pede só o endereço. O serial (nuvem), que não conecta, aparece apenas em cadastro importado que já tem um.

### Testes
- 225 testes passando no Windows. Rodízio e zoom conferidos na janela do app, com 6 câmeras simuladas. Não verificado: DVR real, PC antigo e Linux.

## 0.42.0 — 2026-12-24

### Profundidade Fluent no app
- Fundo **Mica** do Windows 11. No Windows 10, no Linux ou com “Efeitos de transparência” desligado, o app usa uma cor lisa parecida, sem degradê, que mostrava faixas na tela.
- O conteúdo fica numa bandeja arredondada sobre o fundo; cartões, listas e diálogos formam as camadas de cima. Em tela cheia, o fundo é preto e liso.
- Ícones novos de dois tons, com cantos arredondados. A tela aberta tem uma marca verde no menu.

### Página do servidor e TV com o mesmo visual
- Menu lateral com ícones, bandeja, cartões, tema claro e escuro. No celular, o menu vira uma faixa no alto.
- Barra de status do T.I. no rodapé: gravando, DVRs na rede, vídeos ao vivo, processos, memória, disco usado e tempo ligado. Quem só assiste não a vê.
- TV: telas de escolha e de autorização novas, ponto verde na câmera com imagem e aviso simples em destaque, com o motivo técnico pequeno embaixo.
- Sem desfoque ao vivo nas páginas, para não pesar em TV e computador antigos.

### Testes
- 213 testes passando no Windows; app, página e TV conferidos com DVR simulado. Uso de processador igual ao da 0.41 com 4 vídeos. Não verificado: Mica nativo (este Windows está com a transparência desligada), TV de verdade, DVR real e Linux.

## 0.41.0 — 2026-12-24

### Interface mais simples, com cara de estúdio
- Menu lateral sempre com nome embaixo do ícone: **Ao vivo**, **Gravações**, **Gravar**, **Câmeras** e **Ajustes**. Cores mais neutras e vídeo sobre preto.
- Sem câmera aberta, um cartão no centro diz o que fazer, com um botão só: abrir as câmeras, tentar de novo ou adicionar o primeiro DVR.
- Quantidade de câmeras na tela em botões diretos: **1, 4, 9, 16** e **Outros…**. Qualidade com nomes comuns: Economia, Boa, Máxima e Automática.
- As ações da câmera escolhida ficam logo abaixo do vídeo: Ampliar, Foto, Gravações, Fechar e Fechar todas. A câmera escolhida agora tem borda verde; antes, a borda não aparecia.
- No vídeo ficam só o nome e um aviso em linguagem simples, como “Sem imagem. Tentando de novo sozinho”.
- Gravar e Ajustes guardam o que é técnico em **Avançado (T.I.)**.

### Barra de status para o T.I.
- Rodapé da tela Ao vivo com os dados da câmera escolhida: posição, DVR, canal, transporte, codec, resolução, perfil, decodificação, fps, taxa, quadros, tempo no ar e quedas. Sem imagem, mostra o motivo técnico completo.
- Embaixo, o total: câmeras ao vivo, fps e taxa somados, conexões, quantas usam GPU ou CPU, resultado do teste das câmeras, gravação e versão.
- Os números de fps e taxa saíram de cima dos vídeos.

### Correção
- O teste automático das câmeras espera até 12 s, e não 8 s. Com o computador ocupado, câmera boa era dada como sem vídeo e não entrava na tela.

### Testes
- 213 testes passando no Windows; telas conferidas nos temas claro e escuro e na janela mínima, com DVR simulado. Não verificado: DVR real, Linux e telas com escala de 125% ou 150%.

## 0.40.0 — 2026-12-24

### Contas para quem só assiste (servidor)
- Em **Acesso > Pessoas**, crie um usuário e escolha as câmeras dele, ou todas. Ele entra na mesma página, vê só essas câmeras e não muda nada no servidor.
- **Pode assistir e baixar gravações** é opcional e vale só para as câmeras liberadas. Proteger e tirar proteção continuam com o administrador.
- Ao vivo, tocar numa câmera a abre inteira em HD; tocar de novo volta.
- Mudança de permissão vale na hora. Senha nova ou exclusão encerra os acessos abertos dessa pessoa, e o vídeo para em alguns segundos.
- A tela de entrada agora pede o usuário. O administrador é **admin**, com a senha que já existia.
- As tentativas de senha passam a ser contadas por conta: quem tem uma conta não consegue usá-la para continuar tentando a senha do administrador.

### App do Windows assistindo pelo servidor
- Novo tipo **Servidor DvrNext** em Novo dispositivo: endereço, porta, usuário e senha. As câmeras liberadas aparecem sozinhas e acompanham o que o servidor permitir.
- O DVR não recebe conexões novas: app, TV e navegador dividem a mesma, por câmera e qualidade.
- Câmeras vindas do servidor não aparecem na gravação local nem na exportação do cadastro. As gravações do servidor são vistas na página dele.

### Testes
- 213 testes passando no Windows. Com DVR simulado, FFmpeg real, navegador e app abertos nas mesmas duas câmeras, o DVR ficou com 2 conexões. Não verificado: DVR real, dois computadores em rede real, celular e Linux/Proxmox.

## 0.39.0 — 2026-12-24

### Compactação das gravações antigas (servidor e app)
- **Compactar depois de (dias)**, em Gravação: passado o prazo, fica o vídeo completo onde houve movimento e só fotos, uma por quadro completo (em geral a cada 1 ou 2 segundos), onde a cena estava parada. Vem desligado e pede confirmação, porque não tem volta.
- Pensado para PC antigo: não recodifica nada. Os horários e a duração não mudam, e a reprodução e o corte continuam funcionando.
- Usa o movimento que o **DVR** marcou nas gravações dele. Só vale se o relógio do DVR estiver a até 30 segundos do relógio do PC e se o DVR tiver gravado também os momentos parados; o que ele não gravou fica inteiro.
- Se o DVR não informar, procura movimento no próprio arquivo, em prioridade baixa e com pausas. Pode ser desligado. Sem nenhuma das duas informações, a gravação fica inteira.
- Nunca mexe nas protegidas. O original só é trocado depois que o arquivo novo foi comparado com ele.
- **Saúde** mostra a economia, e **Assistir** avisa quando o horário está compactado.

### Testes
- 210 testes passando no Windows. Com vídeo H.264 sintético e o FFmpeg real: compactação, duração, reprodução no navegador e corte atravessando trechos compactados. Não verificado: movimento informado por DVR real, detecção com câmera real, PC antigo e Linux/Proxmox.

## 0.38.0 — 2026-12-24

### Gravações no navegador (servidor)
- Nova aba **Assistir**, com **linha do tempo** do dia: mostra o que foi gravado, o que está protegido e onde faltou gravação. Toque para ir ao horário, arraste para mover e use a roda do mouse ou **Mostrar** para aproximar.
- A reprodução passa sozinha de um arquivo para o outro, pula as falhas e acompanha a gravação em andamento. Velocidade de 0,5× a 16×.
- Gravação que começou na véspera aparece também no dia seguinte.
- **Baixar trecho**: marque começo e fim e receba um MP4 só, mesmo que passe por vários arquivos ou pela meia-noite. Não recodifica, então pode começar um ou dois segundos antes. Limite de 2 horas por trecho.
- Se a câmera mudou de resolução no meio do trecho, a página diz em que horário cortar.

### Proteção contra a limpeza
- **Proteger da limpeza**: a limpeza automática não apaga as gravações marcadas. Elas não contam no limite de tamanho, mas ocupam o disco até a proteção ser retirada.
- A proteção fica num arquivo `.keep` ao lado do vídeo, então vale mesmo se o cadastro se perder. O app do Windows também a respeita.
- **Saúde** mostra quanto as protegidas ocupam, e o aviso de disco cheio também.

### Testes
- 204 testes passando no Windows. Com gravações sintéticas e o FFmpeg real: corte na virada da noite, arquivo interrompido, falha de 8 horas e mudança de resolução. Não verificado: gravação de DVR real, H.265, Linux/Proxmox e celular real.

## 0.37.0 — 2026-12-24

### Avisos no celular (servidor)
- Avisos por **Telegram** e **e-mail**: DVR sem resposta, câmera que parou de gravar, disco sem espaço, e a volta de cada um. Ao ligar, o servidor conta se ficou desligado.
- Só avisa depois que o problema dura o tempo escolhido, uma vez por problema. Com o DVR fora do ar, manda um aviso, e não um por câmera.
- Sem internet, guarda e tenta de novo por até 24 horas. A página mostra os últimos avisos e tem um botão de teste.
- A lista de DVRs mostra se cada um responde na rede. A checagem não faz login.

### Servidor
- **Uma conexão para gravar e assistir**: a TV usa o vídeo da gravação quando a câmera já grava na mesma qualidade.
- Troca de senha pela página, que encerra os outros acessos de administrador.
- Dias da semana na agenda de gravação.
- Ordem das câmeras na tela, arrastando ou com setas.
- Importa os DVRs do programa do Windows.

### App
- **Exportar para o servidor**, em Dispositivos: gera um arquivo com os DVRs e as senhas, cifrado com uma senha escolhida na hora.
- Corrigido: fechar o app ou reiniciar uma câmera no momento exato em que o DVR mudava de estado podia deixar um vídeo aberto sem dono até o app sair. Era a causa da falha intermitente num teste.

### Testes
- 199 testes passando no Windows. No navegador, com vídeo sintético e um Telegram simulado: vídeo dividido com a gravação, queda e volta do DVR com aviso, agenda e ordem das câmeras. Não verificado: Telegram e e-mail reais, Linux/Proxmox, TV e DVR reais.

## 0.36.0 — 2026-12-24

### DvrNext Server
- Novo programa sem janela para Linux, feito para um contêiner ou VM no Proxmox. Conecta aos DVRs, grava e mostra as câmeras pelo navegador. Instalação em [docs/servidor-proxmox.md](docs/servidor-proxmox.md).
- **Página para TV**: um endereço por tela, como `/tv/loja`, em tela cheia. Volta sozinha se o DVR, a rede ou o servidor cair, e recebe as mudanças feitas na administração.
- **Uma conexão por câmera**, dividida entre todas as TVs, sem recodificar. É encerrada quando ninguém assiste. A gravação usa uma conexão própria.
- **Administração**: DVRs, telas, TVs autorizadas, gravação (com lista para assistir e baixar) e saúde do servidor.
- **Acesso**: senha criada com um código que só aparece no registro do servidor. Cada TV é autorizada por um código de 6 números e pode ser removida. Uma TV só abre câmeras que estão em alguma tela.
- Senha recusada pelo DVR gera uma única tentativa para todas as câmeras dele, e não uma por câmera.
- `scripts/publish-server.sh` gera o pacote, inclusive a partir do Windows.

### Testes
- 194 testes passando no Windows. No navegador, com vídeo sintético: quatro câmeras em duas telas, pareamento, queda do DVR, reinício do servidor e remoção de uma TV. Não verificado: instalação no Linux/Proxmox, TV real, DVR real e câmera H.265.

## 0.35.0 — 2026-12-24

### Gravação local no PC
- Nova página **Gravação**: cada câmera pode gravar de forma contínua ou por agenda (inclusive passando da meia-noite), em HD ou SD. O menu do vídeo inicia uma gravação manual.
- Grava direto do DVR, sem recodificar, sem áudio e sem depender do vídeo aberto na tela. Cada câmera abre uma conexão extra com o DVR.
- Arquivos MP4 de cerca de 5 minutos, legíveis mesmo se o app ou o FFmpeg for encerrado à força.
- Limpeza automática por dias, tamanho total e espaço livre mínimo, sempre dos mais antigos. Só apaga arquivos no formato do DvrNext em pastas identificadas por ele. Limites que apagariam vídeo na hora pedem um segundo clique.
- Reconecta sozinho em caso de queda ou vídeo parado. Senha recusada só é tentada de novo após 30 minutos ou ao editar o cadastro.
- Avisos de câmera sem gravar, disco quase cheio e pasta inacessível, e indicador "REC" na Visualização.
- No Windows, fechar a janela mantém a gravação na bandeja. O PC fica acordado enquanto grava.

### Aceleração de vídeo
- Windows: DXVA2 como segunda opção, para placas antigas sem D3D11VA.
- Linux: VAAPI testado em cada placa, com os drivers `i965` e `iHD` das Intel. Opções mostra o que foi detectado e qual pacote instalar. O `.deb` recomenda os drivers VAAPI.
- Substream marcado como Baseline agora pode usar a GPU.
- O vídeo só mostra "GPU" quando o quadro saiu da placa. Antes, o FFmpeg podia passar para a CPU sem o app perceber.
- Senha recusada, queda de rede e canal inexistente não geram mais uma segunda tentativa pela CPU, o que dobrava os logins no DVR.

### Testes
- 186 testes passando no Windows. No app real, com vídeo sintético: queda do DVR, troca de arquivo, app encerrado à força, bandeja, D3D11VA e DXVA2. Não verificado: Linux, GPUs antigas, DVR real e gravação por vários dias.

## 0.34.0 — 2026-12-24

Estabilidade e consumo para um PC ligado 24 horas por dia.

### Novidades
- **A câmera sempre volta sozinha**: "não encontrado", formato não suportado e falhas gerais entram em tentativa lenta (1, 2, 4 e depois 5 minutos, sem fim) em vez de parar o tile. Só param o tile a recusa de senha, a remoção do cadastro e a ação do usuário. A contagem de falhas zera após 60 s com imagem, e cada espera ganha até 20% de variação aleatória.
- **Volta ao HD**: depois de cair para SD, uma nova conexão tenta de novo a qualidade pedida, no máximo a cada 10 minutos.
- **Imagem congelada**: sem quadro novo por 15 s, ou sem o primeiro quadro em 30 s, só o FFmpeg daquela câmera é encerrado e reconectado. Não vale para a Reprodução.
- **Registros em arquivo**: pasta `logs` ao lado do banco em uso, um arquivo por dia (10 MB por arquivo, 14 dias, 200 MB no total), sem usuário nem senha, com erros fatais e uma linha de saúde por hora. Botão "Abrir pasta de registros" em Opções.
- **Reabrir se fechar com erro**: opção desligada por padrão, até 5 vezes em 10 minutos. Encerrar o app pelo Gerenciador de Tarefas também conta como erro.
- **PC acordado**: opção ligada por padrão, válida enquanto houver câmera aberta na Visualização, mesmo reconectando. A tela só fica acesa no modo TV. No Linux usa `systemd-inhibit`, que termina junto com o app.
- **Janela minimizada**: após 60 s os vídeos ao vivo são suspensos, e voltam ao restaurar. Nesse período o PC pode dormir. Reprodução e exportação não são afetadas.
- **`scripts/soak.ps1`**: mede memória, handles, threads, CPU e processos FFmpeg por horas ou dias, sem alterar nada.

### Desempenho
- Cada quadro é copiado uma vez na thread da interface, e não duas, no ao vivo e na Reprodução.
- Só o vídeo com quadro novo é redesenhado, sem percorrer a árvore visual. Fora da Visualização ou com a janela minimizada, nenhum quadro ao vivo é copiado nem desenhado.
- A barra do tile selecionado é atualizada a cada 400 ms, e na hora ao trocar de tile.
- Medição no Windows com 4 câmeras sintéticas 640×360 a 15 fps, build Debug, mesmo computador: o processo do app passou de cerca de 640 para 580 milhões de ciclos por segundo com a janela aberta (-9%) e de 392 para 204 minimizada, antes da suspensão (-48%). A memória privada não mudou de forma perceptível (221–227 MB antes, 224–233 MB depois).

### Correções
- Tiles parados por senha recusada voltam quando um login do mesmo DVR dá certo, sem reiniciar os que já tocam.
- A barra de status mostra "Sem sinal" durante falhas, e não "Conectando".
- Os FFmpeg não ficam soltos se o app morrer (Job Object no Windows).
- `FakeDvr` usa `libopenh264` quando o FFmpeg não tem `libx264`, caso do FFmpeg que acompanha o projeto.

### Testes
- 153 testes passando no Windows, entre eles 100 ciclos de abrir, falhar e fechar vídeo sem sobrar processo nem acumular handles. Não verificado: Linux, DVR real e execução de 24 a 72 horas.

## 0.33.1 — 2026-12-23

### Correções
- **Data da foto na Reprodução**: `TryGetPhotoTimestamp` (usado por `CapturePhoto`) usa a data de `_search.Start` com `Clock`, não mais o campo `Date` do calendário, que pode mudar sem uma nova busca. A hora do computador continua valendo apenas para fotos ao vivo.
- **Gravações que atravessam a meia-noite**: `HandleFound` recorta cada gravação a `search.Start`–`search.End` — os mesmos limites usados nos segmentos — antes de comparar os segundos para abrir com `initialSecond`. A gravação de 25/10 23:30–26/10 00:30 abre em 00:15 às 00:20 e em 00:25 às 10:05 (aviso de última gravação); a de 26/10 23:30–27/10 00:30 abre em 23:45 às 23:50. A busca normal continua começando do início.
- **Etiqueta em grades densas**: com `IsCompact`, a etiqueta do tile mostra só o nome da câmera, sem o nome do DVR; nas demais grades mantém “DVR · Câmera”. A dica do mouse e a barra inferior continuam com o título completo.

### Testes
- 95 testes passando. O teste de timestamp da foto busca um dia de verdade, altera `Date` sem nova busca e confere que a foto mantém o dia pesquisado. Três casos novos cobrem as gravações que atravessam a meia-noite (início e aviso) e um teste novo cobre a etiqueta compacta e a preservação do título completo. Os testes novos falharam antes das correções.

## 0.33.0 — 2026-12-23

### Novidades
- **Foto da câmera**: botão na barra de ações do tile, botão na Reprodução e tecla `S` (na Visualização, usa o tile selecionado).
  Salva direto em `Imagens/DvrNext` com nome `dispositivo-camera-aaaa-MM-dd-HH-mm-ss.png` (nomes limpos por
  `ExportName.Component`); em caso de colisão acrescenta `-2`, `-3`… e nunca sobrescreve. Os pixels são copiados do
  `WriteableBitmap` na thread da interface e o PNG é codificado pelo Avalonia e gravado em segundo plano por uma
  interface pequena (`IPhotoWriter`/`PngPhotoWriter`). Ao vivo usa a hora do PC; na Reprodução usa `Date` e `Clock`
  da gravação. Mostra “Foto salva: …” ou o erro por cerca de 3 s, inclusive no modo TV; sem imagem mostra
  “Sem imagem para salvar.”. `S` é ignorado em TextBox/ComboBox, com diálogo aberto ou com Ctrl/Alt.
- **Nome da câmera sempre visível**: etiqueta translúcida no canto superior esquerdo do tile com `Title` e
  reticências, em uma grade própria que reserva o espaço do selo de estatísticas à direita; em grades densas
  (7+ colunas, como 8×8) o selo e a etiqueta ficam compactos, sem sobreposição, e no modo TV usam tipografia maior.
  A opção “Mostrar o nome da câmera nos vídeos” vem ligada por padrão, é persistida em `ViewPreferences.ShowCameraName`
  e respeitada em todo o app.
- **Menu do botão direito no tile**: Ampliar/Restaurar, Salvar foto, Qualidade (Igual ao geral, SD, HD, HD+),
  Reconectar, Ver gravação e Fechar canal, com itens desabilitados conforme o estado; abre também pela tecla de menu
  e por Shift+F10. O botão direito seleciona o tile sem arrastar nem ampliar. A qualidade por câmera fica em
  `MosaicSlot.QualityOverride` e num campo opcional novo (`SavedSlot.QualityOverride`/`quality_override`) — o campo
  `quality` legado continua sendo gravado para todos os tiles e não vira exceção. A exceção acompanha a câmera na
  troca de posição, é limpa ao substituir a câmera ou fechar o canal e não é reiniciada quando outra câmera muda de
  qualidade ou o seletor global muda. Reconectar reinicia só o tile e chama `DeviceSessionManager.Connect` com
  `userInitiated: true`, voltando a tentar após uma recusa de autenticação.
- **Ver gravação a partir do ao vivo**: o menu do tile abre a Reprodução com o dispositivo e a câmera atuais, data de
  hoje, busca 00:00:00–23:59:59 e início 5 min antes da hora atual (mínimo 00:00:00). `HandleFound` aceita a posição
  inicial opcional; a busca normal continua começando do início. Sem gravação no horário, abre a próxima do dia; se
  não houver nenhuma depois, abre 5 min antes do fim da última gravação do dia sem passar do início dela e avisa. Sem
  gravações, mantém “Nenhuma gravação neste período.”. O modo TV é encerrado antes de trocar de página e os streams ao
  vivo continuam como antes.
- **Arrastar canal da barra lateral para um tile**: o pressionar inicia captura de ponteiro e o soltar decide entre
  clique (até 7,9 px de movimento) e arrasto (a partir de 8 px). O tile de destino fica destacado, a câmera substitui
  a que estiver no tile e o destino é selecionado; soltar fora ou Esc cancela. O clique simples continua usando o
  tile selecionado e o arrasto entre tiles para trocar posições continua funcionando.
- **Limpeza da Visualização e tema**: a linha `LiveSummary` do topo foi removida (mantida na barra de status), assim
  como o botão lateral de Modo TV (ficam o botão TV do cabeçalho e F11). Opções ganhou Tema (Sistema, Claro, Escuro),
  aplicado ao clicar em Salvar opções e persistido em `Preferences.Theme`; `--theme` tem prioridade só na execução
  (o padrão de `AppOptions.Theme` passou a ser nulo quando não informado). O cartão de Opções ficou rolável para o
  botão Salvar continuar visível em 1000×660.

### Testes e QA
- 91 testes automatizados; novos testes cobrem o serviço de foto com gravador falso (nome, pasta, colisão, erro),
  timestamp da Reprodução, fanout de mensagens, nome de câmera, menu/qualidade por câmera, restauração, troca e
  reconexão, abertura de gravação (5 min antes, lacuna, última gravação, sem gravações, modo TV) e arrasto.
- Cenários de QA novos: `photo-writer` (confere o PNG real gerado pelo Avalonia) e `names-8x8` (etiquetas e selo em
  64 tiles). QA visual conferido com banco temporário nos temas claro e escuro, em 1000×660 e 1920×1080 (a janela
  normal do Windows ficou limitada à área de trabalho em 1920×1061; o modo TV ocupou 1920×1080).

## 0.32.1 — 2026-12-23

### Correções
- **Autenticação recusada**: uma recusa de autenticação (inclusive durante uma reconexão) encerra as tentativas
  automáticas do dispositivo e mantém o motivo real no tile (“Autenticação recusada pelo DVR…”). Vários tiles do
  mesmo DVR não multiplicam logins; apenas ação do usuário (clicar no dispositivo, verificar canais ou salvar o
  cadastro) volta a tentar. Falhas de rede e timeout continuam reconectando com backoff.
- **Player de vídeo**: se a leitura do stdout falhar (codec não suportado ou resolução inválida), o FFmpeg é encerrado
  em poucos segundos e a exceção original é propagada, em vez de esperar indefinidamente pelo processo.
- **Fallback para CPU**: `FfmpegCommands` só adiciona `-hwaccel` quando o método foi resolvido; `null` significa CPU
  também no Windows. `HardwareAcceleration.Resolve` respeita `DVRNEXT_HWACCEL` e o parâmetro `configured` antes do
  padrão do Windows (`none` = CPU; `auto`/vazio = `d3d11va`).
- **Streams fora do layout**: reduzir o layout (predefinido ou grade livre) suspende a decodificação das posições
  ocultas mantendo o vínculo; aumentar o layout retoma essas câmeras automaticamente. O modo Ampliar mantém os demais
  streams ativos. Preferências continuam guardando as câmeras ocultas e a restauração não as inicia.
- **Verificação de canais**: não reinicia tiles que já estão com o mesmo dispositivo, canal e qualidade; um canal
  tocando ao vivo conta como funcionando mesmo que a sondagem expire por timeout; mudanças feitas pelo usuário no
  mosaico durante a verificação são preservadas.
- **Teste de fallback GPU→CPU** agora roda no Windows e no Linux com um processo auxiliar de teste (`tests/FakeFfmpeg`).

### Testes
- 75 testes passando no Windows; novas regressões para bloqueio de autenticação (gerenciador e múltiplos tiles),
  encerramento do FFmpeg por codec/resolução inválida, fallback CPU, configuração de aceleração no Windows,
  suspensão/retomada de streams fora do layout, restauração de layout salvo e reconciliação não destrutiva da
  verificação de canais.

## 0.32.0 — 2026-12-23

### Canais
- Auto-detecção/verificação de todos os canais ao conectar: os canais informados pelo DVR são testados via RTSP
  substream SD (primeiro quadro decodificado pelo FFmpeg, timeout curto, até 4 em paralelo).
- Barra lateral: ponto de estado por canal (amarelo verificando, verde funcionando, vermelho sem vídeo) com dica
  técnica (codec, resolução, backend ou erro); rodapé com resumo (“4 de 6 canais funcionando · 2 sem vídeo”) e botão
  **Verificar canais** / **Parar verificação**.
- O mosaico é preenchido automaticamente apenas com os canais que funcionam (os sem vídeo são pulados). A verificação
  é cancelada ao desconectar/excluir/editar o dispositivo e ao fechar o app.
- `StreamProbe`/`RtspChannelProbe` para teste individual e `--fail-channels` no `FakeDvr`; `SeedDemo --local` aceita a
  quantidade de canais e o script de demonstração simula 6 canais com os canais 3 e 5 sem vídeo.

### Testes
- 66 testes (novos: auto-verificação marcando canais e preenchendo o mosaico só com os que funcionam, cancelamento
  da verificação e falha do `StreamProbe` em canal inacessível).

## 0.31.0 — 2026-12-22

### Modo TV, layout e espaçamento
- **Modo TV**: botão no cabeçalho, botão na barra lateral, atalho `F11` e opção `--tv`; coloca a janela em tela cheia,
  oculta navegação/painel/cabeçalho/resumo/barra de status e deixa o mosaico sem margens, bordas ou arredondamento;
  `F11`/`Esc` restauram janela, painel e navegação. Força a Visualização e sai do modo Ampliar ao entrar.
- Dica “Modo TV · F11 ou Esc para sair” surge ao entrar/mover o mouse e some após 4 s; o cursor fica oculto após 3 s
  de inatividade e reaparece ao mover.
- Tiles maiores no modo TV (números 34 px, status 18 px, selo técnico 14 px, barra de título 36 px) e espaçamentos
  revisados no modo normal (linhas da barra lateral 48/32 px, padding/colunas, selo de estatísticas, barra de título e
  ícone de fechar). Itens da navegação compacta ganharam `ToolTip` e nome de automação.
- Levantamento documentado em [docs/layout-review.md](docs/layout-review.md), incluindo recomendações futuras
  (monitor dedicado para TV, quiosque/autostart TV, escala 4K/DPI e wallboard).

### FakeDvr
- Imagens sintéticas suaves: paleta escura de baixo contraste por canal, fundo com deriva lenta, formas translúcidas
  persistentes em movimento lento e número de canal estático, sem piscar nem ruído aleatório por quadro (menos
  estímulo visual/epileptogênico).

### Testes
- 63 testes (novo: modo TV força Visualização, limpa Ampliar, propaga aos slots, sai com Esc e `--tv` inicia ativo).

## 0.30.0 — 2026-12-22

### Visualização
- Barra de status da transmissão abaixo do mosaico: estado (Ao vivo/Conectando/Sem sinal/Livre), canal selecionado,
  codec, resolução de origem, perfil de qualidade, backend (GPU/CPU), FPS, bitrate real e quadros decodificados,
  com o resumo agregado à direita; a seleção do tile atualiza a barra na hora.
- Bitrate real da transmissão: novo `RtspCountingProxy` local mede os bytes RTP recebidos (o FFmpeg reporta o
  bitrate do rawvideo de saída), reescrevendo `Content-Base`/SDP para o endereço local e contando após o `PLAY`.

### Fake DVR e QA
- `FakeDvr` agora também serve RTSP sobre TCP interleaved com H.264 gerado pelo FFmpeg a partir de imagens
  aleatórias animadas por canal/substream (SPS/PPS no SDP, empacotamento RTP single-NAL/FU-A e `SETUP` em nova
  conexão de controle).
- Nova opção `--rtsp-port` (padrão 554) aplicada ao ao vivo, reprodução e exportação; o script
  `scripts/run-fake-dvr.sh` sobe SeedDemo + FakeDvr (RTSP 8554) + DvrNext e o cenário `fake-live` valida a captura.

### Testes
- 62 testes (novos: reescrita de URLs e medição de bytes no `RtspCountingProxy`, parsing de `--rtsp-port` e estado da
  barra de status no ViewModel).

## 0.29.0 — 2026-12-22

### Visualização
- Grade livre personalizada de 1 a 8 colunas × 1 a 8 linhas (1–64 câmeras), escolhida no seletor de layouts
  (**Livre**) com ajuste de colunas/linhas, pré-visualização e persistência em `preferences`.
- Painel contextual recolhível pelo botão no cabeçalho, com visibilidade e largura (160–460 px) lembradas nas
  preferências; o divisor arrastável acompanha o novo limite e o `FANavigationView` passa ao modo compacto abaixo de
  1440 px.
- Troca de câmeras de posição arrastando um tile sobre outro; posições vazias também podem ser trocadas e os streams
  são reiniciados na nova posição.
- Seletor de layouts reancorado à área de conteúdo, dica de arraste na barra lateral e cenários de QA `view-custom`,
  `layout-custom` e `panel-hidden`.

### Testes
- 61 testes (novos: geometria da grade livre em todas as combinações 1–8 × 1–8, persistência de grade/painel/limites,
  notificações da grade e troca de posições no ViewModel).

## 0.28.0 — 2026-12-22

### Visualização ao vivo
- Perfis de qualidade **SD** (substream, até 960×540), **HD** (até 1280×720), **HD+** (até 1920×1080) e **Auto**
  (HD+ para 1 câmera, HD até 4, SD acima); o perfil Auto é reavaliado ao trocar de layout.
- Status em tempo real: FPS e bitrate reais do FFmpeg no selo de cada tile e resumo agregado no cabeçalho
  (canais ao vivo, fps, Mbps e canais sem imagem); estatísticas habilitadas com `-stats_period 0.5`.
- Painel contextual redimensionável com `GridSplitter` (200–480 px) e largura persistida em `preferences`.
- Layout mais limpo no cabeçalho (resumo em linha própria e seletor de qualidade compacto) e texto de ajuda na tela Opções.

### Testes
- 58 testes (novos: perfis de qualidade/Auto, parsing de estatísticas do FFmpeg, largura de painel e resumo).

## 0.27.0 — 2026-12-22

### Linux e mídia
- Build e testes em Linux x64 (`net10.0`), scripts `fetch-ffmpeg.sh` (FFmpeg 8.1 LGPL estático) e `publish.sh`
  (pacote self-contained `tar.gz` + `.sha256`), `build-deb.sh` (`.deb`) e CI GitHub Actions para Linux/Windows.
- Aceleração por GPU multiplataforma (`HardwareAcceleration`: D3D11VA, VAAPI, CUDA, QSV, VideoToolbox) com
  override `DVRNEXT_HWACCEL` e fallback automático para CPU.
- Correção do `-rw_timeout` (removido no FFmpeg 8) que fazia o app reportar “Stream não encontrado” antes de abrir o RTSP.
- Correção do frame buffer dos tiles ao vivo (tela preta), usando `player.Frames`.
- Inicialização automática multiplataforma (Registro, XDG autostart e LaunchAgent), permissões `600` na chave AES
  de credenciais e caminhos XDG/macOS testados.
- Validação real em DVR Dahua: login legado, 32 canais, keep-alive, RTSP HD/SD (CPU e VAAPI) e 4 canais renderizando na interface.

### Aplicativo
- Tema claro/escuro adaptativo com `ThemeDictionaries`, seguindo o sistema por padrão e opção `--theme system|light|dark`.
- Instância única por banco de dados (arquivo `.lock`) e migração explícita de banco SIMNeo com backup (`--migrate-db`).
- Acessibilidade: nomes de automação nos principais controles, navegação por teclado no mosaico e na linha do tempo,
  fechamento de diálogos com Esc e atalhos Ctrl+1–4 para as páginas.
- Capturas de tela do Linux e do tema escuro em `docs/screenshots`; testes ampliados de 44 para 56.

## 0.26.2 — baseline

- Porte inicial do SIMNeo 0.26.2 para Avalonia 12 / FluentAvaloniaUI 3.1, com interface, SQLite, importação do
  SIM Next, protocolos Dahua/DHIP/DVRIP, visualização, reprodução, exportação MP4 e pacote Windows x64.
