using Avalonia;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using DvrNext.Core;
using DvrNext.Media;
using SkiaSharp;

namespace DvrNext.App.Services;

/// <summary>
/// Vídeo em NV12 desenhado direto do buffer do decoder. São 1,5 byte por ponto em vez de 4, sem cópia na thread da
/// interface, e a placa converte as cores. Se ela não servir, a conversão é feita aqui mesmo.
/// </summary>
internal sealed class Nv12Image(VideoFrameBuffer frames, int width, int height) : IImage, IDisposable
{
    // Os mesmos coeficientes de Nv12Colors, para foto e tela terem a mesma cor.
    private const string Shader = """
        uniform shader luma;
        uniform shader chroma;
        uniform float4 scale;
        uniform float4 matrix;
        half4 main(float2 p) {
            float y = (float(luma.eval(p).r) - scale.x) * scale.y;
            float2 c = (float2(chroma.eval(p).rg) - 0.50196078) * scale.z;
            float3 rgb = float3(y + matrix.x * c.y, y - matrix.y * c.x - matrix.z * c.y, y + matrix.w * c.x);
            return half4(half3(clamp(rgb, 0.0, 1.0)), 1.0);
        }
        """;
    private static readonly Lazy<SKRuntimeEffect?> Effect = new(() =>
    {
        try
        {
            var effect = SKRuntimeEffect.CreateShader(Shader, out var errors);
            if (effect is null) AppLog.Warn("A conversão de cores na placa não foi aceita: " + errors);
            return effect;
        }
        catch (Exception ex) { AppLog.Warn("A conversão de cores na placa não está disponível.", ex); return null; }
    });

    private readonly object _gate = new();
    private SKImage? _luma, _chroma, _converted;
    private FrameInfo _shown;
    private bool _disposed;

    public VideoFrameBuffer Frames => frames;
    public Size Size => new(width, height);
    /// <summary>Usado pelos testes para conferir que a imagem foi descartada.</summary>
    internal bool IsDisposed { get { lock (_gate) return _disposed; } }
    /// <summary>Usado pelos testes para conferir que nenhuma imagem nativa ficou presa.</summary>
    internal bool HasNativeImages { get { lock (_gate) return _luma is not null || _chroma is not null || _converted is not null; } }

    internal void RefreshForTest(bool onCard)
    {
        lock (_gate)
        {
            if (_disposed) return;
            Load(onCard);
        }
    }

