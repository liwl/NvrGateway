namespace NvrGateway.Api.Diagnostics;

/// <summary>
/// 容器健康检查使用的轻量 HTTP 探测模式。直接复用镜像内的 .NET 运行时，
/// 不需要在运行镜像中额外安装 curl/wget。
/// 用法：dotnet NvrGateway.Api.dll --healthcheck http://127.0.0.1:5080/health/live
/// 退出码：0=2xx，1=非 2xx 或请求失败，2=用法错误。
/// </summary>
internal static class HealthCheckCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 ||
            !Uri.TryCreate(args[1], UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
        {
            await Console.Error.WriteLineAsync(
                "Usage: NvrGateway.Api --healthcheck <http(s)://host:port/path>");
            return 2;
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead);
            if (response.IsSuccessStatusCode)
            {
                return 0;
            }

            await Console.Error.WriteLineAsync($"Health check failed: HTTP {(int)response.StatusCode}.");
            return 1;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            await Console.Error.WriteLineAsync($"Health check failed: {exception.Message}");
            return 1;
        }
    }
}
