using System.Text.Json;
using CleanAPIs.Application.Services;

namespace CleanAPIs.Gateway.Middleware;

public sealed class ApiKeyAuthMiddleware(RequestDelegate next, ILogger<ApiKeyAuthMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, ApiKeyService apiKeys)
    {
        if (!context.Request.Path.StartsWithSegments("/v1")) { await next(context); return; }
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        { await Error(context, 401, "Missing API key"); return; }
        var raw = header[7..].Trim();
        var key = await apiKeys.ValidateAsync(raw, context.RequestAborted);
        if (key is null) { await Error(context, 401, "Invalid API key"); return; }
        context.Items["ApiKeyId"] = key.Id; context.Items["UserId"] = key.UserId;
        await next(context);
    }
    private static async Task Error(HttpContext c, int status, string message)
    { c.Response.StatusCode=status; c.Response.ContentType="application/json"; await JsonSerializer.SerializeAsync(c.Response.Body,new { error=new { message, type="invalid_request_error" } },cancellationToken:c.RequestAborted); }
}
