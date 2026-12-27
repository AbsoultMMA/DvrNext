# Roadmap do DvrNext

Atualizado em 2026-12-26, na versão 0.55.0. A ordem pode mudar conforme os testes com equipamento real.

- O que já mudou em cada versão: [CHANGELOG.md](CHANGELOG.md)
- Lista técnica completa, com cada item aberto: [TODO.md](TODO.md)

## Objetivo

Ver e gravar câmeras de DVR 24 horas por dia, num PC antigo ou num servidor pequeno, com uma tela que qualquer pessoa entenda. Referência de máquina: i5-3320M com vídeo Intel HD 4000 no Linux.

## Pronto

| Versão | O que trouxe |
| --- | --- |
| 0.52 | Cadastro e gravações protegidos contra falhas de disco, de data e de energia |
| 0.53 | TV simples passa sozinha para imagens, painel personalizável e atualizador |
| 0.54 | Gravações do PC e do servidor no programa, aviso de movimento com foto, cópia do servidor |
| 0.55 | Restauração que não apaga gravações sem perguntar, avisos guardados, celular que continua conectado, movimento na linha do tempo |

## Antes de seguir: provar no equipamento real

Tudo acima passou nos testes automáticos no Windows. Falta confirmar:

- [ ] DVR real por vários dias: limite de conexões, H.265 e volta sozinha depois de uma queda.
- [ ] Servidor instalado num contêiner do Proxmox pelo `install.sh`.
- [ ] TV Android com quatro câmeras, sem piscar e sem entrar em descanso.
- [ ] Aviso de movimento pelo Telegram e por e-mail de verdade, e o link abrindo a gravação certa no celular.
- [ ] Uso do processador e aceleração de vídeo no i5-3320M com Linux.

## Próxima versão: 0.56 (proposta)

Foco: saber que algo parou antes de precisar da gravação.

- [ ] **Aviso de HD com problema**, antes de ele parar de vez.
- [ ] **O programa avisa quando o servidor sai do ar.**
- [ ] **Proteger pela página Gravações** o que foi gravado neste computador, para a limpeza não apagar.
- [ ] **Rodízio na TV**: trocar de tela sozinha a cada intervalo.

## Depois

- [ ] Ícone do servidor na tela inicial do celular, como um aplicativo.
- [ ] Mover câmeras PTZ pelo programa.
- [ ] Completar, a partir do DVR, os períodos em que a gravação local falhou.

## Publicação

- [ ] Publicar a primeira versão em Releases, com os pacotes e os arquivos `.sha256`. Sem isso, o atualizador não encontra nada.
- [ ] Voltar a rodar os testes automáticos no GitHub Actions.
- [ ] Repetir a compilação e os testes no Linux.
