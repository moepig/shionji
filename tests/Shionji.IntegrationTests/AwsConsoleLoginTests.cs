using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Credentials.Internal;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Amazon.Signin;
using Microsoft.Extensions.Logging;
using Shionji.Application;
using Shionji.Domain.ValueObjects;
using Shionji.Infrastructure.Aws;
using Shionji.Infrastructure.Logging;
using Shionji.Presentation;
using Shionji.TestSupport;

namespace Shionji.IntegrationTests;

[NotInParallel]
public class AwsConsoleLoginTests
{
    private const string Session = "arn:aws:iam::123456789012:user/shionji-test";
    private const string Code = "DO_NOT_LOG_AUTH_CODE";
    private static DirectoryInfo _cache = null!;
    private static string? _originalCache;

    [Before(Class)]
    public static void SetUpCache()
    {
        // LoginAWSCredentials はプロセス内で最初に使用したキャッシュディレクトリを再利用する。
        _originalCache = Environment.GetEnvironmentVariable("AWS_LOGIN_CACHE_DIRECTORY");
        _cache = Directory.CreateTempSubdirectory("shionji-login-cache-");
        Environment.SetEnvironmentVariable("AWS_LOGIN_CACHE_DIRECTORY", _cache.FullName);
    }

    [After(Class)]
    public static void RestoreCache()
    {
        Environment.SetEnvironmentVariable("AWS_LOGIN_CACHE_DIRECTORY", _originalCache);
        _cache.Delete(true);
    }

