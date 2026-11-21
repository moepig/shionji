using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Shionji.Infrastructure.Aws;

/// <summary>AWS が既定のブラウザをこの端末へリダイレクトするまで待つ。</summary>
internal sealed class LoginCallback : IDisposable
{
    private readonly HttpListener _listener = new();
    public Uri RedirectUri { get; }

    public LoginCallback()
    {
        // HTTP.sys へ直接登録して、空きポートの確認と確保の間に競合を作らない。
        for (var attempt = 0; ; attempt++)
        {
            var port = RandomNumberGenerator.GetInt32(49152, 65536);
            var origin = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(origin);
            try
            {
                _listener.Start();
                RedirectUri = new Uri(origin + "oauth/callback");
                return;
            }
            catch (HttpListenerException ex) when (ex.NativeErrorCode == 183 && attempt < 9)
            {
                _listener.Close();
                _listener = new HttpListener();
            }
            catch
            {
                _listener.Close();
                throw;
            }
        }
    }

    public async Task<string?> ReceiveAsync(string state, CancellationToken cancellationToken)
    {
        while (true)
        {
            var context = await _listener.GetContextAsync().WaitAsync(cancellationToken);
            var request = context.Request;
            using var response = context.Response;
            if (!IPAddress.IsLoopback(request.RemoteEndPoint.Address) || request.HttpMethod != "GET"
                || request.Url?.AbsolutePath != RedirectUri.AbsolutePath)
            {
                response.StatusCode = 404;
                continue;
            }

            var returnedState = request.QueryString["state"];
            var error = request.QueryString["error"];
            // AWS は承認エラーでは state を省略することがある。コード交換には一致を必須とする。
            if (returnedState != state && !(returnedState is null && error is not null))
            {
                response.StatusCode = 400;
                continue;
            }

            var code = error is null && request.QueryString.GetValues("code") is [var value]
                && !string.IsNullOrWhiteSpace(value) ? value : null;
            var message = code is null
                ? "AWS の承認を受けられませんでした。このタブを閉じて Shionji に戻ってください。"
                : "AWS からの応答を受け取りました。このタブを閉じて Shionji で結果を確認してください。";
            var body = Encoding.UTF8.GetBytes(message);
            response.ContentType = "text/plain; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.ContentLength64 = body.Length;
            await response.OutputStream.WriteAsync(body, cancellationToken);
            return code;
        }
    }

    public void Dispose() => _listener.Close();
}
