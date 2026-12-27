using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Elvi.T3Bridge.Core;

public sealed record T3McpCredential(string Endpoint, string Authorization);

/// <summary>
/// 轻量常驻 HTTP MCP 客户端：按线程复用热会话，直调 T3 编排 MCP 的
/// t3_thread_read（~17ms，比冷启动 Node CLI 快 ~50 倍）与 t3_thread_interrupt。
/// 会话失效（404）自动重连一次；鉴权失败抛出 UnauthorizedAccessException 由调用方剔除凭据。
/// </summary>
public sealed class T3McpHttpClient
{
    private const string ReadToolName = "t3_thread_read";
    private const string InterruptToolName = "t3_thread_interrupt";
    private const string SendToolName = "t3_thread_send";

    private sealed class CachedSession
    {
        public string Endpoint { get; init; } = "";
        public string Authorization { get; init; } = "";
        public string? SessionId { get; set; }
        public int NextId { get; set; } = 1;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, CachedSession> _sessions = new(StringComparer.Ordinal);

    public T3McpHttpClient(ILogger logger, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        _http = handler != null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5)
            });
        _http.Timeout = TimeSpan.FromSeconds(10);
    }

    public async Task<(bool Ok, string? Status)> TryGetThreadStatusAsync(
        T3McpCredential cred,
        string threadId,
        CancellationToken ct)
    {
        try
        {
            JsonObject args = new()
            {
                ["threadId"] = threadId,
                ["view"] = "messages",
                ["limit"] = 1
            };
            string body = await CallToolWithSessionAsync(cred, threadId, ReadToolName, args, ct);
            string? status = ParseThreadStatusFromToolResponse(body);
            return (!string.IsNullOrWhiteSpace(status), status);
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[T3Bridge] MCP HTTP 查线程状态失败，将回落 CLI：{Thread}", threadId);
            return (false, null);
        }
    }

    public async Task<(bool Ok, string Detail)> RequestInterruptAsync(
        T3McpCredential cred,
        string threadId,
        CancellationToken ct)
    {
        JsonObject args = new()
        {
            ["threadId"] = threadId,
            ["reason"] = "Bridge pre-delivery interrupt"
        };
        string body = await CallToolWithSessionAsync(cred, threadId, InterruptToolName, args, ct);
        JsonNode? parsed = TryParseFirstJson(body);
        JsonNode? result = parsed?["result"];
        if (result is null)
        {
            string? message = parsed?["error"]?["message"]?.GetValue<string>();
            return (false, message ?? "响应里没有 result");
        }

        bool isError = result["isError"]?.GetValue<bool>() ?? false;
        string status = result["structuredContent"]?["status"]?.GetValue<string>() ?? "";
        if (!isError && status.Equals("interrupt_requested", StringComparison.OrdinalIgnoreCase))
            return (true, "interrupt_requested");

        return (false, isError ? ExtractErrorText(result) : $"status={status}");
    }

    public async Task<(bool Ok, string Detail)> TrySendToThreadAsync(
        T3McpCredential cred,
        string targetThreadId,
        string message,
        string clientRequestId,
        CancellationToken ct,
        string mode = "auto")
    {
        try
        {
            JsonObject args = new()
            {
                ["threadId"] = targetThreadId,
                ["message"] = message,
                ["mode"] = string.IsNullOrWhiteSpace(mode) ? "auto" : mode.Trim(),
                ["clientRequestId"] = clientRequestId
            };
            string body = await CallToolWithSessionAsync(cred, targetThreadId, SendToolName, args, ct);
            JsonNode? parsed = TryParseFirstJson(body);
            JsonNode? result = parsed?["result"];
            if (result is null)
            {
                string? errMsg = parsed?["error"]?["message"]?.GetValue<string>();
                return (false, errMsg ?? "响应里没有 result");
            }
            bool isError = result["isError"]?.GetValue<bool>() ?? false;
            if (isError)
                return (false, ExtractErrorText(result));
            return (true, "ok");
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[T3Bridge] MCP HTTP t3_thread_send 失败，将回落 CLI：{Thread}", targetThreadId);
            return (false, ex.Message);
        }
    }

    public void DropSession(string threadId) => _sessions.TryRemove(threadId, out _);

    private async Task<string> CallToolWithSessionAsync(
        T3McpCredential cred,
        string threadId,
        string toolName,
        JsonObject arguments,
        CancellationToken ct)
    {
        CachedSession session = _sessions.AddOrUpdate(
            threadId,
            _ => new CachedSession { Endpoint = cred.Endpoint, Authorization = cred.Authorization },
            (_, existing) =>
                string.Equals(existing.Endpoint, cred.Endpoint, StringComparison.Ordinal)
                && string.Equals(existing.Authorization, cred.Authorization, StringComparison.Ordinal)
                    ? existing
                    : new CachedSession { Endpoint = cred.Endpoint, Authorization = cred.Authorization });

        await session.Gate.WaitAsync(ct);
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (string.IsNullOrWhiteSpace(session.SessionId))
                    await InitializeSessionUnsafeAsync(session, ct);

                try
                {
                    JsonObject call = new()
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = ++session.NextId,
                        ["method"] = "tools/call",
                        ["params"] = new JsonObject
                        {
                            ["name"] = toolName,
                            ["arguments"] = (JsonObject)arguments.DeepClone()
                        }
                    };
                    return await PostUnsafeAsync(session, call, ct);
                }
                catch (HttpRequestException ex) when (attempt == 0 && ex.StatusCode == HttpStatusCode.NotFound)
                {
                    session.SessionId = null;
                }
            }
            throw new InvalidOperationException("MCP HTTP 会话重建后仍失败");
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private async Task InitializeSessionUnsafeAsync(CachedSession session, CancellationToken ct)
    {
        session.SessionId = null;
        session.NextId = 1;
        JsonObject init = new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = session.NextId,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "elvi-t3bridge", ["version"] = "1.1.0" }
            }
        };
        await PostUnsafeAsync(session, init, ct);

        JsonObject initialized = new()
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/initialized"
        };
        await PostUnsafeAsync(session, initialized, ct);
    }

    private async Task<string> PostUnsafeAsync(CachedSession session, JsonObject payload, CancellationToken ct)
    {
        using HttpRequestMessage req = new(HttpMethod.Post, session.Endpoint);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(session.Authorization))
        {
            string value = session.Authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? session.Authorization
                : "Bearer " + session.Authorization;
            req.Headers.TryAddWithoutValidation("Authorization", value);
        }
        if (!string.IsNullOrWhiteSpace(session.SessionId))
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", session.SessionId);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException($"MCP HTTP {(int)resp.StatusCode}");
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new HttpRequestException("MCP HTTP 404 (session expired)", null, HttpStatusCode.NotFound);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"MCP HTTP {(int)resp.StatusCode}");

        string? sid = resp.Headers.TryGetValues("mcp-session-id", out IEnumerable<string>? values)
            ? values.FirstOrDefault()
            : null;
        if (!string.IsNullOrWhiteSpace(sid))
            session.SessionId = sid;

        return await resp.Content.ReadAsStringAsync(ct);
    }

    public static string? ParseThreadStatusFromToolResponse(string body)
    {
        JsonNode? parsed = TryParseFirstJson(body);
        JsonNode? result = parsed?["result"];
        if (result is null || (result["isError"]?.GetValue<bool>() ?? false))
            return null;

        string? scStatus = result["structuredContent"]?["thread"]?["status"]?.GetValue<string>()
                           ?? result["structuredContent"]?["status"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(scStatus))
            return scStatus.Trim();

        string? text = result["content"]?[0]?["text"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                JsonNode? inner = JsonNode.Parse(text);
                return inner?["thread"]?["status"]?.GetValue<string>()
                       ?? inner?["status"]?.GetValue<string>();
            }
            catch
            {
            }
        }
        return null;
    }

    public static JsonNode? TryParseFirstJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        foreach (string line in body.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("data:", StringComparison.Ordinal))
                trimmed = trimmed[5..].Trim();
            if (!trimmed.StartsWith('{'))
                continue;
            try
            {
                return JsonNode.Parse(trimmed);
            }
            catch
            {
            }
        }
        try
        {
            return JsonNode.Parse(body);
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractErrorText(JsonNode result)
    {
        string text = result["content"]?[0]?["text"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(text))
            return "调用失败";
        try
        {
            JsonNode? inner = JsonNode.Parse(text);
            string? code = inner?["code"]?.GetValue<string>();
            string? message = inner?["message"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(code) ? text : $"{code}: {message}";
        }
        catch
        {
            return text.Length > 200 ? text[..200] : text;
        }
    }
}
