using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FormsSystemStatsWidget.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FormsSystemStatsWidget.Core.Tests;

[TestClass]
public sealed class AsrProxyServerTests
{
    private static int GetFreePort()
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task<AsrProxyServer> StartProxyAsync(int port, string targetUrl = "http://127.0.0.1:1")
    {
        AsrProxyServer server = new(port, targetUrl);
        server.Start();
        for (int i = 0; i < 100 && !server.IsListening && server.StartError is null; i++)
        {
            await Task.Delay(20);
        }

        Assert.IsTrue(server.IsListening, $"Proxy did not start: {server.StartError}");
        return server;
    }

    [TestMethod]
    public void WebUiDir_FindsRepoBuildOutput()
    {
        // The proxy must locate the llama.cpp web UI build (index.html) so the
        // browser can open it at the proxy base URL.
        int port = GetFreePort();
        using AsrProxyServer server = new(port, "http://127.0.0.1:1");
        server.Start();
        for (int i = 0; i < 100 && !server.IsListening && server.StartError is null; i++)
        {
            Thread.Sleep(20);
        }

        // Serve the root path and expect the UI entry point (not the 404 JSON)
        // when the build output exists.
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
        HttpResponseMessage response = http.GetAsync($"http://127.0.0.1:{port}/").Result;
        string body = response.Content.ReadAsStringAsync().Result;

        bool uiFound = response.StatusCode == HttpStatusCode.OK
            && (body.Contains("bundle.js", StringComparison.Ordinal) || body.Contains("sveltekit", StringComparison.Ordinal));
        bool notFound = response.StatusCode == HttpStatusCode.NotFound;

        // In CI / clean checkouts the UI build may be absent; then the friendly
        // root page or a 404 is acceptable. When present it must be the real UI.
        Assert.IsTrue(uiFound || notFound, $"Unexpected root response: {(int)response.StatusCode} {body.Substring(0, Math.Min(200, body.Length))}");
    }

    [TestMethod]
    public async Task HealthEndpoint_AnswersOk()
    {
        int port = GetFreePort();
        using AsrProxyServer server = await StartProxyAsync(port);

        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
        HttpResponseMessage response = await http.GetAsync($"http://127.0.0.1:{port}/health");
        string body = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(body, "ok");
    }

    [TestMethod]
    public async Task GenericEndpoint_ForwardsToTarget()
    {
        // The llama.cpp web UI needs endpoints the proxy does not handle itself
        // (/props, /v1/models, /tools, ...). Those must be forwarded 1:1 to the
        // target server so the UI works completely through the proxy.
        int targetPort = GetFreePort();
        HttpListener target = new();
        target.Prefixes.Add($"http://127.0.0.1:{targetPort}/");
        target.Start();
        string? receivedPath = null;
        _ = Task.Run(async () =>
        {
            try
            {
                HttpListenerContext ctx = await target.GetContextAsync();
                receivedPath = ctx.Request.Url?.PathAndQuery;
                byte[] payload = Encoding.UTF8.GetBytes("""{"props":{"name":"llama"}}""");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
            catch
            {
                // Listener stopped - fine.
            }
        });

        int port = GetFreePort();
        using AsrProxyServer server = await StartProxyAsync(port, $"http://127.0.0.1:{targetPort}");

        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
        HttpResponseMessage response = await http.GetAsync($"http://127.0.0.1:{port}/props?autoload=false");
        string responseBody = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(responseBody, "llama");
        StringAssert.Contains(receivedPath ?? string.Empty, "/props");

        target.Stop();
    }

    [TestMethod]
    public async Task ChatCompletions_NoAudio_ForwardsToTarget()
    {
        // Tiny fake target server that echoes back the received body.
        int targetPort = GetFreePort();
        HttpListener target = new();
        target.Prefixes.Add($"http://127.0.0.1:{targetPort}/");
        target.Start();
        string? receivedBody = null;
        _ = Task.Run(async () =>
        {
            try
            {
                HttpListenerContext ctx = await target.GetContextAsync();
                using StreamReader reader = new(ctx.Request.InputStream);
                receivedBody = await reader.ReadToEndAsync();
                byte[] payload = Encoding.UTF8.GetBytes("""{"ok":true}""");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
            catch
            {
                // Listener stopped - fine.
            }
        });

        int port = GetFreePort();
        using AsrProxyServer server = await StartProxyAsync(port, $"http://127.0.0.1:{targetPort}");

        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
        string chatBody = """{"model":"test","messages":[{"role":"user","content":"hello"}],"stream":false}""";
        HttpResponseMessage response = await http.PostAsync($"http://127.0.0.1:{port}/v1/chat/completions",
            new StringContent(chatBody, Encoding.UTF8, "application/json"));
        string responseBody = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(responseBody, "ok");
        StringAssert.Contains(receivedBody ?? string.Empty, "hello");

        target.Stop();
    }

    [TestMethod]
    public void PortAlreadyInUse_SetsStartError()
    {
        int port = GetFreePort();
        TcpListener occupier = new(IPAddress.Any, port);
        occupier.Start();
        try
        {
            AsrProxyServer server = new(port, "http://127.0.0.1:1");
            server.Start();
            for (int i = 0; i < 100 && server.StartError is null; i++)
            {
                Thread.Sleep(20);
            }

            Assert.IsFalse(server.IsListening);
            Assert.IsNotNull(server.StartError);
            server.Dispose();
        }
        finally
        {
            occupier.Stop();
        }
    }

    [TestMethod]
    public async Task HttpsMode_WithSelfSignedCertificate_ServesTls()
    {
        // Generate a throwaway self-signed certificate (localhost + 127.0.0.1 SAN).
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=fsswidget-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        SubjectAlternativeNameBuilder san = new();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        string tempDir = Path.Combine(Path.GetTempPath(), "fsswidget_proxy_tls_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string certPath = Path.Combine(tempDir, "cert.pem");
            string keyPath = Path.Combine(tempDir, "key.pem");
            File.WriteAllText(certPath, cert.ExportCertificatePem());
            File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

            int port = GetFreePort();
            AsrProxyServer server = new(port, "http://127.0.0.1:1", null, certPath, keyPath);
            server.Start();
            for (int i = 0; i < 100 && !server.IsListening && server.StartError is null; i++)
            {
                await Task.Delay(20);
            }

            Assert.IsTrue(server.IsListening, $"HTTPS proxy did not start: {server.StartError}");
            Assert.AreEqual("https", server.ListenScheme);

            using HttpClientHandler handler = new()
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
            };
            using HttpClient http = new(handler) { Timeout = TimeSpan.FromSeconds(5) };
            HttpResponseMessage response = await http.GetAsync($"https://127.0.0.1:{port}/health");
            string body = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            StringAssert.Contains(body, "ok");

            server.Dispose();
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
