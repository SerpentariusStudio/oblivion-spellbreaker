using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spellbreaker.Core;
using Spellbreaker.Service;

// Runs as a Windows Service when installed (UseWindowsService), and as a plain console
// app when launched directly — which is exactly the M1 proof-of-concept harness.
Store.EnsureDataDir();

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "Spellbreaker");
builder.Services.AddHostedService<EnforcerWorker>();
builder.Services.AddHostedService<ControlPipeServer>();

var host = builder.Build();
host.Run();
