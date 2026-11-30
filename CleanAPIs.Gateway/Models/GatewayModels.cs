namespace CleanAPIs.Gateway.Models;
public sealed record OpenAiError(OpenAiErrorDetail Error);
public sealed record OpenAiErrorDetail(string Message, string Type);
public sealed record UsageInfo(int PromptTokens, int CompletionTokens, int CachedInputTokens = 0);
