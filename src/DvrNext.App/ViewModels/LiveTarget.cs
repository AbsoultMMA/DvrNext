namespace DvrNext.App.ViewModels;

/// <summary>O que uma posição precisa mostrar: tamanho máximo da imagem, limite de quadros por segundo (0 = sem limite) e se deve usar o vídeo secundário.</summary>
public sealed record LiveTarget(int Width, int Height, int Fps = 0, bool Substream = false)
{
    /// <summary>Neste computador o vídeo secundário pesa menos sem a placa.</summary>
    public bool SmallOnCpu { get; init; }
    /// <summary>A placa que desenha a interface converte NV12: o vídeo pode vir nesse formato, bem menor.</summary>
    public bool Compact { get; init; }

    public static LiveTarget Full { get; } = new(1920, 1080);

    private static readonly (int Width, int Height)[] Steps = [(320, 180), (480, 270), (640, 360), (960, 540), (1280, 720), (1920, 1080)];

    /// <summary>
    /// Menor tamanho padrão que ainda enche o espaço do tile, para vídeos de 4:3 a 16:9. São poucos degraus, para
    /// pequenas mudanças da janela não reabrirem o vídeo; até 10% de ampliação não se nota.
    /// </summary>
    public static LiveTarget ForTile(double width, double height, int minimumHeight, int fps = 0, bool substream = false)
    {
        var neededWidth = Math.Min(width, height * 16 / 9) * 0.9;
        var neededHeight = Math.Min(height, width * 3 / 4) * 0.9;
        foreach (var (w, h) in Steps)
            if (h >= minimumHeight && w >= neededWidth && h >= neededHeight) return new LiveTarget(w, h, fps, substream);
        return Full with { Fps = fps, Substream = substream };
    }
}
