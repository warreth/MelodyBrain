using System.Diagnostics;
using System.Text.Json;
using MelodyBrain.Api.Automation;
using MelodyBrain.Api.Configuration;
using MelodyBrain.Api.Connectors;
using MelodyBrain.Api.Connectors.Downloaders;
using MelodyBrain.Api.Downloads;
using MelodyBrain.Api.Engine;
using MelodyBrain.Api.Hub;
using MelodyBrain.Api.Infrastructure;
using MelodyBrain.Api.Listening;
using MelodyBrain.Api.Models;
using MelodyBrain.Api.Updater;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// Resolve and create the state folders before DI starts. The native model
// library cannot be disposed cleanly when the config store fails during
// container construction, so a missing bind mount must stop here with a
// readable message and a normal exit code.
var startupConfigPath = PathHelpers.ResolvePath(
    Environment.GetEnvironmentVariable("MELODYBRAIN_APP_CONFIG_PATH")
    ?? builder.Configuration["Config:Path"]
    ?? "data/app_config.sqlite",
    builder.Environment.ContentRootPath);
var startupModelsRoot = PathHelpers.ResolvePath(
    builder.Configuration["Updater:ModelsRoot"] ?? "models",
    builder.Environment.ContentRootPath);
var startupError = StartupPaths.EnsureWritable(startupConfigPath, startupModelsRoot);
if (startupError is not null)
{
    Console.Error.WriteLine(startupError);
    return 1;
}

builder.Services.AddSingleton(new StartupPreflightPaths(startupConfigPath, startupModelsRoot));
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "MelodyBrain API",
        Version = "v1",
        Description = "Offline music discovery engine: fuzzy track resolution, radio, playlist extension and mixes.",
    });
});
builder.Services.AddProblemDetails();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(nameof(ModelUpdater), client =>
{
    client.Timeout = TimeSpan.FromMinutes(30);
});
builder.Services.AddHttpClient("Downloader", client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
});
builder.Services.AddHttpClient("ListenBrainz", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient("BpmLookup", client =>
{
    client.Timeout = TimeSpan.FromSeconds(12);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBrain/1.0 (+https://brain.melodybridge.app)");
});
builder.Services.Configure<UpdaterOptions>(builder.Configuration.GetSection("Updater"));

builder.Services.AddSingleton<BrainStore>(services =>
{
    var environment = services.GetRequiredService<IHostEnvironment>();
    var configuration = services.GetRequiredService<IConfiguration>();
    var configured = Environment.GetEnvironmentVariable("MELODYBRAIN_MODEL_PATH")
                     ?? configuration["Model:Path"];
    if (string.IsNullOrWhiteSpace(configured))
    {
        configured = "../../../trainer/build/dev/export/bundle";
    }

    // A hot-swapped model survives a process restart through models/active.json.
    var modelsRoot = PathHelpers.ResolvePath(
        configuration["Updater:ModelsRoot"] ?? "models", environment.ContentRootPath);
    var activePointer = Path.Combine(modelsRoot, "active.json");
    if (Environment.GetEnvironmentVariable("MELODYBRAIN_MODEL_PATH") is null
        && File.Exists(activePointer))
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(activePointer));
            if (document.RootElement.TryGetProperty("path", out var pathElement)
                && pathElement.GetString() is { } activePath
                && Directory.Exists(activePath))
            {
                configured = activePath;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Fall back to the configured model.
        }
    }

    string path;
    try
    {
        path = PathHelpers.ResolveBundlePath(configured, environment.ContentRootPath);
    }
    catch (DirectoryNotFoundException)
    {
        // First run: the UI installs a model into the models root.
        path = PathHelpers.ResolvePath(configured, environment.ContentRootPath);
    }
    return new BrainStore(path, services.GetService<ILogger<BrainStore>>());
});
builder.Services.AddSingleton<TrackResolver>();
builder.Services.AddSingleton<BpmLookupOptions>();
builder.Services.AddSingleton<BpmLookupService>();
builder.Services.AddSingleton<RecommendationService>();
builder.Services.AddSingleton<ModelUpdater>();
builder.Services.AddSingleton<AppConfigStore>(services =>
{
    var environment = services.GetRequiredService<IHostEnvironment>();
    var configuration = services.GetRequiredService<IConfiguration>();
    var configured = Environment.GetEnvironmentVariable("MELODYBRAIN_APP_CONFIG_PATH")
                     ?? configuration["Config:Path"]
                     ?? "data/app_config.sqlite";
    return new AppConfigStore(PathHelpers.ResolvePath(configured, environment.ContentRootPath));
});
builder.Services.AddSingleton<DownloaderFactory>();
builder.Services.AddSingleton(new MelodyBridgeAutoDetectOptions
{
    Enabled = !builder.Environment.IsEnvironment("Testing")
              && Environment.GetEnvironmentVariable("MELODYBRAIN_DISABLE_AUTODETECT") != "1",
});
builder.Services.AddSingleton<MelodyBrain.Api.Services.ActivityService>();
builder.Services.AddSingleton<MelodyBridgeAutoDetectService>();
builder.Services.AddSingleton<DownloadQueue>();
builder.Services.AddSingleton<ListeningHistoryService>();
builder.Services.AddSingleton<PersonalReranker>();
builder.Services.AddSingleton<SmartShuffleService>();
builder.Services.AddSingleton<NowPlayingStore>();
builder.Services.AddSingleton<HubService>();
builder.Services.AddSingleton<ListenBrainzHistoryImporter>(services =>
{
    var factory = services.GetRequiredService<IHttpClientFactory>();
    return new ListenBrainzHistoryImporter(
        factory.CreateClient("ListenBrainz"),
        services.GetRequiredService<BrainStore>(),
        services.GetRequiredService<TrackResolver>(),
        services.GetRequiredService<ListeningHistoryService>(),
        services.GetRequiredService<ILogger<ListenBrainzHistoryImporter>>());
});
builder.Services.AddSingleton<HistoryImportJobService>();
builder.Services.AddSingleton<AutomationService>();
builder.Services.AddHostedService(services => services.GetRequiredService<DownloadQueue>());
if (!builder.Environment.IsEnvironment("Testing"))
{
    // Tests exercise the scheduler service directly and must not start playlists.
    builder.Services.AddHostedService<AutomationWorker>();
    if (Environment.GetEnvironmentVariable("MELODYBRAIN_DISABLE_AUTODETECT") != "1")
    {
        builder.Services.AddHostedService<MelodyBridgeStartupProbe>();
    }
}

