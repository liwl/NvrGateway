using NvrGateway.Api.Configuration;
using NvrGateway.Api.Endpoints;
using NvrGateway.Api.Middleware;

var builder = WebApplication.CreateBuilder(args);

// 注册无状态 NVR 网关的领域服务、适配器和后台任务。
builder.Services.AddNvrGateway(builder.Configuration);

var app = builder.Build();

// 异常处理必须位于鉴权和端点之前，确保 API 始终返回统一 JSON 错误结构。
app.UseNvrGatewayErrorHandling();
app.UseNvrGatewayApiKey();
app.MapNvrGatewayEndpoints();

app.Run();
