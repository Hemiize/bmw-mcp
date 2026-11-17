using BmwMcp.Core;
using BmwMcp.Core.Mock;
using BmwMcp.Ediabas;
using BmwMcp.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// stdout belongs to the MCP protocol. Everything else goes to stderr.
var configPath = ResolveConfigPath(args);
var cfg = BmwConfig.Load(configPath);
var backendOverride = args.SkipWhile(a => a != "--backend").Skip(1).FirstOrDefault();
if (backendOverride is not null) cfg.Backend = backendOverride;

IDiagBackend backend = cfg.Backend.ToLowerInvariant() switch
{
    "mock" => new MockE39Backend(),
    "ediabas" => new EdiabasBackend(cfg.Ediabas),
    var b => throw new ArgumentException($"Unknown backend '{b}' (use mock or ediabas)"),
};
// The mock car comes with its own setup; a real car learns it with the setup tools (stored in data/car-settings.json).
if (backend is MockE39Backend) MockE39Backend.ApplyMockSetup(cfg.Car);
var carSettings = new CarSettingsStore(cfg); // lays data/car-settings.json over bmw-mcp.json
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton(backend);
builder.Services.AddSingleton(new ConfigInfo(configPath));
builder.Services.AddSingleton<DiagService>();
builder.Services.AddSingleton(carSettings);
builder.Services.AddSingleton<JobIndexService>();
builder.Services.AddSingleton<HealthService>();
builder.Services.AddSingleton(sp => new CodingService(sp.GetRequiredService<DiagService>(), backend is MockE39Backend ? MockE39Backend.MockFeatures() : null));
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "bmw-mcp", Version = "0.2.0" })
    .WithStdioServerTransport()
    .WithTools<BmwTools>()
    .WithTools<BmwSetupTools>()
    .WithTools<BmwCodingTools>();

var app = builder.Build();
await app.RunAsync();
backend.Dispose();

static string ResolveConfigPath(string[] args)
{
    var i = Array.IndexOf(args, "--config");
    if (i >= 0 && i + 1 < args.Length) return Path.GetFullPath(args[i + 1]);
    var env = Environment.GetEnvironmentVariable("BMWMCP_CONFIG");
    if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
    return Path.Combine(AppContext.BaseDirectory, "bmw-mcp.json");
}

public sealed record ConfigInfo(string Path);
