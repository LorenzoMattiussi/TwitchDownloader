using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TwitchDownloaderCore.Interfaces;
using TwitchDownloaderCore.Tools;
using TwitchDownloaderCore.TwitchObjects;
using TwitchDownloaderCore.TwitchObjects.Api;

namespace TwitchDownloaderCore
{
    public static partial class TwitchHelper
    {
        private const string HELIX_VIDEOS_URL = "https://api.twitch.tv/helix/videos";
        private const string TWITCH_TOKEN_URL = "https://id.twitch.tv/oauth2/token";
        private const int APP_ACCESS_TOKEN_EXPIRY_MARGIN_SECONDS = 300;

        private static readonly TimeSpan HelixRequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly Lock AppAccessTokenLock = new();
        private static readonly Dictionary<string, (string Token, DateTimeOffset ExpiresAt)> AppAccessTokenCache = new();

        /// <summary>
        /// Fetches the segments Twitch's Audio Recognition muted in a VOD using the Helix Get Videos endpoint.
        /// </summary>
        /// <remarks>
        /// The endpoint only reports muted segments to user access tokens, so a user token from the
        /// credentials is used first, refreshed through <see cref="TwitchApiCredentials.RefreshToken"/>
        /// when Twitch rejects it. When no user token is usable, a cached client-credentials app access
        /// token is used instead. The keys are only ever used for this lookup; downloading the comments
        /// keeps using the public chat endpoints. Muted segments are optional metadata, so this never
        /// throws for missing credentials, a rejected token, or a network failure; it returns
        /// <see langword="null"/> instead and the chat file records no muted segments.
        /// </remarks>
        /// <returns>The muted segments, or <see langword="null"/> when there are none or they could not be fetched.</returns>
        public static Task<List<MutedSegment>> GetVideoMutedSegmentsAsync(long videoId, ITaskLogger logger = null, CancellationToken cancellationToken = default)
        {
            var credentials = TwitchApiCredentials.Resolve();
            if (credentials is null)
            {
                logger?.LogVerbose($"No {TwitchApiCredentials.CLIENT_ID_KEY} with either {TwitchApiCredentials.ACCESS_TOKEN_KEY} or {TwitchApiCredentials.CLIENT_SECRET_KEY} found in the environment or a .env file, skipping muted segments.");
                return Task.FromResult<List<MutedSegment>>(null);
            }

            return GetVideoMutedSegmentsAsync(videoId, httpClient, credentials, logger, cancellationToken);
        }

        /// <summary>Fetches muted segments with explicit credentials and client, so tests can intercept the requests.</summary>
        internal static async Task<List<MutedSegment>> GetVideoMutedSegmentsAsync(long videoId, HttpClient client, TwitchApiCredentials credentials, ITaskLogger logger, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentNullException.ThrowIfNull(credentials);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(HelixRequestTimeout);

            try
            {
                var userTokenRejected = false;
                var userTokenStatusCode = 0;

                if (credentials.HasUserToken)
                {
                    var (mutedSegments, needsRefresh, statusCode) = await FetchMutedSegmentsAsync(videoId, client, credentials.ClientId, credentials.AccessToken, logger, timeoutSource.Token).ConfigureAwait(false);
                    if (!needsRefresh)
                    {
                        return mutedSegments;
                    }

                    userTokenRejected = true;
                    userTokenStatusCode = statusCode;

                    if (credentials.CanRefresh)
                    {
                        var refreshedCredentials = await RefreshUserTokenAsync(client, credentials, logger, timeoutSource.Token).ConfigureAwait(false);
                        if (refreshedCredentials is not null)
                        {
                            (mutedSegments, needsRefresh, _) = await FetchMutedSegmentsAsync(videoId, client, refreshedCredentials.ClientId, refreshedCredentials.AccessToken, logger, timeoutSource.Token).ConfigureAwait(false);
                            if (!needsRefresh)
                            {
                                return mutedSegments;
                            }
                        }
                    }
                }

                if (credentials.CanUseAppToken)
                {
                    var appAccessToken = await GetAppAccessTokenAsync(client, credentials, logger, timeoutSource.Token).ConfigureAwait(false);
                    if (appAccessToken is not null)
                    {
                        var (mutedSegments, _, statusCode) = await FetchMutedSegmentsAsync(videoId, client, credentials.ClientId, appAccessToken, logger, timeoutSource.Token).ConfigureAwait(false);
                        if (mutedSegments is { Count: > 0 })
                        {
                            return mutedSegments;
                        }

                        if (userTokenRejected)
                        {
                            logger?.LogInfo($"Muted segments are only reported to a user access token; Twitch rejected {TwitchApiCredentials.ACCESS_TOKEN_KEY} (HTTP {userTokenStatusCode}) and it could not be refreshed, so the chat file will have muted_segments: null. Update the token in {DescribeCredentialSource(credentials)}.");
                        }

                        return null;
                    }
                }

                if (userTokenRejected)
                {
                    logger?.LogInfo($"Twitch rejected {TwitchApiCredentials.ACCESS_TOKEN_KEY} (HTTP {userTokenStatusCode}) and no usable credentials remain, so the chat file will have muted_segments: null. Update the token in {DescribeCredentialSource(credentials)}.");
                }

                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogVerbose("Muted segments request timed out.");
                return null;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or NotSupportedException)
            {
                logger?.LogVerbose($"Unable to fetch muted segments: {e.Message}");
                return null;
            }
        }

