using System.Text.Json.Serialization;
using NvrGateway.Core;
using NvrGateway.Core.Security;

namespace NvrGateway.Api.Configuration;

/// <summary>集中注册网关领域服务，保持 Program.cs 只负责应用装配。</summary>
internal static class ServiceCollectionExtensions
{
    public static IServiceCollection AddNvrGateway(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // 这里只读取服务级参数；设备地址和凭据始终由 HTTP JSON 动态提交。
        var gatewayOptions = new GatewayOptions();
        configuration.GetSection(GatewayOptions.SectionName).Bind(gatewayOptions);

        services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        services.AddSingleton(gatewayOptions);
        services.AddSingleton<RuntimeIdentity>();
        services.AddSingleton<EphemeralSecretProtector>();
        services.AddSingleton<SessionTokenService>();
        services.AddSingleton<DeviceWriteAuthenticator>();
        services.AddSingleton<CaptchaService>();
        services.AddSingleton<WriteAuditBuffer>();
        services.AddSingleton<DeviceWriteLimiter>();
        services.AddSingleton<DeviceWriteSerializer>();
        services.AddSingleton<SimulatedNvrAdapter>();
        services.AddSingleton<HikvisionNvrAdapter>();
        services.AddSingleton<DahuaNvrAdapter>();
        services.AddSingleton<UniviewNvrAdapter>();
        services.AddSingleton<INvrAdapterFactory, NvrAdapterFactory>();
        services.AddSingleton<RuntimeEventBuffer>();
        services.AddSingleton<WebhookQueue>();
        services.AddSingleton<RuntimeEventPublisher>();
        services.AddSingleton<ConnectionCommandQueue>();
        services.AddSingleton<SessionManager>();

        services.AddHttpClient("NvrWebhook", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("NvrGateway/1.0");
        });

        services.AddHostedService<ConnectionCommandService>();
        services.AddHostedService<ConnectionHealthService>();
        services.AddHostedService<ChannelPollingService>();
        services.AddHostedService<WebhookDispatcher>();
        return services;
    }
}
