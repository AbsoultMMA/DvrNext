using DvrNext.Core;

namespace DvrNext.App.ViewModels;

/// <summary>Política de espera e monitoramento do vídeo ao vivo. Os tempos podem ser reduzidos nos testes.</summary>
public sealed record LiveStreamPolicy
{
    public static LiveStreamPolicy Default { get; } = new();

    public TimeSpan FirstFrameTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan FrozenFrameTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan HealthyResetAfter { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Tempo com a janela minimizada até suspender os vídeos ao vivo.</summary>
    public TimeSpan MinimizedSuspendAfter { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Tempo sem aparecer em nenhuma tela (outra página ou outra câmera ampliada) até suspender o vídeo.</summary>
    public TimeSpan HiddenSuspendAfter { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Espera antes de reabrir o vídeo maior, como ao ampliar, ou mais leve. Aumentar é rápido; diminuir não tem pressa.</summary>
    public TimeSpan GrowAfter { get; init; } = TimeSpan.FromMilliseconds(700);
    public TimeSpan ShrinkAfter { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan MainQualityRetryInterval { get; init; } = TimeSpan.FromMinutes(10);
    public IReadOnlyList<TimeSpan> SlowRetryDelays { get; init; } =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5)];
    public Func<uint, TimeSpan> FailureRetryDelay { get; init; } = Mosaic.RetryDelay;
    public TimeSpan DevicePollInterval { get; init; } = TimeSpan.FromMilliseconds(80);
    public Func<double> JitterSample { get; init; } = () => Random.Shared.NextDouble();

    /// <summary>Depois da quarta falha, repete a espera de cinco minutos indefinidamente.</summary>
    public TimeSpan SlowRetryDelay(int failureNumber)
    {
        var delays = SlowRetryDelays.Count > 0 ? SlowRetryDelays : Default.SlowRetryDelays;
        return delays[Math.Clamp(failureNumber, 1, delays.Count) - 1];
    }

    public bool MainQualityRetryDue(TimeSpan sinceLastMainAttempt) => sinceLastMainAttempt >= MainQualityRetryInterval;

    public TimeSpan AddJitter(TimeSpan delay) => AddJitter(delay, JitterSample());

    /// <summary>Acrescenta de 0% a 20% à espera, sem mudar a base de Mosaic.RetryDelay.</summary>
    public static TimeSpan AddJitter(TimeSpan delay, double sample)
    {
        if (!double.IsFinite(sample)) sample = 0;
        sample = Math.Clamp(sample, 0, 1);
        return TimeSpan.FromTicks((long)Math.Round(delay.Ticks * (1 + 0.2 * sample)));
    }
}
