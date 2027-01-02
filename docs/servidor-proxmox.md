# DvrNext Server no Proxmox

O servidor conecta aos DVRs, grava e mostra as câmeras numa página que a TV abre pela rede. Não precisa de tela nem de placa de vídeo.

## 1. Criar o contêiner

No Proxmox, crie um contêiner (CT) com:

- Modelo **Debian 12** (ou mais novo) ou **Ubuntu 24.04**.
- Não privilegiado, com **Nesting** marcado (já vem assim).
- 2 núcleos, 1 GB de memória e 8 GB de disco para o sistema.
- IP fixo, na mesma rede dos DVRs e da TV.

Uma VM com Debian ou Ubuntu também serve. O passo 3 é igual.

## Desempenho medido

Medição local (2026-12-27) com 2 vCPU e o DVR sintético (FakeDvr), depois de 15 s de aquecimento: servidor ocioso ~0,8% de um núcleo; 4 câmeras HD ao vivo ~9% de um núcleo (4,5% da máquina) e ~340 MB; gravação contínua de 4 câmeras HD ~4% de um núcleo; modo imagens em 4 câmeras ~11% de um núcleo e ~590 MB; análise de movimento em 4 câmeras ~8,5% de um núcleo e ~575 MB. O custo do DVR/encoders e da rede não entra nessa conta. Para o contêiner de 1 GB, use imagens/movimento em poucas câmeras ou aumente a memória.

## 2. Reservar espaço para as gravações

Cada câmera em HD de 4 Mbps ocupa perto de 43 GB por dia. Em **Resources → Add → Mount Point**, crie um disco com o tamanho desejado e o caminho `/gravacoes`. Desmarque **Backup** nele se não quiser as gravações nos backups do Proxmox.

Sem esse disco, as gravações ficam no disco do sistema.

## 3. Instalar

Copie o pacote para o contêiner. Do host Proxmox, trocando `101` pelo número do seu:

```bash
pct push 101 DvrNext-Server-0.56.0-linux-x64.tar.gz /root/dvrnext.tar.gz
pct enter 101
```

Dentro do contêiner:

```bash
cd /root && tar xzf dvrnext.tar.gz
bash DvrNext-Server-0.56.0-linux-x64/install.sh
```

Também dá para instalar pelo `.deb` (Debian/Ubuntu com systemd):

```bash
apt install ./DvrNext-Server-0.56.0-linux-x64.deb
```

O `.deb` cria o usuário `dvrnext`, a pasta `/var/lib/dvrnext-server`, habilita e inicia `dvrnext-server` e `dvrnext-server-update.path` no systemd. O serviço tem `WantedBy=multi-user.target`, então sobe sozinho quando o computador ou o contêiner liga; use `systemctl status dvrnext-server` para conferir e `journalctl -u dvrnext-server` para ver os registros. A configuração fica em `/etc/default/dvrnext-server` (o `apt` preserva suas mudanças). O `.deb` é gerado por `scripts/build-server-deb.sh` depois de `scripts/publish-server.sh`.

O `.deb` e o `.tar.gz` já levam o runtime .NET, o FFmpeg estático (LGPL) e o curl estático (MIT); não é preciso instalar o `ffmpeg` pelo `apt`. Ficam só dependências básicas do sistema (`ca-certificates`, `tzdata` e bibliotecas libc/libstdc++/libssl), presentes em Debian 12/13 e Ubuntu 24.04 ou mais novo; em instalação sem internet completa, `apt install ./DvrNext-Server-0.56.0-linux-x64.deb` pede esses pacotes básicos ao repositório, exceto se já estiverem presentes.

O instalador usa a internet só para instalar o FFmpeg do próprio Debian/Ubuntu. No fim ele mostra os endereços. **Abra a administração e crie a senha logo em seguida:** até lá, qualquer pessoa na sua rede pode criá-la.

Para usar o disco do passo 2:

```bash
chown dvrnext:dvrnext /gravacoes
sed -i 's#^RECORDINGS=.*#RECORDINGS=/gravacoes#' /etc/default/dvrnext-server
systemctl restart dvrnext-server
```

## 4. Configurar

1. No computador, abra `http://IP:8080/admin`, crie a senha e guarde-a bem. Para entrar depois, o usuário é **admin**.
2. Em **DVRs**, cadastre o aparelho. Para trazer os do programa do Windows, abra lá **Câmeras → Mais opções… → Salvar cópia ou levar ao servidor**, escolha uma senha e importe o arquivo aqui. Guarde o arquivo fora do computador ou apague: ele contém as senhas dos DVRs.
3. Em **Telas**, escolha as câmeras e a ordem. Cada tela ganha um endereço, como `/tv/loja`. Em **Rodízio na TV**, dá para fazer a página `/tv` (sem tela fixa) passar sozinha pelas telas liberadas a cada 10 s a 5 min; abrir o endereço de uma tela continua fixando-a.
4. Na TV, abra `http://IP:8080/tv`. Ela mostra um código de 6 números.
5. Na administração, em **Acesso**, digite esse código. A TV fica autorizada e não pede de novo.
6. Em **Gravação**, escolha o que gravar, os dias e o horário.
7. Em **Avisos**, ligue o Telegram ou o e-mail e use **Enviar teste**.

