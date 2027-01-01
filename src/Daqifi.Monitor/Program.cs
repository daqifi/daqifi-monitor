using Daqifi.Monitor;
using Daqifi.Monitor.Web;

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

if (options.ShowVersion)
{
    Console.WriteLine(typeof(MonitorOptions).Assembly.GetName().Version!.ToString(3));
    return 0;
}

try
{
    if (options.WebSetup)
    {
        WebApp.SetUp(options, Console.In, Console.Out);
        return 0;
    }

    if (options.AlertSetup)
    {
        await MonitorAlerts.SetUpAsync(options, Console.In, Console.Out);
        return 0;
    }

    if (options.InfluxSetup)
    {
        await InfluxSetup.RunAsync(options, Console.In, Console.Out);
        return 0;
    }

    if (options.MqttSetup)
    {
        await MqttSetup.RunAsync(options, Console.In, Console.Out);
        return 0;
    }

    if (options.LinkTo is not null)
    {
        WebApp.Link(options, Console.In, Console.Out);
        return 0;
    }

    await using var app = options.Web ? WebApp.Create(options) : await MonitorApp.CreateAsync(options);
    await app.RunAsync();
    return 0;
}
catch (MonitorException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
