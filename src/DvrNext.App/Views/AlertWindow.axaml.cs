using Avalonia;
using Avalonia.Controls;
using DvrNext.App.Controls;

namespace DvrNext.App.Views;

/// <summary>
/// Aviso no canto da tela enquanto o DvrNext está minimizado ou na bandeja. Fica até alguém fechar, porque uma falha de
/// gravação pode acontecer sem ninguém na frente do computador. Não tira o foco do que a pessoa está fazendo.
/// </summary>
public partial class AlertWindow : Window
{
    private const int Gap = 16;

    public AlertWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
        OpenButton.Click += (_, _) => { OpenRequested?.Invoke(); Close(); };
        SizeChanged += (_, _) => PlaceInCorner();
        Opened += (_, _) => PlaceInCorner();
    }

    public event Action? OpenRequested;

    public void Set(string message, bool error)
    {
        Heading.Text = $"{(error ? "Atenção com a gravação" : "Gravação normalizada")} · {DateTime.Now:HH:mm}";
        Message.Text = message;
        Mark.Kind = error ? MarkKind.Error : MarkKind.Ok;
    }

    private void PlaceInCorner()
    {
        if ((Screens.Primary ?? Screens.All.FirstOrDefault()) is not { } screen) return;
        var area = screen.WorkingArea;
        Position = new PixelPoint(area.Right - (int)Math.Ceiling((Bounds.Width + Gap) * screen.Scaling), area.Bottom - (int)Math.Ceiling((Bounds.Height + Gap) * screen.Scaling));
    }
}
