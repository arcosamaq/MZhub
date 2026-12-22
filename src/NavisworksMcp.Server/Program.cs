using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NavisworksMcp.Server;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
// STDOUT carries the protocol, so every log line goes to STDERR.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton<BridgeClient>().AddSingleton<JobStore>().AddSingleton<PlanStore>();
builder.Services.AddMcpServer(o =>
{
    o.ServerInfo = new() { Name = "navisworks-mcp", Version = typeof(BridgeClient).Assembly.GetName().Version!.ToString(3) };
    o.ServerInstructions = """
        Controls the Autodesk Navisworks project that is open on this computer.
        Only report an operation as done when its tool succeeded. An error code of timeout_outcome_unknown or not_verified means exactly that: check the model before repeating.
        Refer to sets, tests and viewpoints by GUID, 'Folder/Name' path, or unique name. Property names vary by project, so look them up with get_element_properties before building searches.
        Running a clash test and reading its stored results are different tools. Show previews to the user and get approval before creating planned tests, deleting, or overwriting files.
        """;
}).WithStdioServerTransport()
  .WithTools<ConnectionTools>(Json.Options).WithTools<DocumentTools>(Json.Options).WithTools<SetTools>(Json.Options)
  .WithTools<ClashTools>(Json.Options).WithTools<ExcelTools>(Json.Options).WithTools<ResultTools>(Json.Options).WithTools<ViewpointTools>(Json.Options);
await builder.Build().RunAsync();
