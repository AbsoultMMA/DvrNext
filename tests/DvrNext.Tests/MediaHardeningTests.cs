using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Recording;

namespace DvrNext.Tests;

public class MediaHardeningTests
{
    [Theory]
    [InlineData("frame=  401 fps= 25 q=28.0 size= 100kB time=00:00:16.04 bitrate= 5.0kbits/s speed=1x")]
    [InlineData("frame=  404 fps= 25 q=28.1 size= 101kB time=00:00:16.16 bitrate= 5.0kbits/s speed=1x")]
    [InlineData("out_time_us=404000")]
    [InlineData("size= 404kB")]
    public void Statistics_lines_do_not_classify_as_authentication_or_not_found(string line)
    {
        var failure = RtspVideoPlayer.ClassifyFailure(line, 1, playback: false);
        Assert.Equal(VideoFailureKind.Other, failure.Kind);
    }

    [Fact]
    public void A_real_refusal_is_still_classified_among_statistics_lines()
    {
        const string stats = "frame=  401 fps= 25 q=28.0 size= 100kB time=00:00:16.04 bitrate= 5.0kbits/s speed=1x";
        var auth = RtspVideoPlayer.ClassifyFailure(stats + "\nmethod DESCRIBE failed: 401 Unauthorized", 1, playback: false);
        Assert.Equal(VideoFailureKind.Authentication, auth.Kind);
        var notFound = RtspVideoPlayer.ClassifyFailure(stats + "\nmethod DESCRIBE failed: 404 Not Found", 1, playback: true);
        Assert.Equal(VideoFailureKind.NotFound, notFound.Kind);
    }

    [Theory]
    [InlineData("frame=  401 fps= 25 q=28.0", true)]
    [InlineData("size= 100kB", true)]
    [InlineData("out_time_us=404000", true)]
    [InlineData("progress=continue", true)]
    [InlineData("total_size=1234", true)]
    [InlineData("method DESCRIBE failed: 401 Unauthorized", false)]
    [InlineData("Option rtsp_transport not found", false)]
    public void Progress_and_statistics_lines_are_recognised(string line, bool expected) =>
        Assert.Equal(expected, RtspVideoPlayer.IsProgressOrStatsLine(line));

