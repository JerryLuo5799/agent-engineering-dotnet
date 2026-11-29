using System.Text.Json;
using AgentEngineering.SampleData;

namespace AgentEngineering.ModelClient;

/// <summary>
/// 模型端点配置，读取仓库根目录的 model.settings.json（不进版本管理）。
/// 模板见 model.settings.example.json，填写方法见仓库 README。
/// </summary>
public sealed record ModelSettings(string Endpoint, string ApiKey, string Model)
{
    public const string FileName = "model.settings.json";

    public static ModelSettings Load()
    {
        var path = Path.Combine(RepoPaths.Root, FileName);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                $"找不到 {path}。把 model.settings.example.json 复制为 {FileName}，填写 Endpoint、ApiKey 和 Model。");
        }

        var settings = JsonSerializer.Deserialize<ModelSettings>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidOperationException($"{path} 不是有效的 JSON。");

        var missing = new[] { ("Endpoint", settings.Endpoint), ("ApiKey", settings.ApiKey), ("Model", settings.Model) }
            .Where(x => string.IsNullOrWhiteSpace(x.Item2)).Select(x => x.Item1).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"{path} 缺少：{string.Join("、", missing)}。");
        }

        return settings;
    }
}
