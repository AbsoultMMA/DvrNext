using System.Globalization;
using System.Text.Json;
using DvrNext.Core;

namespace DvrNext.Server;

/// <summary>Question: a cópia tem limites que apagariam gravações, e nada mudou ainda.</summary>
public sealed record RestoreResult(int Devices, DateTime Taken, string? Question = null);

/// <summary>Cópia do servidor inteiro num arquivo para guardar fora dele, e a volta a partir dela.</summary>
public sealed partial class ServerState
{
    /// <summary>Quando alguém baixou a última cópia deste cadastro.</summary>
    public DateTime? CopyTaken { get { lock (_gate) return _config.CopyTaken; } }

    /// <summary>As senhas saem da proteção deste computador e passam para a do arquivo; por isso a senha do administrador é pedida de novo.</summary>
    public string ExportCopy(string password)
    {
        if (password.Length < DeviceTransfer.MinimumPassword) throw new ServerException($"Use uma senha de {DeviceTransfer.MinimumPassword} letras ou mais no arquivo.");
        ServerBackupContent content;
        lock (_gate)
        {
            _config.CopyTaken = DateTime.Now;
            var config = Access.Locked(() => JsonSerializer.Deserialize<ServerConfig>(JsonSerializer.Serialize(_config))!);
            config.Sessions = [];
            config.Alerts.TelegramToken = Alerting.RevealOrEmpty(config.Alerts.TelegramToken);
            config.Alerts.SmtpPassword = Alerting.RevealOrEmpty(config.Alerts.SmtpPassword);
            content = new ServerBackupContent(ServerHost.Version, DateTime.Now, [.. _devices.Select(d => new NumberedDevice(d.Id, d.Config, _store.Password(d.Id)))], JsonSerializer.Serialize(config), _recording.Serialize());
        }
        var file = ServerBackup.Export(content, password);
        SaveConfig();
        return file;
    }

    /// <summary>
    /// Troca tudo pelo conteúdo da cópia: DVRs, telas, TVs, contas, avisos, gravação e a senha do administrador. As gravações
    /// no disco não mudam. O cadastro de agora fica guardado na pasta das cópias.
    /// <paramref name="copyLimits"/> só importa quando os limites da cópia apagariam gravações: sem resposta, volta a pergunta;
    /// falso mantém os limites deste servidor.
    /// </summary>
    public RestoreResult RestoreCopy(string text, string password, bool? copyLimits = null)
    {
        ServerBackupContent content; ServerConfig next; RecordingSettings recording;
        try
        {
            content = ServerBackup.Import(text, password);
            next = JsonSerializer.Deserialize<ServerConfig>(content.Server) ?? throw new JsonException();
            recording = RecordingSettings.Parse(content.Recording);
        }
        catch (DeviceTransferException ex) { throw new ServerException(ex.Message); }
        catch (JsonException) { throw new ServerException("Este arquivo não é uma cópia de servidor do DvrNext."); }
        // Sem a senha, qualquer um na rede poderia criar uma e virar administrador.
        if (string.IsNullOrEmpty(next.PasswordHash)) throw new ServerException("Esta cópia não tem a senha do administrador.");
        if (!AccessControl.IsValidHash(next.PasswordHash)) throw new ServerException("A senha do administrador desta cópia não pôde ser lida.");
        next.Alerts ??= new(); next.Tvs ??= []; next.Views ??= []; next.Users ??= []; next.AppCameras ??= []; next.Sessions = [];
        var restoredDevices = content.Devices.Select(d => new Device(d.Id, d.Config)).ToList();
        ServerConfigSanitizer.Normalize(next, restoredDevices, plainSecrets: true);
        next.Alerts.TelegramToken = Alerting.Protect(next.Alerts.TelegramToken); next.Alerts.SmtpPassword = Alerting.Protect(next.Alerts.SmtpPassword);
        next.CopyTaken = content.Taken;
        recording.Folder = _options.RecordingsDirectory;
        ServerConfigSanitizer.NormalizeRecording(recording, restoredDevices);
        if (copyLimits != true && LossFrom(recording) is { } loss)
        {
            if (copyLimits is null) return new(content.Devices.Count, content.Taken, loss);
            var here = Recording;
            recording.RetentionDays = here.RetentionDays; recording.MaxGb = here.MaxGb; recording.MinFreeGb = here.MinFreeGb;
            recording.CompactAfterDays = here.CompactAfterDays; recording.CompactAnalyze = here.CompactAnalyze;
        }
        long[] changed;
        lock (_gate)
        {
            try { DatabaseBackup.SaveBeforeReplace(_options.DatabasePath, DateTime.Now); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { throw new ServerException("Não foi possível guardar o cadastro atual antes da troca. Nada mudou. Confira o espaço em disco."); }
            _store.ReplaceAll(content.Devices, new Dictionary<string, string> { ["server"] = JsonSerializer.Serialize(next), [RecordingSettings.StoreKey] = recording.Serialize() });
            changed = [.. _devices.Select(d => d.Id).Union(content.Devices.Select(d => d.Id))];
            _devices = _store.List();
            _recording = recording;
            Access.Replace(next);
        }
        KeepCopy(changed: true);
        foreach (var id in changed) { Hub.ResetDevice(id); Recorder.RestartDevice(id); }
        Recorder.Apply(Recording, Devices);
        Alerting.UpdateMotion();
        AppLog.Warn($"Servidor restaurado da cópia de {content.Taken:dd/MM/yyyy HH:mm}, com {content.Devices.Count} DVR(s).");
        return new(content.Devices.Count, content.Taken);
    }

    /// <summary>O que os limites da cópia apagariam ou reduziriam aqui e os de agora não; nulo quando nada se perde.</summary>
    private string? LossFrom(RecordingSettings next)
    {
        var here = Recording; var loss = new List<string>();
        if (here.RetentionDays != next.RetentionDays || here.MaxGb != next.MaxGb || here.MinFreeGb != next.MinFreeGb)
        {
            if (Recorder.Snapshot.DiskMissing) return "O disco das gravações não está conectado. Não dá para saber se os limites de gravação desta cópia apagariam vídeos quando ele voltar.";
            var (files, gb) = CleanupPreview(next.RetentionDays, next.MaxGb, next.MinFreeGb);
            if (files > 0) loss.Add($"apagariam para sempre {files} arquivo(s) de gravação ({gb.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',')} GB)");
        }
        if (next.CompactAfterDays > 0 && (here.CompactAfterDays == 0 || next.CompactAfterDays < here.CompactAfterDays) && CompactPreview(next.CompactAfterDays) is > 0 and var reduced)
            loss.Add($"tirariam de {reduced} arquivo(s) o vídeo dos momentos parados");
        return loss.Count == 0 ? null : $"Os limites de gravação desta cópia {string.Join(" e ", loss)}.";
    }
}