## Pessoas que só assistem

Em **Acesso > Pessoas**, crie o usuário, escolha as câmeras e diga se ele pode ver gravações. Ele abre `http://IP-DO-SERVIDOR:8080/admin` e entra com o nome e a senha dele. Você continua entrando como **admin**.

No celular, marque **Continuar conectado neste aparelho** para não digitar a senha toda vez; vale até ficar 30 dias sem usar. Não marque no computador de outra pessoa. Se perder o celular, use **Acesso > Desconectar os outros aparelhos**.

## Usar no programa do Windows

1. No DvrNext do Windows, abra **Câmeras > Adicionar** e escolha o tipo **Servidor DvrNext**.
2. Informe o IP do servidor, a porta 8080 e um usuário criado em **Acesso**. O **admin** também funciona, mas uma conta própria é mais segura.
3. Use **Testar conexão** e salve.

As câmeras passam pelo servidor, então o DVR não recebe conexões a mais. Se o mesmo DVR também estiver cadastrado direto no programa, exclua-o para não abrir as duas. As gravações do servidor aparecem na página **Gravações** do programa, se a conta puder vê-las. Para isso, os dois precisam ser 0.54 ou mais novos; para assistir ao vivo, basta a 0.40.

## Assistir, baixar e proteger

Em **Assistir**, escolha a câmera e o dia e toque na linha do tempo. Azul é gravado, laranja é protegido e cinza é falta de gravação.

- **Baixar trecho:** marque o começo e o fim e baixe um MP4 só, de até 2 horas. Ele pode começar um ou dois segundos antes do marcado.
- **Proteger da limpeza:** guarda os arquivos inteiros que têm o trecho. Eles ocupam o disco até você tirar a proteção; acompanhe em **Saúde**.
- **Câmera em H.265:** se o navegador não abrir, baixe o trecho e assista no VLC.

## Ocupar menos espaço

**No DVR (faça primeiro):** no fluxo principal, use taxa de bits variável com limite de 2 Mbps e de 10 a 12 quadros por segundo. Deixe o fluxo extra em H.264, que é o da TV.

**No servidor:** em **Gravação**, preencha **Compactar depois de (dias)**; 3 é um bom começo. Depois do prazo, o vídeo completo fica só onde houve movimento; onde a cena estava parada, ficam fotos. Isso não tem volta, então proteja antes o que for importante.

Para o DVR informar o movimento, o que quase não usa processador:

- ligue a detecção de movimento nas câmeras;
- na agenda de gravação do DVR, marque **Contínua** e **Movimento** juntas;
- acerte o relógio do DVR: a diferença para o servidor pode ser de até 30 segundos.

Sem isso, o servidor procura o movimento no próprio vídeo, o que pesa em PC antigo com várias câmeras em HD. Dá para desligar essa busca; nesse caso, o que o DVR não informar fica inteiro. Algo muito pequeno ou distante pode não ser percebido.

## Avisos no celular

O servidor avisa quando um DVR some da rede, uma câmera para de gravar, o disco fica sem espaço (e também 5 GB antes de atingir o mínimo configurado, para dar tempo de agir), e quando cada problema acaba. Para não encher o celular, só avisa depois que o problema dura alguns minutos (3, se você não mudar).

- **Telegram:** converse com o @BotFather, envie `/newbot` e cole a chave na página. Mande qualquer mensagem ao seu robô e toque em **Procurar conversa**. Para avisar um grupo, coloque o robô nele.
- **E-mail:** use a porta 587. No Gmail, crie uma senha de app.
- **Sem internet:** os avisos ficam guardados e são enviados quando ela voltar, por até 24 horas. Se o servidor reiniciar antes, a fila continua; só as fotos se perdem.
- **Servidor desligado:** ele não consegue avisar enquanto está sem energia. Quando volta, conta por quanto tempo ficou desligado.

### Movimento com foto

Em **Avisos > Movimento**, marque as câmeras, o horário, a sensibilidade e quantos minutos esperar entre um aviso e outro da mesma câmera.

- **Na linha do tempo:** os horários com movimento aparecem em **Assistir**. Com **Marcar na linha do tempo também fora do horário dos avisos**, vale o dia todo e nem precisa de Telegram ou e-mail.
- **Link para a gravação:** se a câmera estiver gravando, o aviso abre o vídeo daquele horário. Confira o **Endereço deste servidor nos avisos**: ele só abre na mesma rede ou por VPN.

- O servidor analisa a imagem normal (substream) das câmeras marcadas durante todo o horário, ou o dia todo com a opção acima, o que usa processador. Comece com poucas e veja o número em **Saúde**.
- Nos primeiros 10 segundos ele só aprende a cena.
- Chuva, sombras, faróis e insetos podem avisar à toa. Se acontecer, use **Só movimentos grandes**.
- Isto é um aviso, não um alarme de segurança: algo muito pequeno ou distante pode passar.