var app = builder.Build();

var modelStore = app.Services.GetRequiredService<BrainStore>();
if (modelStore.HasModel)
{
    using var warmLease = modelStore.Acquire();
    warmLease.Snapshot.Prewarm();
}

app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/swagger"))
    {
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; " +
            "connect-src 'self'; font-src 'self'; object-src 'none'; base-uri 'none'; " +
            "form-action 'self'; frame-ancestors 'none'";
    }
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    if (context.Request.Path.StartsWithSegments("/api")
        || context.Request.Path.StartsWithSegments("/health"))
    {
        context.Response.Headers.CacheControl = "no-store";
    }
    await next();
});

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var feature = context.Features.Get<IExceptionHandlerFeature>();
        var exception = feature?.Error;
        var problem = exception switch
        {
            RecommendationException recommendation => (
                recommendation.StatusCode,
                "Invalid request",
                recommendation.Message),
            BadHttpRequestException badRequest => (
                badRequest.StatusCode,
                "Invalid request",
                "The request could not be processed."),
            HttpRequestException => (
                StatusCodes.Status502BadGateway,
                "External service error",
                "The configured external service could not be reached."),
            TaskCanceledException => (
                StatusCodes.Status504GatewayTimeout,
                "External service timeout",
                "The configured external service did not respond in time."),
            JsonException => (
                StatusCodes.Status502BadGateway,
                "External service error",
                "An external service returned an invalid response."),
            _ => (
                StatusCodes.Status500InternalServerError,
                "Server error",
                "An unexpected server error occurred."),
        };
        var traceId = Activity.Current?.Id ?? context.TraceIdentifier;
        if (problem.Item1 >= StatusCodes.Status500InternalServerError)
        {
            app.Logger.LogError(
                exception,
                "Unhandled request failure {Method} {Path} ({TraceId})",
                context.Request.Method,
                context.Request.Path,
                traceId);
        }
        context.Response.StatusCode = problem.Item1;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new
        {
            type = "about:blank",
            title = problem.Item2,
            status = problem.Item1,
            detail = problem.Item3,
            traceId,
        });
    });
});

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (ModelNotInstalledException)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new
        {
            type = "about:blank",
            title = "Model not installed",
            status = StatusCodes.Status503ServiceUnavailable,
            detail = "Install a Lite or Deep model in Settings, Model.",
            traceId = Activity.Current?.Id ?? context.TraceIdentifier,
        });
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "MelodyBrain API v1");
    options.RoutePrefix = "swagger";
});

app.MapControllers();
app.Lifetime.ApplicationStarted.Register(() => StartupWarmup.Run(app));
app.MapGet("/health", (BrainStore store, IHostEnvironment environment) =>
{
    return Results.Ok(new HealthResponse
    {
        Status = "ok",
        Model = store.CurrentInfo,
        UptimeSeconds = (long)(DateTimeOffset.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds,
    });
});

app.Run();
return 0;

public partial class Program;
