using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Azure.Identity;
using DBADash;
using DBADashAI.Configuration;
using DBADashAI.Mcp;
using DBADashAI.Models;
using System.Text.Json;
using DBADashAI.Services;
using DBADashAI.Services.Authentication;
using DBADashAI.Services.Tools;
using Serilog;
using System.Diagnostics;

// Bootstrap Serilog from serilog.json before the host is built so that any
// startup errors (config load failures, port conflicts, etc.) are captured.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(
        new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("serilog.DBADashAI.json", optional: false, reloadOnChange: true)
            .Build())
    .Enrich.FromLogContext()
    .Enrich.WithProperty("ApplicationName", "DBADashAI")
    .Enrich.WithProperty("MachineName", Environment.MachineName)
    .CreateLogger();

try
{
    Log.Information("DBADashAI starting up");
    RunApp(args);
    Log.Information("DBADashAI shut down cleanly");
}
catch (Exception ex)
{
    Log.Fatal(ex, "DBADashAI terminated unexpectedly");
}
finally
{
    await Log.CloseAndFlushAsync();
}

return;

void RunApp(string[] args)
{

// When invoked with --check-runtime, exit immediately with code 0.
// This lets external callers (e.g. the service installer) verify that the
// required .NET runtime is present without starting the web host.
// If the runtime is missing the .NET host itself exits with code 150 before
// reaching this line.
if (args.Contains("--check-runtime")) return;

var builder = WebApplication.CreateBuilder(args);

// Load user-local overrides from appsettings.local.json if present.
// This file is never deployed from source (excluded from build output and .gitignore)
// so it is the safe place for real secrets, ports, and provider settings.
// It takes priority over appsettings.json but is overridden by environment variables,
// Azure Key Vault, and DPAPI-encrypted values.
builder.Configuration.AddJsonFile(
    Path.Combine(AppContext.BaseDirectory, "appsettings.local.json"),
    optional: true,
    reloadOnChange: true);

LoadSettingsFromServiceConfig(builder.Configuration);

var keyVaultUri = builder.Configuration["KeyVault:VaultUri"];
if (!string.IsNullOrWhiteSpace(keyVaultUri))
{
    var managedIdentityClientId = builder.Configuration["KeyVault:ManagedIdentityClientId"];
    var credentialOptions = new DefaultAzureCredentialOptions();

    if (!string.IsNullOrWhiteSpace(managedIdentityClientId))
    {
        credentialOptions.ManagedIdentityClientId = managedIdentityClientId;
    }

    builder.Configuration.AddAzureKeyVault(
        new Uri(keyVaultUri),
        new DefaultAzureCredential(credentialOptions),
        new AzureKeyVaultConfigurationOptions());
}

// Decrypt any dpapi:-prefixed values stored in appsettings.json using DPAPI LocalMachine scope.
// This provider is added last so it only acts on values that were not already overridden by a
// higher-priority source (environment variables, Azure Key Vault, etc.).
builder.Configuration.AddDpApiSecrets();

// Mode is determined by Registration:ServiceUrl.
// If set  → shared/repository mode: bind to all interfaces, register in DB, auth is always enabled.
// If empty → local mode: bind loopback only, skip DB registration, auth disabled.
var registrationServiceUrl = builder.Configuration["Registration:ServiceUrl"];
var isLocalMode = string.IsNullOrWhiteSpace(registrationServiceUrl);
var listenPort = builder.Configuration.GetValue<int?>("Registration:Port") ?? 5055;

if (isLocalMode)
{
    // Bind to loopback only - not accessible from other machines.
    // Local mode stays on HTTP. Loopback is the security boundary, so there is no certificate.
    builder.WebHost.UseUrls($"http://localhost:{listenPort}");
}
else if (AiHttpsHosting.IsCustomHostingConfigured(builder.Configuration))
{
    // Endpoints or an explicit listen URL are already configured.
    // Leave that hosting in place. Register the certificate thumbprint when it can be read
    // so GUI clients can accept a certificate Windows does not trust.
    Log.Information("AI service is using the existing Kestrel or URL configuration. Automatic HTTPS binding was not applied.");
    var configuredThumbprint = AiHttpsHosting.TryReadConfiguredThumbprint(
        builder.Configuration,
        registrationServiceUrl,
        listenPort,
        builder.Environment.ContentRootPath);
    if (!string.IsNullOrWhiteSpace(configuredThumbprint))
    {
        Log.Information("HTTPS certificate thumbprint {Thumbprint} was read from the existing Kestrel configuration", configuredThumbprint);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [AiHttpsCertificate.ActiveThumbprintConfigurationKey] = configuredThumbprint
        });
    }
    else
    {
        Log.Information("No certificate thumbprint could be read from the Kestrel configuration. GUI clients will accept the server certificate when Windows trusts it for the service host.");
    }
}
else if (ShouldListenOnHttps(builder.Configuration, registrationServiceUrl, listenPort)
         && AiHttpsHosting.HasDefaultCertificate(builder.Configuration))
{
    // Kestrel:Certificates:Default names the certificate but not where to listen.
    // Bind the service port on HTTPS and let Kestrel serve that certificate.
    builder.WebHost.UseUrls($"https://*:{listenPort}");
    var settings = new Dictionary<string, string?>
    {
        [AiHttpsHosting.ServiceUrlHttpsConfigurationKey] = "true"
    };
    var defaultThumbprint = AiHttpsHosting.TryReadConfiguredThumbprint(
        builder.Configuration,
        registrationServiceUrl,
        listenPort,
        builder.Environment.ContentRootPath);
    if (!string.IsNullOrWhiteSpace(defaultThumbprint))
    {
        Log.Information("AI service HTTPS certificate {Thumbprint} from Kestrel:Certificates:Default", defaultThumbprint);
        settings[AiHttpsCertificate.ActiveThumbprintConfigurationKey] = defaultThumbprint;
    }
    else
    {
        Log.Information("No certificate thumbprint could be read from Kestrel:Certificates:Default. GUI clients will accept the server certificate when Windows trusts it for the service host.");
    }

    builder.Configuration.AddInMemoryCollection(settings);
}
else if (ShouldListenOnHttps(builder.Configuration, registrationServiceUrl, listenPort))
{
    // Shared mode listens on HTTPS. A selected store certificate is used when configured;
    // otherwise a self-signed certificate is created and its thumbprint is registered with the URL.
    // ProgramData is writable by the service account. The install directory often is not.
    var certificateDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DBADash",
        "AI");
    var certificate = AiHttpsCertificate.LoadForService(
        builder.Configuration["Security:CertificateThumbprint"],
        registrationServiceUrl!,
        certificateDirectory);
    if (Uri.TryCreate(registrationServiceUrl, UriKind.Absolute, out var serviceUri)
        && !AiHttpsCertificate.HostMatches(certificate, serviceUri.Host))
    {
        Log.Warning(
            "HTTPS certificate {Thumbprint} does not match {Host}. Clients that require a trusted name will fail until the certificate name matches. Clients still accept this certificate while the repository thumbprint matches it.",
            certificate.Thumbprint,
            serviceUri.Host);
    }

    Log.Information("AI service HTTPS certificate {Thumbprint}", certificate.Thumbprint);
    builder.WebHost.UseUrls($"https://*:{listenPort}");
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate);
    });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        [AiHttpsCertificate.ActiveThumbprintConfigurationKey] = certificate.Thumbprint,
        [AiHttpsHosting.ServiceUrlHttpsConfigurationKey] = "true"
    });
}
else
{
    // HTTPS is off, and no separate hosting configuration. The service URL keeps its scheme:
    // an https:// URL means a reverse proxy terminates TLS in front of this HTTP listener.
    builder.WebHost.UseUrls($"http://*:{listenPort}");
    if (Uri.TryCreate(registrationServiceUrl, UriKind.Absolute, out var serviceUri)
        && serviceUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
    {
        Log.Information(
            "AI service is listening on HTTP port {Port}. Service URL {ServiceUrl} uses HTTPS, so TLS is expected to be terminated by a reverse proxy. Set Security:EnableHttps to true to listen on HTTPS instead.",
            listenPort,
            registrationServiceUrl);
    }
    else
    {
        Log.Warning("AI service HTTPS is disabled. API keys will be sent without encryption.");
    }
}

builder.Host.UseWindowsService();
builder.Host.UseSerilog();

// Security is mandatory in shared mode and intentionally disabled in local loopback-only mode.
var securityEnabled = !isLocalMode;

// Register API key manager for repository-based key storage
builder.Services.AddMemoryCache();
builder.Services.AddScoped<ApiKeyManager>();

// Register background service for service discovery
builder.Services.AddHostedService<ServiceRegistrationBackgroundService>();

if (securityEnabled)
{
    builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = ApiKeyAuthenticationOptions.DefaultScheme;
        options.DefaultChallengeScheme = ApiKeyAuthenticationOptions.DefaultScheme;
        options.DefaultAuthenticateScheme = ApiKeyAuthenticationOptions.DefaultScheme;
    }).AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationOptions.DefaultScheme, options => { });

    builder.Services.AddAuthorization(options =>
    {
        // Require authentication on all endpoints by default.
        // Only endpoints explicitly marked with AllowAnonymous (e.g. /health) bypass this.
        options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
    });
}

