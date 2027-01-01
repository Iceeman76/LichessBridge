using System.Text;
using DotNetLab.Bridge;
using DotNetLab.LichessBridge;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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

try
{
    using var host = builder.Build();
    var statusDisplay = host.Services.GetRequiredService<IStatusDisplay>();
    statusDisplay.Show("Connecting to Lichess...");
    await host.RunAsync();

    return 0;
}
catch (OptionsValidationException exception)
{
    return ReportConfigurationErrors([exception]);
}
catch (AggregateException exception) when (exception.Flatten().InnerExceptions.All(error => error is OptionsValidationException))
{
    return ReportConfigurationErrors(exception.Flatten().InnerExceptions.Cast<OptionsValidationException>());
}

static int ReportConfigurationErrors(IEnumerable<OptionsValidationException> exceptions)
{
    Console.Error.WriteLine("Configuration is invalid. Check appsettings.json and appsettings.Local.json.");

    foreach (var failure in exceptions.SelectMany(exception => exception.Failures))
    {
        Console.Error.WriteLine($"- {failure}");
    }

    return 1;
}
