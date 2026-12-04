using Microsoft.Extensions.AI;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace AgentEngineering.App.Tools;

/// <summary>
/// 第 11、12 期：在本机跑的 embedding：bge-small-zh-v1.5（ONNX 量化版，512 维）。
/// 模型服务没有 embedding 接口，所以放在本机算；对外还是 Microsoft.Extensions.AI 的 IEmbeddingGenerator，
/// 换成远程的 embedding 服务时，调用方不用改。模型文件不进仓库，放在 .data/models/bge-small-zh-v1.5/（下载命令见第 12 期 README）。
/// </summary>
public sealed class LocalEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>bge 中文模型建议：短查询去找相关段落时，查询前面加这句说明；被检索的内容不加。</summary>
    public const string QueryPrefix = "为这个句子生成表示以用于检索相关文章：";

    private readonly InferenceSession _session;
    private readonly BertTokenizer _tokenizer;

    public LocalEmbeddings(string modelDirectory)
    {
        _session = new InferenceSession(Path.Combine(modelDirectory, "model_quantized.onnx"));
        _tokenizer = BertTokenizer.Create(Path.Combine(modelDirectory, "vocab.txt"), new BertOptions { LowerCaseBeforeTokenization = false });
    }

    public static string DefaultDirectory => Path.Combine(AgentEngineering.SampleData.RepoPaths.Root, ".data", "models", "bge-small-zh-v1.5");

    /// <summary>模型文件在不在。没有时 app 不注册 search_docs，并打印下载提示。</summary>
    public static bool Exists(string? directory = null)
    {
        directory ??= DefaultDirectory;
        return File.Exists(Path.Combine(directory, "model_quantized.onnx")) && File.Exists(Path.Combine(directory, "vocab.txt"));
    }

    public const string DownloadHint = """
        没有找到 embedding 模型（.data/models/bge-small-zh-v1.5/），search_docs 工具未注册。下载（约 24 MB）：
          mkdir -p .data/models/bge-small-zh-v1.5 && cd .data/models/bge-small-zh-v1.5
          for f in onnx/model_quantized.onnx vocab.txt; do curl -sLO https://huggingface.co/Xenova/bge-small-zh-v1.5/resolve/main/$f; done
        （onnx/model_quantized.onnx 下载后要放在 model_quantized.onnx 这个文件名下）
        """;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var text in values)
        {
            result.Add(new Embedding<float>(Embed(text)));
        }

        return Task.FromResult(result);
    }

    private float[] Embed(string text)
    {
        var ids = _tokenizer.EncodeToIds(text).Take(512).Select(i => (long)i).ToArray();   // 自动加 [CLS] … [SEP]
        var shape = new[] { 1, ids.Length };
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(Enumerable.Repeat(1L, ids.Length).ToArray(), shape)),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[ids.Length], shape)),
        };
        using var outputs = _session.Run(inputs);
        var hidden = outputs.First().AsTensor<float>();   // [1, 长度, 512]
        var dim = hidden.Dimensions[2];
        var vector = new float[dim];
        for (var i = 0; i < dim; i++)
        {
            vector[i] = hidden[0, 0, i];   // bge 取 [CLS] 位置的向量
        }

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        for (var i = 0; i < dim; i++)
        {
            vector[i] /= norm;
        }

        return vector;
    }

    /// <summary>两个向量都已经归一化，点积就是余弦相似度。</summary>
    public static float Similarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var sum = 0f;
        for (var i = 0; i < a.Length; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() => _session.Dispose();
}