// ToolSimilarityScorer is a singleton that builds TF-IDF vectors from tool metadata
// at startup. It accepts IServiceScopeFactory to safely resolve the scoped IAiTool
// registrations once during construction, then discards the scope.
builder.Services.AddSingleton<ToolSimilarityScorer>();
builder.Services.AddSingleton<SystemPromptLoader>();
builder.Services.AddHttpClient();
builder.Services.AddScoped<AiChatClient>();
// The built-in AI's least masking: starts at parametersAndLiterals and follows AI.DataDetail in the repository.
var dataDetailSetting = new AiDataDetailSetting();
builder.Services.AddSingleton(dataDetailSetting);
builder.Services.AddHostedService<AiDataDetailRefreshService>();
builder.Services.AddScoped<AiRequestTelemetryService>();
builder.Services.AddScoped<AiIntentRouter>();
builder.Services.AddScoped<AiConfidenceScorer>();
builder.Services.AddScoped<AiPromptDataSerializer>();
builder.Services.AddScoped<AiSummaryFormatter>();
builder.Services.AddScoped<AiEvidenceRanker>();
builder.Services.AddSingleton<AiFeedbackStore>();
builder.Services.AddScoped<AiRcaTemplateService>();
builder.Services.AddScoped<AiDeadlockPromptBuilder>();
builder.Services.AddScoped<DeadlockAnalysisStore>();
builder.Services.AddScoped<AiPlanPromptBuilder>();
builder.Services.AddScoped<AiPerformancePromptBuilder>();
builder.Services.AddScoped<PerformanceInvestigation>();
builder.Services.AddScoped<PlanAnalysisStore>();
builder.Services.AddScoped<AiRunbookLinkService>();
builder.Services.AddScoped<AiRiskForecastService>();

builder.Services.AddAiTools();

// MCP: the same tools for clients that bring their own model, such as Claude Code.  Nothing here calls a
// model, so it works without an AI provider configured.  On by default in local mode, where only this
// machine can reach it; in shared mode it has to be turned on with Mcp:Enabled.
var mcpEnabled = builder.Configuration.GetValue<bool?>("Mcp:Enabled") ?? isLocalMode;
var mcpMask = AiDataMask.FromConfiguration(builder.Configuration);
if (mcpEnabled)
{
    builder.Services
        // Mcp:DataDetail for this endpoint, and never less than AI.DataDetail, the minimum for everything the service sends.
        .AddMcpServer(options => McpToolRegistration.Configure(options, typeof(Program).Assembly.GetName().Version?.ToString(),
            AiDataMaskSource.From(() => mcpMask.Union(dataDetailSetting.Value))))
        .WithHttpTransport();
    builder.Services.AddMcpTools();
}

// Rate limiting: per-IP token bucket applied to costly AI endpoints.
// Configured via "RateLimiting" in appsettings.json; defaults allow short bursts
// while preventing sustained abuse that would incur AI API costs.
const string AiRateLimitPolicy = "ai-per-ip";
var rlOptions = builder.Configuration
    .GetSection(RateLimitingOptions.SectionName)
    .Get<RateLimitingOptions>() ?? new RateLimitingOptions();

if (rlOptions.Enabled)
{
    builder.Services.AddRateLimiter(limiter =>
    {
        limiter.AddPolicy<string, AiRateLimitPartitioner>(AiRateLimitPolicy);
        limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        limiter.OnRejected = (ctx, _) =>
        {
            ctx.HttpContext.Response.Headers.RetryAfter =
                rlOptions.ReplenishmentPeriodSeconds.ToString();
            return ValueTask.CompletedTask;
        };
    });

    // Make the resolved options available so AiRateLimitPartitioner can read them.
    builder.Services.AddSingleton(rlOptions);
}

var app = builder.Build();

// Local mode has no authentication, so it only answers requests addressed to this machine by a loopback name - a web
// page can't reach it through the browser by rebinding a hostname of its own.  See LoopbackHostGuard.
if (isLocalMode)
{
    app.UseLoopbackHostGuard();
}

// Apply security middleware - ENABLED BY DEFAULT
if (securityEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();

    app.Logger.LogInformation("Security enabled with API key authentication");
}
else
{
    if (isLocalMode)
        app.Logger.LogInformation("Running in local mode (loopback only) - authentication disabled");
    else
        app.Logger.LogWarning("Security is DISABLED - this is not recommended for production use");
}

if (rlOptions.Enabled)
{
    app.UseRateLimiter();
    app.Logger.LogInformation(
        "Rate limiting enabled: {TokenLimit} token bucket, {TokensPerPeriod} tokens/{ReplenishmentPeriodSeconds}s per IP, queue {QueueLimit}",
        rlOptions.TokenLimit, rlOptions.TokensPerPeriod, rlOptions.ReplenishmentPeriodSeconds, rlOptions.QueueLimit);
}

// Helper to conditionally apply authorization
RouteHandlerBuilder ApplyAuth(RouteHandlerBuilder builder) =>
    securityEnabled ? builder.RequireAuthorization() : builder;

// Helper to apply rate limiting only to costly AI endpoints (not health/tools/feedback)
RouteHandlerBuilder ApplyRateLimit(RouteHandlerBuilder builder) =>
    rlOptions.Enabled ? builder.RequireRateLimiting(AiRateLimitPolicy) : builder;

