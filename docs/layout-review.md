# Levantamento de layout e modo TV

Revisão feita em 2026-12-22 sobre o layout FluentAvaloniaUI (0.30.0) com foco em espelhamento na TV, legibilidade à distância
e espaçamento de nomes, ícones e controles. Parte das melhorias já está aplicada na versão 0.31.0.

## 1. Diagnóstico do layout anterior

- **Muito chrome ao redor do vídeo**: navegação (44 px compacta / 200 px expandida) + painel contextual (224 px padrão) +
  cabeçalho (48–60 px) + linha de resumo + barra de status. Em 1240×740 o mosaico perdia cerca de um terço da largura e
  não existia modo de tela cheia sem interface para espelhar na TV.
- **Sem modo TV**: F11 não fazia nada, não havia botão de tela cheia e o painel lateral não sumia automaticamente; o
  cursor e os controles ficavam visíveis o tempo todo.
- **Legibilidade à distância**: números dos tiles vazios em 20 px, selo de estatísticas em 11 px e barra de título do
  tile em 12 px/26 px de altura. Em TV 1080p/4K vista de longe isso fica pequeno.
- **Espaçamentos apertados**: linhas de dispositivo da barra lateral com 46 px de altura e sem padding interno
  (ícones em colunas de 22/22 px, nome/estado com `Spacing=0`); canais com 30 px; barra de título dos tiles com
  margens de 7–8 px; ícone de fechar de 12 px.
- **Navegação compacta sem dica**: abaixo de 1440 px a `FANavigationView` mostra só ícones; os itens não tinham
  `ToolTip`/nome de automação, dificultando descobrir o significado de cada ícone.
- **FakeDvr com estímulo visual excessivo** (anterior ao ajuste): formas, cores e blocos de ruído sorteados a cada
  quadro a 15 fps, fundo com grande variação de brilho e barra piscando — podia incomodar e é inadequado para pessoas
  com sensibilidade a flash/epilepsia fotossensível.

## 2. Melhorias aplicadas na 0.31.0

### Modo TV / espelhamento
- Botão **TV** no cabeçalho, botão **Modo TV (F11)** na barra lateral, atalho **F11** e opção de linha de comando
  `--tv` para já abrir em tela cheia.
- Em modo TV: `WindowState.FullScreen`, `FANavigationView` em modo mínimo sem painel, painel contextual/divisor ocultos,
  cabeçalho, resumo e barra de status ocultos, mosaico sem margem/arredondamento/borda ocupando a janela inteira.
- Força a página Visualização e sai do modo Ampliar ao entrar; **F11** ou **Esc** saem e restauram estado da janela,
  visibilidade do painel e navegação.
- Dica discreta “Modo TV · F11 ou Esc para sair” aparece ao entrar/mover o mouse e some após 4 s; o cursor é ocultado
  após 3 s de inatividade e reaparece ao mover.

### Tipografia e espaçamento
- **Tiles em modo TV**: número 34 px, status 18 px, selo de estatísticas 14 px com padding 9×4, barra de título 36 px
  com fonte 15/14 px.
- **Tiles no modo normal**: número 24 px, status 14 px, selo 12 px (padding 8×3, margem 8 px), barra de título 30 px
  com margens 10/12 px e ícone de fechar 13 px.
- **Barra lateral**: linhas de dispositivo 48 px com padding 6 px, colunas 22/24 px, nome/estado com `Spacing=1` e
  margem 4/6 px; canais com 32 px e padding 4 px; `ToolTip` com o nome completo do dispositivo/canal.
- **Navegação**: itens com `ToolTip` e `AutomationProperties.Name` para o modo compacto.
- **Rodapé do painel**: espaçamento 10 px e botão “Modo TV (F11)” de largura total.

### FakeDvr mais confortável
- Paleta suave e escura por canal, fundo com deriva lenta de baixa amplitude (±9 níveis), 5–7 formas translúcidas
  persistentes com movimento lento (~15 px/s), sem piscar, sem ruído aleatório por quadro e sem troca brusca de cena;
  o número do canal é estático. O resultado continua aleatório por canal/sessão, porém calmo e adequado para
  demonstração em tela grande.

## 3. Recomendações futuras (não incluídas nesta versão)

1. **Seleção de saída/monitor** (`--tv-display N`) usando a API de telas do Avalonia, para mandar o mosaico direto para
   a TV sem depender de espelhamento do sistema operacional.
2. **Perfil de quiosque/TV**: iniciar em `--tv`, conectar automaticamente o primeiro DVR e opcionalmente restaurar layout,
   separado das preferências do modo desktop.
3. **Escala de interface para 4K/1080p** e testes de DPI 125/150% em Wayland/X11; considerar escala automática de fontes
   dos tiles conforme a diagonal/resolução e orçamento de decodificação para 8–16 canais em 4K.
4. **Wallboard**: rotação programada de layouts, relógio/status discreto opcional, títulos persistentes por perfil e
   modo sem interação (cursor sempre oculto, sem barras).
5. **Testes visuais automatizados** para modo TV em 1920×1080/3840×2160 e verificação de contraste/legibilidade;
   validação com leitor de tela na barra lateral e no seletor de layouts.
