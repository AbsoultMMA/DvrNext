using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace DvrNext.Core;

/// <summary>Lê o XML exportado pelo SIM Next e decifra a senha do dispositivo no formato legado.</summary>
public static class SimNextXml
{
    public const int MaxXmlBytes = 20 * 1024 * 1024;
    public const int MaxDevices = 5000;
    public const int MaxChannels = 1024;
    private const string Incompatible = "O XML não contém um cadastro de equipamentos compatível.";

    public static string DecryptPassword(string encoded, string password)
    {
        if (encoded.Any(char.IsWhiteSpace)) throw new ImportException("Senha criptografada inválida.");
        byte[] payload;
        try { payload = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ImportException("Senha criptografada inválida."); }
        if (payload.Length < 32 || payload.Length % 16 != 0)
            throw new ImportException("Senha criptografada incompleta.");

        // Mesma regra do SIMNext/C#: PadRight conta unidades UTF-16 e a chave usa os primeiros 32 bytes UTF-8.
        var padded = password.PadRight(32, ' ');
        var utf8 = Encoding.UTF8.GetBytes(padded);
        var key = utf8.AsSpan(0, 32).ToArray();
        try
        {
            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = payload.AsSpan(0, 16).ToArray();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor();
            byte[] plain;
            try { plain = decryptor.TransformFinalBlock(payload, 16, payload.Length - 16); }
            catch (CryptographicException) { throw new ImportException("Chave incorreta ou senha criptografada corrompida."); }
            try
            {
                var text = new UTF8Encoding(false, true).GetString(plain);
                return text.TrimStart('\uFEFF');
            }
            catch (DecoderFallbackException) { throw new ImportException("Chave incorreta ou texto da senha inválido."); }
        }
        finally { Array.Clear(key); }
    }

    public static List<NewDevice> Parse(string xml, string key)
    {
        if (Encoding.UTF8.GetByteCount(xml) > MaxXmlBytes) throw new ImportException("O XML excede o limite de 20 MB.");
        ValidateDocument(xml);
        XDocument document;
        try { document = XDocument.Parse(xml, LoadOptions.None); }
        catch (XmlException) { throw new ImportException("XML malformado."); }
        var devicesElement = document.Root?.Element("Devices") ?? throw new ImportException(Incompatible);
        var items = devicesElement.Elements("Device").ToList();
        if (items.Count is 0 or > MaxDevices)
            throw new ImportException("O arquivo precisa conter entre 1 e 5000 equipamentos.");

        var result = new List<NewDevice>(items.Count);
        foreach (var item in items)
        {
            var domainEnabled = Bool(item, "IsDomainEnabled");
            var alternative = Bool(item, "IsAlternativeIPEnabled");
            var registerEnabled = Bool(item, "IsRegisterEnabled");
            if (domainEnabled || alternative || registerEnabled)
                throw new ImportException("Conexões alternativas, domínio DDNS e auto-registro ainda não são suportados na importação.");

            var channelElements = item.Element("Channels")?.Elements("Channel").ToList() ?? [];
            if (channelElements.Count > MaxChannels) throw new ImportException("Quantidade de canais excedida.");

            var manufacturer = Required(item, "Manufacturer") switch
            {
                "Dahua" => Manufacturer.Dahua,
                "Jufeng" => Manufacturer.Jufeng,
                _ => throw new ImportException("Fabricante não suportado no XML."),
            };
            var cloud = Bool(item, "IsIntelbrasCloudEnabled");
            var serialNumber = Text(item, "SerialNumber").Trim();
            if (cloud && serialNumber.Length == 0)
                throw new ImportException("O equipamento Cloud não informa um serial válido.");

            var mainIp = Text(item, "MainIPAddress").Trim();
            var primary = mainIp.Length == 0 ? Text(item, "Address").Trim() : mainIp;
            if (cloud && primary.Equals(serialNumber, StringComparison.OrdinalIgnoreCase)) primary = "";
            var serialOnly = primary.Length == 0 && serialNumber.Length > 0;

            var channels = new List<Channel>(channelElements.Count);
            foreach (var element in channelElements)
            {
                var number = ParseUShort(Required(element, "Number"));
                var name = Required(element, "Name");
                channels.Add(new Channel(number, name));
            }

            var port = ParseUShort(Required(item, "Port"));
            var config = new DeviceDraft
            {
                Serial = !serialOnly && serialNumber.Length > 0 ? serialNumber : null,
                Connection = serialOnly ? ConnectionMode.P2p : ConnectionMode.Address,
                Name = Required(item, "Name"),
                Address = serialOnly ? serialNumber : primary,
                Port = port,
                Username = Required(item, "UserName"),
                Manufacturer = manufacturer,
                Channels = channels,
            };
            config.NormalizeSerials();
            config.Validate();
            var encrypted = Text(item, "EncryptedPassword");
            if (encrypted.Length == 0) encrypted = Text(item, "ExportEncryptedPassword");
            var password = encrypted.Length == 0 ? "" : DecryptPassword(encrypted, key);
            result.Add(new NewDevice(config, password));
        }
        return result;
    }

    private static string Required(XElement parent, string name) =>
        parent.Element(name)?.Value ?? throw new ImportException(Incompatible);

    private static string Text(XElement parent, string name) => parent.Element(name)?.Value ?? "";

    private static bool Bool(XElement parent, string name)
    {
        var text = parent.Element(name)?.Value.Trim();
        return text is not null && (text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1");
    }

    private static ushort ParseUShort(string value)
    {
        if (!ushort.TryParse(value.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
            throw new ImportException(Incompatible);
        return number;
    }

    private static void ValidateDocument(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CheckCharacters = true,
            MaxCharactersInDocument = MaxXmlBytes + 16,
        };
        try
        {
            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, settings);
            var rootSeen = false;
            var depth = 0;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.DocumentType) throw new ImportException("XML com DTD não é aceito.");
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (!rootSeen)
                    {
                        if (reader.Depth != 0 || reader.LocalName != "ExportableSystemData")
                            throw new ImportException("Selecione um XML exportado pelo SIM Next.");
                        rootSeen = true;
                        depth = 1;
                    }
                    else
                    {
                        depth = reader.Depth + 1;
                        if (depth > 64) throw new ImportException("XML excede 64 níveis.");
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    depth--;
                }
            }
            if (!rootSeen) throw new ImportException("Selecione um XML exportado pelo SIM Next.");
            if (depth != 0) throw new ImportException("XML incompleto.");
        }
        catch (ImportException) { throw; }
        catch (XmlException ex)
        {
            if (ex.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase)) throw new ImportException("XML com DTD não é aceito.");
            if (ex.Message.Contains("unexpected end", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("fim inesperado", StringComparison.OrdinalIgnoreCase))
                throw new ImportException("XML incompleto.");
            throw new ImportException("XML malformado.");
        }
    }
}
