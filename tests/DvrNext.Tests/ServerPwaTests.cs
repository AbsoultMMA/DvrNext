using System.Net;
using System.Text.Json;

namespace DvrNext.Tests;

/// <summary>Ícone do servidor na tela inicial do celular (PWA) e arquivos estáticos relacionados.</summary>
public partial class AppFlowTests
{
    [Fact]
    public async Task Server_serves_pwa_manifest_icons_and_service_worker_with_manifest_links()
    {
        await using var server = await RunningServer.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(server.Origin) };
        using (var response = await http.GetAsync("/manifest.webmanifest"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("manifest+json", response.Content.Headers.ContentType?.ToString() ?? "");
            var manifest = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("DvrNext", manifest.GetProperty("name").GetString());
            Assert.Equal("standalone", manifest.GetProperty("display").GetString());
            Assert.Equal("/admin", manifest.GetProperty("start_url").GetString());
            var icons = manifest.GetProperty("icons").EnumerateArray().ToList();
            Assert.Contains(icons, i => i.GetProperty("sizes").GetString() == "192x192");
            Assert.Contains(icons, i => i.GetProperty("sizes").GetString() == "512x512" && i.GetProperty("purpose").GetString() == "any");
            Assert.Contains(icons, i => i.GetProperty("purpose").GetString() == "maskable");
        }
        foreach (var icon in new[] { "/icone-180.png", "/icone-192.png", "/icone-512.png", "/icone-512-maskable.png" })
        {
            using var response = await http.GetAsync(icon);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.True(bytes.Length > 1000);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes[..4]);
        }
        using (var response = await http.GetAsync("/sw.js"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("addEventListener", await response.Content.ReadAsStringAsync());
        }
        foreach (var page in new[] { "/admin", "/tv" })
        {
            using var response = await http.GetAsync(page);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("rel=\"manifest\" href=\"/manifest.webmanifest\"", html);
            Assert.Contains("apple-touch-icon", html);
            var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("manifest-src 'self'", csp);
            Assert.Contains("worker-src 'self'", csp);
        }
    }
}
