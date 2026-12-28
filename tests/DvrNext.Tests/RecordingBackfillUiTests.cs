using DvrNext.Core;

namespace DvrNext.Tests;

/// <summary>Campos de completar falhas na página Gravar.</summary>
public partial class AppFlowTests
{
    [Fact]
    public async Task Recording_page_saves_backfill_days_and_triggers_manual_backfill()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        SeedLocal(db, 1, "test-only", "Entrada");
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "gravacoes");
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        var page = vm.LocalRecording;
        Assert.Equal("0", page.BackfillDays);
        Assert.Equal("Desligado.", page.BackfillText);
        // Sem ativar e salvar, o botão só avisa em vez de consultar o DVR.
        page.BackfillNowCommand.Execute(null);
        Assert.Contains("Ative", page.Message);
        page.Folder = folder; page.MinFreeGb = "2"; page.BackfillDays = "3";
        await page.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Salvo.", page.Message);
        using (var store = DvrNextStore.Open(db))
            Assert.Equal(3, RecordingSettings.Parse(store.GetSetting(RecordingSettings.StoreKey)).BackfillDays);
        Assert.False(page.HasUnsavedChanges);
        Assert.Equal("3", page.BackfillDays);
        // Fora da faixa aceita, não salva e explica o limite.
        page.BackfillDays = "999";
        await page.SaveCommand.ExecuteAsync(null);
        Assert.Contains("Completar falhas do DVR", page.Message);
    }
}
