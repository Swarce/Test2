using Cnr.Core;
using Cnr.Services;

// Standalone host: the same server as a PC process for the dev loop.
// The patched game on a device reaches it through `adb reverse tcp:15030 tcp:15030` (and tcp:20013 for KBE).

var settings = new ServerSettings { DataDir = Path.Combine(Environment.CurrentDirectory, "cnr-data") };
for (var i = 0; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
    switch (args[i])
    {
        case "--port": settings.HttpPort = int.Parse(Next()); break;
        case "--kbe-port": settings.KbePort = int.Parse(Next()); break;
        case "--data": settings.DataDir = Path.GetFullPath(Next()); break;
        case "--status-interval": settings.StatusIntervalSeconds = int.Parse(Next()); break;
        case "--debug": Log.MinLevel = LogLevel.Debug; break;
        case "-h" or "--help":
            Console.WriteLine("cnr-server [--port 15030] [--kbe-port 20013] [--data DIR] [--status-interval SECONDS] [--debug]");
            return 0;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}

Log.Open(settings.LogDir);
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Log.Error("crash", $"unhandled exception: {e.ExceptionObject}");
};

await using var server = new GameServer(settings);
server.Start();

var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
await done.Task;
Log.Info("server", "shutting down");
return 0;
