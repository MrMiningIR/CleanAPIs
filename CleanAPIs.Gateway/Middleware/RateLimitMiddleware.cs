using System.Text.Json;
using CleanAPIs.Application.Interfaces;

namespace CleanAPIs.Gateway.Middleware;

public sealed class RateLimitMiddleware(RequestDelegate next, ILogger<RateLimitMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context, IRateLimitService service)
    {
        if (!context.Request.Path.StartsWithSegments("/v1")) { await next(context); return; }
        var id = context.Items["ApiKeyId"]?.ToString() ?? "";
        string model = "";
        if (context.Request.HasJsonContentType())
        { try { context.Request.EnableBuffering(); using var doc=await JsonDocument.ParseAsync(context.Request.Body,cancellationToken:context.RequestAborted); if(doc.RootElement.TryGetProperty("model",out var m)) model=m.GetString()??""; context.Request.Body.Position=0; } catch { if(context.Request.Body.CanSeek)context.Request.Body.Position=0; } }
        try
        {
            if (!await service.IsAllowedAsync(id,model,context.RequestAborted))
            { context.Response.StatusCode=429; context.Response.Headers.RetryAfter="60"; context.Response.ContentType="application/json"; await JsonSerializer.SerializeAsync(context.Response.Body,new {error=new {message="Rate limit exceeded",type="rate_limit_exceeded"}},cancellationToken:context.RequestAborted); return; }
            await service.RecordRequestAsync(id,model,context.RequestAborted);
        }
        catch(Exception ex) { logger.LogWarning(ex,"Redis rate-limit operation failed; allowing request through"); }
        await next(context);
    }
}
