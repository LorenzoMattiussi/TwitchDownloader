using System.Text.Json.Serialization;

namespace TwitchDownloaderCore.TwitchObjects.Api
{
    /// <summary>
    /// The subset of the Helix Get Videos response (https://dev.twitch.tv/docs/api/reference/videos)
    /// that chat downloads use. Only <c>muted_segments</c> is extracted; every other field is ignored.
    /// </summary>
    public class HelixVideosResponse
    {
        [JsonPropertyName("data")]
        public List<HelixVideo> Data { get; set; }
    }

    public class HelixVideo
    {
        [JsonPropertyName("id")]
        public string Id { get; set; }

        [JsonPropertyName("muted_segments")]
        public List<MutedSegment> MutedSegments { get; set; }
    }
}
