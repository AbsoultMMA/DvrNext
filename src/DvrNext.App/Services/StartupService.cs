using System.Text;
using System.Xml.Linq;
using DvrNext.Core;
using Microsoft.Win32;

namespace DvrNext.App.Services;

/// <summary>
/// Inicialização automática: Registro no Windows (HKCU\...\Run), entrada XDG autostart no Linux e
/// LaunchAgent no macOS. Os caminhos base podem ser injetados nos testes.
/// </summary>
public sealed class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DvrNext";
    private const string DesktopFileName = "dvrnext.desktop";
    private const string LaunchAgentLabel = "com.dvrnext.app";
    private readonly string? _home;
    private readonly string? _configHome;

    public StartupService(string? home = null, string? configHome = null)
    {
        _home = home;
        _configHome = configHome;
    }

    public bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public static string Command(string executable, string database) => $"\"{executable}\" --db \"{database}\"";

    /// <summary>Linha Exec do .desktop (especificação Desktop Entry: aspas e escapes em \\ " ` $ e %%).</summary>
    public static string DesktopCommand(string executable, string database) => $"{QuoteDesktopArgument(executable)} --db {QuoteDesktopArgument(database)}";

    public string DesktopEntryPath => Path.Combine(ConfigDirectory(), "autostart", DesktopFileName);
    public string LaunchAgentPath => Path.Combine(HomeDirectory(), "Library", "LaunchAgents", LaunchAgentLabel + ".plist");

    public bool IsEnabled(string executable, string database)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
                return key?.GetValue(ValueName) as string == Command(executable, database);
            }
            if (OperatingSystem.IsLinux())
            {
                var path = DesktopEntryPath;
                return File.Exists(path) && DesktopExec(path) == DesktopCommand(executable, database);
            }
            if (OperatingSystem.IsMacOS())
                return File.Exists(LaunchAgentPath) && PlistMatches(LaunchAgentPath, executable, database);
            return false;
        }
        catch (Exception ex) { AppLog.Warn("Não foi possível consultar a inicialização automática.", ex); return false; }
    }

    public void SetEnabled(bool enabled, string executable, string database)
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                ?? throw new InvalidOperationException("Não foi possível acessar a inicialização automática do sistema.");
            if (enabled) key.SetValue(ValueName, Command(executable, database), RegistryValueKind.String);
            else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            var path = DesktopEntryPath;
            if (!enabled)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var content = new StringBuilder()
                .AppendLine("[Desktop Entry]")
                .AppendLine("Type=Application")
                .AppendLine("Version=1.0")
                .AppendLine("Name=DvrNext")
                .AppendLine("Comment=Monitoramento de DVRs e câmeras IP")
                .AppendLine("Exec=" + DesktopCommand(executable, database))
                .AppendLine("Terminal=false")
                .AppendLine("X-GNOME-Autostart-enabled=true")
                .ToString();
            File.WriteAllText(path, content);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            var path = LaunchAgentPath;
            if (!enabled)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, BuildLaunchAgent(executable, database));
            return;
        }
        throw new PlatformNotSupportedException("Inicialização automática não suportada neste sistema.");
    }

    private string ConfigDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_configHome)) return _configHome!;
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdg)) return xdg;
        return Path.Combine(HomeDirectory(), ".config");
    }

    private string HomeDirectory() => !string.IsNullOrWhiteSpace(_home)
        ? _home!
        : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string? DesktopExec(string path)
    {
        foreach (var line in File.ReadAllLines(path))
            if (line.StartsWith("Exec=", StringComparison.Ordinal)) return line[5..].Trim();
        return null;
    }

    private static string QuoteDesktopArgument(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"' or '`' or '$' or '\\': builder.Append('\\').Append(ch); break;
                case '%': builder.Append("%%"); break;
                default: builder.Append(ch); break;
            }
        }
        builder.Append('"');
        return builder.ToString();
    }

    private static string BuildLaunchAgent(string executable, string database)
    {
        var document = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"),
                new XElement("dict",
                    new XElement("key", "Label"), new XElement("string", LaunchAgentLabel),
                    new XElement("key", "ProgramArguments"),
                    new XElement("array",
                        new XElement("string", executable),
                        new XElement("string", "--db"),
                        new XElement("string", database)),
                    new XElement("key", "RunAtLoad"), new XElement("true"),
                    new XElement("key", "ProcessType"), new XElement("string", "Interactive"))));
        return document.Declaration + Environment.NewLine + document;
    }

    private static bool PlistMatches(string path, string executable, string database)
    {
        var document = XDocument.Load(path);
        var dict = document.Root?.Element("dict");
        if (dict is null) return false;
        var children = dict.Elements().ToList();
        for (var i = 0; i + 1 < children.Count; i += 2)
        {
            if (children[i].Name != "key" || children[i].Value != "ProgramArguments") continue;
            var arguments = children[i + 1].Elements("string").Select(e => e.Value).ToList();
            return arguments.Count == 3 && arguments[0] == executable && arguments[1] == "--db" && arguments[2] == database;
        }
        return false;
    }
}