    [Fact]
    public async Task Counting_proxy_keeps_query_without_credentials_and_answers_a_basic_challenge()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:pw"));
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("DESCRIBE ", first);
                Assert.DoesNotContain("Authorization:", first);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Basic realm=\"dvr\"\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("DESCRIBE ", retry);
                Assert.Equal(1, CountHeader(retry, "Authorization"));
                Assert.Contains($"Authorization: {expected}", retry);
                var response = $"RTSP/1.0 200 OK\r\nCSeq: 1\r\nContent-Base: rtsp://127.0.0.1:{upstreamPort}?channel=1\r\n\r\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
            });
            await using var proxy = RtspCountingProxy.Start($"rtsp://admin:pw@127.0.0.1:{upstreamPort}?channel=1");
            Assert.Equal($"rtsp://127.0.0.1:{proxy.Port}?channel=1", proxy.Url);
            Assert.DoesNotContain("admin", proxy.Url);
            Assert.DoesNotContain("@", proxy.Url);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var clientStream = client.GetStream();
            await clientStream.WriteAsync(Encoding.UTF8.GetBytes($"DESCRIBE rtsp://127.0.0.1:{proxy.Port}?channel=1 RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var header = Encoding.UTF8.GetString(await ReadHeaderAsync(clientStream, timeout.Token));
            Assert.Contains("200 OK", header);
            Assert.Contains($"Content-Base: rtsp://127.0.0.1:{proxy.Port}?channel=1", header);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData("MD5", true)]
    [InlineData("MD5", false)]
    [InlineData("MD5-sess", true)]
    [InlineData("MD5-sess", false)]
    [InlineData("SHA-256", true)]
    [InlineData("SHA-256", false)]
    [InlineData("SHA-256-sess", true)]
    [InlineData("SHA-256-sess", false)]
    public async Task Counting_proxy_answers_digest_challenges(string algorithm, bool qop)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            const string user = "admin", password = "pw", realm = "dvr", nonce = "n1", opaqueValue = "op1";
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.DoesNotContain("Authorization:", first);
                var qopPart = qop ? ", qop=\"auth\"" : "";
                var challenge = $"RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Digest realm=\"{realm}\", nonce=\"{nonce}\", opaque=\"{opaqueValue}\", algorithm={algorithm}{qopPart}\r\n\r\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(challenge), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("DESCRIBE ", retry);
                Assert.Contains("CSeq: 1", retry);
                Assert.Equal(1, CountHeader(retry, "Authorization"));
                AssertDigestAuthorization(retry, "DESCRIBE", $"rtsp://127.0.0.1:{upstreamPort}/cam", user, password, realm, nonce, algorithm, qop, opaqueValue);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"), serverTimeout.Token);
            });
            await using var proxy = RtspCountingProxy.Start($"rtsp://admin:pw@127.0.0.1:{upstreamPort}/cam");
            Assert.DoesNotContain("@", proxy.Url);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"DESCRIBE rtsp://127.0.0.1:{proxy.Port}/cam RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var header = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("200 OK", header);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Counting_proxy_answers_digest_challenges_and_still_measures_and_rewrites()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            const string user = "us@r", password = "p:ss", realm = "dvr";
            var sdp = $"v=0\r\nm=video 0 RTP/AVP 96\r\na=control:rtsp://127.0.0.1:{upstreamPort}/cam/track1\r\n";
            var rtpPacket = new byte[36];
            rtpPacket[0] = (byte)'$'; rtpPacket[1] = 0; rtpPacket[2] = 0; rtpPacket[3] = 32; rtpPacket[4] = 0x80; rtpPacket[5] = 96;
            for (var i = 6; i < rtpPacket.Length; i++) rtpPacket[i] = 0xAB;
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var describe = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith($"DESCRIBE rtsp://127.0.0.1:{upstreamPort}/cam/realmonitor?channel=1&subtype=0 RTSP/1.0", describe);
                Assert.DoesNotContain("Authorization:", describe);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Digest realm=\"dvr\", nonce=\"n1\", qop=\"auth\", opaque=\"op1\", algorithm=MD5\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var describeRetry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.Equal(1, CountHeader(describeRetry, "Authorization"));
                AssertDigestAuthorization(describeRetry, "DESCRIBE", $"rtsp://127.0.0.1:{upstreamPort}/cam/realmonitor?channel=1&subtype=0", user, password, realm, "n1", "MD5", true, "op1");
                var response = $"RTSP/1.0 200 OK\r\nCSeq: 1\r\nContent-Base: rtsp://127.0.0.1:{upstreamPort}/cam/realmonitor?channel=1&subtype=0/\r\nContent-Type: application/sdp\r\nContent-Length: {Encoding.UTF8.GetByteCount(sdp)}\r\n\r\n{sdp}";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var play = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("PLAY ", play);
                Assert.DoesNotContain("Authorization:", play);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 2\r\nWWW-Authenticate: Digest realm=\"dvr\", nonce=\"n2\", qop=\"auth\", opaque=\"op1\", algorithm=MD5, stale=true\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var playRetry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("PLAY ", playRetry);
                Assert.Equal(1, CountHeader(playRetry, "Authorization"));
                AssertDigestAuthorization(playRetry, "PLAY", $"rtsp://127.0.0.1:{upstreamPort}/cam/realmonitor?channel=1&subtype=0", user, password, realm, "n2", "MD5", true, "op1");
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 2\r\n\r\n"), serverTimeout.Token);
                await stream.WriteAsync(rtpPacket, serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                await Task.Delay(500, serverTimeout.Token);
            });
            var upstreamUrl = $"rtsp://us%40r:p%3Ass@127.0.0.1:{upstreamPort}/cam/realmonitor?channel=1&subtype=0";
            await using var proxy = RtspCountingProxy.Start(upstreamUrl);
            Assert.Equal($"rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0", proxy.Url);
            Assert.DoesNotContain("us%40r", proxy.Url);
            Assert.DoesNotContain("p%3Ass", proxy.Url);
            Assert.DoesNotContain("@", proxy.Url);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var clientStream = client.GetStream();
            await clientStream.WriteAsync(Encoding.UTF8.GetBytes($"DESCRIBE rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0 RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var describeHeader = Encoding.UTF8.GetString(await ReadHeaderAsync(clientStream, timeout.Token));
            Assert.Contains($"Content-Base: rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0/", describeHeader);
            var body = new byte[ContentLengthOf(describeHeader)];
            await clientStream.ReadExactlyAsync(body, timeout.Token);
            var sdpReceived = Encoding.UTF8.GetString(body);
            Assert.Contains($"a=control:rtsp://127.0.0.1:{proxy.Port}/cam/track1", sdpReceived);
            Assert.DoesNotContain($":{upstreamPort}", describeHeader + sdpReceived);
            await clientStream.WriteAsync(Encoding.UTF8.GetBytes($"PLAY rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0 RTSP/1.0\r\nCSeq: 2\r\n\r\n"), timeout.Token);
            var playResponse = Encoding.UTF8.GetString(await ReadHeaderAsync(clientStream, timeout.Token));
            Assert.Contains("200 OK", playResponse);
            var receivedPacket = new byte[rtpPacket.Length];
            await clientStream.ReadExactlyAsync(receivedPacket, timeout.Token);
            Assert.Equal(rtpPacket, receivedPacket);
            await WaitUntilAsync(() => proxy.SampleKbps() > 0, 3000);
            Assert.True(proxy.SampleKbps() > 0);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Counting_proxy_recomputes_digest_after_a_stale_second_401()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.DoesNotContain("Authorization:", first);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Digest realm=\"dvr\", nonce=\"n1\", qop=\"auth\", algorithm=MD5\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry1 = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                AssertDdigestMarker(retry1, $"rtsp://127.0.0.1:{upstreamPort}/cam", "n1");
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Digest realm=\"dvr\", nonce=\"n2\", qop=\"auth\", algorithm=MD5, stale=true\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry2 = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.Equal(1, CountHeader(retry2, "Authorization"));
                AssertDdigestMarker(retry2, $"rtsp://127.0.0.1:{upstreamPort}/cam", "n2");
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"), serverTimeout.Token);
            });
            await using var proxy = RtspCountingProxy.Start($"rtsp://admin:pw@127.0.0.1:{upstreamPort}/cam");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"DESCRIBE rtsp://127.0.0.1:{proxy.Port}/cam RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var header = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("200 OK", header);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Counting_proxy_preserves_request_body_on_an_auth_retry()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:pw"));
            var body = Encoding.UTF8.GetBytes("hello world");
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("SET_PARAMETER ", first);
                Assert.DoesNotContain("Authorization:", first);
                var firstBody = new byte[body.Length];
                await stream.ReadExactlyAsync(firstBody, serverTimeout.Token);
                Assert.Equal(body, firstBody);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Basic realm=\"dvr\"\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.Contains($"Authorization: {expected}", retry);
                Assert.Contains($"Content-Length: {body.Length}", retry);
                var retryBody = new byte[body.Length];
                await stream.ReadExactlyAsync(retryBody, serverTimeout.Token);
                Assert.Equal(body, retryBody);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"), serverTimeout.Token);
            });
            await using var proxy = RtspCountingProxy.Start($"rtsp://admin:pw@127.0.0.1:{upstreamPort}/cam");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var request = $"SET_PARAMETER rtsp://127.0.0.1:{proxy.Port}/cam RTSP/1.0\r\nCSeq: 1\r\nContent-Type: text/parameters\r\nContent-Length: {body.Length}\r\n\r\nhello world";
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(request), timeout.Token);
            var response = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("200 OK", response);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Counting_proxy_replaces_client_authorization_on_retry_without_duplicating()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:pw"));
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.Equal(1, CountHeader(first, "Authorization"));
                Assert.Contains("Authorization: Basic Y2xpZW50OnNlY3JldA==", first);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Basic realm=\"dvr\"\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.Equal(1, CountHeader(retry, "Authorization"));
                Assert.Contains($"Authorization: {expected}", retry);
                Assert.DoesNotContain("Y2xpZW50", retry);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"), serverTimeout.Token);
            });
            await using var proxy = RtspCountingProxy.Start($"rtsp://admin:pw@127.0.0.1:{upstreamPort}/cam");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"DESCRIBE rtsp://127.0.0.1:{proxy.Port}/cam RTSP/1.0\r\nCSeq: 1\r\nAuthorization: Basic Y2xpZW50OnNlY3JldA==\r\n\r\n"), timeout.Token);
            var header = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("200 OK", header);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData(false, "Basic realm=\"dvr\"")]
    [InlineData(true, "Digest realm=\"dvr\", algorithm=SHA-512, nonce=\"n1\"")]
    public async Task Counting_proxy_forwards_401_when_it_cannot_answer(bool withCredentials, string challenge)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.DoesNotContain("Authorization:", first);
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: {challenge}\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                await AssertNoMoreDataAsync(stream, 250);
            });
            await using var proxy = withCredentials
                ? RtspCountingProxy.Start($"rtsp://admin:pw@127.0.0.1:{upstreamPort}/cam")
                : RtspCountingProxy.Start($"rtsp://127.0.0.1:{upstreamPort}/cam");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"DESCRIBE rtsp://127.0.0.1:{proxy.Port}/cam RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var header = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("401 Unauthorized", header);
            Assert.Contains("WWW-Authenticate:", header);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(1, false)]
    public async Task Speed_proxy_answers_basic_challenge_and_keeps_scale(int speed, bool expectScale)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:p@ss"));
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("PLAY ", first);
                Assert.DoesNotContain("Authorization:", first);
                if (expectScale) Assert.Contains($"Scale: {speed}.0", first);
                else Assert.DoesNotContain("Scale:", first);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Basic realm=\"dvr\"\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("PLAY ", retry);
                Assert.Equal(1, CountHeader(retry, "Authorization"));
                Assert.Contains($"Authorization: {expected}", retry);
                if (expectScale) Assert.Contains($"Scale: {speed}.0", retry);
                else Assert.DoesNotContain("Scale:", retry);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"), serverTimeout.Token);
            });
            await using var proxy = RtspSpeedProxy.Start((IPEndPoint)listener.LocalEndpoint, speed, "user", "p@ss");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes("PLAY rtsp://127.0.0.1/cam/playback RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var response = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("200 OK", response);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Speed_proxy_answers_digest_challenge_and_keeps_scale()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("PLAY ", first);
                Assert.Contains("Scale: 2.0", first);
                Assert.DoesNotContain("Authorization:", first);
                await stream.WriteAsync(Encoding.UTF8.GetBytes("RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: Digest realm=\"dvr\", nonce=\"n1\", qop=\"auth\", opaque=\"op1\", algorithm=MD5\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                var retry = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("PLAY ", retry);
                Assert.Equal(1, CountHeader(retry, "Authorization"));
                Assert.Contains("Scale: 2.0", retry);
                AssertDigestAuthorization(retry, "PLAY", "rtsp://127.0.0.1/cam/playback", "admin", "pw", "dvr", "n1", "MD5", true, "op1");
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"), serverTimeout.Token);
            });
            await using var proxy = RtspSpeedProxy.Start((IPEndPoint)listener.LocalEndpoint, 2, "admin", "pw");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes("PLAY rtsp://127.0.0.1/cam/playback RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var response = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("200 OK", response);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData(false, "Basic realm=\"dvr\"")]
    [InlineData(true, "Digest realm=\"dvr\", algorithm=SHA-512, nonce=\"n1\"")]
    public async Task Speed_proxy_forwards_401_when_it_cannot_answer(bool withCredentials, string challenge)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var stream = connection.GetStream();
                var first = Encoding.UTF8.GetString(await ReadHeaderAsync(stream, serverTimeout.Token));
                Assert.StartsWith("PLAY ", first);
                Assert.DoesNotContain("Authorization:", first);
                Assert.Contains("Scale: 2.0", first);
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: {challenge}\r\n\r\n"), serverTimeout.Token);
                await stream.FlushAsync(serverTimeout.Token);
                await AssertNoMoreDataAsync(stream, 250);
            });
            await using var proxy = withCredentials
                ? RtspSpeedProxy.Start((IPEndPoint)listener.LocalEndpoint, 2, "user", "pw")
                : RtspSpeedProxy.Start((IPEndPoint)listener.LocalEndpoint, 2);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.LocalEndpoint.Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes("PLAY rtsp://127.0.0.1/cam/playback RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
            var response = Encoding.UTF8.GetString(await ReadHeaderAsync(client.GetStream(), timeout.Token));
            Assert.Contains("401 Unauthorized", response);
            Assert.Contains("WWW-Authenticate:", response);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Rtsp_url_overloads_without_credentials_keep_the_same_path_and_query()
    {
        var endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 554);
        var (start, end) = RecordingPeriod.Parse("2026-10-26 13:39:36", "2026-10-26 13:44:36");
        Assert.Equal("rtsp://192.0.2.10:554/cam/realmonitor?channel=2&subtype=0", RtspUrls.Live(endpoint, 1, true));
        Assert.Equal("rtsp://192.0.2.10:554/cam/realmonitor?channel=1&subtype=1", RtspUrls.Live(endpoint, 0, false));
        Assert.Equal("rtsp://192.0.2.10:554/cam/playback?channel=2&starttime=2026_10_26_13_39_36&endtime=2026_10_26_13_44_36", RtspUrls.Playback(endpoint, 1, start, end));
        Assert.Equal(RtspUrls.Playback(endpoint, 1, start, end), RtspUrls.Export(endpoint, 1, start, end, true));
        Assert.EndsWith("&subtype=1", RtspUrls.Export(endpoint, 1, start, end, false));
        Assert.Equal("rtsp://admin:p%40ss%3Aword%2Fx@192.0.2.10:554/cam/realmonitor?channel=2&subtype=0", RtspUrls.Live(endpoint, "admin", "p@ss:word/x", 1, true));
        Assert.Equal("rtsp://admin:pw@192.0.2.10:554/cam/playback?channel=2&starttime=2026_10_26_13_39_36&endtime=2026_10_26_13_44_36", RtspUrls.Playback(endpoint, "admin", "pw", 1, start, end));
    }

    [Fact]
    public void A_protected_recording_is_not_replaced_by_a_compacted_copy()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dvrnext-hardening-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var original = Path.Combine(folder, "10-00-00.mp4");
            var reduced = Path.Combine(folder, "reduced.tmp");
            File.WriteAllBytes(original, [1, 2, 3]);
            File.WriteAllBytes(reduced, [4, 5]);
            var file = new RecordingFile(original, 1, 0, new DateTime(2026, 1, 1, 10, 0, 0), 3);
            RecordingLibrary.SetProtected(file, true);
            Assert.False(RecordingLibrary.ReplaceWithCompacted(file, reduced));
            Assert.True(File.ReadAllBytes(original).SequenceEqual(new byte[] { 1, 2, 3 }));
            Assert.True(File.Exists(reduced));
            RecordingLibrary.SetProtected(file, false);
            Assert.True(RecordingLibrary.ReplaceWithCompacted(file, reduced));
            Assert.True(File.ReadAllBytes(original).SequenceEqual(new byte[] { 4, 5 }));
            Assert.True(File.Exists(Path.ChangeExtension(original, ".misto")));
            Assert.False(File.Exists(reduced));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<byte[]> ReadHeaderAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, ct);
            if (read == 0) throw new IOException("Conexão encerrada antes do cabeçalho RTSP.");
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == (byte)'\r' && bytes[^3] == (byte)'\n' && bytes[^2] == (byte)'\r' && bytes[^1] == (byte)'\n') break;
        }
        return [.. bytes];
    }

    private static int CountHeader(string header, string name) =>
        header.Split("\r\n").Count(line =>
        {
            var colon = line.IndexOf(':');
            return colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase);
        });

    private static int ContentLengthOf(string header)
    {
        foreach (var line in header.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                return int.Parse(line[(colon + 1)..].Trim());
        }
        return 0;
    }

    private static string? HeaderValue(string header, string name)
    {
        foreach (var line in header.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return line[(colon + 1)..].Trim();
        }
        return null;
    }

    private static Dictionary<string, string> ParseAuthParameters(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < value.Length)
        {
            while (index < value.Length && (value[index] == ' ' || value[index] == ',')) index++;
            if (index >= value.Length) break;
            var nameStart = index;
            while (index < value.Length && value[index] != '=' && value[index] != ',') index++;
            var name = value[nameStart..index].Trim();
            if (index >= value.Length || value[index] != '=') { while (index < value.Length && value[index] != ',') index++; continue; }
            index++;
            while (index < value.Length && value[index] == ' ') index++;
            string item;
            if (index < value.Length && value[index] == '"')
            {
                index++;
                var builder = new StringBuilder();
                while (index < value.Length && value[index] != '"')
                {
                    if (value[index] == '\\' && index + 1 < value.Length) { index++; builder.Append(value[index]); }
                    else builder.Append(value[index]);
                    index++;
                }
                if (index < value.Length && value[index] == '"') index++;
                item = builder.ToString();
            }
            else
            {
                var start = index;
                while (index < value.Length && value[index] != ',') index++;
                item = value[start..index].Trim();
            }
            if (name.Length > 0) result[name] = item;
        }
        return result;
    }

    private static void AssertDigestAuthorization(string header, string method, string uri, string username, string password, string realm, string nonce, string algorithm, bool expectQop, string? opaque)
    {
        var value = HeaderValue(header, "Authorization");
        Assert.NotNull(value);
        Assert.StartsWith("Digest ", value);
        var parameters = ParseAuthParameters(value!["Digest ".Length..]);
        Assert.Equal(username, parameters["username"]);
        Assert.Equal(realm, parameters["realm"]);
        Assert.Equal(nonce, parameters["nonce"]);
        Assert.Equal(uri, parameters["uri"]);
        Assert.Equal(algorithm, parameters.TryGetValue("algorithm", out var announced) ? announced : "MD5");
        if (opaque is not null) Assert.Equal(opaque, parameters["opaque"]);
        var cnonce = parameters.TryGetValue("cnonce", out var found) ? found : "";
        Func<string, string> hash = algorithm.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase) ? Sha256Hex : Md5Hex;
        var ha1 = hash($"{username}:{realm}:{password}");
        if (algorithm.EndsWith("-sess", StringComparison.OrdinalIgnoreCase)) ha1 = hash($"{ha1}:{nonce}:{cnonce}");
        var ha2 = hash($"{method}:{uri}");
        if (expectQop)
        {
            Assert.Equal("auth", parameters["qop"]);
            var nc = parameters["nc"];
            Assert.Matches("^[0-9a-f]{8}$", nc);
            Assert.Equal(hash($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}"), parameters["response"]);
        }
        else
        {
            Assert.False(parameters.ContainsKey("qop"));
            Assert.Equal(hash($"{ha1}:{nonce}:{ha2}"), parameters["response"]);
        }
    }

    private static void AssertDdigestMarker(string header, string uri, string nonce)
    {
        AssertDigestAuthorization(header, "DESCRIBE", uri, "admin", "pw", "dvr", nonce, "MD5", true, null);
    }

    private static string Md5Hex(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static async Task AssertNoMoreDataAsync(Stream stream, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[1];
        try
        {
            var read = await stream.ReadAsync(buffer, cts.Token);
            Assert.True(read == 0, "O proxy não deveria reenviar a requisição.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condição não satisfeita no prazo.");
            await Task.Delay(20);
        }
    }
}
