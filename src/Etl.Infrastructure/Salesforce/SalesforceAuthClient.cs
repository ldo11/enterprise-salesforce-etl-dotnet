using System.Net.Http.Json;
using System.Text.Json.Serialization;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Migration.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure.Salesforce;

public sealed record SalesforceAccessToken(
    string AccessToken,
    string InstanceUrl,
    DateTime ExpiresAtUtc);

public interface ISalesforceAuthClient
{
    Task<SalesforceAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default);

    void InvalidateCachedToken();
}

/// <summary>
/// Authenticates against Salesforce using the OAuth 2.0 Client Credentials Flow
/// (<c>POST /services/oauth2/token</c>) with thread-safe in-memory token caching,
/// reactive 401 cache invalidation, and hard production-Salesforce host blocking.
/// Never logs ClientSecret or raw bearer tokens.
/// </summary>
public sealed class SalesforceAuthClient : ISalesforceAuthClient, IDisposable
{
    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromMinutes(45);

    private readonly HttpClient _httpClient;
    private readonly SalesforceOptions _options;
    private readonly ILogger<SalesforceAuthClient> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private SalesforceAccessToken? _cachedToken;

    public SalesforceAuthClient(
        HttpClient httpClient,
        IOptions<SalesforceOptions> options,
        ILogger<SalesforceAuthClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public void InvalidateCachedToken() =>
        Interlocked.Exchange(ref _cachedToken, null);

    public async Task<SalesforceAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        SalesforceAccessToken? current = Volatile.Read(ref _cachedToken);
        if (current is not null && current.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(2))
        {
            return current;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedToken is not null && _cachedToken.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(2))
            {
                return _cachedToken;
            }

            Uri validatedDomain = SalesforceHostGuard.ValidateLiveSalesforceUrl(
                _options.DomainUrl,
                _options.ConfirmSandbox,
                "Salesforce:DomainUrl");

            if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                throw new InvalidOperationException(
                    "Salesforce:ClientId and Salesforce:ClientSecret are required when Salesforce:UseMock is false. " +
                    "Configure them via 'dotnet user-secrets' or environment variables.");
            }

            string tokenEndpoint = $"{validatedDomain.GetLeftPart(UriPartial.Authority)}/services/oauth2/token";

            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = _options.ClientId,
                    ["client_secret"] = _options.ClientSecret
                })
            };

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Salesforce OAuth 2.0 token request failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                    inner: null,
                    statusCode: response.StatusCode);
            }

            OAuthTokenResponse? payload = await response.Content
                .ReadFromJsonAsync<OAuthTokenResponse>(cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (payload is null ||
                string.IsNullOrWhiteSpace(payload.AccessToken) ||
                string.IsNullOrWhiteSpace(payload.InstanceUrl))
            {
                throw new InvalidOperationException("Salesforce OAuth 2.0 response did not contain access_token and instance_url.");
            }

            Uri validatedInstance = SalesforceHostGuard.ValidateLiveSalesforceUrl(
                payload.InstanceUrl,
                _options.ConfirmSandbox,
                "OAuth instance_url");

            string safeInstanceUrl = validatedInstance.GetLeftPart(UriPartial.Authority);
            _cachedToken = new SalesforceAccessToken(
                AccessToken: payload.AccessToken,
                InstanceUrl: safeInstanceUrl,
                ExpiresAtUtc: DateTime.UtcNow.Add(DefaultTokenLifetime));

            _logger.LogInformation(
                "Acquired Salesforce OAuth 2.0 access token for non-production InstanceUrl={InstanceUrl}.",
                StrictIdentifierValidator.SanitizeSingleLine(safeInstanceUrl, 128));

            return _cachedToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public void Dispose() => _tokenLock.Dispose();

    private sealed class OAuthTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("instance_url")]
        public string? InstanceUrl { get; init; }
    }
}
