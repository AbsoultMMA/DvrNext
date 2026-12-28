using System.Net.Mail;
using System.Text.RegularExpressions;
using DvrNext.Core;
using DvrNext.Media.Recording;

namespace DvrNext.Server;

/// <summary>
/// Deixa uma configuração vinda do banco ou de uma cópia dentro das mesmas regras da página.
/// Não lança: o que não serve é descartado, para um cadastro antigo ou danificado não impedir o servidor de abrir.
/// </summary>
internal static partial class ServerConfigSanitizer
{
    private const int MaxCamerasPerView = 64, MaxAppCameras = ushort.MaxValue + 1;
    private const string Accented = "áàâãäéèêëíìîïóòôõöúùûüçñ", Plain = "aaaaaeeeeiiiiooooouuuucn";

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NotSlug();
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,79}$")] private static partial Regex ValidSlug();
    [GeneratedRegex(@"^[0-9]{3,20}:[A-Za-z0-9_-]{20,100}$")] private static partial Regex TelegramToken();

    public static void Normalize(ServerConfig config, IReadOnlyCollection<Device> devices, bool plainSecrets)
    {
        var cameras = devices.SelectMany(d => (d.Config.Channels ?? []).Select(c => new ViewCamera(d.Id, c.Number))).ToHashSet();
        config.Tvs = NormalizeTvs(config.Tvs);
        config.Views = NormalizeViews(config.Views, cameras);
        config.Users = NormalizeUsers(config.Users, cameras);
        config.Sessions = NormalizeSessions(config.Sessions);
        config.AppCameras = NormalizeAppCameras(config.AppCameras, cameras);
        config.Alerts = NormalizeAlerts(config.Alerts ?? new AlertSettings(), cameras, plainSecrets);
        config.Panel = NormalizePanel(config.Panel);
        config.Updates = UpdateModes.Normalize(config.Updates);
        if (config.RotateSeconds is < 10 or > 3600) config.RotateSeconds = 30;
    }

    public static void NormalizeRecording(RecordingSettings recording, IReadOnlyCollection<Device> devices)
    {
        var cameras = devices.SelectMany(d => (d.Config.Channels ?? []).Select(c => new ViewCamera(d.Id, c.Number))).ToHashSet();
        recording.Cameras = (recording.Cameras ?? []).Where(c => c is not null && cameras.Contains(new ViewCamera(c.Device, c.Channel))).ToList();
    }

    private static string CleanText(string? text, int max)
    {
        var clean = new string((text ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return clean.Length > max ? clean[..max].TrimEnd() : clean;
    }

    private static bool IsSha256Hex(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);

    private static List<ViewCamera> ValidCameras(IEnumerable<ViewCamera?>? cameras, HashSet<ViewCamera> valid, int max = int.MaxValue) =>
        [.. (cameras ?? []).Where(c => c is not null && valid.Contains(c)).Select(c => c!).Distinct().Take(max)];

    private static List<TvAccess> NormalizeTvs(List<TvAccess>? tvs)
    {
        var result = new List<TvAccess>(); var ids = new HashSet<string>(StringComparer.Ordinal); var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tv in tvs ?? [])
        {
            if (tv is null) continue;
            var id = (tv.Id ?? "").Trim(); var name = CleanText(tv.Name, 60); var hash = (tv.TokenHash ?? "").Trim();
            if (id.Length is 0 or > 32 || name.Length == 0 || !IsSha256Hex(hash)) continue;
            if (!ids.Add(id) || !tokens.Add(hash)) continue;
            result.Add(new TvAccess(id, name, hash, tv.Created));
        }
        return result;
    }

    private static List<TvView> NormalizeViews(List<TvView>? views, HashSet<ViewCamera> cameras)
    {
        var result = new List<TvView>(); var slugs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var view in views ?? [])
        {
            if (view is null) continue;
            var name = CleanText(view.Name, 60);
            if (name.Length == 0) continue;
            var selected = ValidCameras(view.Cameras, cameras, MaxCamerasPerView);
            var slug = (view.Slug ?? "").Trim();
            if (slug.Length == 0 || slug.Length > 80 || !ValidSlug().IsMatch(slug)) slug = SlugOf(name);
            if (slug.Length == 0 || slug.Length > 80 || !slugs.Add(slug)) continue;
            result.Add(new TvView(slug, name, Math.Clamp(view.Columns, 0, 8), view.Hd, selected, view.Images));
        }
        return result;
    }

    private static string SlugOf(string name)
    {
        var plain = string.Concat(name.ToLowerInvariant().Select(c => Accented.IndexOf(c) is >= 0 and var at ? Plain[at] : c));
        return NotSlug().Replace(plain, "-").Trim('-');
    }

    private static List<ServerUser> NormalizeUsers(List<ServerUser>? users, HashSet<ViewCamera> cameras)
    {
        var result = new List<ServerUser>(); var ids = new HashSet<string>(StringComparer.Ordinal); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in users ?? [])
        {
            if (user is null) continue;
            var id = (user.Id ?? "").Trim(); var name = CleanText(user.Name, 40);
            if (id.Length is 0 or > 32 || name.Length == 0 || string.Equals(name, "admin", StringComparison.OrdinalIgnoreCase) || !AccessControl.IsValidHash(user.PasswordHash)) continue;
            if (!ids.Add(id) || !names.Add(name)) continue;
            var selected = user.AllCameras ? [] : ValidCameras(user.Cameras, cameras);
            result.Add(new ServerUser(id, name, user.PasswordHash!, user.AllCameras, user.Recordings, selected));
        }
        return result;
    }

    private static List<SavedSession> NormalizeSessions(List<SavedSession>? sessions)
    {
        var result = new List<SavedSession>(); var tokens = new HashSet<string>(StringComparer.Ordinal); var now = DateTime.UtcNow;
        foreach (var session in sessions ?? [])
        {
            if (session is null || session.Until <= now || !IsSha256Hex(session.TokenHash) || !tokens.Add(session.TokenHash)) continue;
            result.Add(new SavedSession(session.TokenHash, session.UserId ?? "", session.Until));
        }
        return result;
    }

    private static List<ViewCamera?> NormalizeAppCameras(List<ViewCamera?>? appCameras, HashSet<ViewCamera> cameras) =>
        [.. (appCameras ?? []).Take(MaxAppCameras).Select(c => c is not null && cameras.Contains(c) ? c : null)];

    private static AlertSettings NormalizeAlerts(AlertSettings alerts, HashSet<ViewCamera> cameras, bool plainSecrets)
    {
        static string Clean(string? text) => (text ?? "").Trim();
        alerts.TelegramToken = plainSecrets ? Clean(alerts.TelegramToken) : alerts.TelegramToken ?? "";
        alerts.TelegramChat = Clean(alerts.TelegramChat);
        alerts.SmtpHost = Clean(alerts.SmtpHost);
        alerts.SmtpUser = Clean(alerts.SmtpUser);
        alerts.SmtpPassword = alerts.SmtpPassword ?? "";
        alerts.EmailFrom = Clean(alerts.EmailFrom);
        alerts.EmailTo = Clean(alerts.EmailTo);
        alerts.DelayMinutes = Math.Clamp(alerts.DelayMinutes, 1, 1440);
        alerts.MotionStart = Math.Clamp(alerts.MotionStart, 0, 1439);
        alerts.MotionEnd = Math.Clamp(alerts.MotionEnd, 0, 1439);
        alerts.MotionPause = Math.Clamp(alerts.MotionPause, 1, 1440);
        alerts.MotionSensitivity = Math.Clamp(alerts.MotionSensitivity, 0, 2);
        alerts.MotionCameras = ValidCameras(alerts.MotionCameras, cameras);
        if (plainSecrets && alerts.TelegramToken.Length > 0 && !TelegramToken().IsMatch(alerts.TelegramToken)) alerts.TelegramToken = "";
        if (alerts.Telegram && (alerts.TelegramToken.Length == 0 || alerts.TelegramChat.Length == 0)) alerts.Telegram = false;
        if (alerts.SmtpPort is < 1 or > 65535) alerts.SmtpPort = 587;
        if (alerts.Email)
        {
            if (alerts.SmtpPort == 465) alerts.Email = false;
            else
            {
                if (alerts.EmailFrom.Length == 0) alerts.EmailFrom = alerts.SmtpUser;
                if (alerts.SmtpHost.Length == 0 || alerts.EmailTo.Length == 0 || !MailAddress.TryCreate(alerts.EmailFrom, out _) || alerts.EmailTo.Split(',').Any(a => !MailAddress.TryCreate(a.Trim(), out _))) alerts.Email = false;
            }
        }
        if (alerts.PublicUrl is { } address)
        {
            address = address.Trim().TrimEnd('/');
            if (address.Length == 0) alerts.PublicUrl = "";
            else if (address.Length > 200 || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.PathAndQuery != "/" || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0) alerts.PublicUrl = null;
            else alerts.PublicUrl = address;
        }
        if (alerts.Motion && (alerts.MotionCameras.Count == 0 || (!alerts.Telegram && !alerts.Email && !alerts.MotionAllDay))) alerts.Motion = false;
        return alerts;
    }

    private static PanelSettings NormalizePanel(PanelSettings? panel)
    {
        try { return (panel ?? new PanelSettings()).Checked(); }
        catch (ServerException) { return new PanelSettings(); }
    }
}
