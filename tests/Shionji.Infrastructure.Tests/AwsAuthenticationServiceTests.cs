using Amazon;
using Amazon.Runtime;
using Amazon.Signin;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Shionji.Domain.Ports;
using Shionji.Domain.ValueObjects;
using Shionji.Infrastructure.Aws;

namespace Shionji.Infrastructure.Tests;

public class AwsAuthenticationServiceTests
{
    private static AwsContext Aws(string profile = "test") =>
        new(ProfileName.Create(profile).Value, AwsRegion.Create("ap-northeast-1").Value);

    private static AwsAuthenticationService Service(TempDir dir, Action<Uri>? openBrowser = null,
        Func<AWSCredentials, AwsContext, IAmazonSecurityTokenService>? createSts = null) =>
        new(new AwsClientFactory(profilesLocation: dir.File("credentials")),
            openBrowser ?? (_ => throw new InvalidOperationException("確認ではブラウザを開かない")),
            _ => new AmazonSigninClient(new AnonymousAWSCredentials(), RegionEndpoint.APNortheast1),
            createSts ?? ((_, _) => throw new InvalidOperationException("STS を呼んではいけない")));

    [Test]
    public async Task ブラウザ起動失敗は理由を返しプロファイルを作らない()
    {
        using var dir = new TempDir();
        var error = await Service(dir, _ => throw new InvalidOperationException("secret"))
            .LoginAsync(Aws(), new Progress<AwsLoginProgress>());
        await Assert.That(error?.Code).IsEqualTo("BrowserOpenFailed");
        await Assert.That(File.Exists(dir.File("config"))).IsFalse();
    }

    [Test]
    [Arguments("credentials", "[test]", "aws_access_key_id = existing")]
    [Arguments("config", "[profile test]", "sso_session = work")]
    [Arguments("config", "[profile test]", "credential_process = example")]
    public async Task 他の認証設定があればブラウザを開かずに中止する(string file, string section, string setting)
    {
        using var dir = new TempDir();
        var contents = $"{section}\n{setting}\n";
        await File.WriteAllTextAsync(dir.File(file), contents);
        var error = await Service(dir).LoginAsync(Aws(), new Progress<AwsLoginProgress>());
        await Assert.That(error?.Code).IsEqualTo("IncompatibleProfile");
        await Assert.That(await File.ReadAllTextAsync(dir.File(file))).IsEqualTo(contents);
    }

    [Test]
    public async Task 承認中に別の認証設定へ変更されたプロファイルを上書きしない()
    {
        using var dir = new TempDir();
        var profiles = new AwsClientFactory(profilesLocation: dir.File("credentials")).CreateLoginProfileStore();
        var aws = Aws();
        await Assert.That(profiles.CheckOrUpdate(aws)).IsNull();
        var config = "[profile test]\nlogin_session = arn:aws:iam::000000000000:role/original\n";
        await File.WriteAllTextAsync(dir.File("config"), config);

        var error = profiles.CheckOrUpdate(aws, "arn:aws:iam::000000000000:role/different");

        await Assert.That(error?.Code).IsEqualTo("DifferentLoginSession");
        await Assert.That(await File.ReadAllTextAsync(dir.File("config"))).IsEqualTo(config);
    }

    [Test]
    public async Task 承認中にキャンセルすると待受を終了して設定を保存しない()
    {
        using var dir = new TempDir();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var browser = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = Service(dir, browser.SetResult).LoginAsync(Aws(), new Progress<AwsLoginProgress>(), timeout.Token);
        var authorize = await browser.Task.WaitAsync(timeout.Token);
        var redirect = System.Web.HttpUtility.ParseQueryString(authorize.Query)["redirect_uri"];
        timeout.Cancel();
        await Assert.That(async () => await login).Throws<OperationCanceledException>();
        using var http = new HttpClient();
        await Assert.That(async () => await http.GetAsync(redirect)).Throws<HttpRequestException>();
        await Assert.That(File.Exists(dir.File("config"))).IsFalse();
    }

    [Test]
    [Arguments(true, AwsAuthenticationState.TemporaryCredentials)]
    [Arguments(false, AwsAuthenticationState.LongTermCredentials)]
    public async Task STSで確認した資格情報が一時キーか長期キーかを区別する(bool temporary, AwsAuthenticationState state)
    {
        using var dir = new TempDir();
        await WriteCredentialsAsync(dir, temporary);
        var called = false;
        var service = Service(dir, createSts: (credentials, _) =>
            {
                called = true;
                return new StubSts();
            });

        var status = await service.GetStatusAsync(Aws());

        await Assert.That(called).IsTrue();
        await Assert.That(status.State).IsEqualTo(state);
        await Assert.That(status.Message).Contains("123456789012");
    }