    [Test]
    [Arguments("default", false)]
    [Arguments("dev with spaces", false)]
    [Arguments("test", true)]
    public async Task ブラウザの応答をSDKで交換して同じプロファイルを再利用できる(string profile, bool deny)
    {
        var directory = Directory.CreateTempSubdirectory("shionji-auth-");
        try
        {
            var path = Path.Combine(directory.FullName, "config");
            const string existing = "[profile other]\noutput = json\n";
            await File.WriteAllTextAsync(path, existing);
            var activity = new ActivityLog(new FakeClock());
            using var logs = LoggerFactory.Create(builder =>
            {
                builder.AddProvider(new FileLoggerProvider(directory.FullName));
                builder.AddProvider(new ActivityLogProvider(activity));
            });

            var aws = new AwsContext(ProfileName.Create(profile).Value, AwsRegion.Create("ap-northeast-1").Value);
            var factory = new AwsClientFactory(profilesLocation: Path.Combine(directory.FullName, "credentials"));
            var browser = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exchange = new TokenTransport();
            var service = new AwsAuthenticationService(factory, browser.SetResult, _ =>
                new AmazonSigninClient(new AnonymousAWSCredentials(), new AmazonSigninConfig
                {
                    RegionEndpoint = RegionEndpoint.APNortheast1,
                    IgnoreConfiguredEndpointUrls = true,
                    HttpClientFactory = exchange,
                }), (credentials, _) => new StubSts(credentials));
            var model = new AwsAuthenticationViewModel(service, logs.CreateLogger<AwsAuthenticationViewModel>(), new ImmediateUi());
            model.SetContext(aws);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var login = model.LoginCommand.ExecuteAsync(null);
            try
            {
                var authorize = await browser.Task.WaitAsync(timeout.Token);
                await Assert.That(authorize.GetLeftPart(UriPartial.Path)).IsEqualTo("https://ap-northeast-1.signin.aws.amazon.com/v1/authorize");
                var query = HttpUtility.ParseQueryString(authorize.Query);
                var redirect = new Uri(query["redirect_uri"]!);
                await Assert.That(redirect.Host).IsEqualTo("127.0.0.1");
                await Assert.That(redirect.AbsolutePath).IsEqualTo("/oauth/callback");
                await Assert.That(query["client_id"]).IsEqualTo(LoginUtils.ClientIdSameDevice);
                await Assert.That(query["code_challenge_method"]).IsEqualTo("SHA-256");

                using var http = new HttpClient();
                using var invalid = await http.GetAsync($"{redirect}?state=wrong&code={Code}", timeout.Token);
                await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(exchange.Body).IsNull();
                var result = deny ? "error=access_denied" : $"code={Code}";
                using var valid = await http.GetAsync($"{redirect}?state={query["state"]}&{result}", timeout.Token);
                valid.EnsureSuccessStatusCode();
                await login.WaitAsync(timeout.Token);

                var config = await File.ReadAllTextAsync(path);
                await Assert.That(config).Contains(existing.TrimEnd());
                if (deny)
                {
                    await Assert.That(config).IsEqualTo(existing);
                    await Assert.That(exchange.Body).IsNull();
                    await Assert.That(model.ErrorText).Contains("承認");
                }
                else
                {
                    await Assert.That(model.ErrorText).IsNull();
                    var tokenInput = JsonDocument.Parse(exchange.Body!).RootElement;
                    await Assert.That(tokenInput.GetProperty("grantType").GetString()).IsEqualTo("authorization_code");
                    await Assert.That(tokenInput.GetProperty("code").GetString()).IsEqualTo(Code);
                    await Assert.That(tokenInput.GetProperty("redirectUri").GetString()).IsEqualTo(redirect.AbsoluteUri);
                    var verifier = tokenInput.GetProperty("codeVerifier").GetString()!;
                    await Assert.That(LoginUtils.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))))
                        .IsEqualTo(query["code_challenge"]);
                    await Assert.That(exchange.HasProof).IsTrue();
                    await Assert.That(config).Contains(Session);
                    await Assert.That(config).DoesNotContain("DO_NOT_LOG");
                    var cached = await factory.GetCredentials(aws).Value.GetCredentialsAsync();
                    await Assert.That(cached.Token).IsEqualTo("DO_NOT_LOG_SESSION_TOKEN");
                }
                await Assert.That(model.IsAuthenticated).IsEqualTo(!deny);
                var fileLog = await File.ReadAllTextAsync(directory.GetFiles("*.log").Single().FullName);
                foreach (var log in new[] { fileLog, string.Join("\n", activity.Recent.Select(e => e.Message)) })
                {
                    await Assert.That(log).Contains("承認を待っています");
                    await Assert.That(log).DoesNotContain("DO_NOT_LOG");
                    await Assert.That(log).DoesNotContain(query["state"]!);
                }
            }
            finally
            {
                await model.StopAsync();
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class TokenTransport : HttpClientFactory
    {
        public string? Body { get; private set; }
        public bool HasProof { get; private set; }

        public override bool UseSDKHttpClientCaching(IClientConfig config) => false;
        public override HttpClient CreateHttpClient(IClientConfig config) => new(new Handler(this));

        private sealed class Handler(TokenTransport transport) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                transport.Body = await request.Content!.ReadAsStringAsync(token);
                transport.HasProof = request.Headers.Contains("DPoP");
                var payload = LoginUtils.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { sub = Session }));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        accessToken = new { accessKeyId = "test-key", secretAccessKey = "DO_NOT_LOG_SECRET", sessionToken = "DO_NOT_LOG_SESSION_TOKEN" },
                        tokenType = "DPoP", expiresIn = 3600, idToken = $"e30.{payload}.AA", refreshToken = "DO_NOT_LOG_REFRESH",
                    }),
                };
            }
        }
    }

    private sealed class StubSts(AWSCredentials credentials) : AmazonSecurityTokenServiceClient(credentials, RegionEndpoint.APNortheast1)
    {
        public override Task<GetCallerIdentityResponse> GetCallerIdentityAsync(GetCallerIdentityRequest request, CancellationToken token = default) =>
            Task.FromResult(new GetCallerIdentityResponse { Account = "123456789012" });
    }

    private sealed class ImmediateUi : IUiDispatcher
    {
        public void Post(Action action) => action();
    }
}
