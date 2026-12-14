using AppDelivery.Infrastructure;

namespace AppDelivery.PolicySimulation;

/// <summary>
/// Claims the oldest waiting simulation, runs it against Intune, and saves the result. One at a time per instance;
/// several instances are safe, since each request is claimed by one. After five failures in a row it pauses five minutes.
/// </summary>
public sealed class SimulationWorker(
    PolicySimulationBook book, PolicySimulator simulator, SimulationState state,
    IConfiguration configuration, ILogger<SimulationWorker> logger) : BackgroundService
{
    private IConfigurationSection Section => configuration.GetSection("PolicySimulation");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!book.Configured)
        {
            state.Note = "ConnectionStrings:Jobs is not set";
            logger.LogWarning("Policy simulation has no shared database (ConnectionStrings:Jobs); nothing will run");
            return;
        }

        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!Section.GetValue("Enabled", true))
                {
                    state.Note = "PolicySimulation:Enabled is off";
                    await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
                    continue;
                }
                state.Note = null;

                if (await book.ClaimAsync(stoppingToken) is not { } work)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
                    continue;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, Section.GetValue("TimeoutMinutes", 10))));
                try
                {
                    logger.LogInformation("Simulating {App} {Version} on {Groups} group(s) for workspace {Workspace}",
                        work.Request.App.Name, work.Request.App.Version, work.Request.Groups.Count, work.Workspace);
                    var result = await simulator.RunAsync(work.Workspace, work.Request, timeout.Token);
                    await book.FinishAsync(work.Id, result, stoppingToken);
                    state.Done++;
                    state.LastResult = $"{work.Request.App.Name}: {result.Verdict} ({result.Seconds:0.#} s)";
                    failures = 0;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    var why = ex is OperationCanceledException ? "It took too long and was stopped."
                        : ex is GraphForbiddenException ? "DAMS isn't allowed to read this from Intune. Check the app registration's permissions."
                        : ex.Message;
                    logger.LogWarning(ex, "Simulation {Id} failed", work.Id);
                    await book.FailAsync(work.Id, why, stoppingToken);
                    state.Failed++;
                    state.LastResult = $"{work.Request.App.Name}: failed";
                    failures++;
                }
                state.LastRun = DateTime.UtcNow;

                if (failures >= 5)
                {
                    state.PausedUntil = DateTime.UtcNow.AddMinutes(5);
                    logger.LogWarning("Five simulations failed in a row; pausing five minutes");
                    await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                    state.PausedUntil = null;
                    failures = 0;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The simulation loop failed; trying again in a minute");
                state.Note = $"loop failed: {ex.Message}";
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }
}
