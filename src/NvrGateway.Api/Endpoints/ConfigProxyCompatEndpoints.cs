using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NvrGateway.Contracts;
using NvrGateway.Core;
using NvrGateway.Core.Security;

namespace NvrGateway.Api.Endpoints;

/// <summary>
/// 兼容《配置代理服务接口使用说明 V2.6》的新增接口。
/// 只新增 /itos/v2/ConfigProxy 路由，不改动现有 /api/v1 接口与会话管理。
/// 每次请求按 devInfo 建立临时设备会话，查询完成后立即注销，不在网关内留痕。
/// </summary>
internal static class ConfigProxyCompatEndpoints
{
    private const int MaxChannelsPerQuery = 100;

    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // 附录：设备类型（devType）到网关品牌的映射。0=海康，1=大华，51=OEM大华，59=宇视。
    private static readonly Dictionary<int, NvrBrand> SupportedDeviceTypes = new()
    {
        [0] = NvrBrand.Hikvision,
        [1] = NvrBrand.Dahua,
        [51] = NvrBrand.Dahua,
        [59] = NvrBrand.Uniview
    };

    // 附录中属于平台/联网类设备的类型：宇视IMOS 10、中盛益华 18、GB28181 55、大华DSS 58、可视通 61、捷诺 66、萤石云 67。
    private static readonly HashSet<int> PlatformDeviceTypes = new() { 10, 18, 55, 58, 61, 66, 67 };

    // 兼容接口中属于设备配置写入的命令；必须先通过写开关、鉴权、并发控制并写入审计。
    private static readonly HashSet<string> WriteCommands = new(StringComparer.Ordinal)
    {
        "SetChannelNameRequest",
        "AdjustTimeRequest",
        "ConfigRecordSched"
    };

