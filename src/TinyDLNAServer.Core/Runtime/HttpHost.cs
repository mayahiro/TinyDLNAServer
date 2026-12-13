using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;
using Microsoft.Extensions.Hosting;

namespace TinyDLNAServer;

internal sealed record Publication(MediaCatalogSnapshot Snapshot, CancellationToken Generation);
internal sealed record HostContext(Settings Settings, Binding[] Bindings, int BootId, int ConfigId,
    Func<Publication> Publication, IFileBoundaryVerifier Boundary, ServerLog Log, CancellationToken Stop)
{
    internal IPNetwork[] Extra { get; } = Settings.Network.AllowedCidrs.Select(IPNetwork.Parse).ToArray();
}

internal sealed class HttpHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private Discovery? _discovery;

    private HttpHost(HostContext context)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = context.Settings.Limits.MaxConcurrentConnections;
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            options.Limits.MaxRequestBodySize = 65536;
            options.Limits.MinResponseDataRate = null;
            foreach (var nic in context.Bindings)
                options.Listen(nic.Address, context.Settings.Network.Port, o => o.Protocols = HttpProtocols.Http1);
        });
        _app = builder.Build();
        _app.Run(new HttpDispatcher(context).DispatchAsync);
    }

    internal static async Task<IAsyncDisposable> StartAsync(HostContext context, bool discover = true)
    {
        if (context.Bindings.Length == 0) throw new InvalidOperationException("No HTTP bindings");
        var host = new HttpHost(context);
        try
        {
            await host._app.StartAsync(context.Stop);
            foreach (var nic in context.Bindings)
                context.Log.Write($"HTTP 待受開始 http://{nic.Address}:{context.Settings.Network.Port}/");
            if (discover)
            {
                host._discovery = new Discovery(context);
                host._discovery.Start();
            }
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_discovery != null) await _discovery.DisposeAsync();
        }
        finally
        {
            using var timeout = new CancellationTokenSource(3000);
            try { await _app.StopAsync(timeout.Token); }
            catch (OperationCanceledException) { }
            finally { await _app.DisposeAsync(); }
        }
    }
}

internal sealed class HttpDispatcher(HostContext host)
{
    private readonly MediaSender _media = new(host.Settings.Limits.MaxConcurrentMediaStreams, host.Boundary, host.Log);
    private readonly Soap _soap = new(host.Settings.Limits.MaxConcurrentBrowseRequests);
    private readonly Dictionary<IPAddress, Endpoint> _endpoints = host.Bindings.ToDictionary(b => b.Address, b =>
    {
        var origin = $"http://{b.Address}:{host.Settings.Network.Port}";
        return new Endpoint(b, origin, Descriptions.Device(host.Settings, origin, host.ConfigId));
    });

    private sealed record Endpoint(Binding Binding, string Origin, byte[] Device);

    internal async Task DispatchAsync(HttpContext context)
    {
        var connection = context.Connection;
        var response = context.Response;
        var request = context.Request;
        if (host.Stop.IsCancellationRequested || connection.LocalIpAddress is not { } local ||
            !_endpoints.TryGetValue(local, out var ep) || !ep.Binding.Allows(connection.RemoteIpAddress, host.Extra))
        {
            response.StatusCode = 403;
            return;
        }

        var publication = host.Publication();
        var path = request.Path.Value ?? "";
        try
        {
            if (path.AsSpan().StartsWith("/media/", StringComparison.Ordinal))
            {
                if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
                {
                    response.StatusCode = 405;
                    response.Headers.Allow = "GET, HEAD";
                    return;
                }
                await _media.SendAsync(context, publication.Snapshot, path, host.Stop);
                return;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, host.Stop, publication.Generation);
            if (path is "/control/ContentDirectory" or "/control/ConnectionManager")
            {
                if (!HttpMethods.IsPost(request.Method))
                {
                    response.StatusCode = 405;
                    response.Headers.Allow = "POST";
                    return;
                }
                await _soap.HandleAsync(context, path == "/control/ContentDirectory",
                    publication.Snapshot, ep.Origin, linked.Token);
                return;
            }
            byte[]? data = path.AsSpan() switch
            {
                "/device.xml" => ep.Device,
                "/icons/icon-48.png" => Descriptions.SmallIcon,
                "/icons/icon-120.png" => Descriptions.LargeIcon,
                "/scpd/ContentDirectory.xml" => Descriptions.DirectoryScpd,
                "/scpd/ConnectionManager.xml" => Descriptions.ConnectionScpd,
                _ => null
            };
            if (data == null) { response.StatusCode = 404; return; }
            bool head = HttpMethods.IsHead(request.Method);
            if (!head && !HttpMethods.IsGet(request.Method))
            {
                response.StatusCode = 405;
                response.Headers.Allow = "GET, HEAD";
                return;
            }
            response.ContentType = path.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : Descriptions.XmlType;
            response.ContentLength = data.Length;
            if (!head) await response.Body.WriteAsync(data, linked.Token);
        }
        catch (BadHttpRequestException ex) { response.StatusCode = ex.StatusCode; }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { context.Abort(); }
        catch (Exception ex)
        {
            host.Log.Write($"HTTP 処理エラー {ex.GetType().Name}", Level.Error);
            if (response.HasStarted) context.Abort();
            else { response.Clear(); response.StatusCode = 500; }
        }
    }
}
