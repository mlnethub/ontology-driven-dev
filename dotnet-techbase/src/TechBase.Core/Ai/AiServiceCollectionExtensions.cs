using Microsoft.Extensions.DependencyInjection;

namespace TechBase.Core.Ai;

/// <summary>
/// AI 编排层注册（只注册 AI 自己的东西；ICapabilityRegistry / OntologyRegistry 由宿主层注册）。
/// </summary>
public static class AiServiceCollectionExtensions
{
    public static IServiceCollection AddTechBaseAi(this IServiceCollection services)
    {
        // HttpClient：Core 项目未引用 Microsoft.Extensions.Http（不能新增 NuGet 包），
        // 这里直接注册一个长生命周期的 HttpClient；API 层若要用 IHttpClientFactory，
        // 在 AddTechBaseAi 之后调用 services.AddHttpClient() 即可（不影响这里的实例）。
        services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        });

        services.AddSingleton<ReadOnlySqlGuard>();
        services.AddSingleton<ReadOnlySqlExecutor>();
        services.AddSingleton<OpenAiClient>();
        services.AddSingleton<AiPromptBuilder>();
        services.AddSingleton<AiConfigService>();
        services.AddSingleton<IAiConfigService>(sp => sp.GetRequiredService<AiConfigService>());
        services.AddSingleton<IAiSettingsProvider>(sp => sp.GetRequiredService<AiConfigService>());
        services.AddSingleton<IChatSessionService, ChatSessionService>();
        services.AddSingleton<IAiChatService, AiChatService>();

        return services;
    }
}
