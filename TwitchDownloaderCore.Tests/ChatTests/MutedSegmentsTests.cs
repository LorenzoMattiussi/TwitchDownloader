using System.Net;
using System.Text;
using System.Text.Json;
using TwitchDownloaderCore.Chat;
using TwitchDownloaderCore.Tools;
using TwitchDownloaderCore.TwitchObjects;

namespace TwitchDownloaderCore.Tests.ChatTests
{
    public class MutedSegmentsTests
    {
        private const string MUTED_SEGMENTS_RESPONSE = """
            {
              "data": [
                {
                  "id": "2932168797",
                  "type": "archive",
                  "muted_segments": [
                    { "duration": 30, "offset": 120 },
                    { "duration": 5, "offset": 1800 }
                  ]
                }
              ],
              "pagination": {}
            }
            """;

        private static ChatRoot CreateChatRoot()
        {
            return new ChatRoot
            {
                FileInfo = new ChatRootInfo { Version = ChatRootVersion.CurrentVersion, CreatedAt = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc) },
                streamer = new Streamer { name = "Streamer", login = "streamer", id = 123 },
                video = new Video { id = "2932168797", title = "VOD", start = 0, end = 3600, length = 3600 },
                comments = []
            };
        }

        private static TwitchApiCredentials CreateCredentials(string accessToken = "user-access-token", string envFilePath = null)
        {
            return new TwitchApiCredentials("client-id", accessToken, null, null, envFilePath);
        }

        private sealed class StubHttpMessageHandler(string responseBody, HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
        {
            public HttpRequestMessage Request { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Request = request;

                return Task.FromResult(new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
                });
            }
        }

        [Fact]
        public void SerializedChatContainsMutedSegments()
        {
            var chatRoot = CreateChatRoot();
            chatRoot.video.muted_segments =
            [
                new MutedSegment { offset = 120, duration = 30 },
                new MutedSegment { offset = 1800, duration = 5 }
            ];

            var json = JsonSerializer.Serialize(chatRoot, ChatSerialization.Options);

            using var document = JsonDocument.Parse(json);
            var mutedSegments = document.RootElement.GetProperty("video").GetProperty("muted_segments");

            Assert.Equal(JsonValueKind.Array, mutedSegments.ValueKind);
            Assert.Equal(2, mutedSegments.GetArrayLength());
            Assert.Equal(120, mutedSegments[0].GetProperty("offset").GetInt32());
            Assert.Equal(30, mutedSegments[0].GetProperty("duration").GetInt32());
            Assert.Equal(1800, mutedSegments[1].GetProperty("offset").GetInt32());
            Assert.Equal(5, mutedSegments[1].GetProperty("duration").GetInt32());
        }

        [Fact]
        public void SerializedChatWritesNullMutedSegments()
        {
            var chatRoot = CreateChatRoot();

            var json = JsonSerializer.Serialize(chatRoot, ChatSerialization.Options);

            using var document = JsonDocument.Parse(json);
            var video = document.RootElement.GetProperty("video");

            Assert.True(video.TryGetProperty("muted_segments", out var mutedSegments));
            Assert.Equal(JsonValueKind.Null, mutedSegments.ValueKind);
        }

        [Fact]
        public void MutedSegmentsRoundTrip()
        {
            var chatRoot = CreateChatRoot();
            chatRoot.video.muted_segments = [new MutedSegment { offset = 120, duration = 30 }];

            var json = JsonSerializer.Serialize(chatRoot, ChatSerialization.Options);
            var roundTripped = JsonSerializer.Deserialize<ChatRoot>(json, ChatSerialization.Options);

            Assert.NotNull(roundTripped?.video.muted_segments);
            Assert.Single(roundTripped.video.muted_segments);
            Assert.Equal(120, roundTripped.video.muted_segments[0].offset);
            Assert.Equal(30, roundTripped.video.muted_segments[0].duration);
        }

        [Fact]
        public void OldChatsDeserializeWithoutMutedSegments()
        {
            const string legacyJson = """
                {
                  "FileInfo": { "Version": { "Major": 1, "Minor": 4, "Patch": 0 } },
                  "video": { "id": "2932168797", "title": "VOD" },
                  "comments": []
                }
                """;

            var chatRoot = JsonSerializer.Deserialize<ChatRoot>(legacyJson, ChatSerialization.Options);

            Assert.NotNull(chatRoot?.video);
            Assert.Null(chatRoot.video.muted_segments);
        }

