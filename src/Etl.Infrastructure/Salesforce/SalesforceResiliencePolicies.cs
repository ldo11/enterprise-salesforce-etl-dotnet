using System.Net;
using GuidewireSalesforceEtl.Core.Configuration;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Extensions.Http;

namespace GuidewireSalesforceEtl.Infrastructure.Salesforce;

public static class SalesforceResiliencePolicies
{
    /// <summary>
    /// Creates an exponential backoff + decorrelated jitter retry policy handling
    /// HTTP 429 (Too Many Requests), HTTP 5xx, HTTP 408, and transient network failures.
    /// </summary>
    public static IAsyncPolicy<HttpResponseMessage> CreateRetryPolicy(
        SalesforceOptions options,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        int retryCount = Math.Max(0, options.HttpRetryCount);
        double baseDelayMs = Math.Max(10, options.HttpBaseDelayMilliseconds);

        return HttpPolicyExtensions
            .HandleTransientHttpError()
            .OrResult(response => response.StatusCode == HttpStatusCode.TooManyRequests)
            .WaitAndRetryAsync(
                retryCount: retryCount,
                sleepDurationProvider: (retryAttempt, outcome, _) =>
                {
                    TimeSpan? retryAfter = outcome.Result?.Headers.RetryAfter?.Delta;
                    if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
                    {
                        return retryAfter.Value;
                    }

                    double exponentialMs = baseDelayMs * Math.Pow(2, retryAttempt - 1);
                    double jitterMs = Random.Shared.NextDouble() * (baseDelayMs * 0.5);
                    return TimeSpan.FromMilliseconds(Math.Min(exponentialMs + jitterMs, 30_000));
                },
                onRetryAsync: (outcome, delay, retryAttempt, _) =>
                {
                    int? statusCode = (int?)outcome.Result?.StatusCode;
                    logger?.LogWarning(
                        "Transient Salesforce HTTP fault (StatusCode={StatusCode}, Error={ErrorType}). Retrying attempt {Attempt}/{MaxRetries} after {DelayMs:F0} ms.",
                        statusCode,
                        outcome.Exception?.GetType().Name ?? "HttpStatus",
                        retryAttempt,
                        retryCount,
                        delay.TotalMilliseconds);

                    return Task.CompletedTask;
                });
    }
}
