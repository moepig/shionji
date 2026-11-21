using Amazon.Runtime.CredentialManagement;
using Amazon.Runtime.Internal.Util;
using Shionji.Domain.Resolution;
using Shionji.Domain.ValueObjects;

namespace Shionji.Infrastructure.Aws;

internal sealed class LoginProfileStore(string credentialsPath, string configPath, CredentialProfileStoreChain chain)
{
    private static readonly HashSet<string> OtherCredentialKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "aws_access_key_id", "aws_secret_access_key", "aws_session_token", "credential_process",
        "role_arn", "web_identity_token_file", "source_profile", "credential_source",
        "sso_session", "sso_start_url", "sso_account_id", "sso_role_name",
    };

    public ErrorDetail? CheckOrUpdate(AwsContext aws, string? loginSession = null)
    {
        var name = aws.Profile.Value;
        if (name.Any(char.IsControl) || name.IndexOfAny(['[', ']']) >= 0)
            return new(FailurePhase.Credentials, "InvalidProfileName", "プロファイル名には制御文字や角括弧を使えません。");

        var config = new ProfileIniFile(configPath, name != "default");
        foreach (var file in new[] { new ProfileIniFile(credentialsPath, false), config })
        {
            if (!file.TryGetSection(name, false, false, out var properties, out _))
                continue;
            if (properties.Keys.Any(OtherCredentialKeys.Contains))
                return Incompatible();
            if (loginSession is not null && properties.TryGetValue("login_session", out var existing)
                && existing != loginSession)
                return new(FailurePhase.Credentials, "DifferentLoginSession",
                    "このプロファイルは別のユーザーまたはロールに紐づいています。元のユーザーでログインするか、別のプロファイル名を指定してください。");
        }

        // Windows の SDK ストアに同名の資格情報がある場合も上書きしない。
        if (chain.TryGetProfile(name, out var stored) && stored.CanCreateAWSCredentials
            && string.IsNullOrEmpty(stored.Options.LoginSession))
            return Incompatible();
        if (loginSession is null)
            return null;

        var hasSection = config.TryGetSection(name, false, false, out var current, out _);
        var changes = new SortedDictionary<string, string> { ["login_session"] = loginSession };
        if (!hasSection || !current.ContainsKey("region"))
            changes["region"] = aws.Region.Value;
        if (!hasSection)
            config.EnsureSectionExists(name == "default" ? name : $"profile {name}");
        config.EditSection(name, changes);
        // SDK は読み込み後にファイルが変更されていれば書き込みを中止する。
        config.Persist();
        return null;
    }

    private static ErrorDetail Incompatible() => new(FailurePhase.Credentials, "IncompatibleProfile",
        "このプロファイルには別方式の資格情報が設定されています。SSO は「SSO ログイン」を使い、コンソール認証には専用のプロファイル名を指定してください。");
}
