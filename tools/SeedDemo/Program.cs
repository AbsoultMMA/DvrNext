using DvrNext.Core;

if (args.Length >= 2 && args[0] == "--list")
{
    using var existing = DvrNextStore.Open(args[1]);
    Console.WriteLine("Dispositivos: " + existing.List().Count);
    foreach (var device in existing.List())
        Console.WriteLine($"{device.Id} | {device.Config.Name} | {device.Config.Address} | {device.Config.Channels.Count} canais | senha={existing.Password(device.Id)}");
    return;
}
if (args.Length >= 2 && args[0] == "--local")
{
    var localDb = args[1];
    var localPort = args.Length >= 3 && int.TryParse(args[2], out var parsed) ? parsed : 37777;
    var localCount = args.Length >= 4 && int.TryParse(args[3], out var parsedCount) ? Math.Clamp(parsedCount, 1, 64) : 4;
    if (File.Exists(localDb)) File.Delete(localDb);
    using var localStore = DvrNextStore.Open(localDb);
    string[] localNames = ["Entrada", "Garagem", "Pátio", "Recepção", "Corredor", "Depósito", "Caixa", "Estacionamento"];
    var localChannels = Enumerable.Range(0, localCount)
        .Select(i => new Channel((ushort)i, i < localNames.Length ? localNames[i] : $"Canal {i + 1:00}"))
        .ToList();
    var local = new DeviceDraft { Name = "DVR Local (teste)", Address = "127.0.0.1", Port = localPort, Username = "admin", Manufacturer = Manufacturer.Dahua, Channels = localChannels };
    localStore.InsertBatch([NewDevice.Create(local, "demo")]);
    Console.WriteLine($"Banco local de teste criado: {Path.GetFullPath(localDb)} (porta {localPort}, {localCount} canais)");
    return;
}
var database = args.Length >= 2 && args[0] == "--db" ? args[1] : throw new ArgumentException("Uso: SeedDemo --db caminho");
if (File.Exists(database)) File.Delete(database);

static Channel Ch(int number, string name) => new((ushort)number, name);

var reception = new DeviceDraft
{
    Name = "DVR Recepção", Address = "192.0.2.10", Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua,
    Channels = [Ch(0, "Entrada"), Ch(1, "Recepção"), Ch(2, "Garagem"), Ch(3, "Estacionamento"), Ch(4, "Corredor 1"), Ch(5, "Corredor 2"), Ch(6, "Caixa"), Ch(7, "Depósito"), Ch(8, "Expedição"), Ch(9, "Portaria"), Ch(10, "Pátio"), Ch(11, "Doca 1"), Ch(12, "Doca 2"), Ch(13, "Escritório"), Ch(14, "Sala de Reunião"), Ch(15, "Arquivo")],
};
var storeBranch = new DeviceDraft
{
    Name = "Loja Centro", Address = "192.0.2.20", Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua,
    Channels = [Ch(0, "Balcão"), Ch(1, "Caixa 1"), Ch(2, "Caixa 2"), Ch(3, "Estoque")],
};
var farm = new DeviceDraft
{
    Name = "Sítio", Address = "192.0.2.30", Port = 37777, Username = "admin", Manufacturer = Manufacturer.Jufeng,
    Channels = [Ch(0, "Porteira"), Ch(1, "Curral"), Ch(2, "Pomar"), Ch(3, "Casa")],
};
var cloud = new DeviceDraft
{
    Name = "Câmera Cloud", Address = "TEST-SERIAL-01", Connection = ConnectionMode.P2p, Serial = null, Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua,
    Channels = [Ch(0, "Frente"), Ch(1, "Fundos")],
};
using var store = DvrNextStore.Open(database);
var count = store.InsertBatch([NewDevice.Create(reception, "demo"), NewDevice.Create(storeBranch, "demo"), NewDevice.Create(farm, "demo"), NewDevice.Create(cloud, "demo")]);
Console.WriteLine($"Banco de demonstração criado com {count} dispositivos: {Path.GetFullPath(database)}");
