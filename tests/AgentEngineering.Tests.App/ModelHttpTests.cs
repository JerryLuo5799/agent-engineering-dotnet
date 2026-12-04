using System.Net;
using System.Text;
using AgentEngineering.App.Agent;

namespace AgentEngineering.Tests.App;

/// <summary>模型端点有限流（429 等一等再试）和原始 HTTP 存档（边转发边记录，不破坏流式）。</summary>
public class ModelHttpTests
{
    private sealed class FakeHandler(Func<int, HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            return respond(Bodies.Count, request, body);
        }
    }

    [Fact]
    public async Task RetriesAfter429WithTheSameRequestBodyAndNeverRunsTwoAtOnce()
    {
        var inner = new FakeHandler((n, _, _) => n < 3
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") });
        var waits = new List<string>();
        using var http = new HttpClient(new RateLimitRetryHandler(waits.Add, TimeSpan.FromMilliseconds(10)) { InnerHandler = inner });

        var response = await http.PostAsync("http://model.test/v1/chat/completions", new StringContent("{\"messages\":[\"你好\"]}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Bodies.Count);
        Assert.All(inner.Bodies, b => Assert.Equal("{\"messages\":[\"你好\"]}", b));   // 重试时请求体原样重发
        Assert.Equal(2, waits.Count);
        Assert.Contains("429", waits[0]);
    }

    [Fact]
    public async Task GivesUpAfterTheMaximumAttemptsAndReturnsThe429()
    {
        var inner = new FakeHandler((_, _, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        using var http = new HttpClient(new RateLimitRetryHandler(null, TimeSpan.FromMilliseconds(1)) { InnerHandler = inner });

        var response = await http.PostAsync("http://model.test/x", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(5, inner.Bodies.Count);
    }

    [Fact]
    public async Task CaptureRecordsTheStreamedBodyWhileItPassesThrough()
    {
        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n\ndata: [DONE]\n\n";
        var inner = new FakeHandler((_, _, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        });
        (string Request, string Response, bool Streamed)? captured = null;
        using var http = new HttpClient(new TeeCaptureHandler((req, res, streamed) => captured = (req, res, streamed)) { InnerHandler = inner });

        using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, "http://model.test/x") { Content = new StringContent("{\"stream\":true}") },
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Null(captured);   // 还没读，没有存档
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(sse, text);                    // 读到的和原来一样
        Assert.NotNull(captured);
        Assert.Equal(sse, captured!.Value.Response);
        Assert.Equal("{\"stream\":true}", captured.Value.Request);
        Assert.True(captured.Value.Streamed);
    }

    [Fact]
    public async Task AppRunSavesHttpFilesNextToTheEvents()
    {
        var dir = Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N"));
        var run = new AppRun(dir);
        run.SaveHttp("{\"a\":1}", "data: x\n\n", streamed: true);
        run.SaveHttp("{\"b\":2}", "{\"c\":3}", streamed: false);
        run.Emit(EventTypes.RunStarted, new { question = "q" });

        Assert.True(File.Exists(Path.Combine(run.Directory, "http-01-request.json")));
        Assert.Equal("data: x\n\n", File.ReadAllText(Path.Combine(run.Directory, "http-01-response.sse")));
        Assert.True(File.Exists(Path.Combine(run.Directory, "http-02-response.json")));
        Assert.True(File.Exists(Path.Combine(run.Directory, "events.jsonl")));
    }
}
