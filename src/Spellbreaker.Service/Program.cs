using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spellbreaker.Core;
using Spellbreaker.Service;

// Runs as a Windows Service when installed (UseWindowsService), and as a plain console
// app when launched directly — which is exactly the M1 proof-of-concept harness.
Store.EnsureDataDir();

// One-shot setup mode for install.ps1 -NoPlan: write the plan file with the master switch
// off and exit, without ever starting the enforcer. It has to happen before the service
// runs, because the service seeds an ENABLED default plan the moment it starts and can arm
// it on the same tick. Done here rather than in PowerShell so the file's shape has exactly
// one definition — a hand-rolled plan.json in the installer would silently rot the next
// time PlanState changes. No-ops if a plan already exists; switching a live plan off is
// the plan editor's job, and waits out the 24h delay like any other weakening.
if (args.Contains("--seed-plan-disabled", StringComparer.OrdinalIgnoreCase))
{
    Console.WriteLine(Store.SeedPlanIfMissing(enabled: false)
        ? $"Weekly plan seeded DISABLED at {Constants.PlanFile} — nothing will arm until you enable it."
        : $"A weekly plan already exists at {Constants.PlanFile}; left untouched.");
    return;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "Spellbreaker");
builder.Services.AddHostedService<EnforcerWorker>();
builder.Services.AddHostedService<ControlPipeServer>();

var host = builder.Build();
host.Run();
