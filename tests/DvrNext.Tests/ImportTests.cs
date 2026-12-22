using System.Text;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.Data.Sqlite;
using DvrNext.Core;

namespace DvrNext.Tests;

public class ImportTests
{
    private const string PasswordVector = "AAECAwQFBgcICQoLDA0OD9u15gqP8tvx0ziZlKmR9TQ7At0mL33qEy0/04gN4gmA";

    private const string Example = """
        <ExportableSystemData>
          <Devices>
            <Device>
              <Name>Loja</Name>
              <MainIPAddress>192.0.2.10</MainIPAddress>
              <SerialNumber>test-SERIAL01</SerialNumber>
              <Port>37777</Port>
              <UserName>AdminMixed</UserName>
              <Manufacturer>Dahua</Manufacturer>
              <EncryptedPassword>AAECAwQFBgcICQoLDA0OD9u15gqP8tvx0ziZlKmR9TQ7At0mL33qEy0/04gN4gmA</EncryptedPassword>
              <Channels>
                <Channel><Number>0</Number><Name>Entrada</Name></Channel>
                <Channel><Number>1</Number><Name>Garagem</Name></Channel>
              </Channels>
            </Device>
          </Devices>
        </ExportableSystemData>
        """;

    private static string DeviceXml(string extra = "", string mainIp = "192.0.2.10", string serial = "test-SERIAL01", string manufacturer = "Dahua", bool cloud = true, bool emptyIp = false) =>
        $"<ExportableSystemData><Devices><Device><Name>Cloud</Name>" +
        (emptyIp ? "<MainIPAddress/>" : $"<MainIPAddress>{mainIp}</MainIPAddress>") +
        $"<SerialNumber>{serial}</SerialNumber><Port>37777</Port><UserName>AdminMixed</UserName><Manufacturer>{manufacturer}</Manufacturer>" +
        (cloud ? "<IsIntelbrasCloudEnabled>true</IsIntelbrasCloudEnabled>" : "") + extra +
        "</Device></Devices></ExportableSystemData>";

    [Fact]
    public void Decrypts_independent_aes_vector_and_rejects_bad_input()
    {
        Assert.Equal("camera-sintetica", SimNextXml.DecryptPassword(PasswordVector, "teste"));
        Assert.Throws<ImportException>(() => SimNextXml.DecryptPassword(PasswordVector, "incorreta"));
        Assert.Equal("Senha criptografada incompleta.", Assert.Throws<ImportException>(() => SimNextXml.DecryptPassword("AAECAwQFBgcICQoLDA0ODw==", "teste")).Message);
        Assert.Equal("Senha criptografada inválida.", Assert.Throws<ImportException>(() => SimNextXml.DecryptPassword("%%%", "teste")).Message);
        Assert.Throws<ImportException>(() => SimNextXml.DecryptPassword(PasswordVector, "a chave excede trinta e dois bytes e corta"));
    }

    [Fact]
    public void Parse_reads_fields_aliases_channels_and_password()
    {
        var devices = SimNextXml.Parse(Example, "teste");
        var device = Assert.Single(devices);
        Assert.Equal("Loja", device.Config.Name); Assert.Equal("192.0.2.10", device.Config.Address);
        Assert.Equal("TEST-SERIAL01", device.Config.Serial); Assert.Equal(37777, device.Config.Port);
        Assert.Equal("AdminMixed", device.Config.Username); Assert.Equal(Manufacturer.Dahua, device.Config.Manufacturer);
        Assert.Equal([0, 1], device.Config.Channels.Select(c => (int)c.Number)); Assert.Equal("Garagem", device.Config.Channels[1].Name);
        Assert.Equal("camera-sintetica", device.Password); Assert.Equal(ConnectionMode.Address, device.Config.Connection);

        var aliasXml = Example.Replace("EncryptedPassword>", "ExportEncryptedPassword>");
        var alias = Assert.Single(SimNextXml.Parse(aliasXml, "teste"));
        Assert.Equal("camera-sintetica", alias.Password);

        var other = new UTF8Encoding(false).GetBytes(Example);
        Assert.NotNull(SimNextXml.Parse(Encoding.UTF8.GetString(other).TrimStart('\uFEFF'), "teste"));
        Assert.Throws<ImportException>(() => SimNextXml.Parse(Example, "errada"));
    }

