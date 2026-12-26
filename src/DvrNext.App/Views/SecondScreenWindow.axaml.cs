using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.App.Views;

/// <summary>Espelho das câmeras no segundo monitor. Desenha os mesmos quadros já decodificados para a janela principal.</summary>
public partial class SecondScreenWindow : Window
{
    private static readonly Cursor Arrow = new(StandardCursorType.Arrow);
    private static readonly Cursor Hidden = new(StandardCursorType.None);
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _closingByApp;

    public SecondScreenWindow()
    {
        InitializeComponent();
        _idle.Tick += (_, _) => { _idle.Stop(); Hint.IsVisible = false; Cursor = Hidden; };
        PointerMoved += (_, _) => WakeUp();
        PointerPressed += (_, e) => { if (e.ClickCount == 2) Vm?.CloseSecondScreen(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { Vm?.CloseSecondScreen(); e.Handled = true; } };
        Closing += (_, e) =>
        {
            // Alt+F4 ou fechar pelo sistema vale como fechar a segunda tela; o app decide quando ela some.
            if (_closingByApp || e.CloseReason != WindowCloseReason.WindowClosing) return;
            e.Cancel = true;
            Dispatcher.UIThread.Post(() => Vm?.CloseSecondScreen());
        };
        Closed += (_, _) => _idle.Stop();
        Mosaic.SizeChanged += (_, e) => Vm?.SetSecondScreenArea(e.NewSize.Width * RenderScaling, e.NewSize.Height * RenderScaling);
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void WakeUp()
    {
        Hint.IsVisible = true;
        Cursor = Arrow;
        _idle.Stop();
        _idle.Start();
    }

    /// <summary>Abre ocupando o monitor inteiro. Sem monitor indicado (só nos testes visuais), abre como janela comum.</summary>
    public void Open(Screen? screen)
    {
        Position = screen?.Bounds.Position ?? new PixelPoint(40, 40);
        SyncTiles();
        Show();
        if (screen is not null) { Position = screen.Bounds.Position; WindowState = WindowState.FullScreen; }
        WakeUp();
    }

    /// <summary>Cria só as posições do formato em uso; a visibilidade não depende de câmera ampliada na janela principal.</summary>
    public void SyncTiles()
    {
        if (Vm is not { } vm) return;
        while (Mosaic.Children.Count < Math.Min(vm.LayoutSize, vm.Slots.Count))
            Mosaic.Children.Add(new LiveTileView(mirror: true) { DataContext = vm.Slots[Mosaic.Children.Count] });
        // Prioridade acima da ligação do tile com a janela principal, que esconde os outros ao ampliar uma câmera.
        for (var i = 0; i < Mosaic.Children.Count; i++) Mosaic.Children[i].SetValue(IsVisibleProperty, i < vm.LayoutSize, BindingPriority.Animation);
    }

    public void InvalidateVideo(int index)
    {
        if (index < Mosaic.Children.Count) ((LiveTileView)Mosaic.Children[index]).InvalidateVideo();
    }

    public void CloseByApp()
    {
        _closingByApp = true;
        Close();
    }
}
