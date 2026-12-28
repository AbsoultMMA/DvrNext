using Avalonia.Media.Imaging;
using DvrNext.App.Services;
using DvrNext.Media;

namespace DvrNext.Tests;

/// <summary>Confere que os bitmaps nativos do vídeo são liberados quando saem da tela, sem quebrar a foto.</summary>
public sealed class AppMemoryTests
{
    private const int Width = 16, Height = 16;

    private static byte[] Nv12Frame(int width, int height, byte luma)
    {
        var bytes = new byte[width * height * 3 / 2];
        Array.Fill(bytes, luma, 0, width * height);
        Array.Fill(bytes, (byte)128, width * height, width * height / 2);
        return bytes;
    }

    private static byte[] PublishNv12(VideoFrameBuffer frames, int width, int height, byte luma)
    {
        var frame = Nv12Frame(width, height, luma);
        frame.CopyTo(frames.GetBackBuffer(frame.Length), 0);
        frames.Publish(width, height, 1, FrameColor.Bt601);
        return frame;
    }

    private static void PublishBgra(VideoFrameBuffer frames, int width, int height, byte shade)
    {
        var buffer = frames.GetBackBuffer(width * height * 4);
        Array.Fill(buffer, shade);
        frames.Publish(width, height, 1, FrameColor.Bgra);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nv12_photo_keeps_working_before_dispose_and_afterwards_nothing_native_is_used(bool onCard)
    {
        var source = new VideoFrameBuffer();
        var frame = PublishNv12(source, Width, Height, 40);
        var image = new Nv12Image(source, Width, Height);

        // Antes do primeiro desenho a foto já usa o quadro mais recente.
        var latest = Assert.IsType<PhotoFrame>(PhotoCapture.Copy(image));
        Assert.Equal(Nv12Colors.ToBgra(frame, Width, Height, FrameColor.Bt601), latest.Pixels);

        image.RefreshForTest(onCard);
        Assert.True(image.HasNativeImages);
        var photo = Assert.IsType<PhotoFrame>(PhotoCapture.Copy(image));
        Assert.Equal((Width, Height), (photo.Width, photo.Height));
        Assert.Equal(Nv12Colors.ToBgra(frame, Width, Height, FrameColor.Bt601), photo.Pixels);

        image.Dispose();
        Assert.True(image.IsDisposed);
        Assert.False(image.HasNativeImages);
        Assert.Null(PhotoCapture.Copy(image));
        Assert.Null(image.Capture());
        // Recarregar depois do descarte não pode tocar as imagens nativas já liberadas.
        image.RefreshForTest(onCard);
        Assert.False(image.HasNativeImages);
        Assert.Null(image.Capture());
        image.Dispose();
        Assert.True(image.IsDisposed);
    }

    [Fact]
    public void Frame_bitmap_replaces_and_disposes_the_previous_nv12_image()
    {
        var source = new VideoFrameBuffer();
        var firstFrame = PublishNv12(source, Width, Height, 20);
        var picture = new FrameBitmap();
        try
        {
            Assert.NotNull(picture.Pull(source));
            var first = Assert.IsType<Nv12Image>(picture.Bitmap);
            first.RefreshForTest(false);
            Assert.Equal(Nv12Colors.ToBgra(firstFrame, Width, Height, FrameColor.Bt601), Assert.IsType<PhotoFrame>(PhotoCapture.Copy(first)).Pixels);

            // Um quadro novo do mesmo tamanho continua usando a mesma imagem, sem descartá-la.
            var secondFrame = PublishNv12(source, Width, Height, 200);
            Assert.NotNull(picture.Pull(source));
            Assert.Same(first, picture.Bitmap);
            first.RefreshForTest(false);
            Assert.Equal(Nv12Colors.ToBgra(secondFrame, Width, Height, FrameColor.Bt601), Assert.IsType<PhotoFrame>(PhotoCapture.Copy(first)).Pixels);

            // Outra resolução troca a imagem e libera a anterior.
            PublishNv12(source, 32, 16, 100);
            Assert.NotNull(picture.Pull(source));
            var second = Assert.IsType<Nv12Image>(picture.Bitmap);
            Assert.NotSame(first, second);
            Assert.True(first.IsDisposed);
            Assert.False(first.HasNativeImages);
            Assert.Null(PhotoCapture.Copy(first));
            second.RefreshForTest(false);
            var photo = Assert.IsType<PhotoFrame>(PhotoCapture.Copy(second));
            Assert.Equal((32, 16), (photo.Width, photo.Height));

            // Reset libera a imagem atual, mas o FrameBitmap pode ser usado de novo.
            picture.Reset();
            Assert.Null(picture.Bitmap);
            Assert.True(second.IsDisposed);
            Assert.False(second.HasNativeImages);
            Assert.Null(PhotoCapture.Copy(second));
            PublishNv12(source, 8, 8, 50);
            Assert.NotNull(picture.Pull(source));
            var third = Assert.IsType<Nv12Image>(picture.Bitmap);
            Assert.NotSame(second, third);
            third.RefreshForTest(false);
            Assert.NotNull(PhotoCapture.Copy(third));
        }
        finally { picture.Dispose(); }
    }

    [Fact]
    public void Frame_bitmap_keeps_the_old_picture_until_the_new_source_publishes_a_frame()
    {
        var oldSource = new VideoFrameBuffer();
        PublishNv12(oldSource, Width, Height, 20);
        var newSource = new VideoFrameBuffer();
        var picture = new FrameBitmap();
        try
        {
            Assert.NotNull(picture.Pull(oldSource));
            var oldImage = Assert.IsType<Nv12Image>(picture.Bitmap);
            oldImage.RefreshForTest(false);
            Assert.NotNull(PhotoCapture.Copy(oldImage));

            // O decoder novo ainda não publicou: a imagem anterior continua na tela e não é descartada.
            Assert.Null(picture.Pull(newSource));
            Assert.Same(oldImage, picture.Bitmap);
            Assert.False(oldImage.IsDisposed);

            var newFrame = PublishNv12(newSource, Width, Height, 180);
            Assert.NotNull(picture.Pull(newSource));
            var newImage = Assert.IsType<Nv12Image>(picture.Bitmap);
            Assert.NotSame(oldImage, newImage);
            Assert.True(oldImage.IsDisposed);
            Assert.False(oldImage.HasNativeImages);
            Assert.Null(PhotoCapture.Copy(oldImage));
            newImage.RefreshForTest(false);
            Assert.Equal(Nv12Colors.ToBgra(newFrame, Width, Height, FrameColor.Bt601), Assert.IsType<PhotoFrame>(PhotoCapture.Copy(newImage)).Pixels);
        }
        finally { picture.Dispose(); }
    }

    [Fact]
    public void Frame_bitmap_replaces_and_disposes_bgra_bitmaps_when_the_size_changes()
    {
        Avalonia.Skia.SkiaPlatform.Initialize();
        var source = new VideoFrameBuffer();
        PublishBgra(source, 8, 8, 0x30);
        var picture = new FrameBitmap();
        try
        {
            Assert.NotNull(picture.Pull(source));
            var first = Assert.IsType<WriteableBitmap>(picture.Bitmap);

            // Mesmo tamanho: o bitmap é reaproveitado, sem descartar o que está na tela.
            PublishBgra(source, 8, 8, 0x60);
            Assert.NotNull(picture.Pull(source));
            Assert.Same(first, picture.Bitmap);

            // Tamanho novo: troca o bitmap e descarta o anterior (Avalonia 12: Bitmap é IDisposable).
            PublishBgra(source, 16, 8, 0x90);
            Assert.NotNull(picture.Pull(source));
            var second = Assert.IsType<WriteableBitmap>(picture.Bitmap);
            Assert.NotSame(first, second);
            Assert.Throws<ObjectDisposedException>(() => { _ = first.PixelSize; });

            picture.Reset();
            Assert.Null(picture.Bitmap);
            Assert.Throws<ObjectDisposedException>(() => { _ = second.PixelSize; });
        }
        finally { picture.Dispose(); }
    }

    [Fact]
    public void Disposed_frame_bitmap_releases_its_picture_and_ignores_later_frames()
    {
        var source = new VideoFrameBuffer();
        PublishNv12(source, Width, Height, 20);
        var picture = new FrameBitmap();
        Assert.NotNull(picture.Pull(source));
        var shown = Assert.IsType<Nv12Image>(picture.Bitmap);
        shown.RefreshForTest(false);
        Assert.True(shown.HasNativeImages);

        picture.Dispose();
        Assert.Null(picture.Bitmap);
        Assert.True(shown.IsDisposed);
        Assert.False(shown.HasNativeImages);
        Assert.Null(PhotoCapture.Copy(shown));

        // Um quadro que chegue depois do descarte não volta a alocar imagem nativa.
        PublishNv12(source, 32, 16, 90);
        Assert.Null(picture.Pull(source));
        Assert.Null(picture.Bitmap);
        picture.Dispose();
    }
}
