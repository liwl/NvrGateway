using NvrGateway.Api.Configuration;
using NvrGateway.Api.Diagnostics;
using NvrGateway.Api.Endpoints;
using NvrGateway.Api.Middleware;

// 容器 HEALTHCHECK 模式：只做一次 HTTP 探测后退出，不启动 Web 主机、不读取业务配置。
if (args.Length > 0 && string.Equals(args[0], "--healthcheck", StringComparison.Ordinal))
{
    Environment.ExitCode = await HealthCheckCommand.RunAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// 注册无状态 NVR 网关的领域服务、适配器和后台任务。
builder.Services.AddNvrGateway(builder.Configuration);

var app = builder.Build();

// 异常处理必须位于鉴权和端点之前，确保 API 始终返回统一 JSON 错误结构。
app.UseNvrGatewayErrorHandling();
app.UseNvrGatewayApiKey();
// 同源静态托管 Web 管理界面，入口为 /ui，保留 GET / 原有 JSON 契约。
app.UseStaticFiles();
var uiIndexPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "ui", "index.html");
Func<IResult> serveUi = () => Results.File(uiIndexPath, "text/html; charset=utf-8");
app.MapGet("/ui", serveUi);
app.MapNvrGatewayEndpoints();

app.Run();
