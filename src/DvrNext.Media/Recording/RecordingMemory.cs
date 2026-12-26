using System.Text.Json;
using DvrNext.Core;

namespace DvrNext.Media.Recording;

/// <summary>
/// O que a gravação lembra entre uma abertura e outra: a última data confiável e em que disco a pasta ficava.
/// Serve para não apagar vídeo por causa de um relógio errado, nem gravar no disco do sistema quando o HD de gravação
/// não montou. Usado só pela rotina de gravação, numa thread de cada vez.
/// </summary>
internal sealed class RecordingMemory
{
    private sealed record Data(DateTime? Clock, string? Folder, string? Mount);

    /// <summary>Computador desligado de sexta a segunda não conta como salto.</summary>
    internal static readonly TimeSpan Ahead = TimeSpan.FromDays(3);
    /// <summary>Fuso e horário de verão mudam menos que isto.</summary>
    internal static readonly TimeSpan Behind = TimeSpan.FromDays(1);
    private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(10);

    private readonly string? _path;
    private Data _data = new(null, null, null);
    private DateTime _savedClock;

    public RecordingMemory(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path)) return;
        try { _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? _data; _savedClock = _data.Clock ?? default; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { AppLog.Warn("Não foi possível ler o estado da gravação.", ex); }
    }

    /// <summary>
    /// Devolve o aviso quando a data não combina com a última conhecida, ou null se ela é confiável. Sem registro
    /// anterior, vale a data da gravação mais nova. <paramref name="files"/> vem em ordem de início.
    /// </summary>
    public string? CheckClock(DateTime now, IReadOnlyList<RecordingFile> files)
    {
        var known = _data.Clock ?? files.LastOrDefault(f => f.Start <= now)?.Start;
        // Sem gravações, não há o que perder.
        if (known is { } last && files.Count > 0)
        {
            var ahead = now - last > Ahead;
            // Fica anotada já: uma gravação nova com a data errada não pode servir de prova de que ela está certa.
            if ((ahead || last - now > Behind) && _data.Clock is null) { _data = _data with { Clock = last }; Save(); }
            if (ahead)
                return $"A data pulou de {last:dd/MM/yyyy} para {now:dd/MM/yyyy}. Confira se ela está certa. Até lá, nenhuma gravação é apagada por ser antiga.";
            if (last - now > Behind)
                return $"A data voltou de {last:dd/MM/yyyy} para {now:dd/MM/yyyy}. Acerte a data: o que for gravado agora fica guardado no dia errado.";
        }
        TrustClock(now);
        return null;
    }

    /// <summary>A pessoa conferiu a data, ou ela segue normalmente.</summary>
    public void TrustClock(DateTime now)
    {
        _data = _data with { Clock = now };
        if ((now - _savedClock).Duration() >= SaveEvery) Save();
    }

    /// <summary>A pasta é a mesma de antes, mas o disco em que ela ficava não está montado.</summary>
    public bool DiskMissing(string folder, string? mount)
    {
        if (mount is null) return false;
        // Um disco montado some para dentro do que fica acima dele: /mnt/hd passa a ser só uma pasta de "/".
        if (_data.Folder == folder && _data.Mount is { } before && before != mount && mount.Length < before.Length) return true;
        if (_data.Folder != folder || _data.Mount != mount) { _data = _data with { Folder = folder, Mount = mount }; Save(); }
        return false;
    }

    public void AcceptDisk(string folder, string? mount) { _data = _data with { Folder = folder, Mount = mount }; Save(); }

    private void Save()
    {
        _savedClock = _data.Clock ?? default;
        if (_path is null) return;
        try
        {
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_data));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn("Não foi possível salvar o estado da gravação.", ex); }
    }
}
