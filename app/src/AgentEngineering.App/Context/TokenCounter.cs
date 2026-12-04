using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.ML.Tokenizers;

namespace AgentEngineering.App.Context;

/// <summary>
/// 第 09 期：请求前估算 Token。用的是通用分词器 o200k_base，不是这个模型自己的分词器，
/// 所以只是估算：误差多大，要拿响应里返回的实际用量来核对（见 TokenBudget.Observe）。
/// </summary>
public sealed class TokenCounter
{
    /// <summary>每条消息除了内容，还有角色、分隔符等开销，按 4 个估。</summary>
    public const int PerMessage = 4;

    /// <summary>工具结果统一序列化成紧凑 JSON（中文不转义），发给模型的就是这段文字，估算和发送用同一份。</summary>
    public static readonly JsonSerializerOptions Compact = new(AIJsonUtilities.DefaultOptions)
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Tokenizer _tokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");

    public int Count(string text) => string.IsNullOrEmpty(text) ? 0 : _tokenizer.CountTokens(text);

    public int Count(ChatMessage message) => PerMessage + message.Contents.Sum(c => c switch
    {
        TextContent t => Count(t.Text),
        FunctionCallContent f => Count(f.Name) + Count(JsonSerializer.Serialize(f.Arguments, Compact)),
        FunctionResultContent r => Count(ResultText(r)),
        _ => 0,
    });

    public int Count(IEnumerable<ChatMessage> messages) => messages.Sum(Count);

    /// <summary>工具定义也占输入：名字、说明和参数的 JSON Schema 都会随每次请求发出去。</summary>
    public int Count(IEnumerable<AITool> tools) =>
        tools.OfType<AIFunction>().Sum(f => 8 + Count(f.Name) + Count(f.Description) + Count(f.JsonSchema.GetRawText()));

    public static string ResultText(FunctionResultContent r) =>
        r.Result as string ?? JsonSerializer.Serialize(r.Result, Compact);
}