    /// <summary>Foto da última versão desenhada, não do quadro mais recente que o decoder já publicou.</summary>
    public PhotoFrame? Capture()
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (_converted is not null) return ReadPhoto(_converted, SKColorType.Bgra8888, _shown.Width, _shown.Height);
            if (_luma is null || _chroma is null || _shown.Width <= 1 || _shown.Height <= 1) return _shown.Width == 0 ? LatestPhoto() : null;
            var luma = ReadPixels(_luma, SKColorType.Gray8, _shown.Width, _shown.Height);
            var chroma = ReadPixels(_chroma, SKColorType.Rg88, _shown.Width / 2, _shown.Height / 2);
            if (luma is null || chroma is null) return null;
            var nv12 = new byte[_shown.Width * _shown.Height * 3 / 2];
            luma.CopyTo(nv12, 0); chroma.CopyTo(nv12, _shown.Width * _shown.Height);
            return new PhotoFrame(Nv12Colors.ToBgra(nv12, _shown.Width, _shown.Height, _shown.Color), _shown.Width, _shown.Height);
        }
    }

    /// <summary>Antes do primeiro desenho ainda não há imagem na tela; o quadro mais recente é o que será mostrado.</summary>
    private PhotoFrame? LatestPhoto()
    {
        if (frames.Peek() is not { Color: not FrameColor.Bgra } info) return null;
        var nv12 = new byte[info.ByteCount];
        if (!frames.CopyLatest(nv12, out var copied) || copied.Version != info.Version) return null;
        return new PhotoFrame(Nv12Colors.ToBgra(nv12, copied.Width, copied.Height, copied.Color), copied.Width, copied.Height);
    }

    private static PhotoFrame? ReadPhoto(SKImage image, SKColorType type, int width, int height) => ReadPixels(image, type, width, height) is { } pixels ? new PhotoFrame(pixels, width, height) : null;

    private static byte[]? ReadPixels(SKImage image, SKColorType type, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var info = new SKImageInfo(width, height, type, SKAlphaType.Opaque);
        var bytes = new byte[info.BytesSize];
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { return image.ReadPixels(info, handle.AddrOfPinnedObject(), info.RowBytes) ? bytes : null; }
        finally { handle.Free(); }
    }

    public void Draw(DrawingContext context, Rect sourceRect, Rect destRect) => context.Custom(new Operation(this, destRect));

    private void Draw(SKCanvas canvas, bool gpu, SKRect target)
    {
        lock (_gate)
        {
            // Depois de descartada, a imagem pode ter sido substituída no FrameBitmap: não desenha nada.
            if (_disposed) return;
            var onCard = gpu && Effect.Value is not null;
            if (frames.Peek() is { } latest && (latest.Version != _shown.Version || (onCard ? _luma : _converted) is null)) Load(onCard);
            if (onCard) { if (_luma is not null && _chroma is not null) DrawPlanes(canvas, target, _luma, _chroma, _shown.Color); }
            else if (_converted is not null) canvas.DrawImage(_converted, target, new SKSamplingOptions(SKFilterMode.Linear));
        }
    }

    private void Load(bool onCard) => frames.Read((data, info) =>
    {
        if (_disposed || info.Color == FrameColor.Bgra || info.Width != width || info.Height != height) return;
        ReleaseImages();
        if (onCard) (_luma, _chroma) = Planes(data, width, height);
        else _converted = Image(Nv12Colors.ToBgra(data, width, height, info.Color), 0, new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        _shown = info;
    });

    /// <summary>Libera as imagens nativas. Quem chama deve segurar _gate; a imagem não deve ser usada de novo depois.</summary>
    private void ReleaseImages()
    {
        _luma?.Dispose(); _chroma?.Dispose(); _converted?.Dispose();
        (_luma, _chroma, _converted) = (null, null, null);
    }

    /// <summary>Descarta as imagens nativas. Chamar na thread de interface, depois de soltar a imagem exibida.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _shown = default;
            ReleaseImages();
        }
    }

    private static (SKImage Luma, SKImage Chroma) Planes(byte[] data, int width, int height) =>
        (Image(data, 0, new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque)),
            Image(data, width * height, new SKImageInfo(width / 2, height / 2, SKColorType.Rg88, SKAlphaType.Opaque)));

    private static SKImage Image(byte[] data, int offset, SKImageInfo info) =>
        SKImage.FromPixelCopy(info, data.AsSpan(offset, info.BytesSize), info.RowBytes);

    private static void DrawPlanes(SKCanvas canvas, SKRect target, SKImage luma, SKImage chroma, FrameColor color)
    {
        var effect = Effect.Value!;
        var c = Nv12Colors.For(color);
        SKShader Plane(SKImage image) => image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear),
            SKMatrix.CreateScaleTranslation(target.Width / image.Width, target.Height / image.Height, target.Left, target.Top));
        using var y = Plane(luma);
        using var uv = Plane(chroma);
        var uniforms = new SKRuntimeEffectUniforms(effect)
        {
            ["scale"] = new[] { c.Black / 255f, c.LumaScale, c.ChromaScale, 0f },
            ["matrix"] = new[] { c.RedV, c.GreenU, c.GreenV, c.BlueU },
        };
        var children = new SKRuntimeEffectChildren(effect) { ["luma"] = y, ["chroma"] = uv };
        using var shader = effect.ToShader(uniforms, children);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(target, paint);
    }

    /// <summary>Desenha um padrão conhecido na placa e confere as cores: driver com defeito pode errar sem avisar. Chamar na thread de desenho.</summary>
    public static bool WorksOn(GRContext gpu)
    {
        using var surface = SKSurface.Create(gpu, false, CheckInfo);
        return surface is not null && ConvertsWell(surface);
    }

    internal static readonly SKImageInfo CheckInfo = new(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul);

    internal static bool ConvertsWell(SKSurface surface)
    {
        if (Effect.Value is null) return false;
        var info = CheckInfo;
        var size = info.Width;
        var data = new byte[size * size * 3 / 2];
        for (var y = 0; y < size; y++) for (var x = 0; x < size; x++) data[y * size + x] = (byte)(30 + x * 3 + y * 3);
        for (var i = 0; i < size * size / 2; i += 2) { data[size * size + i] = (byte)(i % size < size / 2 ? 90 : 170); data[size * size + i + 1] = (byte)(i < size * size / 4 ? 100 : 160); }
        var (luma, chroma) = Planes(data, size, size);
        using (luma) using (chroma) DrawPlanes(surface.Canvas, new SKRect(0, 0, size, size), luma, chroma, FrameColor.Bt601);
        using var result = new SKBitmap(info);
        if (!surface.ReadPixels(info, result.GetPixels(), info.RowBytes, 0, 0)) return false;
        var expected = Nv12Colors.ToBgra(data, size, size, FrameColor.Bt601);
        // Longe das trocas de cor, onde a placa mistura os vizinhos.
        foreach (var x in new[] { 4, 11, 20, 27 })
            foreach (var y in new[] { 4, 11, 20, 27 })
            {
                var got = result.GetPixel(x, y); var at = (y * size + x) * 4;
                if (Math.Abs(got.Blue - expected[at]) > 6 || Math.Abs(got.Green - expected[at + 1]) > 6 || Math.Abs(got.Red - expected[at + 2]) > 6) return false;
            }
        return true;
    }

    private sealed class Operation(Nv12Image image, Rect target) : ICustomDrawOperation
    {
        private static int _logged;
        public Rect Bounds => target;
        public bool HitTest(Point p) => target.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        // A imagem é compartilhada com o FrameBitmap; quem a descarta é o dono, não a operação de desenho.
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            try
            {
                if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
                using var lease = feature.Lease();
                image.Draw(lease.SkCanvas, lease.GrContext is not null, target.ToSKRect());
            }
            catch (Exception ex) { if (Interlocked.Exchange(ref _logged, 1) == 0) AppLog.Error("Falha ao desenhar o vídeo.", ex); }
        }
    }
}
