using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PeakRoomStatus
{
    /// <summary>
    /// 最小 MCP（Model Context Protocol）Streamable HTTP 服务端，挂在 POST /mcp。
    /// 支持：initialize / ping / tools/list / tools/call(check_room_code)。
    /// 无状态，不需要 Mcp-Session-Id；POST 响应 application/json，GET 返回 405。
    /// </summary>
    internal static class McpServer
    {
        private const string DefaultProtocolVersion = "2025-03-26";

        public static async Task HandleAsync(HttpListenerContext ctx)
        {
            if (!McpSettings.Enabled)
            {
                ctx.Response.StatusCode = 403;
                await WriteJsonAsync(ctx, new Dictionary<string, object?>
                {
                    ["error"] = "MCP 服务未开启（请在管理员页面打开 MCP 开关）"
                });
                return;
            }

            if (!ApiKeyStore.Validate(ApiKeyStore.Extract(ctx.Request)))
            {
                ctx.Response.StatusCode = 401;
                await WriteJsonAsync(ctx, new Dictionary<string, object?>
                {
                    ["error"] = "需要有效的 API 密钥（请求头 X-API-Key 或 Authorization: Bearer）"
                });
                return;
            }

            if (ctx.Request.HttpMethod != "POST")
            {
                ctx.Response.StatusCode = 405;
                ctx.Response.AddHeader("Allow", "POST");
                await WriteBytesAsync(ctx, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Method Not Allowed"));
                return;
            }

            const int MaxBodyChars = 256 * 1024;
            string body;
            using (var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8))
            {
                var sb = new StringBuilder();
                var buf = new char[8192];
                int n;
                while ((n = await sr.ReadAsync(buf, 0, buf.Length)) > 0)
                {
                    if (sb.Length + n > MaxBodyChars)
                    {
                        ctx.Response.StatusCode = 413;
                        await WriteBytesAsync(ctx, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Request Entity Too Large"));
                        return;
                    }
                    sb.Append(buf, 0, n);
                }
                body = sb.ToString();
            }

            JsonDocument doc;
            try { doc = JsonDocument.Parse(body); }
            catch (Exception ex)
            {
                await WriteJsonAsync(ctx, Error(null, -32700, "Parse error: " + ex.Message));
                return;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    var responses = new List<object?>();
                    foreach (var item in root.EnumerateArray())
                    {
                        var resp = await ProcessAsync(item);
                        if (resp != null) responses.Add(resp);
                    }
                    if (responses.Count == 0) { await WriteAcceptedAsync(ctx); return; }
                    await WriteJsonAsync(ctx, responses);
                    return;
                }

                var single = await ProcessAsync(root);
                if (single == null) { await WriteAcceptedAsync(ctx); return; }
                await WriteJsonAsync(ctx, single);
            }
        }

        private static async Task<object?> ProcessAsync(JsonElement msg)
        {
            if (msg.ValueKind != JsonValueKind.Object) return Error(null, -32600, "Invalid Request");

            bool hasId = msg.TryGetProperty("id", out var idEl);
            object? id = hasId ? JsonValue(idEl) : null;
            string method = msg.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String ? (mEl.GetString() ?? "") : "";
            JsonElement @params = default;
            if (msg.TryGetProperty("params", out var pEl)) @params = pEl;

            if (method.Length == 0) return hasId ? Error(id, -32600, "Invalid Request") : null;
            if (!hasId) return null;   // notification，无需响应

            switch (method)
            {
                case "initialize":
                {
                    string pv = DefaultProtocolVersion;
                    if (@params.ValueKind == JsonValueKind.Object
                        && @params.TryGetProperty("protocolVersion", out var pvEl)
                        && pvEl.ValueKind == JsonValueKind.String)
                    {
                        string? requested = pvEl.GetString();
                        if (!string.IsNullOrEmpty(requested)) pv = requested;
                    }
                    return Result(id, new Dictionary<string, object?>
                    {
                        ["protocolVersion"] = pv,
                        ["capabilities"] = new Dictionary<string, object?>
                        {
                            ["tools"] = new Dictionary<string, object?> { ["listChanged"] = false }
                        },
                        ["serverInfo"] = new Dictionary<string, object?>
                        {
                            ["name"] = "peakroomstatus",
                            ["version"] = "1.0.0"
                        },
                        ["instructions"] = "PEAK 房间码存活检测。调用 check_room_code 查询 8 位房间码（大写字母/数字）；code 也可传加密值 enc:<base64>（公钥 GET /api/crypto，RSA-OAEP-SHA256）。返回的 map/scene/biomes/variants 已按翻译表翻译（如 森蕈/海岸…），另有 mapRaw/sceneRaw/biomesRaw/variantsRaw 原文与 difficulty 中文难度。"
                    });
                }
                case "ping":
                    return Result(id, new Dictionary<string, object?>());
                case "tools/list":
                    return Result(id, new Dictionary<string, object?>
                    {
                        ["tools"] = new object[] { CheckRoomToolDefinition() }
                    });
                case "tools/call":
                    return await CallToolAsync(id, @params);
                default:
                    return Error(id, -32601, "Method not found: " + method);
            }
        }

        private static object CheckRoomToolDefinition()
            => new Dictionary<string, object?>
            {
                ["name"] = "check_room_code",
                ["description"] = "检查 PEAK 的 8 位房间码是否存活（SteamKit2 登录 + Photon 试加入）。返回 exists/alive、当前人数、耗时。code 可传 8 位明文房间码，也可传 enc:<base64>（用 GET /api/crypto 的 PEM 公钥做 RSA-OAEP-SHA256 加密，管理员页面「加密公钥」可复制/重置）。",
                ["inputSchema"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["properties"] = new Dictionary<string, object?>
                    {
                        ["code"] = new Dictionary<string, object?>
                        {
                            ["type"] = "string",
                            ["description"] = "8 位房间码（大写字母/数字），或 enc:<base64 RSA-OAEP-SHA256 密文>（公钥见 GET /api/crypto 或管理员页面「加密公钥」）"
                        }
                    },
                    ["required"] = new[] { "code" }
                }
            };

        private static async Task<object> CallToolAsync(object? id, JsonElement @params)
        {
            string name = "";
            JsonElement args = default;
            if (@params.ValueKind == JsonValueKind.Object)
            {
                if (@params.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString() ?? "";
                if (@params.TryGetProperty("arguments", out var a)) args = a;
            }

            if (name != "check_room_code")
                return Error(id, -32602, "Unknown tool: " + name);

            string code = "";
            if (args.ValueKind == JsonValueKind.Object
                && args.TryGetProperty("code", out var cEl)
                && cEl.ValueKind == JsonValueKind.String)
            {
                code = cEl.GetString() ?? "";
            }

            if (code.Length == 0)
                return Error(id, -32602, "Missing argument: code");
            if (!WebCrypto.TryDecrypt(code, out string plainCode, out string derr))
                return Error(id, -32602, derr);
            code = plainCode;

            var res = await CheckService.CheckAsync(code);
            string text = res.ToText();

            return Result(id, new Dictionary<string, object?>
            {
                ["content"] = new object[]
                {
                    new Dictionary<string, object?> { ["type"] = "text", ["text"] = text }
                },
                ["structuredContent"] = new Dictionary<string, object?>
                {
                    ["code"] = res.Code,
                    ["alive"] = res.Alive,
                    ["exitCode"] = res.ExitCode,
                    ["region"] = res.Region,
                    ["detail"] = res.Detail,
                    ["players"] = res.PlayerCount,
                    ["full"] = res.Full,
                    ["maxPlayers"] = res.MaxPlayers,
                    ["ascent"] = res.HasAscent ? res.Ascent : (object?)null,
                    ["difficulty"] = res.HasAscent ? res.DifficultyText : null,
                    ["customRun"] = res.HasRunSettings ? res.RunSettingsCustom : (object?)null,
                    ["map"] = res.HasMap ? Translations.Translate(res.MapName) : null,
                    ["mapRaw"] = res.HasMap ? res.MapName : null,
                    ["scene"] = res.HasScene ? Translations.Translate(res.SceneName) : null,
                    ["sceneRaw"] = res.HasScene ? res.SceneName : null,
                    ["rotationIndex"] = res.HasRotation ? res.RotationIndex : (object?)null,
                    ["biomes"] = res.HasRotation ? res.Biomes.Select(Translations.Translate).ToArray() : null,
                    ["biomesRaw"] = res.HasRotation ? res.Biomes : null,
                    ["variants"] = res.HasRotation ? res.BiomeVariants.Select(Translations.Translate).ToArray() : null,
                    ["variantsRaw"] = res.HasRotation ? res.BiomeVariants : null,
                    ["host"] = string.IsNullOrEmpty(res.HostName) ? null : res.HostName,
                    ["hostSteamId"] = string.IsNullOrEmpty(res.HostSteamId) ? null : res.HostSteamId,
                    ["playerNames"] = res.PlayerNames
                },
                ["isError"] = res.ExitCode >= 2
            });
        }

        private static object Result(object? id, object result)
            => new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

        private static object Error(object? id, int code, string message)
            => new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new Dictionary<string, object?> { ["code"] = code, ["message"] = message }
            };

        private static object? JsonValue(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String: return el.GetString();
                case JsonValueKind.Number:
                    if (el.TryGetInt64(out long l)) return l;
                    return el.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }

        private static async Task WriteJsonAsync(HttpListenerContext ctx, object obj)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(obj);
            await WriteBytesAsync(ctx, "application/json; charset=utf-8", bytes);
        }

        private static async Task WriteAcceptedAsync(HttpListenerContext ctx)
        {
            ctx.Response.StatusCode = 202;
            ctx.Response.ContentLength64 = 0;
            ctx.Response.Close();
            await Task.CompletedTask;
        }

        private static async Task WriteBytesAsync(HttpListenerContext ctx, string contentType, byte[] bytes)
        {
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }
}
