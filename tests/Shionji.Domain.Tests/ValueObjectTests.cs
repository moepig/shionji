using Shionji.Domain.ValueObjects;

namespace Shionji.Domain.Tests;

public class DatabaseUserNameTests
{
    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("app\nuser")]
    [Arguments("app\0user")]
    public async Task 空欄と制御文字は受け付けない(string value) =>
        await Assert.That(DatabaseUserName.Create(value).IsFailure).IsTrue();

    [Test]
    public async Task 前後の空白だけを除き大文字小文字を保持する() =>
        await Assert.That(DatabaseUserName.Create(" App_User ").Value.Value).IsEqualTo("App_User");
}

public class PortTests
{
    [Test]
    [Arguments(1)]
    [Arguments(5432)]
    [Arguments(65535)]
    public async Task 有効な範囲のポートを作成できる(int value)
    {
        var result = Port.Create(value);
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Value.Value).IsEqualTo(value);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(65536)]
    public async Task 範囲外のポートは失敗する(int value)
    {
        var result = Port.Create(value);
        await Assert.That(result.IsFailure).IsTrue();
    }
}

public class HostNameTests
{
    [Test]
    [Arguments("db.example.internal")]
    [Arguments("10.0.12.34")]
    [Arguments("  trimmed.example.com  ")]
    public async Task 有効なホスト名を作成できる(string value)
    {
        var result = HostName.Create(value);
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Value.Value).IsEqualTo(value.Trim());
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("has space.example.com")]
    public async Task 不正なホスト名は失敗する(string value)
    {
        var result = HostName.Create(value);
        await Assert.That(result.IsFailure).IsTrue();
    }
}

public class ConfigNameTests
{
    [Test]
    public async Task 空の設定名は失敗する()
    {
        await Assert.That(ConfigName.Create("").IsFailure).IsTrue();
        await Assert.That(ConfigName.Create(new string('a', 65)).IsFailure).IsTrue();
        await Assert.That(ConfigName.Create("api-db").IsSuccess).IsTrue();
    }
}

public class AwsRegionTests
{
    [Test]
    [Arguments("ap-northeast-1")]
    [Arguments("us-east-1")]
    public async Task 有効なリージョンを作成できる(string value)
    {
        await Assert.That(AwsRegion.Create(value).IsSuccess).IsTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("AP-NORTHEAST-1")]
    [Arguments("ap northeast")]
    public async Task 不正なリージョンは失敗する(string value)
    {
        await Assert.That(AwsRegion.Create(value).IsFailure).IsTrue();
    }
}

public class InstanceIdTests
{
    [Test]
    [Arguments("i-0123456789abcdef0")]
    [Arguments("i-12345678")]
    public async Task 有効なインスタンスIDを作成できる(string value)
    {
        await Assert.That(InstanceId.Create(value).IsSuccess).IsTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("i-XYZ")]
    [Arguments("instance-1")]
    public async Task 不正なインスタンスIDは失敗する(string value)
    {
        await Assert.That(InstanceId.Create(value).IsFailure).IsTrue();
    }
}

public class SsmTargetIdTests
{
    [Test]
    public async Task EC2インスタンスのターゲットはインスタンスIDそのもの()
    {
        var target = SsmTargetId.ForInstance(TestData.Instance("i-0123456789abcdef0"));
        await Assert.That(target.Value).IsEqualTo("i-0123456789abcdef0");
    }

    [Test]
    public async Task ECSタスクのターゲットは規定の形式になる()
    {
        var target = SsmTargetId.ForEcsTask(TestData.Cluster("prod"), "task123", "runtime456");
        await Assert.That(target.Value).IsEqualTo("ecs:prod_task123_runtime456");
    }
}

public class GeneratedConnectionTests
{
    [Test]
    public async Task 接続先の空白と長さとポート範囲を検証する()
    {
        var random = new Random(5432);
        int[] boundaries = [0, 1, 252, 253, 254];
        int[] ports = [int.MinValue, -1, 0, 1, 65535, 65536, int.MaxValue];
        for (var i = 0; i < 512; i++)
        {
            var length = i < boundaries.Length ? boundaries[i] : random.Next(260);
            var host = new string((char)random.Next('a', 'z' + 1), length);
            var embeddedSpace = i >= boundaries.Length && length > 1 && random.Next(2) == 0;
            if (embeddedSpace)
                host = host.Insert(random.Next(1, length), "\u3000");

            var result = HostName.Create($"\t{host} \r\n");
            await Assert.That(result.IsSuccess).IsEqualTo(!embeddedSpace && length is > 0 and <= 253);
            if (result.IsSuccess)
                await Assert.That(result.Value.ToString()).IsEqualTo(host);

            var number = i < ports.Length ? ports[i] : random.Next(-1000, 70000);
            var port = Port.Create(number);
            await Assert.That(port.IsSuccess).IsEqualTo(number > 0 && number <= ushort.MaxValue);
            if (port.IsSuccess)
                await Assert.That(port.Value.ToString()).IsEqualTo(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