        private static async Task<(List<MutedSegment> Segments, bool NeedsRefresh, int StatusCode)> FetchMutedSegmentsAsync(long videoId, HttpClient client, string clientId, string accessToken, ITaskLogger logger, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{HELIX_VIDEOS_URL}?id={videoId}");
            request.Headers.Add("Client-Id", clientId);
            request.Headers.Add("Authorization", $"Bearer {accessToken}");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // The caller can try a refreshed user token or an app access token instead
                return (null, true, (int)response.StatusCode);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                logger?.LogInfo("Twitch rate limited the muted segments request; the chat file will have muted_segments: null.");
                return (null, false, (int)response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                logger?.LogVerbose($"Muted segments request failed with HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
                return (null, false, (int)response.StatusCode);
            }

            var videosResponse = await response.Content.ReadFromJsonAsync<HelixVideosResponse>(JsonSerializerOptions, cancellationToken).ConfigureAwait(false);
            var mutedSegments = videosResponse?.Data?.FirstOrDefault()?.MutedSegments;

            if (mutedSegments is { Count: > 0 })
            {
                logger?.LogInfo($"Found {mutedSegments.Count:N0} muted segment(s) in the VOD.");
            }
            else
            {
                logger?.LogVerbose("Twitch reports no muted segments for this video.");
            }

            return (mutedSegments, false, (int)response.StatusCode);
        }

        /// <summary>
        /// Returns a cached client-credentials app access token, requesting a new one when the cached
        /// token is within five minutes of expiring. Reusing the token avoids a token request per download.
        /// </summary>
        private static async Task<string> GetAppAccessTokenAsync(HttpClient client, TwitchApiCredentials credentials, ITaskLogger logger, CancellationToken cancellationToken)
        {
            lock (AppAccessTokenLock)
            {
                if (AppAccessTokenCache.TryGetValue(credentials.ClientId, out var cachedToken)
                    && DateTimeOffset.UtcNow < cachedToken.ExpiresAt.AddSeconds(-APP_ACCESS_TOKEN_EXPIRY_MARGIN_SECONDS))
                {
                    return cachedToken.Token;
                }
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = credentials.ClientId,
                ["client_secret"] = credentials.ClientSecret,
                ["grant_type"] = "client_credentials"
            });

            using var response = await client.PostAsync(TWITCH_TOKEN_URL, content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogVerbose($"Unable to get an app access token: HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
                return null;
            }

            var tokenResponse = await response.Content.ReadFromJsonAsync<HelixTokenResponse>(JsonSerializerOptions, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(tokenResponse?.AccessToken))
            {
                logger?.LogVerbose("The app access token response contained no access token.");
                return null;
            }

            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(tokenResponse.ExpiresIn, APP_ACCESS_TOKEN_EXPIRY_MARGIN_SECONDS));
            lock (AppAccessTokenLock)
            {
                AppAccessTokenCache[credentials.ClientId] = (tokenResponse.AccessToken, expiresAt);
            }

            return tokenResponse.AccessToken;
        }

        private static async Task<TwitchApiCredentials> RefreshUserTokenAsync(HttpClient client, TwitchApiCredentials credentials, ITaskLogger logger, CancellationToken cancellationToken)
        {
            try
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = credentials.ClientId,
                    ["client_secret"] = credentials.ClientSecret,
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = credentials.RefreshToken
                });

                using var response = await client.PostAsync(TWITCH_TOKEN_URL, content, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    logger?.LogVerbose($"Refreshing the user access token failed with HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
                    return null;
                }

                var tokenResponse = await response.Content.ReadFromJsonAsync<HelixTokenResponse>(JsonSerializerOptions, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(tokenResponse?.AccessToken))
                {
                    logger?.LogVerbose("The token refresh response contained no access token.");
                    return null;
                }

                var refreshedCredentials = credentials.WithRefreshedTokens(tokenResponse.AccessToken, tokenResponse.RefreshToken);

                // Twitch rotates refresh tokens, so the replacement has to be stored or the next run cannot refresh
                if (!refreshedCredentials.TryPersistRefreshedTokens(out var persistError))
                {
                    logger?.LogVerbose(persistError is null
                        ? "The refreshed tokens were not written back because they did not come from a .env file."
                        : $"The refreshed tokens could not be written back: {persistError}");
                }
                else
                {
                    logger?.LogVerbose($"Refreshed the user access token and saved it to {refreshedCredentials.EnvFilePath}.");
                }

                return refreshedCredentials;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or NotSupportedException)
            {
                logger?.LogVerbose($"Unable to refresh the user access token: {e.Message}");
                return null;
            }
        }

        /// <summary>Drops the cached app access tokens. Used by tests to keep them independent.</summary>
        internal static void ClearAppAccessTokenCache()
        {
            lock (AppAccessTokenLock)
            {
                AppAccessTokenCache.Clear();
            }
        }

        private static string DescribeCredentialSource(TwitchApiCredentials credentials)
        {
            return credentials.EnvFilePath ?? "the environment";
        }
    }
}
