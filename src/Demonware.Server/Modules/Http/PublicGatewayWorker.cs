using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Demonware.Core;
using Demonware.Core.Monitoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Hosting;

namespace Demonware.Server.Modules.Http;

/// <summary>Terminates TLS for Auth3 and forwards decrypted HTTP to the existing gateway.</summary>
public sealed class PublicGatewayWorker(IConfiguration config, ServiceHealthRegistry health) : BackgroundService
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false
    });
    private WebApplication? _app;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var httpsPort = config.GetValue("Ports:Https", Ports.GatewayHttps);
        var httpPort = config.GetValue("Ports:Http", Ports.GatewayHttp);
        var backendPort = config.GetValue("Ports:HttpBackend", Ports.GatewayBackend);
        var certificatePath = config["Tls:CertificatePath"] ?? "data/auth3-local.pfx";
        if (!Path.IsPathRooted(certificatePath))
            certificatePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, certificatePath));

        using var certificate = LocalAuth3Certificate.LoadOrCreate(certificatePath);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ListenAnyIP(httpPort);
            options.ListenAnyIP(httpsPort, listen => listen.UseHttps(certificate, https =>
            {
                // Let Windows negotiate the enabled TLS versions; explicit v1 protocol flags
                // can make Kestrel fail handshakes on hosts where TLS 1.0/1.1 are disabled.
                https.SslProtocols = SslProtocols.None;
            }));
        });

        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (!context.Request.IsHttps
                && (path.StartsWith("/dashboard", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/dashboard/", StringComparison.OrdinalIgnoreCase)))
            {
                var redirect = new UriBuilder(Uri.UriSchemeHttps, context.Request.Host.Host, httpsPort)
                {
                    Path = $"{context.Request.PathBase}{context.Request.Path}",
                    Query = context.Request.QueryString.Value?.TrimStart('?') ?? string.Empty
                };
                context.Response.Redirect(redirect.Uri.ToString());
                return;
            }
            await next();
        });
        _app.Run(context => ProxyToHttpGateway(context, backendPort));
        await _app.StartAsync(stoppingToken);
        health.Set("HTTP gateway", "TCP", httpPort, true, "Listening on all interfaces");
        health.Set("HTTPS gateway", "TCP", httpsPort, true, $"TLS on all interfaces; backend :{backendPort}");
        Log.Ok("HTTP", $"public listener on 0.0.0.0:{httpPort}");
        Log.Ok("HTTPS", $"public TLS listener on 0.0.0.0:{httpsPort} (backend :{backendPort}) cert={certificatePath}");

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await _app.StopAsync(CancellationToken.None);
            health.Set("HTTP gateway", "TCP", httpPort, false, "Stopped");
            health.Set("HTTPS gateway", "TCP", httpsPort, false, "Stopped");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
            await _app.StopAsync(cancellationToken);
        health.Set("HTTP gateway", "TCP", config.GetValue("Ports:Http", Ports.GatewayHttp), false, "Stopped");
        health.Set("HTTPS gateway", "TCP", config.GetValue("Ports:Https", Ports.GatewayHttps), false, "Stopped");
        _http.Dispose();
        await base.StopAsync(cancellationToken);
    }

    private async Task ProxyToHttpGateway(HttpContext context, int httpPort)
    {
        var originalHost = context.Request.Host.Value;
        var target = $"http://127.0.0.1:{httpPort}{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);

        if (context.Request.ContentLength is > 0
            || context.Request.Headers.ContainsKey("Transfer-Encoding")
            || HttpMethods.IsPost(context.Request.Method)
            || HttpMethods.IsPut(context.Request.Method)
            || HttpMethods.IsPatch(context.Request.Method))
        {
            request.Content = new StreamContent(context.Request.Body);
        }

        foreach (var header in context.Request.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Expect", StringComparison.OrdinalIgnoreCase)
                || header.Key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))
                continue;

            var values = header.Value.ToArray();
            if (!request.Headers.TryAddWithoutValidation(header.Key, values))
                request.Content?.Headers.TryAddWithoutValidation(header.Key, values);
        }

        // HttpListener's non-admin fallback is registered for localhost. Preserve the
        // original authority separately so the gateway can still route by game hostname.
        request.Headers.Host = $"127.0.0.1:{httpPort}";
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", originalHost);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", context.Request.Scheme);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", context.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;

            foreach (var header in response.Headers)
            {
                if (!IsHopByHopHeader(header.Key))
                    context.Response.Headers[header.Key] = header.Value.ToArray();
            }
            foreach (var header in response.Content.Headers)
            {
                if (!IsHopByHopHeader(header.Key))
                    context.Response.Headers[header.Key] = header.Value.ToArray();
            }

            context.Response.Headers.Remove("transfer-encoding");
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error("HTTPS", $"gateway proxy failed: {ex.Message}");
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsync("Gateway unavailable", context.RequestAborted);
            }
        }
    }

    private static bool IsHopByHopHeader(string name) =>
        name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Trailer", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);

    private static class LocalAuth3Certificate
    {
        public static X509Certificate2 LoadOrCreate(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
            {
                try
                {
                    var existing = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.UserKeySet);
                    if (existing.HasPrivateKey && existing.NotAfter > DateTime.UtcNow.AddDays(30))
                        return existing;
                    existing.Dispose();
                }
                catch (CryptographicException) { }
            }

            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            san.AddDnsName("localhost");
            san.AddDnsName("prod.umbrella.demonware.net");
            request.CertificateExtensions.Add(san.Build());

            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
            File.WriteAllBytes(path, generated.Export(X509ContentType.Pfx));
            Log.Info("HTTPS", $"created local Auth3 certificate at {path}");
            return X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.UserKeySet);
        }
    }
}
