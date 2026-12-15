using AppDelivery.Application;
using AppDelivery.Domain;
using AppDelivery.Infrastructure;

namespace AppDelivery.PolicySimulation;

/// <summary>
/// Claims the oldest waiting simulation, runs it against Intune, and saves the result. One at a time per instance;
/// several instances are safe, since each request is claimed by one. After five failures in a row it pauses five minutes.
/// </summary>
public sealed class SimulationWorker(
    PolicySimulationBook book, PolicySimulator simulator, SimulationState state, IActivityStore activity, ITenantContext tenant,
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

                // Intune and the tenant's database are read for this request's tenant (its workspace).
                tenant.TenantId = work.Workspace;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, Section.GetValue("TimeoutMinutes", 10))));
                try
                {
                    logger.LogInformation("Simulating {App} {Version} on {Groups} group(s) for workspace {Workspace}",
                        work.Request.App.Name, work.Request.App.Version, work.Request.Groups.Count, work.Workspace);
                    var result = await simulator.RunAsync(work.Workspace, work.Request, timeout.Token);
                    await book.FinishAsync(work.Id, result, stoppingToken);
                    await RecordAsync(work.Workspace, work.Id, work.Request, KindOf(result.Readiness), Said(result), stoppingToken);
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
                    await RecordAsync(work.Workspace, work.Id, work.Request, ActivityKind.SimulationInconclusive,
                        $"Policy simulation failed: {why}", stoppingToken);
                    state.Failed++;
                    state.LastResult = $"{work.Request.App.Name}: failed";
                    failures++;
                }
                finally
                {
                    tenant.TenantId = Guid.Empty;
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

    private static string KindOf(string readiness) => readiness switch
    {
        PolicySimulator.Ready => ActivityKind.SimulationReady,
        PolicySimulator.Inconclusive => ActivityKind.SimulationInconclusive,
        _ => ActivityKind.SimulationWarnings,
    };

    private static string Said(SimulationResult result) => result.Readiness switch
    {
        PolicySimulator.Ready => $"Policy simulation: ready. {result.Summary}",
        PolicySimulator.NotReady => $"Policy simulation: blocked. {result.Summary}",
        PolicySimulator.Inconclusive => $"Policy simulation: inconclusive. {result.Summary}",
        _ => $"Policy simulation: ready with warnings. {result.Summary}",
    };

    /// <summary>The outcome in the activity log: the audit record, and a notification for those who need to act.</summary>
    private async Task RecordAsync(Guid workspace, Guid run, SimulationRequest request, string kind, string detail, CancellationToken ct)
    {
        try
        {
            await activity.RecordAsync(new ActivityEvent
            {
                WorkspaceId = workspace,
                Kind = kind,
                App = request.App.Name,
                Version = request.App.Version,
                Detail = detail,
                Reference = run,
            }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The run is saved either way; a missing log line never fails it.
            logger.LogWarning(ex, "Could not record simulation {Id} in the activity log", run);
        }
    }
}
