using System.Globalization;
using Cnr.WorkshopArchive.Official;
using Cnr.WorkshopArchive.Probe;

namespace Cnr.WorkshopArchive;

/// <summary>
/// cnr-workshop-archive: the PC-side, one-time, read-only archive of the official workshop (docs/workshop-archive.md).
/// This slice has one command, <c>probe</c> (design §6). The crawl and pack commands come in later slices.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!Cli.TryParse(args, Console.Out, out var opts, out int exit)) return exit;
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        using var sender = new HttpClientSender();
        try
        {
            var outcome = await new ProbeRunner(opts!, sender, () => DateTimeOffset.UtcNow, Console.Out).RunAsync(cts.Token);
            return outcome.ExitCode;
        }
        catch (OperationCanceledException)
        {
            Console.Out.WriteLine("Cancelled.");
            return 30;
        }
    }
}

/// <summary>Command-line parsing (no user data is read: only these options).</summary>
public static class Cli
{
    public const string Usage = """
        usage: cnr-workshop-archive probe [options]

        Step 1 of the read-only workshop archive: one router check and one workshop list page, with no login and
        no token. Writes probe-decision.json (no personal data) into the output folder.

          --out <dir>              output folder (default: workshop-work)
          --dry-run                print every request the probe would send, send nothing
          --front <url>            override the router front (default https://cnrfps-ga.jdgames.us:15030);
                                   must be https and a public host
          --router-language <n>    send this LanguageCode (1-13, 1 = English) in the router check; only if a
                                   previous probe said ROUTER_FAILED with Param_Error
          --reprobe                probe again within 24 hours of a REJECTED / EMPTY result
          --help                   this text

        exit codes: 0 ACCEPTED, 10 REJECTED_AUTH, 11 ROUTER_FAILED, 12 UNREACHABLE, 13 MAINTENANCE,
                    14 REJECTED_OTHER, 15 ACCEPTED_EMPTY, 2 usage, 3 refused locally (nothing sent),
                    4 internal gate refusal (nothing sent), 30 cancelled
        """;

    public static bool TryParse(string[] args, TextWriter output, out ProbeOptions? options, out int exitCode)
    {
        options = null; exitCode = ExitCodes.Usage;
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help") { output.WriteLine(Usage); exitCode = args.Length == 0 ? ExitCodes.Usage : 0; return false; }
        if (args[0] != "probe") { output.WriteLine($"unknown command '{args[0]}'"); output.WriteLine(Usage); return false; }
        string outDir = "workshop-work", front = Endpoints.FrontDefault;
        int? lang = null; bool reprobe = false, dry = false;
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a)
            {
                case "--out": outDir = Next() ?? ""; if (outDir.Length == 0) return Fail(output, "--out needs a folder"); break;
                case "--front": front = Next() ?? ""; break;
                case "--router-language":
                    if (!int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int l)
                        || l < Endpoints.MinLanguageCode || l > Endpoints.MaxLanguageCode)
                        return Fail(output, $"--router-language needs a number {Endpoints.MinLanguageCode}-{Endpoints.MaxLanguageCode}");
                    lang = l; break;
                case "--reprobe": reprobe = true; break;
                case "--dry-run": dry = true; break;
                case "--help" or "-h": output.WriteLine(Usage); exitCode = 0; return false;
                default: return Fail(output, $"unknown option '{a}'");
            }
        }
        if (!ServerTarget.TryParseFront(front, out var frontTarget, out var why)) return Fail(output, "--front: " + why);
        options = new ProbeOptions(outDir, frontTarget!, lang, reprobe, dry);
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