    [Fact]
    public void Imported_serials_ignore_case_but_preserve_ip_and_domains()
    {
        foreach (var host in new[] { "TeSt-SeRiAl01", "Camera.Example.org" })
        {
            var draft = SimNextXml.Parse(DeviceXml(mainIp: host), "").Single().Config;
            if (host.Equals("test-SERIAL01", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(ConnectionMode.P2p, draft.Connection); Assert.Equal("TEST-SERIAL01", draft.Address); Assert.Null(draft.Serial);
            }
            else
            {
                Assert.Equal(ConnectionMode.Address, draft.Connection); Assert.Equal(host, draft.Address); Assert.Equal("TEST-SERIAL01", draft.Serial);
            }
        }
        var serialOnly = SimNextXml.Parse(DeviceXml(emptyIp: true, serial: "TESTSERIAL"), "").Single().Config;
        Assert.Equal(ConnectionMode.P2p, serialOnly.Connection); Assert.Equal("TESTSERIAL", serialOnly.Address); Assert.Null(serialOnly.Serial);
        var noCloudFlag = SimNextXml.Parse(DeviceXml(mainIp: "test-SERIAL01", cloud: false), "").Single().Config;
        Assert.Equal(ConnectionMode.Address, noCloudFlag.Connection); Assert.Equal("test-SERIAL01", noCloudFlag.Address); Assert.Equal("TEST-SERIAL01", noCloudFlag.Serial);
        var jufeng = SimNextXml.Parse(DeviceXml(manufacturer: "Jufeng", cloud: false), "").Single().Config;
        Assert.Equal(Manufacturer.Jufeng, jufeng.Manufacturer);
    }

    [Fact]
    public void Rejects_wrong_root_dtd_invalid_xml_cloud_without_serial_and_unsupported_flags()
    {
        foreach (var xml in new[]
        {
            "<Other><Devices/></Other>",
            "<ExportableSystemData>",
            "<!DOCTYPE x [<!ENTITY y 'a'>]><ExportableSystemData><Devices/></ExportableSystemData>",
            "<ExportableSystemData><Devices/></ExportableSystemData>",
            "<ExportableSystemData><Devices><Device><Name>X</Name></Device></Devices></ExportableSystemData>",
        })
        {
            Assert.Throws<ImportException>(() => SimNextXml.Parse(xml, "teste"));
        }
        Assert.Throws<ImportException>(() => SimNextXml.Parse(DeviceXml(serial: " "), ""));
        foreach (var flag in new[] { "IsDomainEnabled", "IsAlternativeIPEnabled", "IsRegisterEnabled" })
        {
            var xml = DeviceXml(extra: $"<{flag}>true</{flag}>");
            Assert.Contains("alternativas", Assert.Throws<ImportException>(() => SimNextXml.Parse(xml, "")).Message);
        }
        Assert.Throws<ImportException>(() => SimNextXml.Parse(DeviceXml(manufacturer: "Hikvision"), ""));
        var channels = string.Concat(Enumerable.Range(0, 1025).Select(i => $"<Channel><Number>{i}</Number><Name>C{i}</Name></Channel>"));
        var tooMany = $"<ExportableSystemData><Devices><Device><Name>X</Name><MainIPAddress>192.0.2.1</MainIPAddress><Port>37777</Port><UserName>admin</UserName><Manufacturer>Dahua</Manufacturer><Channels>{channels}</Channels></Device></Devices></ExportableSystemData>";
        Assert.Contains("canais", Assert.Throws<ImportException>(() => SimNextXml.Parse(tooMany, "")).Message);
    }

    private static void WriteZip(string path, string? password, IReadOnlyList<string> names, string xml, bool aes = true, bool applyPasswordToPlain = false)
    {
        using var file = File.Create(path);
        using var zip = new ZipOutputStream(file);
        zip.SetLevel(6);
        if (password is not null || applyPasswordToPlain) zip.Password = password;
        var bytes = Encoding.UTF8.GetBytes(xml);
        foreach (var name in names)
        {
            var entry = new ZipEntry(name) { DateTime = DateTime.Now, AESKeySize = password is not null && aes ? 256 : 0 };
            zip.PutNextEntry(entry);
            zip.Write(bytes, 0, bytes.Length);
            zip.CloseEntry();
        }
        zip.Finish();
    }

    [Fact]
    public void Zip_imports_plain_and_aes_encrypted_exports_and_rejects_wrong_password()
    {
        var directory = Path.Combine(Path.GetTempPath(), "simneo-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "export.zip");
        foreach (var password in new[] { (string?)null, "teste" })
        {
            WriteZip(path, password, ["folder/devices.XML"], Example);
            var devices = SimNextZip.Import(path, "teste");
            var device = Assert.Single(devices);
            Assert.Equal("camera-sintetica", device.Password);
            Assert.Equal("Loja", device.Config.Name);
            if (password is not null) Assert.Throws<ImportException>(() => SimNextZip.Import(path, "errada"));
        }
        WriteZip(path, "teste", ["devices.xml"], Example, aes: false);
        Assert.Single(SimNextZip.Import(path, "teste"));
        Assert.Throws<ImportException>(() => SimNextZip.Import(path, "incorrect"));
    }

    [Fact]
    public void Zip_rejects_missing_or_multiple_xml_and_oversized_or_invalid_files()
    {
        var directory = Path.Combine(Path.GetTempPath(), "simneo-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "export.zip");
        foreach (var names in new[] { new[] { "other.txt" }, new[] { "a.xml", "b.xml" } })
        {
            WriteZip(path, null, names, "test");
            Assert.Throws<ImportException>(() => SimNextZip.Import(path, ""));
        }
        WriteZip(path, null, ["large.xml"], new string('x', SimNextXml.MaxXmlBytes + 1));
        Assert.Contains("excede", Assert.Throws<ImportException>(() => SimNextZip.Import(path, "")).Message);
        File.WriteAllText(path, "invalid zip");
        Assert.Throws<ImportException>(() => SimNextZip.Import(path, ""));
        Assert.Throws<ImportException>(() => SimNextZip.Import(Path.Combine(directory, "missing.zip"), ""));
    }

    [Fact]
    public void Encrypted_zip_import_persists_password_and_duplicate_fails_atomically()
    {
        var directory = Path.Combine(Path.GetTempPath(), "simneo-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "export.zip");
        WriteZip(path, "teste", ["devices.xml"], Example);
        var batch = SimNextZip.Import(path, "teste");
        var db = Path.Combine(directory, "dvrnext.db");
        using var store = DvrNextStore.Open(db);
        Assert.Equal(1, store.InsertBatch(batch));
        Assert.Throws<SqliteException>(() => store.InsertBatch(batch));
        var device = Assert.Single(store.List());
        Assert.Equal("camera-sintetica", store.Password(device.Id));
        Assert.Equal(2, device.Config.Channels.Count);
    }
}
