using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Credentials.Internal;
using Amazon.Runtime.SharedInterfaces;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Amazon.Signin;
using Shionji.Domain.Ports;
using Shionji.Domain.Resolution;
using Shionji.Domain.ValueObjects;

namespace Shionji.Infrastructure.Aws;

public sealed class AwsAuthenticationService : IAwsAuthenticationService
{
    private readonly AwsClientFactory _factory;
    private readonly Action<Uri> _openBrowser;
    private readonly Func<AwsContext, AmazonSigninClient> _createSignin;
    private readonly Func<AWSCredentials, AwsContext, IAmazonSecurityTokenService> _createSts;
    private readonly LoginProfileStore _profiles;

    public AwsAuthenticationService(AwsClientFactory factory)
        : this(factory, uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(),
            aws => new AmazonSigninClient(new AnonymousAWSCredentials(), new AmazonSigninConfig
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(aws.Region.Value),
                IgnoreConfiguredEndpointUrls = true,
                MaxErrorRetry = 0,
            }),
            (credentials, aws) => new AmazonSecurityTokenServiceClient(credentials,
                new AmazonSecurityTokenServiceConfig
                {
                    RegionEndpoint = RegionEndpoint.GetBySystemName(aws.Region.Value),
                    Timeout = TimeSpan.FromSeconds(20),
                    MaxErrorRetry = 0,
                }))
    {
    }

    internal AwsAuthenticationService(AwsClientFactory factory, Action<Uri> openBrowser,
        Func<AwsContext, AmazonSigninClient> createSignin,
        Func<AWSCredentials, AwsContext, IAmazonSecurityTokenService> createSts)
    {
        _factory = factory;
        _openBrowser = openBrowser;
        _createSignin = createSignin;
        _createSts = createSts;
        _profiles = factory.CreateLoginProfileStore();
    }

    public async Task<ErrorDetail?> LoginAsync(
        AwsContext aws, IProgress<AwsLoginProgress> progress, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            return await Task.Run(() => SignInAsync(aws, progress, timeout.Token), timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return Error("AwsLoginTimeout", "認証がタイムアウトしました。もう一度ログインしてください。");
        }
        catch (HttpListenerException)
        {
            return Error("CallbackFailed", "ブラウザからの応答を受け取れませんでした。もう一度ログインしてください。");
        }
        catch (Exception)
        {
            return Error("AwsLoginFailed", "AWS にログインできませんでした。通信環境、サインイン権限、プロファイルの設定を確認してください。");
        }
    }

    private async Task<ErrorDetail?> SignInAsync(AwsContext aws, IProgress<AwsLoginProgress> progress, CancellationToken token)
    {
        if (_profiles.CheckOrUpdate(aws) is { } error)
            return error;

        using var client = _createSignin(aws);
        ICoreAmazonSignin signin = client;
        using var callback = new LoginCallback();
        var state = Guid.NewGuid().ToString();
        var verifier = LoginUtils.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        var query = HttpUtility.ParseQueryString("");
        query["response_type"] = "code";
        query["client_id"] = LoginUtils.ClientIdSameDevice;
        query["scope"] = "openid";
        query["redirect_uri"] = callback.RedirectUri.AbsoluteUri;
        query["state"] = state;
        query["code_challenge"] = LoginUtils.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        query["code_challenge_method"] = "SHA-256";
        var authorize = new UriBuilder(signin.GetBaseEndpoint()) { Path = "/v1/authorize", Query = query.ToString() };

        token.ThrowIfCancellationRequested();
        progress.Report(new(AwsLoginStage.OpeningBrowser));
        try
        {
            _openBrowser(authorize.Uri);
        }
        catch (Exception)
        {
            return Error("BrowserOpenFailed", "ブラウザを起動できませんでした。既定のブラウザを確認してください。");
        }
        progress.Report(new(AwsLoginStage.WaitingForApproval));
        var code = await callback.ReceiveAsync(state, token);
        if (code is null)
            return Error("ApprovalDenied", "ブラウザで承認されませんでした。必要に応じてもう一度ログインしてください。");

        progress.Report(new(AwsLoginStage.ExchangingCode));
        // SDK が DPoP の鍵と証明を生成し、更新用のトークンと一緒に標準キャッシュへ保存する。
        var result = await signin.CreateOAuth2TokenAsync(new CoreCreateOAuth2TokenRequest
        {
            TokenInput = new CoreCreateOAuth2TokenRequestBody
            {
                ClientId = LoginUtils.ClientIdSameDevice,
                GrantType = "authorization_code",
                RedirectUri = callback.RedirectUri.AbsoluteUri,
                Code = code,
                CodeVerifier = verifier,
            },
        }, true, token);
        token.ThrowIfCancellationRequested();
        var session = LoginUtils.ExtractLoginSessionFromIdentityToken(result.TokenOutput.IdToken);
        return _profiles.CheckOrUpdate(aws, session);
    }

    public async Task<AwsAuthenticationStatus> GetStatusAsync(
        AwsContext aws, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await Task.Run(async () =>
            {
                var result = _factory.GetCredentials(aws);
                if (!result.IsSuccess)
                    return new AwsAuthenticationStatus(AwsAuthenticationState.NotAuthenticated, result.Error.Message);

                var credentials = result.Value;
                if (credentials is SSOAWSCredentials sso)
                    sso.Options.SupportsGettingNewToken = false;

                var snapshot = await credentials.GetCredentialsAsync().WaitAsync(timeout.Token);
                // トークンの存在だけでは期限切れ・失効を判断できないため STS で確認する。
                AWSCredentials fixedCredentials = snapshot.UseToken
                    ? new SessionAWSCredentials(snapshot.AccessKey, snapshot.SecretKey, snapshot.Token)
                    : new BasicAWSCredentials(snapshot.AccessKey, snapshot.SecretKey);
                using var sts = _createSts(fixedCredentials, aws);
                var identity = await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest(), timeout.Token);
                return new AwsAuthenticationStatus(
                    snapshot.UseToken ? AwsAuthenticationState.TemporaryCredentials : AwsAuthenticationState.LongTermCredentials,
                    $"AWS アカウント: {identity.Account}");
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var credentialError = AwsErrors.Classify(ex, FailurePhase.Permission, aws.Profile, isSsoProfile: false);
            return credentialError.Phase == FailurePhase.Credentials
                ? new AwsAuthenticationStatus(AwsAuthenticationState.NotAuthenticated,
                    "資格情報が無効か期限切れです。再ログインしてください。")
                : new AwsAuthenticationStatus(AwsAuthenticationState.CheckFailed,
                    "認証状態を確認できません。通信環境と AWS プロファイルを確認してください。");
        }
    }

    private static ErrorDetail Error(string code, string message) => new(FailurePhase.Credentials, code, message);
}
