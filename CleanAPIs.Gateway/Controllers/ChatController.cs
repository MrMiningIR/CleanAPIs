using System.Net;
using System.Text;
using System.Text.Json;
using CleanAPIs.Application.Services;
using CleanAPIs.Domain.Entities;
using CleanAPIs.Infrastructure.Data;
using CleanAPIs.Infrastructure.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace CleanAPIs.Gateway.Controllers;

[ApiController]
[Route("v1/chat/completions")]
public sealed class ChatController(
    IModelRepository modelRepository,
    WalletRepository walletRepository,
    AppDbContext db,
    IHttpClientFactory clients,
    IConfiguration config,
    ILogger<ChatController> logger) : ControllerBase
{
    private const int DefaultMaxTokens = 1000;
    private const int ReservePromptTokenEstimate = 3000;

    [HttpPost]
    public async Task<IActionResult> Complete([FromBody] JsonElement body, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return BadRequest(Error("Request body must be a JSON object", "invalid_request_error"));

        var modelName = body.TryGetProperty("model", out var mo) && mo.ValueKind == JsonValueKind.String
            ? mo.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(modelName))
            return BadRequest(Error("'model' is required", "invalid_request_error"));

        var stream = body.TryGetProperty("stream", out var st) && st.ValueKind == JsonValueKind.True;

        var model = await modelRepository.GetByNameAsync(modelName, ct);
        if (model is null || !model.IsActive)
            return NotFound(Error("The model does not exist", "invalid_request_error"));

        if (HttpContext.Items["UserId"] is not Guid userId || userId == Guid.Empty)
            return Unauthorized(Error("Missing API key context", "invalid_request_error"));
        var keyId = HttpContext.Items["ApiKeyId"] is Guid k ? k : Guid.Empty;

        var maxTokens = ReadInt(body, "max_tokens") ?? ReadInt(body, "max_completion_tokens") ?? DefaultMaxTokens;
        if (maxTokens <= 0) maxTokens = DefaultMaxTokens;

        // Reserve an upper bound (prompt estimate + declared output) so a request can never overdraw the wallet.
        var reserved = TokenCostCalculator.Calculate(model, ReservePromptTokenEstimate, 0, maxTokens);

        var log = new ApiUsageLog
        {
            UserId = userId, ApiKeyId = keyId, Model = modelName,
            CostRial = reserved, Status = "Pending"
        };
        db.ApiUsageLogs.Add(log);
        await db.SaveChangesAsync(ct);

        if (!await walletRepository.ReserveAsync(userId, log.Id, reserved, ct))
        {
            log.Status = "Rejected";
            await db.SaveChangesAsync(ct);
            return StatusCode(402, Error("Insufficient balance", "insufficient_balance"));
        }

        try
        {
            var client = clients.CreateClient("upstream");
            using var req = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
            {
                Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json")
            };
            var apiKey = config.GetValue<string>("Upstream:ApiKey");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var upstreamError = await resp.Content.ReadAsStringAsync(ct);
                await walletRepository.ReleaseAsync(log.Id, ct);
                await MarkUsageAsync(log, 0, 0, 0, "UpstreamError", ct);
                return StatusCode((int)resp.StatusCode, Error(upstreamError, "upstream_error"));
            }

            if (stream)
                return await RelayStreamAsync(resp, model, log, reserved, ct);

            var json = await resp.Content.ReadAsStringAsync(ct);
            var usage = ParseUsage(json);
            var actual = usage is null ? reserved : TokenCostCalculator.Calculate(model, usage.PromptTokens, usage.CachedInputTokens, usage.CompletionTokens);
            await walletRepository.SettleAsync(log.Id, actual, ct);
            await MarkUsageAsync(log, usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, actual, "Completed", ct);
            return Content(json, "application/json", Encoding.UTF8);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client disconnected: release the reservation so the user is not charged for an aborted call.
            await SafeReleaseAsync(log.Id);
            await MarkUsageAsync(log, 0, 0, 0, "Cancelled", CancellationToken.None);
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Upstream proxy failure for usage {UsageId}", log.Id);
            await SafeReleaseAsync(log.Id);
            await MarkUsageAsync(log, 0, 0, 0, "Failed", CancellationToken.None);
            return StatusCode(502, Error(ex.Message, "upstream_error"));
        }
    }

    private async Task<IActionResult> RelayStreamAsync(HttpResponseMessage resp, AiModel model, ApiUsageLog log, decimal reserved, CancellationToken ct)
    {
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        var usage = new UsageInfo(0, 0, 0);
        var sawUsage = false;
        var decoder = Encoding.UTF8.GetDecoder();
        var pending = new StringBuilder();          // holds an incomplete SSE line between chunks
        var buffer = new byte[8192];

        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        int n;
        while ((n = await input.ReadAsync(buffer, ct)) > 0)
        {
            await Response.Body.WriteAsync(buffer.AsMemory(0, n), ct);
            await Response.Body.FlushAsync(ct);

            var chars = new char[decoder.GetCharCount(buffer, 0, n)];
            decoder.GetChars(buffer, 0, n, chars, 0);
            pending.Append(chars);
            var text = pending.ToString();
            var lastNewline = text.LastIndexOf('\n');
            if (lastNewline >= 0)
            {
                var complete = text[..lastNewline];
                pending.Clear().Append(text[(lastNewline + 1)..]);
                if (TryReadStreamUsage(complete, out var u)) { usage = u; sawUsage = true; }
            }
        }
        if (pending.Length > 0 && TryReadStreamUsage(pending.ToString(), out var tail)) { usage = tail; sawUsage = true; }

        var actual = sawUsage ? TokenCostCalculator.Calculate(model, usage.PromptTokens, usage.CachedInputTokens, usage.CompletionTokens) : reserved;
        await walletRepository.SettleAsync(log.Id, actual, ct);
        await MarkUsageAsync(log, usage.PromptTokens, usage.CompletionTokens, actual, "Completed", CancellationToken.None);
        return new EmptyResult();
    }

    /// <summary>Scans SSE "data:" lines for a usage object (final chunk with include_usage).</summary>
    private static bool TryReadStreamUsage(string sseBlock, out UsageInfo usage)
    {
        usage = default!;
        foreach (var line in sseBlock.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = trimmed[5..].Trim();
            if (payload.Length == 0 || payload == "[DONE]") continue;
            var parsed = ParseUsage(payload);
            if (parsed is not null) { usage = parsed; return true; }
        }
        return false;
    }

    private async Task MarkUsageAsync(ApiUsageLog log, int inputTokens, int outputTokens, decimal cost, string status, CancellationToken ct)
    {
        try
        {
            log.InputTokens = inputTokens;
            log.OutputTokens = outputTokens;
            log.CostRial = cost;
            log.Status = status;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not persist usage log {UsageId}", log.Id); }
    }

    private async Task SafeReleaseAsync(Guid usageId)
    {
        try { await walletRepository.ReleaseAsync(usageId, CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not release reservation for usage {UsageId}", usageId); }
    }

    private static int? ReadInt(JsonElement body, string name)
        => body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static object Error(string message, string type) => new { error = new { message, type } };

    private static UsageInfo? ParseUsage(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!d.RootElement.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return null;
            var p = u.TryGetProperty("prompt_tokens", out var x) && x.TryGetInt32(out var pv) ? pv : 0;
            var c = u.TryGetProperty("completion_tokens", out var y) && y.TryGetInt32(out var cv) ? cv : 0;
            var cached = u.TryGetProperty("prompt_tokens_details", out var det)
                         && det.ValueKind == JsonValueKind.Object
                         && det.TryGetProperty("cached_tokens", out var z) && z.TryGetInt32(out var zv) ? zv : 0;
            return new UsageInfo(p, c, cached);
        }
        catch { return null; }
    }

    private sealed record UsageInfo(int PromptTokens, int CompletionTokens, int CachedInputTokens);
}
