using System.Text.Json.Serialization;

namespace TwitchDownloaderCore.TwitchObjects.Api
{
    /// <summary>
    /// The response of the Twitch token endpoint when a user access token is refreshed
    /// (https://dev.twitch.tv/docs/authentication/refresh-tokens).
    /// </summary>
    public class HelixTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("scope")]
        public List<string> Scope { get; set; }

        [JsonPropertyName("token_type")]
        public string TokenType { get; set; }
    }
}