        [Fact]
        public async Task ExtractsMutedSegmentsFromHelixResponse()
        {
            var handler = new StubHttpMessageHandler(MUTED_SEGMENTS_RESPONSE);
            using var client = new HttpClient(handler);

            var segments = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, CreateCredentials(), null, CancellationToken.None);

            Assert.NotNull(segments);
            Assert.Equal(2, segments.Count);
            Assert.Equal(120, segments[0].offset);
            Assert.Equal(30, segments[0].duration);
            Assert.Equal(1800, segments[1].offset);
            Assert.Equal(5, segments[1].duration);

            Assert.NotNull(handler.Request);
            Assert.Equal("/helix/videos?id=2932168797", handler.Request.RequestUri!.AbsolutePath + handler.Request.RequestUri.Query);
            Assert.Equal("client-id", handler.Request.Headers.GetValues("Client-Id").Single());
            Assert.Equal("Bearer user-access-token", handler.Request.Headers.Authorization!.ToString());
        }

        [Fact]
        public async Task ReturnsNullWhenTwitchReportsNoMutedSegments()
        {
            const string response = """{ "data": [ { "id": "2932168797", "muted_segments": null } ] }""";
            using var client = new HttpClient(new StubHttpMessageHandler(response));

            var segments = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, CreateCredentials(), null, CancellationToken.None);

            Assert.Null(segments);
        }

        [Fact]
        public async Task ReturnsNullWhenVideoIsMissingFromTheResponse()
        {
            const string response = """{ "data": [] }""";
            using var client = new HttpClient(new StubHttpMessageHandler(response));

            var segments = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, CreateCredentials(), null, CancellationToken.None);

            Assert.Null(segments);
        }

        [Fact]
        public async Task ReturnsNullWhenTheTokenIsRejectedAndCannotBeRefreshed()
        {
            using var client = new HttpClient(new StubHttpMessageHandler("""{ "error": "Unauthorized" }""", HttpStatusCode.Unauthorized));

            var segments = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, CreateCredentials(), null, CancellationToken.None);

            Assert.Null(segments);
        }

        [Fact]
        public async Task UsesACachedAppTokenWhenNoUserTokenIsAvailable()
        {
            TwitchHelper.ClearAppAccessTokenCache();
            try
            {
                var handler = new AppTokenStubHandler();
                using var client = new HttpClient(handler);
                var credentials = new TwitchApiCredentials("app-only-client-id", null, null, "app-secret", null);

                var first = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, credentials, null, CancellationToken.None);
                var second = await TwitchHelper.GetVideoMutedSegmentsAsync(2932168797, client, credentials, null, CancellationToken.None);

                Assert.NotNull(first);
                Assert.Single(first);
                Assert.Equal(2702, first[0].offset);
                Assert.NotNull(second);

                // The token is cached until shortly before it expires, so two downloads cost one token request
                Assert.Equal(1, handler.TokenRequestCount);
                Assert.Equal(2, handler.VideoRequestCount);
                Assert.Contains("grant_type=client_credentials", handler.TokenRequestBody);
                Assert.Equal("Bearer app-token", handler.VideoAuthorization);
            }
            finally
            {
                TwitchHelper.ClearAppAccessTokenCache();
            }
        }

        private sealed class AppTokenStubHandler : HttpMessageHandler
        {
            private const string APP_TOKEN_RESPONSE = """{ "access_token": "app-token", "expires_in": 3600 }""";
            private const string APP_TOKEN_VIDEOS_RESPONSE = """
                { "data": [ { "id": "2932168797", "muted_segments": [ { "offset": 2702, "duration": 180 } ] } ] }
                """;

            public int TokenRequestCount { get; private set; }
            public int VideoRequestCount { get; private set; }
            public string TokenRequestBody { get; private set; }
            public string VideoAuthorization { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.Host == "id.twitch.tv")
                {
                    TokenRequestCount++;
                    TokenRequestBody = request.Content is null
                        ? null
                        : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(APP_TOKEN_RESPONSE, Encoding.UTF8, "application/json")
                    };
                }

                VideoRequestCount++;
                VideoAuthorization = request.Headers.Authorization?.ToString();

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(APP_TOKEN_VIDEOS_RESPONSE, Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
