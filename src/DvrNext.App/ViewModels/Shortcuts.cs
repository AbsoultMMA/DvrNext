namespace DvrNext.App.ViewModels;

public sealed record Shortcut(string Keys, string Text);
public sealed record ShortcutGroup(string Title, IReadOnlyList<Shortcut> Items);

/// <summary>Lista mostrada em F1. Ao mudar um atalho, mude aqui também.</summary>
public static class Shortcuts
{
    public static IReadOnlyList<ShortcutGroup> General { get; } =
    [
        new("Em qualquer tela",
        [
            new("Ctrl + 1 a 5", "Trocar de página, na ordem do menu"),
            new("S", "Salvar foto (Ao vivo e Gravações)"),
            new("F11", "Tela cheia"),
            new("Esc", "Fechar a janela ou voltar"),
            new("F1", "Abrir esta lista"),
        ]),
        new("Linha do tempo das gravações",
        [
            new("← →", "Voltar ou avançar"),
            new("Home / End", "Ir ao começo ou ao fim"),
        ]),
    ];

    public static IReadOnlyList<ShortcutGroup> Cameras { get; } =
    [
        new("Lista de câmeras",
        [
            new("↑ ↓", "Andar pela lista"),
            new("Enter", "Abrir a câmera"),
            new("← →", "Fechar ou abrir o equipamento"),
            new("Shift + F10", "Mais opções"),
        ]),
        new("Vídeos ao vivo",
        [
            new("Setas", "Escolher o vídeo"),
            new("Enter", "Ampliar ou voltar"),
            new("Shift + F10", "Mais opções"),
        ]),
    ];
}
