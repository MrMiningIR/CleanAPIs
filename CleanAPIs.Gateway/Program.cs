using CleanAPIs.Application.Interfaces;
using CleanAPIs.Application.Services;
using CleanAPIs.Infrastructure.Data;
using CleanAPIs.Infrastructure.Repositories;
using CleanAPIs.Infrastructure.Services;
using CleanAPIs.Gateway.Middleware;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddProblemDetails();
builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

// Redis is optional at startup: the gateway must still serve 503-style errors instead of crashing.
builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>()["Redis:ConnectionString"] ?? "localhost:6379";
    var options = ConfigurationOptions.Parse(cfg);
    options.AbortOnConnectFail = false;   // degrade gracefully, reconnect in background
    options.ConnectTimeout = 2000;
    return ConnectionMultiplexer.Connect(options);
});

builder.Services.AddScoped<ApiKeyRepository>();
builder.Services.AddScoped<IApiKeyRepository>(s => s.GetRequiredService<ApiKeyRepository>());
builder.Services.AddScoped<ApiKeyService>();
builder.Services.AddScoped<ModelRepository>();
builder.Services.AddScoped<IModelRepository>(s => s.GetRequiredService<ModelRepository>());
builder.Services.AddScoped<WalletRepository>();
builder.Services.AddScoped<IWalletRepository>(s => s.GetRequiredService<WalletRepository>());
builder.Services.AddScoped<WalletService>();
builder.Services.AddScoped<IRateLimitService, RateLimitService>();

var upstreamBaseUrl = builder.Configuration["Upstream:BaseUrl"] ?? "https://api.openai.com";
builder.Services.AddHttpClient("upstream", (sp, c) =>
{
    c.BaseAddress = new Uri(upstreamBaseUrl.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromMinutes(5); // streaming responses can be long-lived
});

var app = builder.Build();

app.UseMiddleware<ApiKeyAuthMiddleware>();
app.UseMiddleware<RateLimitMiddleware>();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapControllers();

app.Run();
