using AppDelivery.Application;
using AppDelivery.Infrastructure;
using AppDelivery.PolicySimulation;
using Serilog;

// ============================================================================
// Policy simulation: answers the simulation requests the API saves in the shared database. For each, it reads the
// target devices, their groups and every Intune policy that reaches them (App Control, AppLocker, attack surface
// reduction, firewall, script policy), checks each against the app, and saves per device whether the install is
// ready, at risk, blocked or won't install. Reads Intune only. Its own process, so heavy Intune reads never slow the
// screens. Several instances are safe: each request is claimed by one. Port 5059, health only.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls(Health.Url(builder.Configuration, 5059));

builder.Logging.ClearProviders();

var logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "policy-simulation")
    .Enrich.WithProperty("Host", Environment.MachineName)
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .WriteTo.File("logs/policysimulation-.txt", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7, buffered: true, flushToDiskInterval: TimeSpan.FromSeconds(10))
    .CreateLogger();

Log.Logger = logger;
builder.Logging.AddSerilog(logger);

// Workspace settings and the Intune credentials, the same as the worker reads them.
builder.Services.AddAppDeliveryStores(builder.Configuration);
builder.Services.AddAppDeliveryIntune(builder.Configuration);

builder.Services.AddSingleton<PolicySimulationBook>();
builder.Services.AddSingleton<PolicySimulator>();
builder.Services.AddSingleton<SimulationState>();
builder.Services.AddHostedService<SimulationWorker>();

var app = builder.Build();

// Health: whether there is a database, whether it's on, and how the last runs went.
app.MapGet("/health", async (SimulationState state, PolicySimulationBook book, IConfiguration configuration, CancellationToken ct) =>
{
    var on = configuration.GetSection("PolicySimulation").GetValue("Enabled", true);
    var checks = new List<Check>
    {
        new("database", book.Configured, book.Configured ? "shared database set" : "ConnectionStrings:Jobs is not set"),
        new("enabled", true, on ? "on" : "off (PolicySimulation:Enabled)"),
        new("paused", state.PausedUntil is null, state.PausedUntil is { } until ? $"after five failures, until {until:u}" : "no"),
        new("last run", true, state.LastRun is { } at ? $"{at:u}: {state.LastResult}" : "none yet"),
        new("since start", true, $"{state.Done} done, {state.Failed} failed"),
    };
    if (book.Configured)
    {
        try { checks.Add(new Check("waiting", true, $"{await book.WaitingAsync(ct)} waiting or running")); }
        catch (Exception ex) { checks.Add(new Check("waiting", false, ex.Message)); }
    }
    if (state.Note is { } note) checks.Add(new Check("note", false, note));
    var (status, body) = Health.Report("policy-simulation", checks);
    return Results.Json(body, statusCode: status);
}).AllowAnonymous();

Log.Information("Policy simulation is starting on {Host}", Environment.MachineName);

try
{
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Policy simulation stopped unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}
