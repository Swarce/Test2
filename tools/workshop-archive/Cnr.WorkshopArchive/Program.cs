using System.Globalization;
using Cnr.Official;
using Cnr.WorkshopArchive.Net;
using Cnr.WorkshopArchive.Probe;

namespace Cnr.WorkshopArchive;

/// <summary>
/// cnr-workshop-archive: the PC-side, read-only probe of the official workshop (docs/workshop-archive.md). One command,
/// <c>probe</c> (design §6, D1: no login, no token, never changes). The tool has no login of any kind: the one
/// throwaway guest belongs to the phone's embedded server only (user decisions (1) and (2): one guest per install,
/// its random id generated and stored by the server; live on the phone only, the PC crawl dropped).
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!Cli.TryParse(args, Console.Out, out var opts, out int exit)) return exit;
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        using var sender = new HttpClientSender();
        return await Run(new ProbeRunner(opts!.Probe, sender, () => DateTimeOffset.UtcNow, Console.Out), opts.Probe.OutDir,
            Console.Out, cts.Token);
    }

    /// <summary>Runs the probe. A cancel, or an output folder that cannot be written (read-only, a file of that name,
    /// no permission), ends with its exit code and one line, never with a stack trace.</summary>
    internal static async Task<int> Run(ProbeRunner runner, string outDir, TextWriter output, CancellationToken ct)
    {
        try
        {
            return (await runner.RunAsync(ct)).ExitCode;
        }
        catch (OperationCanceledException)
        {
            output.WriteLine("Cancelled.");
            return ExitCodes.Cancelled;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"error: cannot write to {outDir}: {e.Message}");
            return ExitCodes.LocalIo;
        }
    }
}

/// <summary>The parsed command line: the probe's options (the only command).</summary>
public sealed record CliOptions(ProbeOptions Probe);

/// <summary>Command-line parsing (no user data is read: only these options).</summary>
public static class Cli
{
    public const string Usage = """
        usage: cnr-workshop-archive probe [options]

        probe          Exactly two requests, one router check at https://cnrfps-ga.jdgames.us:15030 and one
                       workshop list page, with no login and no token. Writes probe-decision.json (no personal
                       data). The tool has no login command: the official workshop is shown live on the phone,
                       where the patched game's own server keeps the install's one throwaway guest.

        options:
          --out <dir>              output folder (default: workshop-work)
          --dry-run                print every request the probe would send, with all bytes; send nothing,
                                   write nothing
          --router-language <n>    send this LanguageCode (1-13) in the router check instead of the stock 1
          --reprobe                probe again within 24 hours of a REJECTED / EMPTY result
          --help                   this text

        exit codes: 0 ACCEPTED, 10 REJECTED_AUTH, 11 ROUTER_FAILED, 12 UNREACHABLE, 13 MAINTENANCE,
                    14 REJECTED_OTHER, 15 ACCEPTED_EMPTY, 2 usage, 3 refused locally (nothing sent),
                    4 internal gate refusal (nothing sent), 5 the output folder cannot be written,
                    30 cancelled
        """;

    public static bool TryParse(string[] args, TextWriter output, out CliOptions? options, out int exitCode)
    {
        options = null; exitCode = ExitCodes.Usage;
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help") { output.WriteLine(Usage); exitCode = args.Length == 0 ? ExitCodes.Usage : 0; return false; }
        string cmd = args[0];
        if (cmd != "probe") { output.WriteLine($"unknown command '{cmd}'"); output.WriteLine(Usage); return false; }
        string outDir = "workshop-work";
        int? lang = null; bool reprobe = false, dry = false;
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a)
            {
                case "--out": outDir = Next() ?? ""; if (outDir.Length == 0) return Fail(output, "--out needs a folder"); break;
                case "--router-language":
                    if (!int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int l)
                        || l < Endpoints.MinLanguageCode || l > Endpoints.MaxLanguageCode)
                        return Fail(output, $"--router-language needs a number {Endpoints.MinLanguageCode}-{Endpoints.MaxLanguageCode}");
                    lang = l; break;
                case "--reprobe": reprobe = true; break;
                case "--dry-run": dry = true; break;
                case "--help" or "-h": output.WriteLine(Usage); exitCode = 0; return false;
                default: return Fail(output, $"unknown option '{a}' for {cmd}");
            }
        }
        options = new CliOptions(new ProbeOptions(outDir, lang, reprobe, dry));
        exitCode = 0;
        return true;
    }

    private static bool Fail(TextWriter output, string message)
    {
        output.WriteLine(message);
        output.WriteLine(Usage);
        return false;
    }
}
