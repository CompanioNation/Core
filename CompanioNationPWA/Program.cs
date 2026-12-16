using CompanioNation.Shared;
using CompanioNationPWA;
using CompanioNationPWA.Services;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.Logging;


var builder = WebAssemblyHostBuilder.CreateDefault(args);

// Register the CompanioNationSignalRClient as a singleton
builder.Services.AddSingleton<ICompanioNationSignalRClient, CompanioNationSignalRClient>();

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.AddSingleton<CultureService>();
builder.Services.AddSingleton<TabDataCache>();
builder.Services.AddSingleton<TabCachePreloader>();
builder.Services.AddSingleton<InFlightCacheWriter>();

// Forward framework-level Error/Critical logs to the server via SignalR.
// This catches unhandled exceptions that show #blazor-error-ui but bypass ErrorBoundary.
builder.Services.AddSingleton<ILoggerProvider, SignalRLoggerProvider>();

var host = builder.Build();

// Initialize culture from localStorage or browser auto-detection before rendering
var cultureService = host.Services.GetRequiredService<CultureService>();
await cultureService.InitializeCultureAsync();

await host.RunAsync();
