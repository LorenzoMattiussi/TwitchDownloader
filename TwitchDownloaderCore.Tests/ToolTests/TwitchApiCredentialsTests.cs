using TwitchDownloaderCore.Tools;

namespace TwitchDownloaderCore.Tests.ToolTests
{
    public class TwitchApiCredentialsTests : IDisposable
    {
        private readonly string _tempDirectory = Path.Combine(AppContext.BaseDirectory, "TwitchApiCredentialsTests", Guid.NewGuid().ToString("N"));

        private FileInfo WriteEnvFile(string contents)
        {
            Directory.CreateDirectory(_tempDirectory);
            var path = Path.Combine(_tempDirectory, Guid.NewGuid().ToString("N") + ".env");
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

        [Fact]
        public void ParsesEnvFileValues()
        {
            var values = TwitchApiCredentials.ParseEnvFile(
                "# A comment\r\n" +
                "\r\n" +
                "TWITCH_CLIENT_ID=abc123\r\n" +
                "export TWITCH_OAUTH_TOKEN=\"oauth:def456\"\r\n" +
                "QUOTED_SINGLE='single value'\r\n" +
                "TRAILING_COMMENT=value # not part of the value\r\n" +
                "EMPTY=\r\n" +
                "MALFORMED_LINE\r\n" +
                " = missing key\r\n");

            Assert.Equal("abc123", values[TwitchApiCredentials.CLIENT_ID_KEY]);
            Assert.Equal("oauth:def456", values[TwitchApiCredentials.ACCESS_TOKEN_KEY]);
            Assert.Equal("single value", values["QUOTED_SINGLE"]);
            Assert.Equal("value", values["TRAILING_COMMENT"]);
            Assert.Equal("", values["EMPTY"]);
            Assert.False(values.ContainsKey("MALFORMED_LINE"));
        }

        [Fact]
        public void EnvironmentValuesTakePriorityOverEnvFile()
        {
            var envFile = WriteEnvFile($"{TwitchApiCredentials.CLIENT_ID_KEY}=file-id\n{TwitchApiCredentials.ACCESS_TOKEN_KEY}=file-token\n");

            var credentials = TwitchApiCredentials.Resolve(
                key => key switch
                {
                    TwitchApiCredentials.CLIENT_ID_KEY => "env-id",
                    TwitchApiCredentials.ACCESS_TOKEN_KEY => "env-token",
                    _ => null
                },
                [envFile]);

            Assert.NotNull(credentials);
            Assert.Equal("env-id", credentials.ClientId);
            Assert.Equal("env-token", credentials.AccessToken);
            Assert.Null(credentials.EnvFilePath);
        }

        [Fact]
        public void MissingEnvironmentValuesFallBackToEnvFile()
        {
            var envFile = WriteEnvFile($"{TwitchApiCredentials.CLIENT_ID_KEY}=file-id\n{TwitchApiCredentials.ACCESS_TOKEN_KEY}=oauth:file-token\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);

            Assert.NotNull(credentials);
            Assert.Equal("file-id", credentials.ClientId);
            Assert.Equal("file-token", credentials.AccessToken);
            Assert.Equal(envFile.FullName, credentials.EnvFilePath);
        }

        [Fact]
        public void EmptyEnvironmentValuesAreTreatedAsMissing()
        {
            var envFile = WriteEnvFile($"{TwitchApiCredentials.CLIENT_ID_KEY}=file-id\n{TwitchApiCredentials.ACCESS_TOKEN_KEY}=file-token\n");

            var credentials = TwitchApiCredentials.Resolve(key => key switch
            {
                TwitchApiCredentials.CLIENT_ID_KEY => "  ",
                TwitchApiCredentials.ACCESS_TOKEN_KEY => "",
                _ => null
            }, [envFile]);

            Assert.NotNull(credentials);
            Assert.Equal("file-id", credentials.ClientId);
            Assert.Equal("file-token", credentials.AccessToken);
        }

        [Fact]
        public void ReturnsNullWhenEitherKeyIsMissing()
        {
            var envFile = WriteEnvFile($"{TwitchApiCredentials.CLIENT_ID_KEY}=only-an-id\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile, new FileInfo(Path.Combine(_tempDirectory, "does-not-exist.env"))]);

            Assert.Null(credentials);
        }

        [Fact]
        public void LaterEnvFilesCanFillMissingKeys()
        {
            var firstFile = WriteEnvFile($"{TwitchApiCredentials.CLIENT_ID_KEY}=file-id\n");
            var secondFile = WriteEnvFile($"{TwitchApiCredentials.ACCESS_TOKEN_KEY}=file-token\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [firstFile, secondFile]);

            Assert.NotNull(credentials);
            Assert.Equal("file-id", credentials.ClientId);
            Assert.Equal("file-token", credentials.AccessToken);
            Assert.Equal(secondFile.FullName, credentials.EnvFilePath);
        }

        [Fact]
        public void DefaultEnvFilesPointNextToTheExecutableFirst()
        {
            var envFiles = TwitchApiCredentials.GetDefaultEnvFiles().Select(x => x.FullName).ToList();

            Assert.NotEmpty(envFiles);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, ".env"), envFiles[0]);
        }

        [Fact]
        public void ResolvesClientCredentialsWithoutAUserToken()
        {
            var envFile = WriteEnvFile(
                $"{TwitchApiCredentials.CLIENT_ID_KEY}=client-id\n" +
                $"{TwitchApiCredentials.CLIENT_SECRET_KEY}=client-secret\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);

            Assert.NotNull(credentials);
            Assert.False(credentials.HasUserToken);
            Assert.True(credentials.CanUseAppToken);
            Assert.False(credentials.CanRefresh);
        }

        [Fact]
        public void ReturnsNullWhenOnlyTheClientIdIsKnown()
        {
            var envFile = WriteEnvFile($"{TwitchApiCredentials.CLIENT_ID_KEY}=client-id\n");

            Assert.Null(TwitchApiCredentials.Resolve(_ => null, [envFile]));
        }

        [Fact]
        public void LoadsRefreshTokenAndClientSecretForRefreshing()
        {
            var envFile = WriteEnvFile(
                $"{TwitchApiCredentials.CLIENT_ID_KEY}=client-id\n" +
                $"{TwitchApiCredentials.ACCESS_TOKEN_KEY}=access-token\n" +
                $"{TwitchApiCredentials.REFRESH_TOKEN_KEY}=refresh-token\n" +
                $"{TwitchApiCredentials.CLIENT_SECRET_KEY}=client-secret\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);

            Assert.NotNull(credentials);
            Assert.True(credentials.CanRefresh);
            Assert.Equal("refresh-token", credentials.RefreshToken);
            Assert.Equal("client-secret", credentials.ClientSecret);
        }

        [Fact]
        public void CannotRefreshWithoutTheClientSecret()
        {
            var envFile = WriteEnvFile(
                $"{TwitchApiCredentials.CLIENT_ID_KEY}=client-id\n" +
                $"{TwitchApiCredentials.ACCESS_TOKEN_KEY}=access-token\n" +
                $"{TwitchApiCredentials.REFRESH_TOKEN_KEY}=refresh-token\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);

            Assert.NotNull(credentials);
            Assert.False(credentials.CanRefresh);
        }

        [Fact]
        public void PersistsRefreshedTokensPreservingTheRestOfTheFile()
        {
            var envFile = WriteEnvFile(
                "# Twitch API keys\r\n" +
                $"{TwitchApiCredentials.CLIENT_ID_KEY}=client-id\r\n" +
                $"{TwitchApiCredentials.ACCESS_TOKEN_KEY}=\"old-token\"\r\n" +
                $"{TwitchApiCredentials.REFRESH_TOKEN_KEY}=old-refresh\r\n" +
                "UNRELATED=keep\r\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);
            Assert.NotNull(credentials);

            var refreshed = credentials.WithRefreshedTokens("new-token", "new-refresh");
            Assert.True(refreshed.TryPersistRefreshedTokens(out var error));
            Assert.Null(error);

            var text = File.ReadAllText(envFile.FullName);
            Assert.StartsWith("# Twitch API keys", text);
            Assert.Contains($"{TwitchApiCredentials.CLIENT_ID_KEY}=client-id\r\n", text);

            var persisted = TwitchApiCredentials.ParseEnvFile(text);
            Assert.Equal("new-token", persisted[TwitchApiCredentials.ACCESS_TOKEN_KEY]);
            Assert.Equal("new-refresh", persisted[TwitchApiCredentials.REFRESH_TOKEN_KEY]);
            Assert.Equal("keep", persisted["UNRELATED"]);
        }

        [Fact]
        public void PersistAppendsTokenLinesThatAreMissing()
        {
            var envFile = WriteEnvFile(
                $"{TwitchApiCredentials.CLIENT_ID_KEY}=client-id\n" +
                $"{TwitchApiCredentials.ACCESS_TOKEN_KEY}=old-token\n");

            var credentials = TwitchApiCredentials.Resolve(_ => null, [envFile]);
            Assert.NotNull(credentials);

            var refreshed = credentials.WithRefreshedTokens("new-token", "new-refresh");
            Assert.True(refreshed.TryPersistRefreshedTokens(out _));

            var persisted = TwitchApiCredentials.ParseEnvFile(File.ReadAllText(envFile.FullName));
            Assert.Equal("new-token", persisted[TwitchApiCredentials.ACCESS_TOKEN_KEY]);
            Assert.Equal("new-refresh", persisted[TwitchApiCredentials.REFRESH_TOKEN_KEY]);
        }

        [Fact]
        public void DoesNotPersistCredentialsThatCameFromTheEnvironment()
        {
            var credentials = TwitchApiCredentials.Resolve(
                key => key switch
                {
                    TwitchApiCredentials.CLIENT_ID_KEY => "env-id",
                    TwitchApiCredentials.ACCESS_TOKEN_KEY => "env-token",
                    TwitchApiCredentials.CLIENT_SECRET_KEY => "env-secret",
                    TwitchApiCredentials.REFRESH_TOKEN_KEY => "env-refresh",
                    _ => null
                },
                []);

            Assert.NotNull(credentials);
            Assert.Null(credentials.EnvFilePath);
            Assert.False(credentials.WithRefreshedTokens("new", "new-refresh").TryPersistRefreshedTokens(out _));
        }
    }
}