// Combined helper — auth + rate limit
RouteHandlerBuilder ApplyAuthAndRateLimit(RouteHandlerBuilder builder) =>
    ApplyRateLimit(ApplyAuth(builder));

// Unauthenticated health check endpoint - safe for monitoring/load balancers
// Returns basic status plus a repository fingerprint (SHA-256 of server|database)
// so GUI clients can verify the AI service is pointed at the same repository.
// The fingerprint is computed once (it queries the DB for its canonical identity)
// and cached so the health endpoint stays cheap under frequent probing. If the
// repository is unavailable when first computed the value is null, so it is retried
// lazily on subsequent health calls - a transient startup outage must not disable
// mismatch detection until the service is restarted.
var repositoryConnectionString = app.Configuration.GetConnectionString("Repository");
var cachedRepositoryFingerprint = DBADash.RepositoryFingerprint.GetFingerprint(repositoryConnectionString);
var fingerprintLock = new object();
app.MapGet("/api/ai/health", () =>
{
    if (cachedRepositoryFingerprint == null)
    {
        lock (fingerprintLock)
        {
            cachedRepositoryFingerprint ??= DBADash.RepositoryFingerprint.GetFingerprint(repositoryConnectionString);
        }
    }
    return Results.Ok(new
    {
        status = "healthy",
        service = "DBADashAI",
        version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown",
        timestamp = DateTime.UtcNow,
        repositoryFingerprint = cachedRepositoryFingerprint
    });
}).AllowAnonymous();

// Behind the same API key as everything else in shared mode: claude mcp add --transport http dbadash
// http://host:5055/mcp --header "X-API-Key: <key>".  Not rate limited - a tool call costs a repository
// query, not model tokens, and one question from a client is often several calls.
if (mcpEnabled)
{
    var mcpEndpoint = app.MapMcp("/mcp");
    if (securityEnabled)
    {
        mcpEndpoint.RequireAuthorization();
    }

    app.Logger.LogInformation("MCP endpoint enabled at /mcp");
}

ApplyAuth(app.MapGet("/api/ai/diagnostics", (IConfiguration config, IHttpClientFactory httpClientFactory, SystemPromptLoader systemPromptLoader) =>
{
    var provider = config["AI:Provider"] ?? "(not set - auto)";
    var repoCs = config.GetConnectionString("Repository") ?? "(not set)";
    var repoSafe = System.Text.RegularExpressions.Regex.Replace(repoCs, @"(?i)(password|pwd|api.?key)\s*=\s*[^;]+", "$1=***");

    var azureEndpoint = config["AzureOpenAI:Endpoint"] ?? "";
    var azureKey = string.IsNullOrWhiteSpace(config["AzureOpenAI:ApiKey"]) ? "(not set)" : "***set***";
    var azureDeployment = config["AzureOpenAI:Deployment"] ?? "(not set)";

    var anthropicUrl = config["Anthropic:BaseUrl"] ?? "(not set)";
    var anthropicKey = string.IsNullOrWhiteSpace(config["Anthropic:ApiKey"]) ? "(not set)" : "***set***";
    var anthropicModel = config["Anthropic:Model"] ?? "(not set)";
    var anthropicVersion = config["Anthropic:Version"] ?? "(not set)";

    var bedrockRegion = config["Bedrock:Region"] ?? "(not set)";
    var bedrockUrl = string.IsNullOrWhiteSpace(config["Bedrock:Url"]) ? "(not set - bedrock-runtime in the region)" : config["Bedrock:Url"];
    var bedrockKey = string.IsNullOrWhiteSpace(config["Bedrock:ApiKey"]) ? "(not set)" : "***set***";
    var bedrockAuthentication = !string.IsNullOrWhiteSpace(config["Bedrock:ApiKey"]) ? "API key"
        : string.IsNullOrWhiteSpace(config["Bedrock:Profile"]) ? "AWS credentials (default chain)"
        : $"AWS credentials (profile {config["Bedrock:Profile"]})";
    var bedrockModel = config["Bedrock:Model"] ?? "(not set)";

    var ollamaBaseUrl = AiChatClient.OllamaBaseUrl(config);
    var ollamaKey = string.IsNullOrWhiteSpace(config["Ollama:ApiKey"]) ? "(not set)" : "***set***";
    var ollamaModel = config["Ollama:Model"] ?? "(not set)";
    var ollamaContextLength = config["Ollama:ContextLength"] ?? $"(default {AiChatClient.DefaultOllamaContextLength})";

    var registrationServiceUrlStatus = config["Registration:ServiceUrl"];
    var isLocalModeStatus = string.IsNullOrWhiteSpace(registrationServiceUrlStatus);
    var securityEnabledStatus = !isLocalModeStatus;

    return Results.Ok(new
    {
        provider,
        repository = repoSafe,
        azureOpenAI = new { endpoint = azureEndpoint, apiKey = azureKey, deployment = azureDeployment },
        anthropic = new { baseUrl = anthropicUrl, apiKey = anthropicKey, model = anthropicModel, version = anthropicVersion },
        bedrock = new { region = bedrockRegion, url = bedrockUrl, authentication = bedrockAuthentication, apiKey = bedrockKey, model = bedrockModel },
        ollama = new { baseUrl = ollamaBaseUrl, apiKey = ollamaKey, model = ollamaModel, contextLength = ollamaContextLength },
        security = new { enabled = securityEnabledStatus },
        systemPrompt = new { source = systemPromptLoader.Source, length = systemPromptLoader.Prompt.Length },
        utc = DateTime.UtcNow
    });
}));

ApplyAuth(app.MapGet("/api/ai/test-anthropic", async (IConfiguration config, IHttpClientFactory httpClientFactory, CancellationToken cancellationToken) =>
{
    var baseUrl = (config["Anthropic:BaseUrl"] ?? "https://api.anthropic.com").TrimEnd('/') + "/";
    var apiKey = config["Anthropic:ApiKey"] ?? "";
    var model = config["Anthropic:Model"] ?? "";
    var version = config["Anthropic:Version"] ?? "2023-06-01";
    var isFoundry = baseUrl.Contains(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase);

    if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(model))
    {
        return Results.BadRequest(new { error = "Anthropic:ApiKey or Anthropic:Model not configured." });
    }

    try
    {
        var client = httpClientFactory.CreateClient();

        var requestUrl = new Uri(new Uri(baseUrl), "v1/messages");
        var payload = new
        {
            model,
            max_tokens = 64,
            messages = new[] { new { role = "user", content = "Reply with only: OK" } }
        };

        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        // Build a fresh HttpRequestMessage so headers are scoped to this request only
        // and do not leak into future requests that reuse the same HttpClient instance.
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
        request.Headers.Add("x-api-key", AiChatClient.SanitizeHeaderValue(apiKey));
        request.Headers.Add("anthropic-version", AiChatClient.SanitizeHeaderValue(version));
        request.Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        return Results.Ok(new
        {
            statusCode = (int)response.StatusCode,
            success = response.IsSuccessStatusCode,
            baseUrl,
            model,
            version,
            isFoundry,
            responseBody = body
        });
    }
    catch (Exception ex)
    {
        return Results.Ok(new { error = ex.Message, baseUrl, model, version, isFoundry });
    }
}));

