using System.Text;
using DotNetLab.Bridge;
using DotNetLab.LichessBridge;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spectre.Console;

if (Console.IsOutputRedirected is false)
{
    if (OperatingSystem.IsWindows())
    {
        Console.OutputEncoding = Encoding.UTF8;
    }

    AnsiConsole.Clear();
}

var builder = BridgeConfiguration.CreateApplicationBuilder(args, AppContext.BaseDirectory);

builder.Logging.ClearProviders();
var logFilePath = builder.Configuration["Logging:FilePath"];

if (string.IsNullOrWhiteSpace(logFilePath) is false)
{
    builder.Logging.AddProvider(new FileLoggerProvider(logFilePath));
}

builder.Services.AddSingleton<ILoggerProvider, DashboardLoggerProvider>();
builder.Services.AddLichessBridge(builder.Configuration);
builder.Services.AddSingleton<IStatusDisplay, ConsoleStatusDisplay>();
builder.Services.AddHostedService<ConsoleInputService>();

using var host = builder.Build();
var statusDisplay = host.Services.GetRequiredService<IStatusDisplay>();
statusDisplay.Show("Connecting to Lichess...");

await host.RunAsync();
