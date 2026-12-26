using DvrNext.Core;

namespace DvrNext.Media;

public static class MediaThreads
{
    /// <summary>
    /// Cada FFmpeg pode prender duas threads na leitura das saídas, e são até 64 câmeras, mais testes e gravações. O .NET
    /// só passa do número de núcleos aos poucos: sem esta reserva, o repasse do vídeo parava e as câmeras caíam juntas ao
    /// abrir. É um limite, não um gasto: as threads só nascem quando há trabalho.
    /// </summary>
    internal const int Minimum = 256;

    public static void Reserve()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        if (workers < Minimum && !ThreadPool.SetMinThreads(Minimum, io)) AppLog.Warn("Não foi possível reservar threads para o vídeo.");
    }
}
