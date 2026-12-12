using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TechBase.Core.Ai;
using TechBase.Core.Capabilities;
using TechBase.Core.Ontology;
using TechBase.Core.Security;
using TechBase.Data;
using TechBase.Mcp;
using TechBase.Shared;

var builder = Host.CreateApplicationBuilder(args);

// stdout 归 MCP 协议：所有日志必须走 stderr
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.Configure<AppOptions>(builder.Configuration.GetSection(AppOptions.Section));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.Section));
builder.Services.Configure<SupabaseOptions>(builder.Configuration.GetSection(SupabaseOptions.Section));
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.Section));
builder.Services.Configure<AiOptions>(builder.Configuration.GetSection(AiOptions.Section));
builder.Services.Configure<McpOptions>(builder.Configuration.GetSection(McpOptions.Section));

var appOptions = builder.Configuration.GetSection(AppOptions.Section).Get<AppOptions>() ?? new AppOptions();
var modelsDir = ResolveDirectory(appOptions.ModelsDir, "models");

builder.Services.AddSingleton<DbSessionFactory>();
builder.Services.AddSingleton<SupabaseClientFactory>();
builder.Services.AddSingleton<KeycloakTokenProvider>();
builder.Services.AddSingleton(_ => OntologyRegistry.Load(modelsDir));
builder.Services.AddSingleton<IdentityService>();
builder.Services.AddSingleton<ICapabilityRegistry, CapabilityRegistry>();
builder.Services.AddTechBaseAi();
builder.Services.AddSingleton<McpSession>();
builder.Services.AddSingleton<McpOptionsAccessor>();
builder.Services.AddSingleton<TechBaseTools>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "dotnet-techbase",
            Version = "1.0.0",
        };
    })
    .WithStdioServerTransport()
    .WithTools<TechBaseTools>();

await builder.Build().RunAsync();

static string ResolveDirectory(string configured, string fallbackRelative)
{
    var candidates = new List<string>
    {
        configured,
        Path.Combine(AppContext.BaseDirectory, configured),
        Path.Combine(Directory.GetCurrentDirectory(), configured),
    };

    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
        candidates.Add(Path.Combine(directory.FullName, configured));
        candidates.Add(Path.Combine(directory.FullName, fallbackRelative));
        directory = directory.Parent;
    }

    return candidates.FirstOrDefault(Directory.Exists) ?? configured;
}
