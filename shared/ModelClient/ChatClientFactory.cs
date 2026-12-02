using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;

namespace AgentEngineering.ModelClient;

public static class ChatClientFactory
{
    /// <summary>
    /// 按 model.settings.json 创建一个 OpenAI 兼容端点的 IChatClient。
    /// 传入 onHttpExchange 时，每次 HTTP 往返的原始请求体和响应体都会交给它（不含请求头，不会泄露密钥）。
    /// 传入 innerHandler 时，请求不发到网络，交给它处理（例如 shared/Replay 的固定回包）。
    /// </summary>
    public static IChatClient Create(ModelSettings settings, Action<HttpExchange>? onHttpExchange = null, HttpMessageHandler? innerHandler = null)
    {
        var options = new OpenAIClientOptions { Endpoint = new Uri(settings.Endpoint) };
        if (onHttpExchange is not null || innerHandler is not null)
        {
            var handler = innerHandler ?? new HttpClientHandler();
            if (onHttpExchange is not null)
            {
                handler = new CaptureHandler(onHttpExchange) { InnerHandler = handler };
            }

            options.Transport = new HttpClientPipelineTransport(new HttpClient(handler));
        }

        return new OpenAIClient(new ApiKeyCredential(settings.ApiKey), options)
            .GetChatClient(settings.Model)
            .AsIChatClient();
    }

    private sealed class CaptureHandler(Action<HttpExchange> onExchange) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            onExchange(new HttpExchange(request.Method.Method, request.RequestUri?.ToString() ?? "", requestBody,
                (int)response.StatusCode, responseBody));
            return response;
        }
    }
}

public sealed record HttpExchange(string Method, string Url, string RequestBody, int StatusCode, string ResponseBody);
