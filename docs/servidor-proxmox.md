# DvrNext Server no Proxmox

O servidor conecta aos DVRs, grava e mostra as câmeras numa página que a TV abre pela rede. Não precisa de tela nem de placa de vídeo.

## 1. Criar o contêiner

No Proxmox, crie um contêiner (CT) com:

- Modelo **Debian 12** (ou mais novo) ou **Ubuntu 24.04**.
- Não privilegiado, com **Nesting** marcado (já vem assim).
- 2 núcleos, 1 GB de memória e 8 GB de disco para o sistema.
- IP fixo, na mesma rede dos DVRs e da TV.

Uma VM com Debian ou Ubuntu também serve. O passo 3 é igual.

## 2. Reservar espaço para as gravações

Cada câmera em HD de 4 Mbps ocupa perto de 43 GB por dia. Em **Resources → Add → Mount Point**, crie um disco com o tamanho desejado e o caminho `/gravacoes`. Desmarque **Backup** nele se não quiser as gravações nos backups do Proxmox.

Sem esse disco, as gravações ficam no disco do sistema.

## 3. Instalar

Copie o pacote para o contêiner. Do host Proxmox, trocando `101` pelo número do seu:

```bash
pct push 101 DvrNext-Server-0.52.0-linux-x64.tar.gz /root/dvrnext.tar.gz
pct enter 101
```

Dentro do contêiner:

```bash
cd /root && tar xzf dvrnext.tar.gz
bash DvrNext-Server-0.52.0-linux-x64/install.sh
```

O instalador usa a internet só para instalar o FFmpeg do próprio Debian/Ubuntu. No fim ele mostra os endereços e o código do primeiro acesso.

Para usar o disco do passo 2:

```bash
chown dvrnext:dvrnext /gravacoes
sed -i 's#^RECORDINGS=.*#RECORDINGS=/gravacoes#' /etc/default/dvrnext-server
systemctl restart dvrnext-server
```

O código muda a cada vez que o servidor liga, até você criar a senha. Para ver o atual:

```bash
journalctl -u dvrnext-server -o cat | grep "Primeiro acesso" | tail -1
```

## 4. Configurar

1. No computador, abra `http://IP:8080/admin`, digite o código e crie a senha.
2. Em **DVRs**, cadastre o aparelho. Para trazer os do programa do Windows, abra lá **Câmeras → Mais opções… → Exportar para o servidor**, escolha uma senha e importe o arquivo aqui. Depois apague o arquivo, porque ele contém as senhas dos DVRs.
3. Em **Telas**, escolha as câmeras e a ordem. Cada tela ganha um endereço, como `/tv/loja`.
4. Na TV, abra `http://IP:8080/tv`. Ela mostra um código de 6 números.
5. Na administração, em **Acesso**, digite esse código. A TV fica autorizada e não pede de novo.
6. Em **Gravação**, escolha o que gravar, os dias e o horário.
7. Em **Avisos**, ligue o Telegram ou o e-mail e use **Enviar teste**.

## Pessoas que só assistem

Em **Acesso > Pessoas**, crie o usuário, escolha as câmeras e diga se ele pode ver gravações. Ele abre `http://IP-DO-SERVIDOR:8080/admin` e entra com o nome e a senha dele. Você continua entrando como **admin**.

## Usar no programa do Windows

1. No DvrNext do Windows, abra **Câmeras > Adicionar** e escolha o tipo **Servidor DvrNext**.
2. Informe o IP do servidor, a porta 8080 e um usuário criado em **Acesso**. O **admin** também funciona, mas uma conta própria é mais segura.
3. Use **Testar conexão** e salve.

As câmeras passam pelo servidor, então o DVR não recebe conexões a mais. Se o mesmo DVR também estiver cadastrado direto no programa, exclua-o para não abrir as duas. As gravações do servidor ficam na página dele. Servidor e programa precisam ser da versão 0.40 ou mais nova.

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

O servidor avisa quando um DVR some da rede, uma câmera para de gravar, o disco fica sem espaço, e quando cada problema acaba. Para não encher o celular, só avisa depois que o problema dura alguns minutos (3, se você não mudar).

- **Telegram:** converse com o @BotFather, envie `/newbot` e cole a chave na página. Mande qualquer mensagem ao seu robô e toque em **Procurar conversa**. Para avisar um grupo, coloque o robô nele.
- **E-mail:** use a porta 587. No Gmail, crie uma senha de app.
- **Sem internet:** os avisos ficam guardados e são enviados quando ela voltar, por até 24 horas. Se o servidor reiniciar antes, os que estavam na fila se perdem.
- **Servidor desligado:** ele não consegue avisar enquanto está sem energia. Quando volta, conta por quanto tempo ficou desligado.

Os nomes dos DVRs e das câmeras passam pelo Telegram ou pelo seu e-mail. Senhas, endereços e imagens não são enviados.

## Cuidados

- **Vídeo em H.264.** Muitas TVs não abrem H.265. No DVR, deixe o fluxo extra (substream) em H.264. A qualidade "Normal" usa esse fluxo.
- **TV antiga.** Se o navegador da TV não abrir o vídeo, use uma TV box com Chrome.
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
| Atualizar | Rodar o `install.sh` do pacote novo |

O cadastro tem cópias diárias em `/var/lib/dvrnext-server/copias`. Se o arquivo se estragar, o servidor volta sozinho da mais nova e avisa.

Esqueceu a senha? Pare o serviço e apague só a configuração de acesso. Isso também remove as telas e as TVs autorizadas; DVRs e gravações continuam:

```bash
apt-get install -y sqlite3
systemctl stop dvrnext-server
sqlite3 /var/lib/dvrnext-server/dvrnext-server.db "DELETE FROM app_settings WHERE key='server'"
systemctl start dvrnext-server
```
