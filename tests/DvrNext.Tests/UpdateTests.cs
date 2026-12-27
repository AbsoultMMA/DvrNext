using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Server;

namespace DvrNext.Tests;

/// <summary>Nenhum destes testes usa a internet: o GitHub é imitado na memória.</summary>
public sealed class UpdateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dvrnext-upd-").FullName;
    private static string Program => OperatingSystem.IsWindows() ? "DvrNext.exe" : "DvrNext";
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class GitHub : HttpMessageHandler
    {
        public string Tag = "v9.1.0"; public byte[] Package = []; public string? Hash; public bool Published = true; public string[]? Names; public bool Offline;
        public readonly List<HttpRequestMessage> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Offline) throw new HttpRequestException("sem rede");
            var url = request.RequestUri!.ToString();
            HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            if (url == "https://api.github.com/repos/AbsoultMMA/DvrNext/releases/latest")
            {
                if (!Published) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                var version = Tag.TrimStart('v'); var names = Names ?? [UpdateSource.AppPackage(version)!, UpdateSource.AppPackage(version) + ".sha256"];
                // O endereço informado pela resposta é ignorado: o DvrNext monta o dele.
                return Task.FromResult(Ok(JsonSerializer.SerializeToUtf8Bytes(new { tag_name = Tag, assets = names.Select(n => new { name = n, browser_download_url = "https://exemplo.invalid/" + n }) })));
            }
            Assert.StartsWith($"https://github.com/AbsoultMMA/DvrNext/releases/download/{Tag}/", url);
            return Task.FromResult(Ok(url.EndsWith(".sha256") ? Encoding.ASCII.GetBytes((Hash ?? Convert.ToHexString(SHA256.HashData(Package)).ToLowerInvariant()) + "  pacote\n") : Package));
        }
    }

    private static byte[] Pack(params (string Name, string Text)[] files)
    {
        var memory = new MemoryStream();
        if (OperatingSystem.IsWindows())
        {
            using var zip = new ZipArchive(memory, ZipArchiveMode.Create, true);
            foreach (var (name, text) in files) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(text); }
        }
        else
        {
            using var gzip = new GZipStream(memory, CompressionLevel.Fastest, true); using var tar = new TarWriter(gzip);
            foreach (var (name, text) in files) tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "DvrNext/" + name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
        }
        return memory.ToArray();
    }

    [Theory]
    [InlineData("9.1.0", "9.0.9", true)]
    [InlineData("0.100.0", "0.53.0", true)]
    [InlineData("0.53.0", "0.53.0", false)]
    [InlineData("0.52.9", "0.53.0", false)]
    [InlineData("x", "0.53.0", false)]
    public void Only_a_higher_version_is_new(string candidate, string current, bool expected) => Assert.Equal(expected, UpdateSource.IsNewer(candidate, current));

    [Fact]
    public async Task Search_accepts_only_a_complete_release_and_sends_nothing_about_the_computer()
    {
        var github = new GitHub(); using var source = new UpdateSource(github);
        Assert.Equal("9.1.0", (await source.FindAsync("0.53.0", UpdateSource.AppPackage))!.Version);
        Assert.Null(await source.FindAsync("9.1.0", UpdateSource.AppPackage));
        var request = github.Requests[0];
        Assert.Equal("DvrNext-Updater", request.Headers.UserAgent.ToString()); Assert.Single(request.Headers); Assert.Empty(request.RequestUri!.Query);

        github.Tag = "v9.1.0/../../outro"; await Assert.ThrowsAsync<UpdateException>(() => source.FindAsync("0.53.0", UpdateSource.AppPackage));
        github.Tag = "9.1.0"; github.Names = [UpdateSource.AppPackage("9.1.0")!]; await Assert.ThrowsAsync<UpdateException>(() => source.FindAsync("0.53.0", UpdateSource.AppPackage));
        github.Published = false; Assert.Null(await source.FindAsync("0.53.0", UpdateSource.AppPackage));
        github.Offline = true; Assert.Contains("internet", (await Assert.ThrowsAsync<UpdateException>(() => source.FindAsync("0.53.0", UpdateSource.AppPackage))).Message);
    }

    [Fact]
    public async Task App_downloads_checks_and_reuses_the_package_and_refuses_a_changed_one()
    {
        var install = Directory.CreateDirectory(Path.Combine(_root, "programa")).FullName; var data = Path.Combine(_root, "dados");
        var github = new GitHub { Package = Pack((Program, "novo"), ("ffmpeg/leia.txt", "x")), Hash = new string('0', 64) };
        using (var updates = new UpdateService(data, install, "0.53.0", new UpdateSource(github), installable: true))
        {
            await updates.CheckAsync();
            Assert.Equal(UpdateStage.Failed, updates.Stage); Assert.Contains("não confere", updates.Error);
            Assert.Throws<UpdateException>(() => updates.LaunchInstall([]));
            Assert.Empty(Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories));

            github.Hash = null; await updates.CheckAsync();
            Assert.Equal(UpdateStage.Ready, updates.Stage);
        }
        github.Requests.Clear();
        using (var again = new UpdateService(data, install, "0.53.0", new UpdateSource(github), installable: true)) { await again.CheckAsync(); Assert.Equal(UpdateStage.Ready, again.Stage); }
        Assert.Single(github.Requests);
        // Instalada a versão, o que foi baixado some.
        using (var after = new UpdateService(data, install, "9.1.0", new UpdateSource(github), installable: true)) { await after.CheckAsync(); Assert.Equal(UpdateStage.Current, after.Stage); }
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(data, "atualizacao")));

        github.Requests.Clear();
        using var copy = new UpdateService(data, install, "0.53.0", new UpdateSource(github));
        Assert.False(copy.CanInstall);
        await copy.CheckAsync(); Assert.Equal(UpdateStage.Available, copy.Stage); Assert.Single(github.Requests);
    }

    [Fact]
    public void Swap_keeps_personal_files_and_undoes_everything_when_one_file_cannot_be_replaced()
    {
        string source = Path.Combine(_root, "novo"), target = Path.Combine(_root, "programa");
        void Write(string folder, string name, string text) { var path = Path.Combine(folder, name); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        string Read(string name) => File.ReadAllText(Path.Combine(target, name));
        Write(target, "a.txt", "velho"); Write(target, "sub/b.txt", "velho"); Write(target, "minha foto.png", "minha");
        Write(source, "a.txt", "novo"); Write(source, "sub/b.txt", "novo"); Write(source, "c.txt", "novo");
        var swap = new UpdateSwap(source, target);
        swap.Apply(); Assert.Equal(("novo", "novo", "novo", "minha"), (Read("a.txt"), Read("sub/b.txt"), Read("c.txt"), Read("minha foto.png")));
        swap.Undo(); Assert.Equal(("velho", "velho", "minha"), (Read("a.txt"), Read("sub/b.txt"), Read("minha foto.png")));
        Assert.False(File.Exists(Path.Combine(target, "c.txt"))); Assert.False(Directory.Exists(Path.Combine(target, UpdateSwap.WorkFolder)));

        // Uma pasta com o nome de um arquivo novo impede a troca no meio do caminho.
        Directory.CreateDirectory(Path.Combine(target, "c.txt"));
        Assert.ThrowsAny<Exception>(() => new UpdateSwap(source, target).Apply());
        Assert.Equal(("velho", "velho"), (Read("a.txt"), Read("sub/b.txt")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Version_that_does_not_open_goes_back_and_is_remembered(int exitCode)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "novo")).FullName, target = Directory.CreateDirectory(Path.Combine(_root, "programa")).FullName, data = Directory.CreateDirectory(Path.Combine(_root, "dados")).FullName;
        var program = OperatingSystem.IsWindows() ? "teste.cmd" : "teste";
        void Script(string folder, string windows, string linux)
        {
            var path = Path.Combine(folder, program);
            File.WriteAllText(path, OperatingSystem.IsWindows() ? "@echo off\r\n" + windows + "\r\n" : "#!/bin/sh\n" + linux + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Script(target, "echo %3> \"%~dp0antiga.txt\"", "echo $3 > \"$(dirname \"$0\")/antiga.txt\""); Script(source, $">\"%~2\" echo novo\r\nexit /b {exitCode}", $"echo novo > \"$2\"\nexit {exitCode}");
        var database = Path.Combine(data, "cadastro.db"); File.WriteAllText(database, "antigo");
        var before = File.ReadAllText(Path.Combine(target, program));
        Assert.Equal(exitCode == 0 ? 0 : 1, UpdateApplier.Run([UpdateApplier.Argument, target, "2147483000", data, "9.1.0", "--db", database, "--tv"], source, program));
        Assert.Equal(exitCode == 0, before != File.ReadAllText(Path.Combine(target, program)));
        Assert.Equal(exitCode != 0, File.Exists(Path.Combine(data, UpdateApplier.FailedFile)));
        // A versão nova mexeu no cadastro; ao voltar, a anterior recebe o dela.
        Assert.Equal(exitCode == 0 ? "novo" : "antigo", File.ReadAllText(database).Trim());
        // A versão anterior reabre com as mesmas opções.
        if (exitCode != 0) Assert.True(SpinWait.SpinUntil(() => { try { return File.ReadAllText(Path.Combine(target, "antiga.txt")).Trim() == "--tv"; } catch (IOException) { return false; } }, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Server_only_leaves_a_request_and_does_not_repeat_a_failed_version_at_night()
    {
        string updater = Directory.CreateDirectory(Path.Combine(_root, "atualizador")).FullName, run = Directory.CreateDirectory(Path.Combine(_root, "run")).FullName;
        var options = new ServerOptions(_root, _root) { UpdateFolder = updater, RequestFolder = run };
        var github = new GitHub { Names = [UpdateSource.ServerPackage("9.1.0"), UpdateSource.ServerPackage("9.1.0") + ".sha256"] };
        var night = new DateTime(2026, 12, 26, 3, 30, 0); var request = Path.Combine(run, "atualizar");
        await using var updates = new ServerUpdates(options, () => UpdateModes.Auto, new UpdateSource(github));
        Assert.Throws<ServerException>(updates.Install);
        await updates.CheckAsync();
        Assert.False(updates.RunNight(night.AddHours(9))); Assert.False(File.Exists(request));

        void Outcome(bool ok, string version, DateTime when) => File.WriteAllText(Path.Combine(updater, "estado.json"), JsonSerializer.Serialize(new { quando = when.ToString("yyyy-MM-ddTHH:mm:ssZ"), ok, versao = version, texto = "x" }));
        Outcome(false, "9.1.0", DateTime.UtcNow.AddDays(-1)); Assert.False(updates.RunNight(night));
        Outcome(false, "9.0.0", DateTime.UtcNow.AddDays(-1)); Assert.True(updates.RunNight(night));
        Assert.Equal("", File.ReadAllText(request));
        Assert.Throws<ServerException>(updates.Install);
        Outcome(false, "9.1.0", DateTime.UtcNow.AddSeconds(1)); updates.Install();
    }

    [Fact]
    public void Server_script_downloads_only_from_the_same_place_as_the_program()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var script = File.ReadAllText(Path.Combine(root, "packaging", "server", "atualizar.sh"));
        Assert.Contains($"REPO=\"{UpdateSource.Repository}\"", script); Assert.DoesNotContain("http://", script.Replace("http://127.0.0.1", "")); Assert.DoesNotContain("\r", script);
    }
}