Os nomes dos DVRs e das câmeras passam pelo Telegram ou pelo seu e-mail e, com **Mandar uma foto junto**, também a imagem da câmera. Com o link, vai junto o endereço do servidor na sua rede. Senhas e endereços dos DVRs não são enviados.

## Cuidados

- **Ícone no celular.** Abra o endereço do servidor no navegador do celular e use **Adicionar à tela inicial**; os ícones e o manifesto são servidos pelo próprio servidor. Em HTTP na rede local alguns navegadores criam só um atalho; para instalar como aplicativo em modo tela cheia use HTTPS (por exemplo atrás de um proxy reverso) ou um túnel/VPN.
- **Vídeo em H.264.** Muitas TVs não abrem H.265. No DVR, deixe o fluxo extra (substream) em H.264. A qualidade "Normal" usa esse fluxo.
- **Atrás de proxy reverso (nginx/Caddy) no mesmo computador:** defina `DVR_NEXT_TRUST_PROXY=1` no ambiente do serviço (por exemplo em `/etc/default/dvrnext-server`) para o servidor usar o IP e o HTTPS reais informados pelo proxy; sem essa variável, os cabeçalhos `Forwarded` não são aceitos. O servidor HTTP continua indicado só para a rede local ou VPN.
- **TV simples.** Muitas TVs só abrem dois ou três vídeos de uma vez. As câmeras que falharem passam sozinhas para imagens em sequência, menos fluidas que o vídeo. Se a tela ficar piscando, marque **Enviar imagens no lugar do vídeo** em **Telas**. Isso usa mais processador do servidor.
- **Não abra a porta 8080 para a internet.** A página usa HTTP, sem criptografia. Para ver de fora, use uma VPN, como WireGuard ou Tailscale.
- **Hora certa.** As gravações usam a hora do contêiner: `timedatectl set-timezone America/Sao_Paulo`. Se a data pular mais de 3 dias ou voltar mais de 1, o servidor para de apagar gravações antigas e pede para conferir em **Saúde**. A falta de espaço continua apagando as mais antigas.
- **Disco das gravações.** Se ele não estiver montado, a gravação para e o servidor avisa, em vez de encher o disco do sistema.
- **Pasta de rede.** Se a pasta de gravação ficar num compartilhamento, o usuário `dvrnext` precisa poder escrever nela.

## Manutenção

| O que fazer | Comando |
| --- | --- |
| Ver se está ligado | `systemctl status dvrnext-server` |
| Ver mensagens | `journalctl -u dvrnext-server -f` |
| Registros completos | `/var/lib/dvrnext-server/logs` |
| Mudar porta ou pasta | `/etc/default/dvrnext-server`, depois `systemctl restart dvrnext-server` |
| Atualizar | Em **Saúde**, **Atualizar agora**, ou `dvrnext-server-update` como root |
| Ver a última atualização | `journalctl -u dvrnext-server-update` |

## Personalizar e atualizar

Em **Saúde > Personalizar**, escolha os números, os gráficos, a barra de baixo, o nome do painel e as cores.

O servidor procura uma versão nova por dia no GitHub. Em **Saúde > Atualizações**, escolha entre avisar, instalar sozinho de madrugada ou não procurar. A gravação para por cerca de um minuto. Se a versão nova não ligar, a anterior volta com o cadastro de antes.

Isso funciona a partir da 0.53. Se a sua é mais antiga, rode o `install.sh` do pacote novo uma vez.

## Cópia para guardar fora

As cópias diárias ficam no mesmo disco e só abrem neste servidor. Para o caso de o disco queimar, em **Saúde > Cópia do servidor**, digite a senha do administrador, escolha uma senha para o arquivo e use **Baixar cópia**. Guarde o arquivo e a senha em outro lugar e repita quando mudar algo.

Para voltar: instale o servidor, crie uma senha qualquer, abra **Saúde > Restaurar** e escolha o arquivo. Tudo é trocado, inclusive a senha do administrador, que volta a ser a daquela época. As gravações não vão na cópia; as que já estão no disco continuam ligadas às câmeras. A pasta das gravações é sempre a deste servidor.

Se os limites guardados na cópia fossem apagar gravações daqui, a página mostra quantas e pergunta. **Cancelar** restaura o resto e mantém os limites deste servidor.

O que havia antes fica em `copias`, com o nome `antes-de-restaurar`.

O cadastro tem cópias diárias em `/var/lib/dvrnext-server/copias`. Se o arquivo se estragar, o servidor volta sozinho da mais nova e avisa.

Esqueceu a senha? Pare o serviço e apague só a configuração de acesso. Isso também remove as telas e as TVs autorizadas; DVRs e gravações continuam:

```bash
apt-get install -y sqlite3
systemctl stop dvrnext-server
sqlite3 /var/lib/dvrnext-server/dvrnext-server.db "DELETE FROM app_settings WHERE key='server'"
systemctl start dvrnext-server
```
