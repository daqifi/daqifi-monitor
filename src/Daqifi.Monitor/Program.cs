using Daqifi.Monitor;

var options = MonitorOptions.Parse(args, out var fault);
if (options is null)
{
    Console.Error.WriteLine(fault);
    return 1;
}

if (options.ShowHelp)
{
    Console.WriteLine(MonitorOptions.Help);
    return 0;
}

await using var app = await MonitorApp.CreateAsync(options);
await app.RunAsync();
return 0;
