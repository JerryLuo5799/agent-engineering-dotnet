using System.Net;
using System.Text;

namespace AgentEngineering.Replay;

/// <summary>
/// 固定回包：按顺序返回事先录下的模型 HTTP 响应体，不访问网络。
/// 模型那一侧固定下来，应用这一侧（工具执行、校验、Run 记录）照常真实运行，演示每次都能复现。
/// </summary>
public sealed class ReplayHandler(IReadOnlyList<string> responseBodies) : HttpMessageHandler
{
    private int _next;

    /// <summary>从一次 Run 的目录读取录下的响应体（http-01-response.json、http-02-response.json……）。</summary>
    public static ReplayHandler FromRunDirectory(string runDirectory)
    {
        var files = Directory.GetFiles(runDirectory, "http-*-response.json").Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"{runDirectory} 里没有录下的模型响应（http-NN-response.json）。");
        }

        return new ReplayHandler(files.Select(File.ReadAllText).ToList());
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_next >= responseBodies.Count)
        {
            throw new InvalidOperationException($"固定回包只有 {responseBodies.Count} 条，应用发出了第 {_next + 1} 次请求。");
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBodies[_next++], Encoding.UTF8, "application/json"),
        });
    }
}