    [Test]
    [Arguments("ExpiredToken", AwsAuthenticationState.NotAuthenticated)]
    [Arguments("InvalidClientTokenId", AwsAuthenticationState.NotAuthenticated)]
    [Arguments("ServiceUnavailable", AwsAuthenticationState.CheckFailed)]
    public async Task 失効と通信障害を区別する(string errorCode, AwsAuthenticationState state)
    {
        using var dir = new TempDir();
        await WriteCredentialsAsync(dir, true);
        var service = Service(dir, createSts: (_, _) => new StubSts(new AmazonSecurityTokenServiceException("secret-detail") { ErrorCode = errorCode }));

        var status = await service.GetStatusAsync(Aws());

        await Assert.That(status.State).IsEqualTo(state);
        await Assert.That(status.Message).DoesNotContain("secret-detail");
    }

    [Test]
    public async Task プロファイルが無ければ未認証でSTSを呼ばない()
    {
        using var dir = new TempDir();
        await WriteCredentialsAsync(dir, false);
        var service = Service(dir, createSts: (_, _) => throw new InvalidOperationException("呼び出してはいけない"));

        var status = await service.GetStatusAsync(Aws("missing"));

        await Assert.That(status.State).IsEqualTo(AwsAuthenticationState.NotAuthenticated);
    }

    [Test]
    public async Task SDKは作成後の資格情報ファイルの変更も読み込む()
    {
        using var dir = new TempDir();
        await WriteCredentialsAsync(dir, false);
        var service = Service(dir, createSts: (_, _) => new StubSts());
        await service.GetStatusAsync(Aws());
        await WriteCredentialsAsync(dir, true);

        var status = await service.GetStatusAsync(Aws());

        await Assert.That(status.State).IsEqualTo(AwsAuthenticationState.TemporaryCredentials);
    }

    [Test]
    public async Task 新規ログイン用プロファイルにregionが無ければ接続先から補う()
    {
        using var dir = new TempDir();
        var path = dir.File("credentials");
        await File.WriteAllTextAsync(path, "[test]\nlogin_session = arn:aws:iam::000000000000:user/shionji-test\n");

        var result = new AwsClientFactory(profilesLocation: path).GetCredentials(Aws());

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Value).IsTypeOf<LoginAWSCredentials>();
        await Assert.That(((LoginAWSCredentials)result.Value).Options.Region).IsEqualTo("ap-northeast-1");
    }

    [Test]
    [NotInParallel]
    public async Task ログインのキャッシュが無ければブラウザを開かず未認証となる()
    {
        using var dir = new TempDir();
        var original = Environment.GetEnvironmentVariable("AWS_LOGIN_CACHE_DIRECTORY");
        Environment.SetEnvironmentVariable("AWS_LOGIN_CACHE_DIRECTORY", dir.Path);
        try
        {
            var path = dir.File("credentials");
            await File.WriteAllTextAsync(path, "[test]\nlogin_session = arn:aws:iam::000000000000:user/shionji-test\n");
            var service = Service(dir);

            var status = await service.GetStatusAsync(Aws());

            await Assert.That(status.State).IsEqualTo(AwsAuthenticationState.NotAuthenticated);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_LOGIN_CACHE_DIRECTORY", original);
        }
    }

    private static async Task<string> WriteCredentialsAsync(TempDir dir, bool temporary)
    {
        var path = dir.File("credentials");
        await File.WriteAllTextAsync(path, "[test]\naws_access_key_id = test-key\naws_secret_access_key = test-secret\n"
            + (temporary ? "aws_session_token = test-token\n" : ""));
        return path;
    }

    private sealed class StubSts(Exception? error = null) : AmazonSecurityTokenServiceClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override Task<GetCallerIdentityResponse> GetCallerIdentityAsync(
            GetCallerIdentityRequest request, CancellationToken cancellationToken = default) => error is null
            ? Task.FromResult(new GetCallerIdentityResponse { Account = "123456789012" })
            : Task.FromException<GetCallerIdentityResponse>(error);
    }

}
