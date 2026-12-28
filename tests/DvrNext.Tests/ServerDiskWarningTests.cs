using DvrNext.Server;

namespace DvrNext.Tests;

/// <summary>Aviso prévio de disco ficando sem espaço (antes de a gravação parar).</summary>
public class ServerDiskWarningTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void Disk_space_warning_fires_five_gb_before_the_minimum_and_recovers_above_it()
    {
        var low = AlertService.DiskSpaceCondition(24 * Gb, null, 20);
        Assert.NotNull(low);
        Assert.True(low!.Bad);
        Assert.Contains("ficando sem espaço", low.Problem);
        Assert.Contains("24", low.Problem.Replace(',', '.'));
        Assert.Contains("voltou ao normal", low.Recovered);

        var fine = AlertService.DiskSpaceCondition(26 * Gb, null, 20);
        Assert.NotNull(fine);
        Assert.False(fine!.Bad);

        Assert.Null(AlertService.DiskSpaceCondition(10 * Gb, "Disco quase cheio: 10 GB livres.", 20));
        Assert.Null(AlertService.DiskSpaceCondition(null, null, 20));
    }

    [Fact]
    public void Disk_space_alert_waits_for_the_delay_and_sends_recovery_only_after_using_again()
    {
        var now = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
        var low = AlertService.DiskSpaceCondition(24 * Gb, null, 20)!;
        var fine = AlertService.DiskSpaceCondition(26 * Gb, null, 20)!;
        var tracker = new AlertTracker();
        Assert.Empty(tracker.Step(now, new Dictionary<string, AlertCondition> { ["disco-pouco"] = low }, TimeSpan.FromMinutes(3)));
        Assert.Equal(low.Problem, Assert.Single(tracker.Step(now.AddMinutes(3), new Dictionary<string, AlertCondition> { ["disco-pouco"] = low }, TimeSpan.FromMinutes(3))));
        Assert.Empty(tracker.Step(now.AddMinutes(6), new Dictionary<string, AlertCondition> { ["disco-pouco"] = low }, TimeSpan.FromMinutes(3)));
        Assert.Empty(tracker.Step(now.AddMinutes(7), new Dictionary<string, AlertCondition> { ["disco-pouco"] = fine }, TimeSpan.FromMinutes(3)));
        Assert.Equal(fine.Recovered, Assert.Single(tracker.Step(now.AddMinutes(10), new Dictionary<string, AlertCondition> { ["disco-pouco"] = fine }, TimeSpan.FromMinutes(3))));
    }
}
