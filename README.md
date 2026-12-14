# Policy simulation

Answers the policy simulation requests the API saves (`/policy-simulation/runs`). For each one it reads the
target devices, their groups and the Intune policies that reach them, checks each policy against the app,
and saves per device: ready, at risk, blocked or won't install. Reads Intune only, never changes it.

- Port **5059**, health only: `GET /health`
- Shared database: `ConnectionStrings__Jobs` (same as the API and worker). Table `policy_simulations`.
- Intune credentials come from the workspace settings in that database, like the worker.
- Several copies are safe: each request is claimed by one.

## Settings (appsettings.json)

| Key | Default | |
|---|---|---|
| `PolicySimulation:Enabled` | `true` | Off: requests wait, Intune isn't read. |
| `PolicySimulation:TimeoutMinutes` | `10` | A run longer than this is saved as failed. |

## Install (Windows service)

```powershell
dotnet publish AppDelivery.PolicySimulation -c Release -o C:\dams\policysimulation
nssm install DamsPolicySimulation C:\dams\policysimulation\AppDelivery.PolicySimulation.exe
nssm set DamsPolicySimulation AppDirectory C:\dams\policysimulation
nssm set DamsPolicySimulation AppEnvironmentExtra ConnectionStrings__Jobs=<shared connection string>
nssm start DamsPolicySimulation
```

Check: `Invoke-RestMethod http://localhost:5059/health`

## Graph permissions

Already granted for DAMS: `DeviceManagementManagedDevices.Read.All`, `DeviceManagementConfiguration.Read.All`,
`Group.Read.All`. Nothing new.
