using AgentEngineering.Ep15.TicketMcpServer;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentEngineering.Ep15.Tickets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

// 第 15 期：把只读工单查询做成一个本地 MCP Server（stdio）。
// stdout 留给 MCP 协议消息，日志一律写 stderr；客户端可以把 stderr 收集成调用记录。
// --relaxed-json：回包里的中文不转义（SDK 默认转义成 u 加四位十六进制，模型读到的是转义序列，token 更多）。
// 故障注入（只用于演示）：环境变量 TICKET_FAULT，取值见 Tickets/Fault.cs。
Console.OutputEncoding = System.Text.Encoding.UTF8;
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("ticket-server", LogLevel.Information);

builder.Services.AddSingleton(new TicketQueries(TicketQueries.OpenStore()));
builder.Services.AddSingleton(Fault.Parse(Environment.GetEnvironmentVariable("TICKET_FAULT")));
var json = args.Contains("--relaxed-json")
    ? new JsonSerializerOptions(McpJsonUtilities.DefaultOptions) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }
    : null;
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "ticket-server", Version = "1.0.0" })
    .WithStdioServerTransport()
    .WithTools<TicketMcpTools>(json);

await builder.Build().RunAsync();
