using DotNetLab.LichessBridge.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Engine;

public sealed class EngineStartupValidator(IChessEngineFactory engineFactory, ILogger<EngineStartupValidator> logger, IOptions<LichessOptions> lichessOptions, IOptions<AutoBotChallengeOptions> autoChallengeOptions) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Validating chess engine startup and protocol handshake");
        await using var engine = engineFactory.Create();
        await engine.StartAsync(cancellationToken);
        var autoChallenge = autoChallengeOptions.Value;
        var chess960Enabled = lichessOptions.Value.ChallengeFilter.Variants.Contains("chess960", StringComparer.OrdinalIgnoreCase) ||
            autoChallenge.Profiles.Any(profile => profile.Enabled && profile.Variant.Equals("chess960", StringComparison.OrdinalIgnoreCase));

        if (chess960Enabled && engine.SupportsChess960 is false)
        {
            throw new InvalidOperationException("Chess960 is configured. Select an engine that supports it with the configured protocol.");
        }

        await engine.StopAsync(cancellationToken);
        logger.LogInformation("Chess engine startup validation succeeded");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
