using Cnr.Core;
using Cnr.Services;

// Standalone host: the same server as a PC process for the dev loop.
// The patched game on a device reaches it through `adb reverse tcp:15030 tcp:15030` (and tcp:20013 for KBE).

var settings = new ServerSettings { DataDir = Path.Combine(Environment.CurrentDirectory, "cnr-data") };
static int Port(string s) => int.TryParse(s, out var p) && p is > 0 and < 65536 ? p : throw new ArgumentException($"'{s}' is not a port number");
try
{
for (var i = 0; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
    switch (args[i])
    {
        case "--port": settings.HttpPort = Port(Next()); break;
        case "--kbe-port": settings.KbePort = Port(Next()); break;
        case "--data": settings.DataDir = Path.GetFullPath(Next()); break;
        case "--status-interval":
            settings.StatusIntervalSeconds = int.TryParse(Next(), out var sec) && sec > 0 ? sec : throw new ArgumentException("--status-interval needs a positive number of seconds");
            break;
        case "--game": settings.GameApk = Path.GetFullPath(Next()); break;
        case "--debug": Log.MinLevel = LogLevel.Debug; break;
        case "-h" or "--help":
            Console.WriteLine("cnr-server [--port 15030] [--kbe-port 20013] [--data DIR] [--game GAME.xapk|.apk] [--status-interval SECONDS] [--debug]");
            return 0;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}
}
catch (ArgumentException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}

// Game config (online features) from the player's own copy: --game, else CNR_XAPK; read at runtime, never copied.
settings.GameApk ??= Cnr.Services.Online.Config.ApkLocator.FromEnvironment();
Log.Open(settings.LogDir);
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Log.Error("crash", $"unhandled exception: {e.ExceptionObject}");
};

await using var server = new GameServer(settings);
try { server.Start(); }
catch (Exception e) when (e is InvalidOperationException or System.Net.Sockets.SocketException)
{
    Log.Error("server", $"cannot start: {e.Message}. Is another cnr-server (or something else) using port {settings.HttpPort} or {settings.KbePort}?");
    return 1;
}

var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
await done.Task;
Log.Info("server", "shutting down");
return 0;