ApplyAuth(app.MapPost("/api/ai/feedback", (
    AiFeedbackRequest request,
    AiFeedbackStore store,
    ILoggerFactory loggerFactory) =>
{
    var validationError = request.Validate();
    if (!string.IsNullOrWhiteSpace(validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    store.Add(request);

    var logger = loggerFactory.CreateLogger("AiFeedback");
    logger.LogInformation("AI feedback received. RequestId={RequestId}, Helpful={Helpful}, Tool={Tool}, Category={Category}",
        LogSanitizer.SanitizeForLog(request.RequestId),
        request.IsHelpful,
        LogSanitizer.SanitizeForLog(request.ToolName ?? "(unknown)"),
        LogSanitizer.SanitizeForLog(request.Category ?? string.Empty));

    return Results.Ok(new { status = "saved" });
}));

ApplyAuth(app.MapGet("/api/ai/feedback", (AiFeedbackStore store) =>
{
    var records = store.GetRecent(200);
    return Results.Ok(records);
}));

ApplyAuth(app.MapGet("/api/ai/tools", (IEnumerable<IAiTool> tools) =>
{
    var result = tools.Select(t => new
    {
        t.Name,
        t.Description,
        t.InputHint,
        t.Keywords
    });

    return Results.Ok(result);
}));

ApplyAuth(app.MapGet("/api/ai/examples", async (SqlToolExecutor sql, ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
{
    try
    {
        var rows = await sql.QueryNoParamsAsync("AI.ExampleQuestions_Get", cancellationToken);

        var grouped = rows
            .GroupBy(r => r.TryGetValue("Category", out var c) && c is not null ? c.ToString() ?? "" : "")
            .Where(g => !string.IsNullOrWhiteSpace(g.Key))
            .Select(g => new
            {
                category = g.Key,
                questions = g.Select(r => r.TryGetValue("Question", out var q) && q is not null ? q.ToString() ?? "" : "")
                             .Where(q => !string.IsNullOrWhiteSpace(q))
                             .ToList()
            })
            .OrderBy(g => g.category)
            .ToList();

        return Results.Ok(grouped);
    }
    catch (Exception ex)
    {
        var logger = loggerFactory.CreateLogger("AiExamples");
        logger.LogError(ex, "Failed to load example questions");
        return Results.Ok(Array.Empty<object>());
    }
}));

ApplyAuth(app.MapGet("/api/ai/models", async (SqlToolExecutor sql, IConfiguration config, AiChatClient aiChat, ILogger<Program> logger, CancellationToken cancellationToken) =>
{
    try
    {
        // The repository's list is of hosted models.  Ollama serves whatever has been pulled onto it.
        if (string.Equals(config["AI:Provider"]?.Trim(), "Ollama", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var installed = await aiChat.GetOllamaModelsAsync(cancellationToken);
                return Results.Ok(installed.Select(name => new { modelName = name, displayName = name }).ToList());
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not list Ollama models");
                return Results.Ok(Array.Empty<object>());
            }
        }

        // Likewise Bedrock: the models on offer depend on the account and region.
        if (string.Equals(config["AI:Provider"]?.Trim(), "Bedrock", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var available = await aiChat.GetBedrockModelsAsync(cancellationToken);
                return Results.Ok(available.Select(m => new { modelName = m.Id, displayName = m.Name }).ToList());
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not list Bedrock models");
                return Results.Ok(Array.Empty<object>());
            }
        }

        var rows = await sql.QueryNoParamsAsync("AI.Models_Get", cancellationToken);
        var models = rows.Select(r => new
        {
            modelName = r.TryGetValue("ModelName", out var m) && m is not null ? m.ToString() : "",
            displayName = r.TryGetValue("DisplayName", out var d) && d is not null ? d.ToString() : ""
        }).Where(m => !string.IsNullOrWhiteSpace(m.modelName)).ToList();

        return Results.Ok(models);
    }
    catch
    {
        return Results.Ok(Array.Empty<object>());
    }
}));

ApplyAuthAndRateLimit(app.MapPost("/api/ai/ask", async (
    AiAskRequest request,
    IEnumerable<IAiTool> tools,
    AiIntentRouter router,
    AiChatClient aiChat,
    AiRequestTelemetryService telemetry,
    AiConfidenceScorer confidenceScorer,
    AiSummaryFormatter summaryFormatter,
    AiEvidenceRanker evidenceRanker,
    AiRcaTemplateService rcaTemplateService,
    AiDataDetailSetting dataDetail,
    CancellationToken cancellationToken) =>
{
    var validationError = request.Validate();
    if (!string.IsNullOrWhiteSpace(validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    var requestId = Guid.NewGuid().ToString("N");
    var totalSw = telemetry.Start(requestId, request.Question, request.ToolName);
    var mask = dataDetail.For(request.DataDetail);

    try
    {
        var routing = router.SelectTools(request, tools);
        if (routing.Tools.Count == 0)
        {
            return Results.BadRequest(new { error = "No tool available." });
        }

        // Build a per-execution request that carries the resolved filters without
        // mutating the original caller-supplied request object.
        var resolvedRequest = new AiAskRequest
        {
            Question = request.Question,
            ToolName = request.ToolName,
            IncludeAiSummary = request.IncludeAiSummary,
            MaxRows = request.MaxRows,
            ModelOverride = request.ModelOverride,
            InstanceFilter = routing.InstanceFilter,
            HoursBack = routing.HoursBack
        };

        var toolResults = new List<AiToolExecutionResult>();
        var allEvidence = new List<AiEvidenceItem>();

        foreach (var tool in routing.Tools)
        {
            var toolSw = Stopwatch.StartNew();
            var result = await tool.RunAsync(resolvedRequest, cancellationToken);
            toolSw.Stop();

            toolResults.Add(new AiToolExecutionResult
            {
                Tool = tool.Name,
                // Masked here, by column name, before it is summarised or sent back for a follow-up.
                Data = DBADashAI.Mcp.AiDataMasker.MaskJson(JsonSerializer.SerializeToElement(result.Data), mask),
                Evidence = result.Evidence,
                RowCount = result.RowCount,
                ExecutionMs = toolSw.ElapsedMilliseconds
            });
            allEvidence.AddRange(result.Evidence);
        }

        var primaryTool = routing.Tools[0].Name;
        var rankedEvidence = evidenceRanker.Rank(allEvidence);
        var confidence = confidenceScorer.Score(toolResults, rankedEvidence);

        var response = new AiAskResponse
        {
            RequestId = requestId,
            Tool = routing.Tools.Count == 1 ? primaryTool : "multi-tool",
            Data = routing.Tools.Count == 1
                ? toolResults[0].Data
                : JsonSerializer.SerializeToElement(new
                {
                    generatedUtc = DateTime.UtcNow,
                    tools = toolResults.Select(tr => new
                    {
                        tr.Tool,
                        tr.RowCount,
                        tr.ExecutionMs,
                        tr.Data
                    })
                }),
            ToolRuns = toolResults.Select(tr => new AiAskToolRun
            {
                Tool = tr.Tool,
                RowCount = tr.RowCount,
                ExecutionMs = tr.ExecutionMs
            }).ToList(),
            Evidence = rankedEvidence,
            ToolExecutionMs = toolResults.Sum(t => t.ExecutionMs),
            ConfidenceScore = confidence.score,
            ConfidenceLabel = confidence.label
        };

        if (request.IncludeAiSummary)
        {
            var selectedToolNames = toolResults.Select(t => t.Tool).ToList();
            var rcaTemplate = rcaTemplateService.GetTemplate(request.Question, selectedToolNames);
            var prompt = summaryFormatter.BuildSummaryPayload(request.Question, toolResults, rankedEvidence, response.ConfidenceLabel, rcaTemplate);
            response.Summary = await aiChat.SummarizeWithPromptAsync(prompt, cancellationToken, request.ModelOverride, mask);
        }

        totalSw.Stop();
        response.TotalExecutionMs = totalSw.ElapsedMilliseconds;

        telemetry.Complete(
            requestId,
            response.Tool,
            toolResults.Sum(r => r.RowCount),
            response.ToolExecutionMs,
            response.TotalExecutionMs,
            response.ConfidenceScore,
            response.ConfidenceLabel);

        return Results.Ok(response);
    }
    catch (OperationCanceledException)
    {
        telemetry.Fail(requestId, new TimeoutException("AI request cancelled or timed out."));
        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
    }
    catch (Exception ex)
    {
        telemetry.Fail(requestId, ex);
        return Results.Problem(
            title: "AI request failed",
            detail: $"RequestId={requestId}. {ex.Message}",
            statusCode: StatusCodes.Status500InternalServerError);
    }
}));

// A follow-up to /ask.  The tools are not run again: the caller sends back the data the first answer
// was built from, and the opening prompt is rebuilt from it here, so the conversation stays about the
// data that was on screen when it started.
ApplyAuthAndRateLimit(app.MapPost("/api/ai/ask/follow-up", async (
    AiAskFollowUpRequest request,
    IEnumerable<IAiTool> tools,
    AiChatClient aiChat,
    AiRequestTelemetryService telemetry,
    AiSummaryFormatter summaryFormatter,
    AiRcaTemplateService rcaTemplateService,
    AiDataDetailSetting dataDetail,
    IConfiguration config,
    CancellationToken cancellationToken) =>
{
    var validationError = request.Validate(tools.Select(t => t.Name).ToList());
    if (!string.IsNullOrWhiteSpace(validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    var toolResults = request.ToToolResults();
    if (toolResults is null)
    {
        return Results.BadRequest(new { error = "Data is not the shape ToolRuns describes." });
    }

    // The data comes back from the client as the first answer had it.  Masked again with this request's masking, in case
    // the minimum has risen since: the backstop in ChatAsync sees it only once it is prose.
    var mask = dataDetail.For(request.DataDetail);
    foreach (var toolResult in toolResults)
    {
        toolResult.Data = AiDataMasker.MaskJson(toolResult.Data, mask);
    }

    var requestId = Guid.NewGuid().ToString("N");
    var totalSw = telemetry.Start(requestId, request.Question, "ask-follow-up");

    var model = request.ModelOverride
                ?? AiChatClient.ConfiguredModel(config)
                ?? "unknown";

    try
    {
        var toolNames = toolResults.Select(t => t.Tool).ToList();
        var rcaTemplate = rcaTemplateService.GetTemplate(request.OriginalQuestion, toolNames);
        var evidence = request.Evidence.OrderBy(e => e.Rank).ToList();
        var prompt = summaryFormatter.BuildSummaryPayload(request.OriginalQuestion, toolResults, evidence,
            string.IsNullOrWhiteSpace(request.ConfidenceLabel) ? "Low" : request.ConfidenceLabel!, rcaTemplate);

        var messages = AiConversation.Build(prompt, request.History, request.Question);
        var result = await aiChat.ChatAsync(messages, cancellationToken, request.ModelOverride, mask);

        if (!result.Success)
        {
            return AnalysisFailure(telemetry, requestId, "AI follow-up failed", result,
                result.Failure == AiChatFailure.TooLarge
                    ? "The conversation has outgrown the model's context window.  Ask a new question to start again."
                    : null);
        }

        totalSw.Stop();
        telemetry.Complete(requestId, "ask-follow-up", 0, 0, totalSw.ElapsedMilliseconds, 0, "n/a");

        return Results.Ok(new AiAskFollowUpResponse
        {
            RequestId = requestId,
            Answer = result.Text,
            Model = model,
            TotalExecutionMs = totalSw.ElapsedMilliseconds
        });
    }
    catch (OperationCanceledException)
    {
        telemetry.Fail(requestId, new TimeoutException("AI request cancelled or timed out."));
        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
    }
    catch (Exception ex)
    {
        telemetry.Fail(requestId, ex);
        return Results.Problem(
            title: "AI follow-up failed",
            detail: $"RequestId={requestId}. {ex.Message}",
            statusCode: StatusCodes.Status500InternalServerError);
    }
}));

// Analysis of an artifact the caller already holds, rather than a question answered from the
// repository: the deadlock graph, and what the caller's own rules made of it, go up together.
ApplyAuthAndRateLimit(app.MapPost("/api/ai/analyse-deadlock", async (
    AiDeadlockAnalysisRequest request,
    AiChatClient aiChat,
    AiDeadlockPromptBuilder promptBuilder,
    AiRequestTelemetryService telemetry,
    DeadlockAnalysisStore store,
    AiDataDetailSetting dataDetail,
    IConfiguration config,
    CancellationToken cancellationToken) =>
{
    var validationError = request.Validate() ?? dataDetail.Refusal(request.DataDetail);
    if (!string.IsNullOrWhiteSpace(validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    // The caller masked the graph before summarising it - the participants are prose the service can't mask - and said
    // how; Refusal has checked that covers the setting.  The graph and definitions are masked again here, which changes
    // nothing for a caller that did it right.
    var mask = dataDetail.For(request.DataDetail);
    request.GraphXml = DBADashAI.Mcp.AiDataMasker.MaskXml(request.GraphXml, mask);
    foreach (var definition in request.Schema)
    {
        definition.Ddl = DBADashAI.Mcp.AiDataMasker.MaskSql(definition.Ddl, mask);
    }

    var requestId = Guid.NewGuid().ToString("N");
    var isFollowUp = request.History.Count > 0;
    var totalSw = telemetry.Start(
        requestId,
        $"Deadlock {(isFollowUp ? "follow-up" : "analysis")} {request.Signature}",
        "deadlock-analysis");

    // Resolved up front: it is stored with the analysis, and reported back to the caller.
    var model = request.ModelOverride
                ?? AiChatClient.ConfiguredModel(config)
                ?? "unknown";
    var payloadVersion = string.IsNullOrWhiteSpace(request.PayloadVersion) ? "1" : request.PayloadVersion!;

    // A conversation and its position in it.  The caller mints the id on the first turn and sends it
    // back with every follow-up; one that doesn't is a caller from before conversations existed, and
    // its answer stands on its own, which is what a conversation of one turn is.
    var conversationId = request.ConversationId ?? Guid.NewGuid();
    var turnNumber = request.History.Count(t => t.IsAssistant) + 1;

    try
    {
        // Always asks the model.  The caller has seen any previous analysis of this pattern before
        // getting here - the viewer shows it on opening - so a request is a request for another
        // opinion, not for the one already on their screen.
        //
        // The opening prompt is rebuilt from the payload on every turn rather than replayed from the
        // caller: the deadlock, the findings and the definitions are what the answer has to stay
        // tied to, and rebuilding them here means a follow-up cannot quietly change what the model
        // was told the first time.
        var prompt = promptBuilder.Build(request);
        var messages = AiConversation.Build(prompt, request.History, request.Question);
        var result = await aiChat.ChatAsync(messages, cancellationToken, request.ModelOverride, mask);

        if (!result.Success)
        {
            return AnalysisFailure(telemetry, requestId, "Deadlock analysis failed", result,
                result.Failure == AiChatFailure.TooLarge
                    ? "A deadlock request has no optional part to drop, so this needs a model with a larger "
                      + "context window."
                    : null);
        }

        var analysis = result.Text;

        // The opening analysis is shared and is this service's to record.  A follow-up is its asker's
        // and is kept on their machine instead, so a copy written here would put in the shared table
        // the very thing the viewer took out of it.
        var clientStores = request.ClientStoresTurn && turnNumber > 1;

        if (!clientStores)
        {
            await store.SaveAsync(request.Signature, model, payloadVersion, analysis, request.InstanceId,
                request.SignatureVersion, request.GraphXml, request.DeadlockHash, conversationId, turnNumber, request.Question,
                cancellationToken);
        }

        totalSw.Stop();
        telemetry.Complete(requestId, "deadlock-analysis", 1, 0, totalSw.ElapsedMilliseconds, 0, "n/a");

        return Results.Ok(new AiDeadlockAnalysisResponse
        {
            RequestId = requestId,
            Signature = request.Signature,
            Analysis = analysis,
            Model = model,
            ConversationId = conversationId,
            TurnNumber = turnNumber,
            TotalExecutionMs = totalSw.ElapsedMilliseconds
        });
    }
    catch (OperationCanceledException)
    {
        telemetry.Fail(requestId, new TimeoutException("AI request cancelled or timed out."));
        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
    }
    catch (Exception ex)
    {
        telemetry.Fail(requestId, ex);
        return Results.Problem(
            title: "Deadlock analysis failed",
            detail: $"RequestId={requestId}. {ex.Message}",
            statusCode: StatusCodes.Status500InternalServerError);
    }
}));

// The same deal as the deadlock endpoint above, over a query plan: one statement, everything the
// caller's own parser made of it, and the showplan XML where it was small enough to send.
ApplyAuthAndRateLimit(app.MapPost("/api/ai/analyse-plan", async (
    AiPlanAnalysisRequest request,
    AiChatClient aiChat,
    AiPlanPromptBuilder promptBuilder,
    AiRequestTelemetryService telemetry,
    PlanAnalysisStore store,
    AiDataDetailSetting dataDetail,
    IConfiguration config,
    CancellationToken cancellationToken) =>
{
    var validationError = request.Validate() ?? dataDetail.Refusal(request.DataDetail);
    if (!string.IsNullOrWhiteSpace(validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    // As for a deadlock: the caller masked the plan before summarising it, Refusal has checked that covers the setting,
    // and what can be masked again here is, which changes nothing for a caller that did it right.
    var mask = dataDetail.For(request.DataDetail);
    request.StatementText = DBADashAI.Mcp.AiDataMasker.MaskSql(request.StatementText, mask);
    request.PlanXml = string.IsNullOrEmpty(request.PlanXml) ? request.PlanXml : DBADashAI.Mcp.AiDataMasker.MaskXml(request.PlanXml, mask);
    request.TableDefinitions.RemoveAll(d => d is null);
    foreach (var definition in request.TableDefinitions)
    {
        definition.Ddl = DBADashAI.Mcp.AiDataMasker.MaskSql(definition.Ddl, mask);
    }

    var requestId = Guid.NewGuid().ToString("N");
    var isFollowUp = request.History.Count > 0;
    var totalSw = telemetry.Start(
        requestId,
        $"Query plan {(isFollowUp ? "follow-up" : "analysis")} {request.Signature}",
        "plan-analysis");

    // Resolved up front: it is stored with the analysis, and reported back to the caller.
    var model = request.ModelOverride
                ?? AiChatClient.ConfiguredModel(config)
                ?? "unknown";
    var payloadVersion = string.IsNullOrWhiteSpace(request.PayloadVersion) ? "1" : request.PayloadVersion!;

    var conversationId = request.ConversationId ?? Guid.NewGuid();
    var turnNumber = request.History.Count(t => t.IsAssistant) + 1;

    try
    {
        // Rebuilt from the payload on every turn rather than replayed from the caller, so a follow-up
        // cannot quietly change the plan the first answer was about.
        var prompt = promptBuilder.Build(request);
        var messages = AiConversation.Build(prompt, request.History, request.Question);
        var result = await aiChat.ChatAsync(messages, cancellationToken, request.ModelOverride, mask);

        if (!result.Success)
        {
            return AnalysisFailure(telemetry, requestId, "Query plan analysis failed", result,
                result.Failure == AiChatFailure.TooLarge && !string.IsNullOrWhiteSpace(request.PlanXml)
                    ? "Send it again with the plan XML unticked - the summary alone is most of what the answer is "
                      + "built from - or configure a model with a larger context window."
                    : null);
        }

        var analysis = result.Text;

        // The opening analysis is shared and is this service's to record.  A follow-up is its asker's
        // and is kept on their machine instead, so a copy written here would put in the shared table
        // the very thing the viewer took out of it.
        var clientStores = request.ClientStoresTurn && turnNumber > 1;

        if (!clientStores)
        {
            await store.SaveAsync(request.Signature, request.PlanHash, model, payloadVersion, analysis,
                request.InstanceId, request.StatementText, conversationId, turnNumber, request.Question,
                cancellationToken);
        }

        totalSw.Stop();
        telemetry.Complete(requestId, "plan-analysis", 1, 0, totalSw.ElapsedMilliseconds, 0, "n/a");

        return Results.Ok(new AiPlanAnalysisResponse
        {
            RequestId = requestId,
            Signature = request.Signature,
            PlanHash = request.PlanHash,
            Analysis = analysis,
            Model = model,
            ConversationId = conversationId,
            TurnNumber = turnNumber,
            TotalExecutionMs = totalSw.ElapsedMilliseconds
        });
    }
    catch (OperationCanceledException)
    {
        telemetry.Fail(requestId, new TimeoutException("AI request cancelled or timed out."));
        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
    }
    catch (Exception ex)
    {
        telemetry.Fail(requestId, ex);
        return Results.Problem(
            title: "Query plan analysis failed",
            detail: $"RequestId={requestId}. {ex.Message}",
            statusCode: StatusCodes.Status500InternalServerError);
    }
}));

// An instance's performance over a window, summarised by the caller from the charts' own procedures.
// Unlike the deadlock and plan endpoints nothing is stored: the analysis is about a moment, and the
// viewer keeps the conversation in memory for as long as the reader is asking about it.
ApplyAuthAndRateLimit(app.MapPost("/api/ai/analyse-performance", async (
    AiPerformanceAnalysisRequest request,
    AiChatClient aiChat,
    AiPerformancePromptBuilder promptBuilder,
    PerformanceInvestigation investigation,
    AiRequestTelemetryService telemetry,
    IConfiguration config,
    ILogger<PerformanceInvestigation> logger,
    AiDataDetailSetting dataDetail,
    CancellationToken cancellationToken) =>
{
    var validationError = request.Validate();
    if (!string.IsNullOrWhiteSpace(validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    // The figures are aggregates with nothing to mask; the lookups the model asks for are masked as they are formatted.
    var mask = dataDetail.For(request.DataDetail);

    var requestId = Guid.NewGuid().ToString("N");
    var isFollowUp = request.History.Count > 0;
    var totalSw = telemetry.Start(
        requestId,
        $"Performance {(isFollowUp ? "follow-up" : "analysis")} for instance {request.InstanceId}",
        "performance-analysis");

    var model = request.ModelOverride
                ?? AiChatClient.ConfiguredModel(config)
                ?? "unknown";

    var conversationId = request.ConversationId ?? Guid.NewGuid();
    var turnNumber = request.History.Count(t => t.IsAssistant) + 1;

    try
    {
        // Rebuilt from the payload on every turn, so a follow-up cannot quietly change the figures the
        // first answer was about.
        var prompt = promptBuilder.Build(request);

        // The lookups the model may make before it answers - see PerformanceInvestigation.  Offered on
        // follow-ups too, and the offer is part of the rebuilt opening prompt, so it reads the same on
        // every turn of a conversation that was started with it.
        var canInvestigate = investigation.CanInvestigate(request);
        var maxLookups = Math.Clamp(config.GetValue<int?>("AI:PerformanceInvestigation:MaxLookups") ?? PerformanceInvestigation.DefaultMaxLookups, 0, 6);
        if (canInvestigate && maxLookups > 0) prompt += PerformanceInvestigation.Instructions(request, maxLookups);

        var messages = AiConversation.Build(prompt, request.History, request.Question);
        var investigations = new List<AiPerformanceInvestigation>();
        var lookupsLeft = canInvestigate ? maxLookups : 0;
        // No lookup starts after this, so the request ends within the deadline plus two model calls (the one
        // in flight and the answer) - inside the GUI's wait, which is set from the same figures.
        var lookupDeadline = TimeSpan.FromSeconds(Math.Clamp(config.GetValue<int?>("AI:PerformanceInvestigation:DeadlineSeconds") ?? PerformanceInvestigation.DefaultDeadlineSeconds, 30, 3600));
        var toldToAnswer = false;
        AiChatResult result;

        while (true)
        {
            result = await aiChat.ChatAsync(messages, cancellationToken, request.ModelOverride, mask);
            if (!result.Success)
            {
                return AnalysisFailure(telemetry, requestId, "Performance analysis failed", result,
                    result.Failure == AiChatFailure.TooLarge
                        ? "Send it again with fewer sections or without the time series, or configure a model with a larger context window."
                        : null);
            }

            var lookup = canInvestigate ? PerformanceInvestigation.FindRequest(result.Text) : null;
            if (lookup is null) break;
            if (lookupsLeft == 0 || totalSw.Elapsed > lookupDeadline)
            {
                // Asked once more for the answer itself, rather than returning a reply that is only a request.
                if (toldToAnswer) break;
                toldToAnswer = true;
                messages.Add(new AiConversationTurn { Role = AiConversationTurn.Assistant, Content = result.Text });
                messages.Add(new AiConversationTurn { Role = AiConversationTurn.User, Content = PerformanceInvestigation.NoMoreLookups });
                continue;
            }
            lookupsLeft--;

            string summary, lookupResult;
            try
            {
                (summary, lookupResult) = await investigation.RunAsync(lookup, request, cancellationToken, mask);
                if (summary.StartsWith("A lookup the model asked for could not be read", StringComparison.Ordinal))
                {
                    logger.LogInformation("Performance investigation request could not be read. RequestId={RequestId}, Request={Request}",
                        requestId, LogSanitizer.TruncateAndSanitizeForLog(lookup, 500));
                }
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 2812)
            {
                // The procedures arrive with the repository upgrade.  None of the others will be there either,
                // so the model is told it has no more lookups rather than trying each in turn.
                logger.LogWarning("Performance investigation is unavailable: {Error} Upgrade the repository database. RequestId={RequestId}", ex.Message, requestId);
                summary = "Lookups are not available - the repository database needs upgrading to this version of DBA Dash";
                lookupResult = "Lookups are not available on this repository.";
                lookupsLeft = 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A slow query or a lost connection: the analysis goes on without it.
                var errorId = Guid.NewGuid().ToString("N")[..8];
                logger.LogWarning(ex, "Performance investigation lookup failed. ErrorId={ErrorId}, RequestId={RequestId}", errorId, requestId);
                summary = $"A lookup failed (ErrorId={errorId})";
                lookupResult = "That lookup failed in the repository.  Answer from what you have.";
            }

            var turn = PerformanceInvestigation.ResultTurn(lookupResult, lookupsLeft);
            investigations.Add(new AiPerformanceInvestigation { Summary = summary, Request = result.Text, Result = turn });
            messages.Add(new AiConversationTurn { Role = AiConversationTurn.Assistant, Content = result.Text });
            messages.Add(new AiConversationTurn { Role = AiConversationTurn.User, Content = turn });
        }

        // Told there were no more lookups, a model can still ask for one.  What it said around the request is the answer.
        var analysis = canInvestigate ? PerformanceInvestigation.RemoveRequests(result.Text) : result.Text;
        if (string.IsNullOrWhiteSpace(analysis))
        {
            analysis = "The model asked for more detail than it was allowed and gave no answer.  Ask a follow-up for its reading of what it found.";
        }

        totalSw.Stop();
        telemetry.Complete(requestId, "performance-analysis", 1 + investigations.Count, 0, totalSw.ElapsedMilliseconds, 0, "n/a");

        return Results.Ok(new AiPerformanceAnalysisResponse
        {
            RequestId = requestId,
            Analysis = analysis,
            Model = model,
            ConversationId = conversationId,
            TurnNumber = turnNumber,
            TotalExecutionMs = totalSw.ElapsedMilliseconds,
            Investigations = investigations
        });
    }
    catch (OperationCanceledException)
    {
        telemetry.Fail(requestId, new TimeoutException("AI request cancelled or timed out."));
        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
    }
    catch (Exception ex)
    {
        telemetry.Fail(requestId, ex);
        return Results.Problem(
            title: "Performance analysis failed",
            detail: $"RequestId={requestId}. {ex.Message}",
            statusCode: StatusCodes.Status500InternalServerError);
    }
}));

// A few sentences for the top of a daily health report.  One call, no lookups: the report is the evidence.
ApplyAuthAndRateLimit(app.MapPost("/api/ai/summarise-daily-report", async (
    AiDailyReportSummaryRequest request,
    AiChatClient aiChat,
    AiRequestTelemetryService telemetry,
    AiDataDetailSetting dataDetail,
    IConfiguration config,
    CancellationToken cancellationToken) =>
{
    var validationError = request.Validate() ?? dataDetail.Refusal(request.DataDetail);
    if (!string.IsNullOrWhiteSpace(validationError))
    {
        return Results.BadRequest(new { error = validationError });
    }

    var requestId = Guid.NewGuid().ToString("N");
    var sw = telemetry.Start(requestId, "Daily report summary", "daily-report-summary");
    try
    {
        var prompt = $"""
            You are summarising a SQL Server daily health report for the DBAs who receive it by email.

            The readers skim it, so keep it short and in exactly this shape:
            - First, one sentence of at most 20 words on how today looks overall.
            - Then 2 to 5 bullet points, most urgent first, one topic each.  Start each with "- **Topic:** " (for example "- **Missing backups:** ")
              and keep it under 30 words.  Name at most 3 instances in a point, then "and N others".  Issues marked new matter more than
              ongoing ones; say "new" where it applies.
            - Mention performance only where the report shows a problem or a change from baseline, and say what's behind it when the report says.
            - If nothing needs attention, write only the first sentence, saying so.
            - No headings, no other markdown, no closing remarks.
            - Use only what is in the report.  Don't guess at causes it doesn't show, and don't recommend anything it doesn't support.

            Report: {request.ReportName}

            {request.Report}
            """;

        var result = await aiChat.ChatAsync(
            new[] { new AiConversationTurn { Role = AiConversationTurn.User, Content = prompt } },
            cancellationToken, null, AiDataMask.Metadata);
        if (!result.Success)
        {
            return AnalysisFailure(telemetry, requestId, "Daily report summary failed", result, null);
        }

        sw.Stop();
        telemetry.Complete(requestId, "daily-report-summary", 1, 0, sw.ElapsedMilliseconds, 0, "n/a");
        return Results.Ok(new AiDailyReportSummaryResponse
        {
            RequestId = requestId,
            Summary = result.Text.Trim(),
            Model = AiChatClient.ConfiguredModel(config)
        });
    }
    catch (OperationCanceledException)
    {
        telemetry.Fail(requestId, new TimeoutException("AI request cancelled or timed out."));
        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
    }
    catch (Exception ex)
    {
        telemetry.Fail(requestId, ex);
        return Results.Problem(title: "Daily report summary failed", detail: $"RequestId={requestId}. {ex.Message}", statusCode: StatusCodes.Status500InternalServerError);
    }
}));

ApplyAuthAndRateLimit(app.MapPost("/api/ai/proactive-digest", async (
    IEnumerable<IAiTool> tools,
    AiRiskForecastService forecastService,
    AiConfidenceScorer confidenceScorer,
    AiChatClient aiChat,
    CancellationToken cancellationToken) =>
{
    var requestId = Guid.NewGuid().ToString("N");

    try
    {
        var selected = tools.Where(t => t.Name is ActiveAlertsSummaryTool.ToolName
            or BackupsRiskSummaryTool.ToolName
            or DrivesRiskSummaryTool.ToolName
            or WaitsSummaryTool.ToolName
            or BlockingSummaryTool.ToolName
            or ConfigDriftSummaryTool.ToolName)
            .ToList();

        var request = new AiAskRequest
        {
            Question = "Generate proactive risk forecast digest for DBA operations.",
            IncludeAiSummary = false,
            MaxRows = 50
        };

        var toolResults = new List<AiToolExecutionResult>();
        var evidence = new List<AiEvidenceItem>();

        foreach (var tool in selected)
        {
            var sw = Stopwatch.StartNew();
            var result = await tool.RunAsync(request, cancellationToken);
            sw.Stop();

            toolResults.Add(new AiToolExecutionResult
            {
                Tool = tool.Name,
                Data = JsonSerializer.SerializeToElement(result.Data),
                Evidence = result.Evidence,
                RowCount = result.RowCount,
                ExecutionMs = sw.ElapsedMilliseconds
            });
            evidence.AddRange(result.Evidence);
        }

        var risks = forecastService.BuildForecasts(toolResults);
        var confidence = confidenceScorer.Score(toolResults, evidence);

        var summaryPrompt = $"""
            Build a concise proactive DBA digest with headings:
            ## Summary
            ## Top Risks Next 24h
            ## Preventive Actions
            ## Confidence

            Forecast JSON:
            {System.Text.Json.JsonSerializer.Serialize(risks)}

            Confidence Label: {confidence.label}
            """;

        var summary = await aiChat.SummarizeWithPromptAsync(summaryPrompt, cancellationToken);

        var response = new AiProactiveDigestResponse
        {
            RequestId = requestId,
            GeneratedUtc = DateTime.UtcNow,
            Risks = risks,
            Summary = summary,
            ConfidenceScore = confidence.score,
            ConfidenceLabel = confidence.label
        };

        return Results.Ok(response);
    }
    catch (OperationCanceledException)
    {
        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Proactive digest request {RequestId} failed.", requestId);
        return Results.Problem(
            title: "Proactive digest request failed",
            detail: $"RequestId={requestId}. {ex.Message}",
            statusCode: StatusCodes.Status500InternalServerError);
    }
}));

app.Run();

/// <summary>
/// A provider that did not answer, reported rather than stored.
///
/// The store is where the viewer looks for what was said about this artifact last time, so a
/// sentence explaining that a key had expired would sit there as the analysis of the plan and be
/// shown, months later, as one.  It is also why the size failure is worth its own status code:
/// it is the only one the reader can act on, and what they should do about it is send less.
/// </summary>
static IResult AnalysisFailure(
    AiRequestTelemetryService telemetry,
    string requestId,
    string title,
    AiChatResult result,
    string? advice)
{
    telemetry.Fail(requestId, new InvalidOperationException(result.Text));

    return Results.Problem(
        title: title,
        detail: string.IsNullOrWhiteSpace(advice)
            ? $"RequestId={requestId}. {result.Text}"
            : $"RequestId={requestId}. {result.Text} {advice}",
        statusCode: result.Failure switch
        {
            AiChatFailure.TooLarge => StatusCodes.Status413PayloadTooLarge,
            AiChatFailure.NotConfigured => StatusCodes.Status503ServiceUnavailable,
            AiChatFailure.Timeout => StatusCodes.Status504GatewayTimeout,
            _ => StatusCodes.Status502BadGateway
        });
}

static void LoadSettingsFromServiceConfig(ConfigurationManager config)
{
    // If a repository connection string is not already set in appsettings.json, try to
    // inherit it from ServiceConfig.json. This allows the AI service to be deployed
    // alongside the collection service without duplicating the connection string.
    if (!string.IsNullOrWhiteSpace(config.GetConnectionString("Repository")))
        return;

    try
    {
        var cfg = BasicConfig.Load<CollectionConfig>();
        var destination = cfg.DestinationConnection.Type == DBADashConnection.ConnectionType.SQL ? cfg.DestinationConnection.ConnectionString : string.Empty;
        if (!string.IsNullOrWhiteSpace(destination))
            config["ConnectionStrings:Repository"] = destination;
    }
    catch(Exception ex)
    {
        // ServiceConfig.json is optional - swallow and continue
        Log.Information("Error loading ServiceConfig.json for repository connection string inheritance: {Error}", ex.Message);
        }
}

// An explicit Security:EnableHttps wins. When it is not set, an https:// service URL on a different
// port than the listener is an existing reverse-proxy setup, which keeps listening on HTTP.
static bool ShouldListenOnHttps(IConfiguration configuration, string? serviceUrl, int listenPort) =>
    configuration.GetValue<bool?>("Security:EnableHttps")
    ?? !AiHttpsCertificate.IsTlsTerminatedUpstream(serviceUrl, listenPort);
} // end RunApp
