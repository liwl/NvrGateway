using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NvrGateway.Core;

/// <summary>并发投递 Webhook，并对超时、限流和服务端错误执行有界重试。</summary>
public sealed class WebhookDispatcher : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly WebhookQueue _queue;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GatewayOptions _options;
    private readonly ILogger<WebhookDispatcher> _logger;

    public WebhookDispatcher(
        WebhookQueue queue,
        IHttpClientFactory httpClientFactory,
        GatewayOptions options,
        ILogger<WebhookDispatcher> logger)
    {
        _queue = queue;
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = Enumerable.Range(0, Math.Max(1, _options.WebhookConcurrency))
            .Select(_ => RunWorkerAsync(stoppingToken));
        return Task.WhenAll(workers);
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        await foreach (var delivery in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            await DeliverAsync(delivery, stoppingToken);
        }
    }

    private async Task DeliverAsync(WebhookDelivery delivery, CancellationToken stoppingToken)
    {
        var body = JsonSerializer.Serialize(delivery.Event, JsonOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, delivery.Target)
        {
            Content = JsonContent.Create(delivery.Event, options: JsonOptions)
        };

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        request.Headers.TryAddWithoutValidation("X-Nvr-Event-Id", delivery.Event.EventId);
        request.Headers.TryAddWithoutValidation("X-Nvr-Instance-Id", delivery.Event.InstanceId.ToString());
        request.Headers.TryAddWithoutValidation("X-Nvr-Timestamp", timestamp);

        if (!string.IsNullOrEmpty(delivery.Secret))
        {
            request.Headers.TryAddWithoutValidation(
                "X-Nvr-Signature",
                $"sha256={CreateSignature(delivery.Secret, timestamp, body)}");
        }

        var retry = false;
        try
        {
            var client = _httpClientFactory.CreateClient("NvrWebhook");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.WebhookTimeoutSeconds)));
            using var response = await client.SendAsync(request, timeout.Token);

            retry = response.StatusCode == HttpStatusCode.RequestTimeout ||
                    response.StatusCode == HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500;

            if (!response.IsSuccessStatusCode && !retry)
            {
                _logger.LogWarning(
                    "Webhook event {EventId} was rejected with HTTP {StatusCode}",
                    delivery.Event.EventId,
                    (int)response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            retry = true;
        }
        catch (HttpRequestException exception)
        {
            retry = true;
            _logger.LogDebug(exception, "Webhook event {EventId} delivery failed", delivery.Event.EventId);
        }

        if (!retry)
        {
            return;
        }

        if (delivery.Attempt >= Math.Max(1, _options.WebhookMaxAttempts))
        {
            _logger.LogWarning(
                "Webhook event {EventId} was dropped after {Attempts} attempts",
                delivery.Event.EventId,
                delivery.Attempt);
            return;
        }

        var delaySeconds = delivery.Attempt switch
        {
            1 => 1,
            2 => 5,
            3 => 15,
            4 => 30,
            _ => 60
        };

        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
        _queue.TryEnqueue(delivery with { Attempt = delivery.Attempt + 1 });
    }

    private static string CreateSignature(string secret, string timestamp, string body)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var bytes = Encoding.UTF8.GetBytes($"{timestamp}.{body}");
        return Convert.ToHexString(hmac.ComputeHash(bytes)).ToLowerInvariant();
    }
}
