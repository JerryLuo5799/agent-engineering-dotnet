using System.Net;
using AgentEngineering.ModelClient;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Agent;

/// <summary>
/// 创建一次 Run 用的模型客户端：原始 HTTP 往返存进这次 Run 的目录（第 01 期），遇到 429 等一等再试。
/// 存档不能像 shared 的 CaptureHandler 那样先把响应读完再交出去——那样流式输出（第 06 期）会变成一次性到达，
/// 所以这里换成边转发边记录的版本。
/// </summary>
public static class ModelHttp
{
    public static IChatClient CreateClient(ModelSettings settings, AppRun run, Action<string>? log = null)
    {
        var retry = new RateLimitRetryHandler(log) { InnerHandler = new HttpClientHandler() };
        var capture = new TeeCaptureHandler(run.SaveHttp) { InnerHandler = retry };
        return ChatClientFactory.Create(settings, onHttpExchange: null, innerHandler: capture);
    }
}

/// <summary>模型端点有限流：遇到 429 按 Retry-After（没有就指数退避）等待后重试，总共最多等约 80 秒。</summary>
public sealed class RateLimitRetryHandler(Action<string>? log = null, TimeSpan? firstWait = null) : DelegatingHandler
{
    private const int MaxAttempts = 5;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[]? body = null;
        if (request.Content is not null)
        {
            body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        }

        for (var attempt = 1; ; attempt++)
        {
            using var attemptRequest = Clone(request, body);
            var response = await base.SendAsync(attemptRequest, cancellationToken);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= MaxAttempts)
            {
                return response;
            }

            var wait = response.Headers.RetryAfter?.Delta
                       ?? TimeSpan.FromSeconds((firstWait ?? TimeSpan.FromSeconds(5)).TotalSeconds * Math.Pow(2, attempt - 1));
            wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, 40));
            response.Dispose();
            log?.Invoke($"模型端点返回 429，等待 {wait.TotalSeconds:0} 秒后重试（第 {attempt} 次）");
            await Task.Delay(wait, cancellationToken);
        }
    }

    private static HttpRequestMessage Clone(HttpRequestMessage source, byte[]? body)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri) { Version = source.Version };
        foreach (var header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (body is not null)
        {
            clone.Content = new ByteArrayContent(body);
            foreach (var header in source.Content!.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return clone;
    }
}

/// <summary>边转发边记录：响应体一边交给调用方读，一边攒下来，读完（或关闭）时交给存档回调。</summary>
public sealed class TeeCaptureHandler(Action<string, string, bool> onExchange) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var requestBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var response = await base.SendAsync(request, cancellationToken);
        var streamed = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
        var original = response.Content;
        var tee = new TeeStream(await original.ReadAsStreamAsync(cancellationToken), text => onExchange(requestBody, text, streamed));
        var content = new StreamContent(tee);
        foreach (var header in original.Headers)
        {
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = content;
        return response;
    }

    private sealed class TeeStream(Stream inner, Action<string> onComplete) : Stream
    {
        private readonly MemoryStream _copy = new();
        private bool _done;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            Record(buffer.AsSpan(offset, n));
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            Record(buffer.Span[..n]);
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void Record(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > 0)
            {
                _copy.Write(bytes);
            }
            else
            {
                Complete();
            }
        }

        private void Complete()
        {
            if (_done)
            {
                return;
            }

            _done = true;
            onComplete(System.Text.Encoding.UTF8.GetString(_copy.ToArray()));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Complete();
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
