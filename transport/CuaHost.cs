using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeepSeek.Cua.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PiCua;

public static class CuaHost
{
    public const int MaxRequest = 1024 * 1024, MaxResponse = 32 * 1024 * 1024;
    private const int MaxAuth = 1024;
    public static async Task Run(ServerConfig config, Func<IDesktopSession> createSession)
    {
        using var cert = config.LoadCertificate();
        string pin = "sha256:" + Convert.ToHexStringLower(cert.GetCertHash(HashAlgorithmName.SHA256));
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Host.UseConsoleLifetime();
        builder.WebHost.UseKestrel(options => {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 16;
            options.Limits.MaxConcurrentUpgradedConnections = 8;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Listen(IPAddress.Parse(config.Listen), config.Port, endpoint => {
                endpoint.Protocols = HttpProtocols.Http1;
                endpoint.UseHttps(tls => {
                    tls.ServerCertificate = cert;
                    tls.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                });
            });
        });
        await using var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions {
            KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(15)
        });
        using var controller = new SemaphoreSlim(1, 1);
        app.Run(async ctx => {
            if (!ctx.Request.IsHttps || ctx.Request.Path != "/cua" || ctx.Request.Headers.ContainsKey("Origin") ||
                !ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 404; return; }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping);
            var address = ctx.Connection.RemoteIpAddress;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(10));
                if (!await Authenticate(socket, config.Psk, pin, handshake.Token))
                {
                    Console.Error.WriteLine($"{address} 认证失败");
                    await Send(socket, Rpc.Error("auth", -32001, "AUTH_FAILED", "认证失败"), handshake.Token);
                    return;
                }
                if (!controller.Wait(0))
                {
                    await Send(socket, Rpc.Error("auth", -32002, "BUSY", "已有控制会话，请稍后重试"), handshake.Token);
                    return;
                }
                try
                {
                    await using var session = createSession();
                    Console.WriteLine($"{address} 已连接，可控制当前桌面；Ctrl+C 停止服务");
                    await Send(socket, Rpc.Success("auth", new { version = 1 }), handshake.Token);
                    await Serve(socket, session, lifetime.Token);
                }
                finally { controller.Release(); Console.WriteLine($"{address} 已断开"); }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or InvalidDataException
                or NativeFailure or JsonException or DecoderFallbackException)
            { Console.Error.WriteLine($"连接结束：{ex.GetType().Name}"); }
            finally
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var stop = new CancellationTokenSource(1000);
                    try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stop.Token); }
                    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
                }
            }
        });
        await app.StartAsync();
        Console.WriteLine($"监听 {config.Listen}:{config.Port}/cua\n证书指纹 {pin}\nCtrl+C 停止服务");
        await app.WaitForShutdownAsync();
    }

    private static async Task<bool> Authenticate(WebSocket ws, string key, string pin, CancellationToken token)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await Send(ws, new { jsonrpc = "2.0", method = "challenge", @params = new { nonce, version = 1 } }, token);
        var text = await Read(ws, MaxAuth, token);
        if (text == null) return false;
        var request = Rpc.Decode(text);
        if (request is not { Id: "auth", Method: "authenticate" } ||
            !request.Params.TryGetProperty("proof", out var proof) || proof.ValueKind != JsonValueKind.String) return false;
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes($"pi-cua-v1\n{pin}\n{nonce}"));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Convert.ToBase64String(expected)),
            Encoding.UTF8.GetBytes(proof.GetString()!));
    }

    // One outstanding call per connection. A simultaneous read notices a disconnect even during a long UIA call.
    private static async Task Serve(WebSocket socket, IDesktopSession session, CancellationToken token)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
        var read = Read(socket, MaxRequest, connection.Token);
        try
        {
            while (await read is { } text)
            {
                read = Read(socket, MaxRequest, connection.Token);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                operation.CancelAfter(TimeSpan.FromSeconds(60));
                var task = Task.Run(() => Rpc.Dispatch(text, session, operation.Token));
                if (await Task.WhenAny(task, read) == read && !task.IsCompleted)
                {
                    // No pipelining or replay. A close, malformed frame or second call cancels the current operation.
                    operation.Cancel();
                    try { await task; } catch (OperationCanceledException) { }
                    return;
                }
                var result = await task;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(result, WireJson.Options);
                if (bytes.Length > MaxResponse)
                    await Send(socket, Rpc.Error(Rpc.Decode(text).Id, -32003, "RESPONSE_LIMIT", "响应超过大小限制"), operation.Token);
                else await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, operation.Token);
            }
        }
        finally
        {
            connection.Cancel();
            try { await read; } catch (Exception) when (read.IsFaulted || read.IsCanceled) { }
        }
    }

    private static Task Send(WebSocket socket, object value, CancellationToken token) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, WireJson.Options).AsMemory(), WebSocketMessageType.Text, true, token).AsTask();

    private static async Task<string?> Read(WebSocket socket, int limit, CancellationToken token)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > limit)
                throw new InvalidDataException("只接受限长文本消息");
            message.Write(buffer, 0, frame.Count);
            if (frame.EndOfMessage) return WireJson.Utf8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }
}
