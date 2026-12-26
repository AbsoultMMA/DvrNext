using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.OpenGL;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using DvrNext.App.Services;

namespace DvrNext.App.Controls;

/// <summary>Descobre, no primeiro desenho da janela, se a interface usa a placa de vídeo ou o processador. Não desenha nada.</summary>
public sealed class RendererProbe : Control
{
    private bool _done;
    /// <summary>Nome da placa informado pelo driver (null quando o desenho é feito pelo processador) e se ela converte as cores do vídeo.</summary>
    public event Action<string?, bool>? Detected;

    public RendererProbe() { Width = Height = 1; IsHitTestVisible = false; }

    public override void Render(DrawingContext context)
    {
        if (!_done) context.Custom(new Operation(this));
    }

    private void Report(string? renderer, bool convertsColors) => Dispatcher.UIThread.Post(() =>
    {
        if (_done) return;
        _done = true;
        Detected?.Invoke(renderer, convertsColors);
        InvalidateVisual();
    });

    private sealed class Operation(RendererProbe owner) : ICustomDrawOperation
    {
        public Rect Bounds => new(0, 0, 1, 1);
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            // Chamado na thread de desenho; uma falha aqui não pode derrubar a janela.
            try
            {
                if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
                using var lease = feature.Lease();
                if (lease.GrContext is not { } gpu) { owner.Report(null, false); return; }
                var name = gpu.Backend.ToString();
                using (var platform = lease.TryLeasePlatformGraphicsApi())
                    if (platform?.Context is IGlContext gl && gl.GlInterface.Renderer is { Length: > 0 } renderer) name = renderer;
                owner.Report(name, Nv12Image.WorksOn((SkiaSharp.GRContext)gpu));
            }
            catch (Exception ex) { DvrNext.Core.AppLog.Warn("Não foi possível identificar quem desenha a interface.", ex); }
        }
    }
}
