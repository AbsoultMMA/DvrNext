using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App.Services;

/// <summary>Quadro já copiado da thread de interface: BGRA compacto, pronto para ser codificado em segundo plano.</summary>
public sealed record PhotoFrame(byte[] Pixels, int Width, int Height);

/// <summary>Uma foto com os dados que identificam a origem e o horário da gravação exibida.</summary>
public sealed record CapturedPhoto(PhotoFrame Frame, string DeviceName, string ChannelName, DateTime TakenAt);

/// <summary>Ponto pequeno para gravar o PNG; os testes substituem a codificação e a escrita por uma versão falsa.</summary>
public interface IPhotoWriter
{
    Task WriteAsync(string path, PhotoFrame frame, CancellationToken cancellationToken = default);
}

/// <summary>Organiza a pasta, o nome sem caracteres inválidos e a numeração que impede sobrescrever fotos.</summary>
public sealed class CameraPhotoService
{
    private readonly IPhotoWriter _writer;

    public CameraPhotoService(IPhotoWriter writer, string? folder = null)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        Folder = string.IsNullOrWhiteSpace(folder) ? DefaultFolder() : folder;
    }

    public string Folder { get; }

    public static string DefaultFolder()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(pictures))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            pictures = string.IsNullOrWhiteSpace(home) ? AppContext.BaseDirectory : Path.Combine(home, "Pictures");
        }
        return Path.Combine(pictures, "DvrNext");
    }

    /// <summary>Grava em segundo plano e devolve o caminho completo. O quadro já deve estar copiado.</summary>
    public async Task<string> SaveAsync(PhotoFrame frame, string deviceName, string channelName, DateTime takenAt, CancellationToken cancellationToken = default)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.LongLength < (long)frame.Width * frame.Height * 4)
            throw new ArgumentException("O quadro da foto é inválido.", nameof(frame));
        var folder = Folder;
        var baseName = $"{ExportName.Component(deviceName, "Dispositivo")}-{ExportName.Component(channelName, "Canal")}-{takenAt.ToString("yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture)}";
        return await Task.Run(async () =>
        {
            Directory.CreateDirectory(folder);
            for (var attempt = 0; ; attempt++)
            {
                var path = FindAvailablePath(folder, baseName);
                try
                {
                    await _writer.WriteAsync(path, frame, cancellationToken).ConfigureAwait(false);
                    return path;
                }
                catch (IOException) when (attempt < 8 && File.Exists(path))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string FindAvailablePath(string folder, string baseName)
    {
        var path = Path.Combine(folder, baseName + ".png");
        for (var suffix = 2; File.Exists(path); suffix++)
            path = Path.Combine(folder, $"{baseName}-{suffix}.png");
        return path;
    }
}

/// <summary>Codifica o quadro copiado com o encoder PNG do Avalonia e cria o arquivo sem nunca sobrescrever.</summary>
public sealed class PngPhotoWriter : IPhotoWriter
{
    public Task WriteAsync(string path, PhotoFrame frame, CancellationToken cancellationToken = default) =>
        Task.Run(() => Write(path, frame), cancellationToken);

    private static void Write(string path, PhotoFrame frame)
    {
        using var bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var locked = bitmap.Lock())
        {
            var rowBytes = frame.Width * 4;
            for (var y = 0; y < frame.Height; y++)
                Marshal.Copy(frame.Pixels, y * rowBytes, locked.Address + y * locked.RowBytes, rowBytes);
        }
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
    }
}

/// <summary>Copia o conteúdo de um WriteableBitmap reutilizado para memória própria na thread de interface.</summary>
public static class PhotoCapture
{
    public static PhotoFrame? Copy(IImage? image)
    {
        if (image is Nv12Image video)
        {
            return video.Capture();
        }
        if (image is not WriteableBitmap bitmap) return null;
        var width = bitmap.PixelSize.Width;
        var height = bitmap.PixelSize.Height;
        if (width <= 0 || height <= 0) return null;
        var rowBytes = checked(width * 4);
        var pixels = new byte[checked(rowBytes * height)];
        using var locked = bitmap.Lock();
        for (var y = 0; y < height; y++)
            Marshal.Copy(locked.Address + y * locked.RowBytes, pixels, y * rowBytes, rowBytes);
        return new PhotoFrame(pixels, width, height);
    }
}