    public static IEndpointRouteBuilder MapConfigProxyCompatEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/itos/v2/ConfigProxy", HandleConfigProxyAsync);
        return endpoints;
    }

    private static async Task<IResult> HandleConfigProxyAsync(
        HttpContext context,
        INvrAdapterFactory adapters,
        GatewayOptions options,
        DeviceWriteAuthenticator authenticator,
        DeviceWriteLimiter writeLimiter,
        DeviceWriteSerializer writeSerializer,
        WriteAuditBuffer auditBuffer,
        ILoggerFactory loggerFactory)
    {
        var stopwatch = Stopwatch.StartNew();
        var cmdType = context.Request.Query["cmdType"].ToString();
        var cancellationToken = context.RequestAborted;
        var logger = loggerFactory.CreateLogger("NvrGateway.Compat");

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return WriteCommands.Contains(cmdType)
                ? BadWriteRequest(context, cmdType, auditBuffer, stopwatch.ElapsedMilliseconds, "请求体不是合法的 JSON")
                : BadRequest("请求体不是合法的 JSON");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return WriteCommands.Contains(cmdType)
                    ? BadWriteRequest(context, cmdType, auditBuffer, stopwatch.ElapsedMilliseconds, "请求体必须是 JSON 对象")
                    : BadRequest("请求体必须是 JSON 对象");
            }

            try
            {
                if (WriteCommands.Contains(cmdType))
                {
                    return await HandleWriteCommandAsync(
                        context,
                        root,
                        cmdType,
                        adapters,
                        options,
                        authenticator,
                        writeLimiter,
                        writeSerializer,
                        auditBuffer,
                        cancellationToken);
                }

                return cmdType switch
                {
                    "GetChannelListRequest" => await GetChannelListAsync(root, adapters, cancellationToken),
                    "GetChannelNameRequest" => await GetChannelNameAsync(root, adapters, cancellationToken),
                    "QueryChannelStatus" => await QueryChannelStatusAsync(root, adapters, cancellationToken),
                    "CheckPlatformOnlineStatusRequest" => await CheckOnlineStatusAsync(root, adapters, cancellationToken),
                    "DvrTypeIsPlatformRequest" => DvrTypeIsPlatform(root),
                    "GetResourceListRequest" or "QueryResourceStart" => Error(1, $"{cmdType} 需要平台类设备，当前不支持"),
                    _ => Error(1, $"不支持的 cmdType: {cmdType}")
                };
            }
            catch (JsonException)
            {
                return BadRequest("请求参数格式错误");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "ConfigProxy compatibility request {CmdType} failed", cmdType);
                return Error(1, "设备访问异常");
            }
        }
    }

    // 写命令统一闸门：开关 → 鉴权 → 有界并发 → 操作超时 → 审计。所有写尝试都必须留下审计记录。
    private static async Task<IResult> HandleWriteCommandAsync(
        HttpContext context,
        JsonElement root,
        string cmdType,
        INvrAdapterFactory adapters,
        GatewayOptions options,
        DeviceWriteAuthenticator authenticator,
        DeviceWriteLimiter writeLimiter,
        DeviceWriteSerializer writeSerializer,
        WriteAuditBuffer auditBuffer,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var envelope = ReadWriteEnvelope(root);
        var traceId = context.TraceIdentifier;
        var clientAddress = ClientAddress(context);
        var actionSummary = BuildActionSummary(cmdType, envelope, root);

        IResult RecordAndReturn(
            string actor,
            int errorId,
            string errorMsg,
            string? vendorCode,
            int httpStatus,
            string? summaryOverride = null)
        {
            auditBuffer.Append(
                traceId,
                clientAddress,
                cmdType,
                envelope.DevType,
                envelope.DevIp,
                envelope.DevPort,
                envelope.ChannelNo,
                actor,
                summaryOverride ?? actionSummary,
                errorId,
                errorMsg,
                vendorCode,
                httpStatus,
                stopwatch.ElapsedMilliseconds);

            return httpStatus == StatusCodes.Status200OK
                ? Error(errorId, errorMsg)
                : Results.Json(new { errorId, errorMsg }, statusCode: httpStatus);
        }

        if (!options.EnableDeviceWrites)
        {
            return RecordAndReturn(
                DeviceWriteAuthenticator.AnonymousActor,
                1,
                "设备写入未启用",
                null,
                StatusCodes.Status200OK);
        }

        var auth = authenticator.Authenticate(context);
        if (!auth.IsAuthorized)
        {
            return RecordAndReturn(
                auth.Actor,
                401,
                auth.ErrorMessage,
                null,
                StatusCodes.Status401Unauthorized);
        }

        if (!writeLimiter.TryEnter())
        {
            return RecordAndReturn(
                auth.Actor,
                1,
                $"写操作并发已达上限: {Math.Max(1, options.WriteOperationConcurrency)}",
                null,
                StatusCodes.Status200OK);
        }

        try
        {
            var timeoutSeconds = Math.Max(1, options.OperationTimeoutSeconds);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            WriteOutcome outcome;
            try
            {
                outcome = await DispatchWriteCommandAsync(
                    cmdType, root, adapters, writeSerializer, timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                var message = cancellationToken.IsCancellationRequested
                    ? "客户端已取消写操作请求"
                    : $"设备写操作超时（{timeoutSeconds} 秒）";
                outcome = new WriteOutcome(1, message);
            }
            catch (JsonException)
            {
                outcome = new WriteOutcome(400, "请求参数格式错误", HttpStatus: StatusCodes.Status400BadRequest);
            }
            catch (Exception exception)
            {
                outcome = new WriteOutcome(1, $"设备写操作异常: {exception.Message}");
            }

            return RecordAndReturn(
                auth.Actor,
                outcome.ErrorId,
                outcome.ErrorMsg,
                outcome.VendorCode,
                outcome.HttpStatus,
                outcome.ActionSummary);
        }
        finally
        {
            writeLimiter.Exit();
        }
    }

    // 各写命令的入口：设置通道名称、设备校时与配置通道录像计划。
    private static async Task<WriteOutcome> DispatchWriteCommandAsync(
        string cmdType,
        JsonElement root,
        INvrAdapterFactory adapters,
        DeviceWriteSerializer writeSerializer,
        CancellationToken cancellationToken)
    {
        switch (cmdType)
        {
            case "SetChannelNameRequest":
                return await SetChannelNameAsync(root, adapters, writeSerializer, cancellationToken);
            case "AdjustTimeRequest":
                return await AdjustTimeAsync(root, adapters, writeSerializer, cancellationToken);
            case "ConfigRecordSched":
                return await ConfigRecordScheduleAsync(root, adapters, writeSerializer, cancellationToken);
            default:
                return new WriteOutcome(1, $"不支持的 cmdType: {cmdType}");
        }
    }

    private static async Task<WriteOutcome> SetChannelNameAsync(
        JsonElement root,
        INvrAdapterFactory adapters,
        DeviceWriteSerializer writeSerializer,
        CancellationToken cancellationToken)
    {
        var request = root.Deserialize<ChannelNameRequest>(RequestJsonOptions);
        if (request is null)
        {
            return new WriteOutcome(1, "请求参数无效");
        }

        if (request.ChnNo <= 0)
        {
            return new WriteOutcome(1, $"chnNo 无效: {request.ChnNo}");
        }

        var name = (request.ChnName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return new WriteOutcome(1, "chnName 不能为空");
        }

        return await RunWriteSessionAsync(
            request.DevInfo,
            adapters,
            writeSerializer,
            async (adapter, sessionToken, host, token) =>
            {
                var channels = await adapter.GetChannelsAsync(sessionToken, host, token);
                if (channels.All(channel => channel.ChannelNo != request.ChnNo))
                {
                    return new WriteOutcome(1, $"通道不存在: {request.ChnNo}");
                }

                var result = await adapter.SetChannelNameAsync(
                    sessionToken, host, request.ChnNo, name, token);
                if (!result.Success)
                {
                    var error = result.Error;
                    return new WriteOutcome(1, error?.Message ?? "设置通道名称失败", error?.VendorCode);
                }

                return new WriteOutcome(0, string.Empty);
            },
            cancellationToken);
    }

    // 设备校时：以网关当前 UTC 为基准，由适配器按设备本地时区换算后写入并回读校验；
    // 审计摘要必须包含网关时间、写入前设备时间与差值，以及写入目标与回读偏差。
    private static async Task<WriteOutcome> AdjustTimeAsync(
        JsonElement root,
        INvrAdapterFactory adapters,
        DeviceWriteSerializer writeSerializer,
        CancellationToken cancellationToken)
    {
        var request = root.Deserialize<DeviceRequest>(RequestJsonOptions);
        if (request is null)
        {
            return new WriteOutcome(1, "请求参数无效");
        }

        return await RunWriteSessionAsync(
            request.DevInfo,
            adapters,
            writeSerializer,
            async (adapter, sessionToken, host, token) =>
            {
                var gatewayUtcNow = DateTimeOffset.UtcNow;
                var result = await adapter.AdjustTimeAsync(sessionToken, host, gatewayUtcNow, token);
                var summary = BuildAdjustTimeSummary(gatewayUtcNow, result);
                if (result.Success)
                {
                    return new WriteOutcome(0, string.Empty, ActionSummary: summary);
                }

                var error = result.Error;
                return new WriteOutcome(
                    1,
                    error?.Message ?? "设备校时失败",
                    error?.VendorCode,
                    ActionSummary: summary);
            },
            cancellationToken);
    }

    private static string BuildAdjustTimeSummary(DateTimeOffset gatewayUtcNow, AdapterTimeAdjustResult result)
    {
        var builder = new StringBuilder();
        builder.Append("校时: 网关时间=")
            .Append(gatewayUtcNow.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

        if (result.DeviceTimeBefore is { } deviceBefore)
        {
            builder.Append(", 设备时间=")
                .Append(FormatAuditTime(deviceBefore))
                .Append(", 差值=")
                .Append(FormatSignedSeconds(result.Skew ?? (deviceBefore - gatewayUtcNow)));
        }

        if (result.WriteTarget is { } target)
        {
            builder.Append(", 写入目标=").Append(FormatAuditTime(target));
        }

        if (result.DeviceTimeAfter is { } deviceAfter)
        {
            builder.Append(", 回读时间=").Append(FormatAuditTime(deviceAfter));
            if (result.WriteTarget is { } targetTime)
            {
                builder.Append(", 回读偏差=")
                    .Append(FormatSignedSeconds(deviceAfter - targetTime));
            }
        }

        return builder.ToString();
    }

    private static string FormatAuditTime(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string FormatSignedSeconds(TimeSpan value)
    {
        var seconds = value.TotalSeconds;
        var sign = seconds >= 0 ? "+" : string.Empty;
        return $"{sign}{seconds.ToString("0.0", CultureInfo.InvariantCulture)}s";
    }

    // 配置通道录像计划：先完整校验请求字段，非法请求不访问设备；
    // 合法请求按整周替换写入目标通道并回读校验，审计记录包含通道、开关、全天日期与分段摘要。
    private static async Task<WriteOutcome> ConfigRecordScheduleAsync(
        JsonElement root,
        INvrAdapterFactory adapters,
        DeviceWriteSerializer writeSerializer,
        CancellationToken cancellationToken)
    {
        if (!TryBuildRecordPlan(root, out var devInfo, out var chnNo, out var plan, out var validationError))
        {
            return new WriteOutcome(1, validationError);
        }

        var summary = Truncate(
            $"录像计划: chnNo={chnNo}, {RecordScheduleRules.Describe(plan)}",
            500);

        return await RunWriteSessionAsync(
            devInfo,
            adapters,
            writeSerializer,
            async (adapter, sessionToken, host, token) =>
            {
                var channels = await adapter.GetChannelsAsync(sessionToken, host, token);
                if (channels.All(channel => channel.ChannelNo != chnNo))
                {
                    return new WriteOutcome(1, $"通道不存在: {chnNo}", ActionSummary: summary);
                }

                var result = await adapter.SetRecordScheduleAsync(sessionToken, host, chnNo, plan, token);
                if (!result.Success)
                {
                    var error = result.Error;
                    return new WriteOutcome(
                        1,
                        error?.Message ?? "配置通道录像计划失败",
                        error?.VendorCode,
                        ActionSummary: summary);
                }

                return new WriteOutcome(0, string.Empty, ActionSummary: summary);
            },
            cancellationToken);
    }

    private static bool TryBuildRecordPlan(
        JsonElement root,
        out DevInfo? devInfo,
        out int chnNo,
        out RecordSchedulePlan plan,
        out string error)
    {
        devInfo = null;
        chnNo = 0;
        plan = RecordScheduleRules.CreateEmpty();
        error = string.Empty;

        if (TryGetProperty(root, "devInfo", out var devInfoElement) &&
            devInfoElement.ValueKind == JsonValueKind.Object)
        {
            devInfo = devInfoElement.Deserialize<DevInfo>(RequestJsonOptions);
        }

        if (ReadInt(root, "chnNo") is not int channelNo || channelNo <= 0)
        {
            error = "chnNo 无效";
            return false;
        }

        chnNo = channelNo;

        if (ReadInt(root, "record") is not int recordFlag || (recordFlag != 0 && recordFlag != 1))
        {
            error = "record 必须为 0 或 1";
            return false;
        }

        var allDay = new bool[RecordScheduleRules.DaysPerWeek];
        if (TryGetProperty(root, "recordAllDayList", out var allDayList) &&
            allDayList.ValueKind != JsonValueKind.Null)
        {
            if (allDayList.ValueKind != JsonValueKind.Array)
            {
                error = "recordAllDayList 必须为数组";
                return false;
            }

            var index = 0;
            foreach (var item in allDayList.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = $"recordAllDayList 第 {index} 项必须为对象";
                    return false;
                }

                if (ReadInt(item, "dayOfWeek") is not int day || day < 0 || day > 6)
                {
                    error = $"recordAllDayList 第 {index} 项 dayOfWeek 必须为 0-6";
                    return false;
                }

                if (ReadInt(item, "recordAllDay") is not int allDayFlag ||
                    (allDayFlag != 0 && allDayFlag != 1))
                {
                    error = $"recordAllDayList 第 {index} 项 recordAllDay 必须为 0 或 1";
                    return false;
                }

                allDay[day] = allDayFlag == 1;
            }
        }

        var segmentsByDay = new List<RecordScheduleSegment>[RecordScheduleRules.DaysPerWeek];
        for (var day = 0; day < segmentsByDay.Length; day++)
        {
            segmentsByDay[day] = new List<RecordScheduleSegment>();
        }

        if (TryGetProperty(root, "recordSchedList", out var schedList) &&
            schedList.ValueKind != JsonValueKind.Null)
        {
            if (schedList.ValueKind != JsonValueKind.Array)
            {
                error = "recordSchedList 必须为数组";
                return false;
            }

            var index = 0;
            foreach (var item in schedList.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = $"recordSchedList 第 {index} 项必须为对象";
                    return false;
                }

                if (ReadInt(item, "dayOfWeek") is not int day || day < 0 || day > 6)
                {
                    error = $"recordSchedList 第 {index} 项 dayOfWeek 必须为 0-6";
                    return false;
                }

                var startText = ReadString(item, "startTime");
                if (!RecordScheduleRules.TryParseTimeOfDay(
                        startText,
                        allowEndOfDay: false,
                        out var startMinute))
                {
                    error = $"recordSchedList 第 {index} 项 startTime 必须为 HH:MM（00:00-23:59）";
                    return false;
                }

                var stopText = ReadString(item, "stopTime");
                if (!RecordScheduleRules.TryParseTimeOfDay(
                        stopText,
                        allowEndOfDay: true,
                        out var stopMinute))
                {
                    error = $"recordSchedList 第 {index} 项 stopTime 必须为 HH:MM（00:00-24:00）";
                    return false;
                }

                if (startMinute >= stopMinute)
                {
                    error = $"recordSchedList 第 {index} 项 startTime 必须早于 stopTime";
                    return false;
                }

                segmentsByDay[day].Add(new RecordScheduleSegment(startMinute, stopMinute));
            }
        }

        for (var day = 0; day < RecordScheduleRules.DaysPerWeek; day++)
        {
            var daySegments = segmentsByDay[day];
            if (daySegments.Count == 0)
            {
                continue;
            }

            daySegments.Sort(static (left, right) =>
            {
                var compare = left.StartMinute.CompareTo(right.StartMinute);
                return compare != 0 ? compare : left.EndMinute.CompareTo(right.EndMinute);
            });

            var maxEnd = -1;
            foreach (var segment in daySegments)
            {
                if (segment.StartMinute < maxEnd)
                {
                    error = $"recordSchedList 中 dayOfWeek={day} 的录像时间段重叠";
                    return false;
                }

                if (segment.EndMinute > maxEnd)
                {
                    maxEnd = segment.EndMinute;
                }
            }
        }

        var days = new RecordScheduleDay[RecordScheduleRules.DaysPerWeek];
        for (var day = 0; day < RecordScheduleRules.DaysPerWeek; day++)
        {
            // 同一天全天录像优先并忽略该日分段。
            days[day] = allDay[day]
                ? new RecordScheduleDay(true, Array.Empty<RecordScheduleSegment>())
                : new RecordScheduleDay(false, segmentsByDay[day].ToArray());
        }

        plan = new RecordSchedulePlan(recordFlag == 1, days);
        return true;
    }

    /// <summary>
    /// 写命令的临时设备会话：按设备串行、临时登录、执行写动作、注销；
    /// 不写入网关会话表，也不产生连接状态事件。
    /// </summary>
    private static async Task<WriteOutcome> RunWriteSessionAsync(
        DevInfo? devInfo,
        INvrAdapterFactory adapters,
        DeviceWriteSerializer writeSerializer,
        Func<INvrAdapter, string, string, CancellationToken, Task<WriteOutcome>> action,
        CancellationToken cancellationToken)
    {
        if (!TryResolveDevice(
                devInfo,
                out var brand,
                out var host,
                out var port,
                out var user,
                out var password,
                out var error))
        {
            return new WriteOutcome(1, error);
        }

        var adapter = adapters.Get(brand);
        using (await writeSerializer.AcquireAsync(
                   DeviceWriteSerializer.DeviceKey(host, port),
                   cancellationToken))
        {
            var loginRequest = new AdapterConnectionRequest(
                $"compat:{host}:{port}:{Guid.NewGuid():N}",
                brand,
                host,
                port,
                user,
                password);

            AdapterLoginResult login;
            try
            {
                login = await adapter.LoginAsync(loginRequest, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new WriteOutcome(1, $"登录设备失败: {exception.Message}");
            }

            var sessionToken = login.SessionToken;
            if (!login.Success || string.IsNullOrEmpty(sessionToken))
            {
                return new WriteOutcome(
                    1,
                    login.Error?.Message ?? "登录设备失败",
                    login.Error?.VendorCode);
            }

            try
            {
                return await action(adapter, sessionToken, host, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return new WriteOutcome(1, $"设备写操作失败: {exception.Message}");
            }
            finally
            {
                try
                {
                    await adapter.LogoutAsync(sessionToken, CancellationToken.None);
                }
                catch
                {
                    // 临时会话注销失败不影响写操作结果。
                }
            }
        }
    }

    private static IResult BadWriteRequest(
        HttpContext context,
        string cmdType,
        WriteAuditBuffer auditBuffer,
        long elapsedMs,
        string errorMsg)
    {
        auditBuffer.Append(
            context.TraceIdentifier,
            ClientAddress(context),
            cmdType,
            0,
            string.Empty,
            0,
            null,
            DeviceWriteAuthenticator.AnonymousActor,
            string.Empty,
            400,
            errorMsg,
            null,
            StatusCodes.Status400BadRequest,
            elapsedMs);
        return BadRequest(errorMsg);
    }

    private static WriteAuditEnvelope ReadWriteEnvelope(JsonElement root)
    {
        var devType = 0;
        var devIp = string.Empty;
        var devPort = 0;
        if (TryGetProperty(root, "devInfo", out var devInfo) && devInfo.ValueKind == JsonValueKind.Object)
        {
            devType = ReadInt(devInfo, "devType") ?? 0;
            devIp = Truncate(ReadString(devInfo, "devIp") ?? string.Empty, 255);
            devPort = ReadInt(devInfo, "devPort") ?? 0;
        }

        return new WriteAuditEnvelope(
            devType,
            devIp,
            devPort,
            ReadInt(root, "chnNo"),
            ReadString(root, "chnName"),
            ReadInt(root, "record"),
            ReadArrayLength(root, "recordAllDayList"),
            ReadArrayLength(root, "recordSchedList"));
    }

    private static string BuildActionSummary(string cmdType, WriteAuditEnvelope envelope, JsonElement root)
    {
        return cmdType switch
        {
            "SetChannelNameRequest" =>
                $"设置通道名称: chnNo={FormatNullable(envelope.ChannelNo)}, chnName=\"{Truncate((envelope.ChnName ?? string.Empty).Trim(), 200)}\"",
            "AdjustTimeRequest" => "校时: 以网关当前 UTC 时间为基准",
            "ConfigRecordSched" => BuildRecordSchedSummary(root, envelope),
            _ => cmdType
        };
    }

    private static string BuildRecordSchedSummary(JsonElement root, WriteAuditEnvelope envelope)
    {
        var builder = new StringBuilder();
        builder.Append("录像计划: chnNo=").Append(FormatNullable(envelope.ChannelNo))
            .Append(", record=").Append(FormatNullable(envelope.RecordFlag))
            .Append(", 全天=[");
        var first = true;
        if (TryGetProperty(root, "recordAllDayList", out var allDayList) &&
            allDayList.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in allDayList.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    ReadInt(item, "recordAllDay") == 1 &&
                    ReadInt(item, "dayOfWeek") is int day)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    builder.Append(day);
                    first = false;
                }
            }
        }

        builder.Append("], 分段=[");
        first = true;
        if (TryGetProperty(root, "recordSchedList", out var schedList) &&
            schedList.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in schedList.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!first)
                {
                    builder.Append(';');
                }

                var day = ReadInt(item, "dayOfWeek");
                var start = ReadString(item, "startTime");
                var stop = ReadString(item, "stopTime");
                builder.Append(FormatNullable(day)).Append(':')
                    .Append(start ?? "-").Append('-').Append(stop ?? "-");
                first = false;
            }
        }

        builder.Append(']');
        return Truncate(builder.ToString(), 500);
    }

    private static string ClientAddress(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.ToString();
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        if (TryGetProperty(element, name, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number))
        {
            return number;
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        if (TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static int ReadArrayLength(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.GetArrayLength()
            : 0;

    private static string FormatNullable(int? value) => value?.ToString() ?? "-";

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "...";

    private static async Task<IResult> GetChannelListAsync(
        JsonElement root,
        INvrAdapterFactory adapters,
        CancellationToken cancellationToken)
    {
        var request = root.Deserialize<DeviceRequest>(RequestJsonOptions);
        return await WithDeviceSessionAsync(
            request?.DevInfo,
            adapters,
            cancellationToken,
            async (adapter, sessionToken, host, token) =>
            {
                var channels = await adapter.GetChannelsAsync(sessionToken, host, token);
                return Results.Json(new
                {
                    chnList = channels.Select(channel => new
                    {
                        chnNo = channel.ChannelNo,
                        streamId = string.Empty,
                        chnName = channel.Name ?? string.Empty
                    }).ToArray(),
                    alarmInList = Array.Empty<object>(),
                    alarmOutList = Array.Empty<object>(),
                    errorId = 0,
                    errorMsg = string.Empty
                });
            });
    }

    private static async Task<IResult> GetChannelNameAsync(
        JsonElement root,
        INvrAdapterFactory adapters,
        CancellationToken cancellationToken)
    {
        var request = root.Deserialize<ChannelNameRequest>(RequestJsonOptions);
        var chnNo = request?.ChnNo ?? 0;
        return await WithDeviceSessionAsync(
            request?.DevInfo,
            adapters,
            cancellationToken,
            async (adapter, sessionToken, host, token) =>
            {
                var channels = await adapter.GetChannelsAsync(sessionToken, host, token);
                var channel = channels.FirstOrDefault(item => item.ChannelNo == chnNo);
                if (channel is null)
                {
                    return Error(1, $"通道不存在: {chnNo}");
                }

                return Results.Json(new
                {
                    chnName = channel.Name ?? string.Empty,
                    errorId = 0,
                    errorMsg = string.Empty
                });
            });
    }

    private static async Task<IResult> QueryChannelStatusAsync(
        JsonElement root,
        INvrAdapterFactory adapters,
        CancellationToken cancellationToken)
    {
        var request = root.Deserialize<ChannelStatusRequest>(RequestJsonOptions);
        var requestedChannels = request?.ChnList;
        if (requestedChannels is { Count: > MaxChannelsPerQuery })
        {
            return Error(1, $"一次查询最多 {MaxChannelsPerQuery} 个通道");
        }

        return await WithDeviceSessionAsync(
            request?.DevInfo,
            adapters,
            cancellationToken,
            async (adapter, sessionToken, host, token) =>
            {
                var channels = await adapter.GetChannelsAsync(sessionToken, host, token);
                var targets = requestedChannels is { Count: > 0 }
                    ? requestedChannels
                    : channels.Select(channel => new ChannelRef { ChnNo = channel.ChannelNo }).ToList();

                var statuses = new List<ChannelStatusResponse>(targets.Count);
                foreach (var target in targets)
                {
                    var channel = channels.FirstOrDefault(item => item.ChannelNo == target.ChnNo);
                    if (channel is null)
                    {
                        statuses.Add(new ChannelStatusResponse(
                            target.ChnNo,
                            target.StreamId ?? string.Empty,
                            "OFF",
                            1,
                            "通道不存在"));
                        continue;
                    }

                    var online = channel.Online ?? (channel.SignalStatus == SignalStatus.Normal);
                    statuses.Add(new ChannelStatusResponse(
                        channel.ChannelNo,
                        target.StreamId ?? string.Empty,
                        online ? "ON" : "OFF",
                        0,
                        string.Empty));
                }

                return Results.Json(new
                {
                    errorId = 0,
                    errorMsg = string.Empty,
                    chnStsList = statuses
                });
            });
    }

    private static async Task<IResult> CheckOnlineStatusAsync(
        JsonElement root,
        INvrAdapterFactory adapters,
        CancellationToken cancellationToken)
    {
        var request = root.Deserialize<DeviceRequest>(RequestJsonOptions);
        if (!TryResolveDevice(
                request?.DevInfo,
                out var brand,
                out var host,
                out var port,
                out var user,
                out var password,
                out var error))
        {
            return Offline(error);
        }

        var adapter = adapters.Get(brand);
        var loginRequest = new AdapterConnectionRequest(
            $"compat:{host}:{port}:{Guid.NewGuid():N}",
            brand,
            host,
            port,
            user,
            password);

        AdapterLoginResult login;
        try
        {
            login = await adapter.LoginAsync(loginRequest, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Offline($"登录设备失败: {exception.Message}");
        }

        var sessionToken = login.SessionToken;
        if (!login.Success || string.IsNullOrEmpty(sessionToken))
        {
            return Offline(login.Error?.Message ?? "登录设备失败");
        }

        try
        {
            var probe = await adapter.ProbeAsync(sessionToken, host, cancellationToken);
            return probe.Online
                ? Results.Json(new { onlineStatus = "ON", errorMsg = string.Empty })
                : Offline(probe.Error?.Message ?? "设备离线");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Offline($"探测设备失败: {exception.Message}");
        }
        finally
        {
            try
            {
                await adapter.LogoutAsync(sessionToken, CancellationToken.None);
            }
            catch
            {
                // 探测目的已达到，注销失败不影响在线结论。
            }
        }
    }

    private static IResult DvrTypeIsPlatform(JsonElement root)
    {
        var request = root.Deserialize<DvrTypeRequest>(RequestJsonOptions);
        var devType = request?.DevType ?? 0;
        return Results.Json(new
        {
            isPlatform = PlatformDeviceTypes.Contains(devType) ? 1 : 0
        });
    }

    private static async Task<IResult> WithDeviceSessionAsync(
        DevInfo? devInfo,
        INvrAdapterFactory adapters,
        CancellationToken cancellationToken,
        Func<INvrAdapter, string, string, CancellationToken, Task<IResult>> action)
    {
        if (!TryResolveDevice(
                devInfo,
                out var brand,
                out var host,
                out var port,
                out var user,
                out var password,
                out var error))
        {
            return Error(1, error);
        }

        var adapter = adapters.Get(brand);
        var loginRequest = new AdapterConnectionRequest(
            $"compat:{host}:{port}:{Guid.NewGuid():N}",
            brand,
            host,
            port,
            user,
            password);

        AdapterLoginResult login;
        try
        {
            login = await adapter.LoginAsync(loginRequest, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Error(1, $"登录设备失败: {exception.Message}");
        }

        var sessionToken = login.SessionToken;
        if (!login.Success || string.IsNullOrEmpty(sessionToken))
        {
            return Error(1, login.Error?.Message ?? "登录设备失败");
        }

        try
        {
            return await action(adapter, sessionToken, host, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Error(1, $"查询设备失败: {exception.Message}");
        }
        finally
        {
            try
            {
                await adapter.LogoutAsync(sessionToken, CancellationToken.None);
            }
            catch
            {
                // 临时会话注销失败不影响本次响应。
            }
        }
    }

    private static bool TryResolveDevice(
        DevInfo? devInfo,
        out NvrBrand brand,
        out string host,
        out int port,
        out string user,
        out string password,
        out string error)
    {
        brand = default;
        host = string.Empty;
        port = 0;
        user = string.Empty;
        password = string.Empty;
        error = string.Empty;

        if (devInfo is null)
        {
            error = "缺少 devInfo";
            return false;
        }

        if (!SupportedDeviceTypes.TryGetValue(devInfo.DevType, out brand))
        {
            error = PlatformDeviceTypes.Contains(devInfo.DevType)
                ? $"暂不支持平台类设备类型: {devInfo.DevType}"
                : $"不支持的设备类型: {devInfo.DevType}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(devInfo.DevIp))
        {
            error = "devIp 不能为空";
            return false;
        }

        if (devInfo.DevPort is <= 0 or > 65535)
        {
            error = "devPort 超出范围";
            return false;
        }

        if (string.IsNullOrWhiteSpace(devInfo.DevUser))
        {
            error = "devUser 不能为空";
            return false;
        }

        host = devInfo.DevIp.Trim();
        port = devInfo.DevPort;
        user = devInfo.DevUser;
        password = devInfo.DevPwd ?? string.Empty;
        return true;
    }

    private static IResult Error(int errorId, string errorMsg)
        => Results.Json(new { errorId, errorMsg });

    private static IResult BadRequest(string errorMsg)
        => Results.Json(
            new { errorId = 400, errorMsg },
            statusCode: StatusCodes.Status400BadRequest);

    private static IResult Offline(string errorMsg)
        => Results.Json(new { onlineStatus = "OFF", errorMsg });

    private sealed class DeviceRequest
    {
        public DevInfo? DevInfo { get; set; }
    }

    private sealed class ChannelNameRequest
    {
        public DevInfo? DevInfo { get; set; }
        public int ChnNo { get; set; }
        public string? StreamId { get; set; }
        public string? ChnName { get; set; }
    }

    private sealed class ChannelStatusRequest
    {
        public DevInfo? DevInfo { get; set; }
        public List<ChannelRef>? ChnList { get; set; }
    }

    private sealed class ChannelRef
    {
        public int ChnNo { get; set; }
        public string? StreamId { get; set; }
    }

    private sealed class DvrTypeRequest
    {
        public int DevType { get; set; }
    }

    private sealed class DevInfo
    {
        public int DevType { get; set; }
        public string? DevIp { get; set; }
        public int DevPort { get; set; }
        public string? DevUser { get; set; }
        public string? DevPwd { get; set; }
    }

    private sealed record ChannelStatusResponse(
        int ChnNo,
        string StreamId,
        string OnlineStatus,
        int ErrorId,
        string ErrorMsg);

    private sealed record WriteOutcome(
        int ErrorId,
        string ErrorMsg,
        string? VendorCode = null,
        int HttpStatus = StatusCodes.Status200OK,
        string? ActionSummary = null);

    private sealed record WriteAuditEnvelope(
        int DevType,
        string DevIp,
        int DevPort,
        int? ChannelNo,
        string? ChnName,
        int? RecordFlag,
        int RecordAllDayCount,
        int RecordSchedCount);
}
