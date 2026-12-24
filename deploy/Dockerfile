# syntax=docker/dockerfile:1
# 仅支持 Linux amd64：.NET 6 运行时与厂商 Linux x64 原生库均为 x64，且必须使用 glibc 基础镜像。
FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/aspnet:6.0-bookworm-slim

# 运行镜像不包含 curl/wget；健康检查使用内置的 --healthcheck 探测模式（只复用 .NET 运行时）。
# 原生 SDK 与仓库目录一致：发布到 /app/sdk/{Brand}/Linux/x64，海康组件在同级 HCNetSDKCom。
ENV ASPNETCORE_URLS=http://0.0.0.0:5080 \
    LD_LIBRARY_PATH=/app/sdk/Hikvision/Linux/x64:/app/sdk/Hikvision/Linux/x64/HCNetSDKCom:/app/sdk/Dahua/Linux/x64:/app/sdk/Uniview/Linux/x64 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    HOME=/tmp

WORKDIR /app

# 使用固定 UID/GID 的非 root 运行账号；/app 归该账号所有，供 SDK 可能需要的本地常量/日志临时文件。
RUN groupadd --gid 10001 nvrgateway \
    && useradd --uid 10001 --gid 10001 --no-create-home --home-dir /tmp --shell /usr/sbin/nologin nvrgateway

# app/ 为 deploy/refresh-app.sh（dotnet publish -c Release -r linux-x64）生成的产物。
# 不拷贝任何 .env、密码或密钥；配置只在运行时通过环境变量注入。
COPY --chown=10001:10001 app/ /app/

USER 10001:10001

EXPOSE 5080

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["dotnet", "/app/NvrGateway.Api.dll", "--healthcheck", "http://127.0.0.1:5080/health/live"]

ENTRYPOINT ["dotnet", "/app/NvrGateway.Api.dll"]
