using System.Text;
using ICSharpCode.SharpZipLib.Zip;

namespace DvrNext.Core;

/// <summary>Importa o ZIP exportado pelo SIM Next sem extrair nenhum caminho interno para o disco.</summary>
public static class SimNextZip
{
    public const long MaxZipBytes = 100L * 1024 * 1024;
    public const int MaxEntries = 5000;

    public static List<NewDevice> Import(string path, string password)
    {
        FileStream file;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxZipBytes) throw new ImportException("O ZIP excede o limite de 100 MB.");
            file = File.OpenRead(path);
        }
        catch (ImportException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ImportException("Não foi possível ler o arquivo selecionado.");
        }
        try
        {
            using (file)
            using (var zip = OpenZip(file))
            {
                zip.Password = password;
                var entries = new List<ZipEntry>();
                foreach (ZipEntry entry in zip) entries.Add(entry);
                if (entries.Count > MaxEntries) throw new ImportException("O ZIP contém arquivos demais.");
                var xmlEntries = entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).ToList();
                if (xmlEntries.Count != 1)
                    throw new ImportException("Selecione um ZIP contendo exatamente um arquivo XML de equipamentos.");
                var selected = xmlEntries[0];
                if (selected.Size > SimNextXml.MaxXmlBytes) throw new ImportException("O XML excede o limite de 20 MB.");
                byte[] bytes;
                try
                {
                    using var stream = zip.GetInputStream(selected);
                    if (stream is null) throw new ImportException("Não foi possível abrir o XML. Confira a senha do ZIP.");
                    using var buffer = new MemoryStream();
                    var chunk = new byte[81920];
                    int read;
                    while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        buffer.Write(chunk, 0, read);
                        if (buffer.Length > SimNextXml.MaxXmlBytes) throw new ImportException("O XML excede o limite de 20 MB.");
                    }
                    bytes = buffer.ToArray();
                }
                catch (ImportException) { throw; }
                catch (ZipException)
                {
                    throw new ImportException(string.IsNullOrEmpty(password)
                        ? "Não foi possível abrir o XML. O arquivo pode estar protegido por senha."
                        : "Senha do ZIP incorreta ou arquivo corrompido.");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    throw new ImportException("Senha do ZIP incorreta ou arquivo corrompido.");
                }
                string xml;
                try { xml = new UTF8Encoding(false, true).GetString(bytes); }
                catch (DecoderFallbackException) { throw new ImportException("O XML precisa estar em UTF-8."); }
                return SimNextXml.Parse(xml.TrimStart('\uFEFF'), password);
            }
        }
        catch (ImportException) { throw; }
        catch (ZipException) { throw new ImportException("Arquivo ZIP inválido ou não suportado."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new ImportException("Arquivo ZIP inválido ou não suportado.");
        }
    }

    private static ZipFile OpenZip(FileStream file)
    {
        try { return new ZipFile(file); }
        catch (ZipException) { throw new ImportException("Arquivo ZIP inválido ou não suportado."); }
    }
}
