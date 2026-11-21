using System.Net;
using System.Text;
using TwitchDownloaderCore.Tools;

namespace TwitchDownloaderCore.Tests.ChatTests
{
    public class MutedSegmentsRefreshTests : IDisposable
    {
        private const string MUTED_SEGMENTS_RESPONSE = """
            {
              "data": [
                { "id": "2932168797", "muted_segments": [ { "offset": 2702, "duration": 180 } ] }
              ]
            }
            """;

        private readonly string _tempDirectory = Path.Combine(AppContext.BaseDirectory, "MutedSegmentsRefreshTests", Guid.NewGuid().ToString("N"));

        private FileInfo WriteEnvFile(string contents)
        {
            Directory.CreateDirectory(_tempDirectory);
            var path = Path.Combine(_tempDirectory, ".env");
            File.WriteAllText(path, contents);
            return new FileInfo(path);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }

        private sealed class RefreshStubHandler(string refreshedAccessToken) : HttpMessageHandler
        {
            public int VideoRequestCount { get; private set; }
            public string RefreshRequestBody { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.Host == "id.twitch.tv")
                {
                    RefreshRequestBody = request.Content is null
                        ? null
                        : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                    return Json("""{ "access_token": "refreshed-token", "refresh_token": "refreshed-refresh", "expires_in": 3600 }""");
                }

                VideoRequestCount++;
                var authorization = request.Headers.Authorization?.Parameter;
                if (authorization != refreshedAccessToken)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("""{ "error": "Unauthorized", "status": 401 }""", Encoding.UTF8, "application/json")
                    };
                }

                return Json(MUTED_SEGMENTS_RESPONSE);
            }

            private static HttpResponseMessage Json(string body)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
        }

        [Fact]
        public async Task RefreshesRejectedTokenAndPersistsItToTheEnvFile()
        {
            var envFile = WriteEnvFile(
                "# Twitch API keys\r\n" +
                "TWITCH_CLIENT_ID=client-id\r\n" +
                "TWITCH_OAUTH_TOKEN=stale-token\r\n" +
                "TWITCH_REFRESH_TOKEN=stale-refresh\r\n" +
                "TWITCH_CLIENT_SECRET=client-secret\r\n");
            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);
            Assert.NotNull(credentials);
            Assert.True(credentials.CanRefresh);

            var handler = new RefreshStubHandler("refreshed-token");
            using var client = new HttpClient(handler);

            var segments = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, credentials, null, CancellationToken.None);

            Assert.NotNull(segments);
            Assert.Single(segments);
            Assert.Equal(2702, segments[0].offset);
            Assert.Equal(180, segments[0].duration);
            Assert.Equal(2, handler.VideoRequestCount);
            Assert.Contains("grant_type=refresh_token", handler.RefreshRequestBody);
            Assert.Contains("refresh_token=stale-refresh", handler.RefreshRequestBody);
            Assert.Contains("client_secret=client-secret", handler.RefreshRequestBody);

            var persisted = TwitchApiCredentials.ParseEnvFile(File.ReadAllText(envFile.FullName));
            Assert.Equal("client-id", persisted[TwitchApiCredentials.CLIENT_ID_KEY]);
            Assert.Equal("refreshed-token", persisted[TwitchApiCredentials.ACCESS_TOKEN_KEY]);
            Assert.Equal("refreshed-refresh", persisted[TwitchApiCredentials.REFRESH_TOKEN_KEY]);
            Assert.Equal("client-secret", persisted[TwitchApiCredentials.CLIENT_SECRET_KEY]);
            Assert.StartsWith("# Twitch API keys", File.ReadAllText(envFile.FullName));
        }

        [Fact]
        public async Task DoesNotRefreshWithoutTheClientSecret()
        {
            var envFile = WriteEnvFile(
                "TWITCH_CLIENT_ID=client-id\nTWITCH_OAUTH_TOKEN=stale-token\nTWITCH_REFRESH_TOKEN=stale-refresh\n");
            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);
            Assert.NotNull(credentials);
            Assert.False(credentials.CanRefresh);

            var handler = new RefreshStubHandler("refreshed-token");
            using var client = new HttpClient(handler);

            var segments = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, credentials, null, CancellationToken.None);

            Assert.Null(segments);
            Assert.Equal(1, handler.VideoRequestCount);
            Assert.Null(handler.RefreshRequestBody);
            Assert.Equal("stale-token", TwitchApiCredentials.ParseEnvFile(File.ReadAllText(envFile.FullName))[TwitchApiCredentials.ACCESS_TOKEN_KEY]);
        }

        [Fact]
        public async Task ReturnsNullWhenTheRefreshIsRejected()
        {
            var envFile = WriteEnvFile(
                "TWITCH_CLIENT_ID=client-id\nTWITCH_OAUTH_TOKEN=stale-token\nTWITCH_REFRESH_TOKEN=revoked-refresh\nTWITCH_CLIENT_SECRET=client-secret\n");
            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);
            Assert.NotNull(credentials);

            using var client = new HttpClient(new RejectedRefreshHandler());

            var segments = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, credentials, null, CancellationToken.None);

            Assert.Null(segments);
            Assert.Equal("stale-token", TwitchApiCredentials.ParseEnvFile(File.ReadAllText(envFile.FullName))[TwitchApiCredentials.ACCESS_TOKEN_KEY]);
        }

        private sealed class RejectedRefreshHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.Host == "id.twitch.tv")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{ "status": 400, "message": "Invalid refresh token" }""", Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{ "error": "Unauthorized", "status": 401 }""", Encoding.UTF8, "application/json")
                });
            }
        }
    }
}
