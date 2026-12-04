using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentEngineering.App.TicketServer;
using AgentEngineering.App.Tickets;
using AgentEngineering.SampleData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

// 第 15 期：把只读工单查询做成本地 MCP Server（stdio）。
// stdout 留给 MCP 协议消息，日志一律写 stderr，客户端可以把 stderr 收集成调用记录。
// --relaxed-json：回包里的中文不转义（SDK 默认转义成 \uXXXX，模型读到转义序列，token 更多）。
// --today yyyy-MM-dd：和 app 用同一个「今天」；--db 路径：和 app 用同一个工单库（只读查询）。
// 故障注入（只用于演示和测试）：环境变量 TICKET_FAULT，取值见 TicketQueries.cs 里的 Fault。
Console.OutputEncoding = System.Text.Encoding.UTF8;

string? Option(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();

var today = Option("--today") is { } t ? DateOnly.Parse(t, CultureInfo.InvariantCulture) : DateOnly.FromDateTime(DateTime.Today);
var store = Option("--db") is { } db ? new TicketStore(db) : new TicketStore();

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("ticket-server", LogLevel.Information);

builder.Services.AddSingleton(new TicketQueries(store, today));
builder.Services.AddSingleton(Fault.Parse(Environment.GetEnvironmentVariable("TICKET_FAULT")));
var json = args.Contains("--relaxed-json")
    ? new JsonSerializerOptions(McpJsonUtilities.DefaultOptions) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }
    : null;
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "ticket-server", Version = "1.0.0" })
    .WithStdioServerTransport()
    .WithTools<TicketMcpTools>(json);

await builder.Build().RunAsync();
