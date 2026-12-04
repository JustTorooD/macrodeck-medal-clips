using MacroDeck.Plugin.Hosting;
using MacroDeck.Plugin.Serilog;
using MedalDeck;

var plugin = MacroDeckPlugin.CreatePlugin(args)
    .UseMacroDeckLogging()
    .RegisterIntegration<MedalIntegration>()
    .Build();

await plugin.RunAsync();
