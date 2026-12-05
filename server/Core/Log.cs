using System.Collections.Concurrent;
using System.Text;

namespace Cnr.Core;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// Process-wide logger: one file per start, an optional mirror folder the player can reach,
/// and a ring buffer of recent lines for crash reports. Thread-safe; never throws.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<string> Recent = new();
    private const int RecentMax = 400;
    private static StreamWriter? _file;
    private static StreamWriter? _mirror;

    public static LogLevel MinLevel { get; set; } = LogLevel.Info;
    public static bool Console { get; set; } = true;

    /// <summary>Optional extra sink for each formatted line (e.g. Android logcat). Must never throw.</summary>
    public static Action<LogLevel, string, string>? Sink { get; set; }
    public static string? CurrentFile { get; private set; }

    /// <summary>Open a new log file for this start. Keeps the newest <paramref name="keep"/> files.</summary>
    public static void Open(string dir, string? mirrorDir = null, int keep = 10)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var name = $"cnr-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log";
                CurrentFile = Path.Combine(dir, name);
                _file = new StreamWriter(new FileStream(CurrentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                Prune(dir, keep);
                if (mirrorDir != null)
                {
                    Directory.CreateDirectory(mirrorDir);
                    _mirror = new StreamWriter(new FileStream(Path.Combine(mirrorDir, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                    Prune(mirrorDir, keep);
                }
            }
            catch (Exception e)
            {
                System.Console.Error.WriteLine($"[log] cannot open log file: {e.Message}");
            }
        }
        Info("log", $"build {BuildInfo.Name} (Build {BuildInfo.Build}) for client {BuildInfo.ClientVersion}");
    }

    private static void Prune(string dir, int keep)
    {
        var files = new DirectoryInfo(dir).GetFiles("cnr-*.log").OrderByDescending(f => f.Name).Skip(keep);
        foreach (var f in files) { try { f.Delete(); } catch { /* best effort */ } }
    }

    public static void Debug(string tag, string msg) => Write(LogLevel.Debug, tag, msg);
    public static void Info(string tag, string msg) => Write(LogLevel.Info, tag, msg);
    public static void Warn(string tag, string msg) => Write(LogLevel.Warn, tag, msg);
    public static void Error(string tag, string msg) => Write(LogLevel.Error, tag, msg);
    public static void Error(string tag, string msg, Exception e) => Write(LogLevel.Error, tag, $"{msg}: {e}");

    public static void Write(LogLevel level, string tag, string msg)
    {
        if (level < MinLevel) return;
        var line = $"{DateTime.UtcNow:HH:mm:ss.fff} {Letter(level)} [{tag}] {msg}";
        Recent.Enqueue(line);
        while (Recent.Count > RecentMax && Recent.TryDequeue(out _)) { }
        lock (Gate)
        {
            try
            {
                _file?.WriteLine(line);
                _mirror?.WriteLine(line);
                if (Console) System.Console.WriteLine(line);
            }
            catch { /* logging must never break the server */ }
        }
        try { Sink?.Invoke(level, tag, msg); } catch { /* a sink must never break the server */ }
    }

    /// <summary>The most recent log lines, oldest first (for crash reports).</summary>
    public static string[] Tail() => Recent.ToArray();

    private static char Letter(LogLevel l) => l switch
    {
        LogLevel.Debug => 'D',
        LogLevel.Info => 'I',
        LogLevel.Warn => 'W',
        _ => 'E',
    };
}
