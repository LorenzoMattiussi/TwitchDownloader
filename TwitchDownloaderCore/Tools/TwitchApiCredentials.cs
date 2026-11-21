using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace TwitchDownloaderCore.Tools
{
    /// <summary>
    /// The Twitch API credentials used to read extra video metadata from the Helix API.
    /// </summary>
    /// <remarks>
    /// The Get Videos endpoint only reports muted segments to user access tokens, so an app access
    /// token built from a client id and secret is only a fallback. Credentials are read from the
    /// process environment first and then from the nearest .env file so that the published CLI can
    /// keep its keys next to its exe.
    /// </remarks>
    internal sealed record TwitchApiCredentials(string ClientId, string AccessToken, string RefreshToken, string ClientSecret, string EnvFilePath)
    {
        public const string CLIENT_ID_KEY = "TWITCH_CLIENT_ID";
        public const string CLIENT_SECRET_KEY = "TWITCH_CLIENT_SECRET";
        public const string ACCESS_TOKEN_KEY = "TWITCH_OAUTH_TOKEN";
        public const string REFRESH_TOKEN_KEY = "TWITCH_REFRESH_TOKEN";

        private const string ENV_FILE_NAME = ".env";
        private const string EXPORT_PREFIX = "export ";

        /// <summary>Whether a user access token is available.</summary>
        public bool HasUserToken => !string.IsNullOrEmpty(AccessToken);

        /// <summary>Whether an app access token can be requested with the client credentials.</summary>
        public bool CanUseAppToken => !string.IsNullOrEmpty(ClientSecret);

        /// <summary>Whether the credentials can mint a new user access token when the current one is rejected.</summary>
        public bool CanRefresh => HasUserToken && !string.IsNullOrEmpty(RefreshToken) && CanUseAppToken;

        /// <summary>
        /// Resolves the credentials from the process environment, falling back to the .env file next
        /// to the executable and then the one in the working directory.
        /// </summary>
        /// <returns>The resolved credentials, or <see langword="null"/> when either key is missing.</returns>
        [return: MaybeNull]
        public static TwitchApiCredentials Resolve()
        {
            return Resolve(Environment.GetEnvironmentVariable, GetDefaultEnvFiles());
        }

        /// <summary>
        /// Resolves the credentials from the supplied lookups. Environment values take priority over
        /// the .env files, and the first file containing a missing key wins.
        /// </summary>
        /// <returns>The resolved credentials, or <see langword="null"/> when either required key is missing.</returns>
        [return: MaybeNull]
        internal static TwitchApiCredentials Resolve(Func<string, string> environment, IEnumerable<FileInfo> envFiles)
        {
            var files = new List<(FileInfo File, Dictionary<string, string> Values)>();
            foreach (var envFile in envFiles ?? [])
            {
                var values = TryReadEnvFile(envFile);
                if (values is not null)
                {
                    files.Add((envFile, values));
                }
            }

            (string Value, string Source) ResolveKey(string key, Func<string, string> normalize)
            {
                var fromEnvironment = normalize(environment?.Invoke(key));
                if (fromEnvironment is not null)
                {
                    return (fromEnvironment, null);
                }

                foreach (var (file, values) in files)
                {
                    if (values.TryGetValue(key, out var fromFileValue))
                    {
                        var normalized = normalize(fromFileValue);
                        if (normalized is not null)
                        {
                            return (normalized, file.FullName);
                        }
                    }
                }

                return (null, null);
            }

            var (clientId, clientIdSource) = ResolveKey(CLIENT_ID_KEY, Normalize);
            var (accessToken, accessTokenSource) = ResolveKey(ACCESS_TOKEN_KEY, NormalizeAccessToken);
            var (refreshToken, _) = ResolveKey(REFRESH_TOKEN_KEY, Normalize);
            var (clientSecret, _) = ResolveKey(CLIENT_SECRET_KEY, Normalize);

            // A user token is used when present, an app token can be requested when only the
            // client credentials are configured.
            if (clientId is null || (accessToken is null && clientSecret is null))
            {
                return null;
            }

            // Refreshed tokens are written back to the file the access token came from, if any
            return new TwitchApiCredentials(clientId, accessToken, refreshToken, clientSecret, accessTokenSource ?? clientIdSource);
        }

        /// <summary>The .env files that are checked, in order.</summary>
        internal static IEnumerable<FileInfo> GetDefaultEnvFiles()
        {
            var executableDirectory = AppContext.BaseDirectory;
            var workingDirectory = Environment.CurrentDirectory;

            yield return new FileInfo(Path.Combine(executableDirectory, ENV_FILE_NAME));

            if (!string.Equals(executableDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase))
            {
                yield return new FileInfo(Path.Combine(workingDirectory, ENV_FILE_NAME));
            }
        }

        /// <summary>Returns a copy of these credentials that uses the tokens returned by the refresh endpoint.</summary>
        public TwitchApiCredentials WithRefreshedTokens(string accessToken, string refreshToken)
        {
            return this with
            {
                AccessToken = accessToken,
                RefreshToken = string.IsNullOrEmpty(refreshToken) ? RefreshToken : refreshToken
            };
        }

        /// <summary>
        /// Writes the refreshed token pair back to the .env file the credentials were read from.
        /// </summary>
        /// <remarks>
        /// Twitch rotates refresh tokens, so the old one stops working as soon as it is used. Persisting
        /// the replacement keeps the file usable for the next run. Every other line is left untouched.
        /// </remarks>
        /// <returns><see langword="true"/> when the file was updated.</returns>
        public bool TryPersistRefreshedTokens(out string error)
        {
            error = null;

            if (string.IsNullOrEmpty(EnvFilePath))
            {
                return false;
            }

            try
            {
                var bytes = File.ReadAllBytes(EnvFilePath);
                var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                var text = new UTF8Encoding(false).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));

                text = ReplaceEnvValue(text, ACCESS_TOKEN_KEY, AccessToken);
                if (!string.IsNullOrEmpty(RefreshToken))
                {
                    text = ReplaceEnvValue(text, REFRESH_TOKEN_KEY, RefreshToken);
                }

                File.WriteAllText(EnvFilePath, text, new UTF8Encoding(hasBom));
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                error = e.Message;
                return false;
            }
        }

        /// <summary>Parses the <c>KEY=value</c> pairs of a .env file. Malformed lines are ignored.</summary>
        internal static Dictionary<string, string> ParseEnvFile(string contents)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(contents))
            {
                return values;
            }

            foreach (var rawLine in contents.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                if (line.StartsWith(EXPORT_PREFIX, StringComparison.Ordinal))
                {
                    line = line[EXPORT_PREFIX.Length..].TrimStart();
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = line[..separator].Trim();
                if (key.Length == 0)
                {
                    continue;
                }

                var value = line[(separator + 1)..].Trim();
                if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
                {
                    value = value[1..^1];
                }
                else
                {
                    // Drop trailing comments on unquoted values, e.g. KEY=value # comment
                    var commentIndex = value.IndexOf(" #", StringComparison.Ordinal);
                    if (commentIndex >= 0)
                    {
                        value = value[..commentIndex].TrimEnd();
                    }
                }

                values[key] = value;
            }

            return values;
        }

        /// <summary>Replaces the value of one key while preserving the file's line endings, quotes and comments.</summary>
        internal static string ReplaceEnvValue(string contents, string key, string value)
        {
            var linePattern = new Regex($@"^(\s*(?:{EXPORT_PREFIX})?{Regex.Escape(key)}\s*=\s*)(.*?)(\s*)$");
            var lines = contents.Split('\n');
            var replaced = false;

            for (var i = 0; i < lines.Length; i++)
            {
                var hasCarriageReturn = lines[i].EndsWith('\r');
                var line = hasCarriageReturn ? lines[i][..^1] : lines[i];

                var match = linePattern.Match(line);
                if (match.Success)
                {
                    lines[i] = match.Groups[1].Value + FormatEnvValue(match.Groups[2].Value, value) + match.Groups[3].Value + (hasCarriageReturn ? "\r" : "");
                    replaced = true;
                    continue;
                }

                lines[i] = hasCarriageReturn ? line + "\r" : line;
            }

            var result = string.Join('\n', lines);
            if (!replaced)
            {
                var newLine = contents.Contains("\r\n") ? "\r\n" : "\n";
                result = result.Length == 0 || result.EndsWith('\n')
                    ? result + key + "=" + value + newLine
                    : result + newLine + key + "=" + value + newLine;
            }

            return result;
        }

        [return: MaybeNull]
        private static string FormatEnvValue(string previousValue, string value)
        {
            // Keep the spacing style and any quotes or trailing comment of the previous value
            var trimmed = previousValue.Trim();
            var quote = trimmed.Length >= 2 && trimmed[0] is '"' or '\'' && trimmed[^1] == trimmed[0] ? trimmed[0] : '\0';
            var commentIndex = quote == '\0' ? trimmed.IndexOf(" #", StringComparison.Ordinal) : -1;
            var comment = commentIndex >= 0 ? trimmed[commentIndex..] : null;

            return quote == '\0'
                ? value + (comment is null ? "" : " " + comment.TrimStart())
                : $"{quote}{value}{quote}{(comment is null ? "" : " " + comment.TrimStart())}";
        }

        [return: MaybeNull]
        private static Dictionary<string, string> TryReadEnvFile(FileInfo envFile)
        {
            try
            {
                if (envFile is null || !envFile.Exists)
                {
                    return null;
                }

                return ParseEnvFile(File.ReadAllText(envFile.FullName));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        [return: MaybeNull]
        private static string Normalize(string value)
        {
            value = value?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }

        /// <summary>Normalizes an access token, accepting the IRC style <c>oauth:</c> prefix.</summary>
        [return: MaybeNull]
        private static string NormalizeAccessToken(string value)
        {
            value = Normalize(value);
            if (value is not null && value.StartsWith("oauth:", StringComparison.OrdinalIgnoreCase))
            {
                value = Normalize(value["oauth:".Length..]);
            }

            return value;
        }
    }
}
