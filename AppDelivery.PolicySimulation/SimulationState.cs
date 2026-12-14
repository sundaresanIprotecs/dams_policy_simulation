namespace AppDelivery.PolicySimulation;

/// <summary>How the service is doing, for /health. No content, no keys.</summary>
public sealed class SimulationState
{
    public DateTime? LastRun { get; set; }
    public string? LastResult { get; set; }
    public int Done { get; set; }
    public int Failed { get; set; }
    public DateTime? PausedUntil { get; set; }
    public string? Note { get; set; }
}
