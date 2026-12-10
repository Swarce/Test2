using System.Globalization;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.WorkshopArchive.Guest;
using Cnr.WorkshopArchive.Net;
using Cnr.Official.Kbe;
using Cnr.WorkshopArchive.Probe;

namespace Cnr.WorkshopArchive;

/// <summary>
/// cnr-workshop-archive: the PC-side, one-time, read-only archive of the official workshop (docs/workshop-archive.md).
/// Commands: <c>probe</c> (design §6, D1: no login, never changes), and the D4 commands <c>login</c> and
/// <c>guest-check</c> (design §6A: the folder's one throwaway guest). The crawl and pack commands come later.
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
            if (opts!.Probe is { } probe)
                return (await new ProbeRunner(probe, sender, () => DateTimeOffset.UtcNow, Console.Out).RunAsync(cts.Token)).ExitCode;
            var outcome = await new GuestCheckRunner(opts.Guest!, sender, new TcpKbeConnector(), () => DateTimeOffset.UtcNow, Console.Out)
                .RunAsync(cts.Token);
            return outcome.ExitCode;
        }
        catch (OperationCanceledException)
        {
            Console.Out.WriteLine("Cancelled.");
            return 30;
        }
    }
}

/// <summary>The parsed command line: exactly one of <see cref="Probe"/> and <see cref="Guest"/> is set.</summary>
public sealed record CliOptions(ProbeOptions? Probe, GuestOptions? Guest);

/// <summary>Command-line parsing (no user data is read: only these options).</summary>
public static class Cli
{
    public const string Usage = """
        usage: cnr-workshop-archive <command> [options]

        probe          Step 1 (done; kept for the record): exactly two requests, one router check at
                       https://cnrfps-ga.jdgames.us:15030 and one workshop list page, with no login and no token.
                       Writes probe-decision.json (no personal data).
        guest-check    The router check, then (only when no valid reading pass is stored) ONE login of this
                       folder's throwaway guest, exactly like a fresh install's first start (a random id made by
                       the tool, never your account), then one workshop list page with the guest's reading pass.
                       Writes guest-decision.json (no personal data, no guest id, no token).
        login          The router check and (only when needed) that one guest login; no list page.

        options:
          --out <dir>              output folder (default: workshop-work); the guest lives in <dir>/guest/
          --dry-run                print every request and every game-session frame that could be sent, with
                                   all bytes; send nothing, write nothing
          --router-language <n>    send this LanguageCode (1-13) in the router check instead of the stock 1
          --reprobe                (probe only) probe again within 24 hours of a REJECTED / EMPTY result
          --game-file <file>       (login / guest-check, first run only) your own game file (.xapk or .apk);
                                   the tool reads the game's public Greetings constant from it. Default: the
                                   CNR_XAPK environment variable
          --business-id <hex>      (login / guest-check, first run only) that constant typed in instead
          --help                   this text

        exit codes: 0 ACCEPTED / OK, 10 REJECTED_AUTH (probe), 11 ROUTER_FAILED, 12 UNREACHABLE,
                    13 MAINTENANCE, 14 REJECTED_OTHER, 15 ACCEPTED_EMPTY, 16 GUEST_REFUSED or
                    ACCOUNT_NAME_MISMATCH, 17 game-session login failed (KBE_*), 18 NO_TOKEN,
                    19 TOKEN_REJECTED, 20 GUEST_UNUSABLE, 21 LOGIN_BUDGET, 22 SETUP_NEEDED, 2 usage,
                    3 refused locally (nothing sent), 4 internal gate refusal (nothing sent), 30 cancelled
        """;

    public static bool TryParse(string[] args, TextWriter output, out CliOptions? options, out int exitCode)
    {
        options = null; exitCode = ExitCodes.Usage;
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help") { output.WriteLine(Usage); exitCode = args.Length == 0 ? ExitCodes.Usage : 0; return false; }
        string cmd = args[0];
        if (cmd is not ("probe" or "guest-check" or "login")) { output.WriteLine($"unknown command '{cmd}'"); output.WriteLine(Usage); return false; }
        bool probe = cmd == "probe";
        string outDir = "workshop-work";
        int? lang = null; bool reprobe = false, dry = false;
        string? biz = null, gameFile = null;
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
                case "--reprobe" when probe: reprobe = true; break;
                case "--dry-run": dry = true; break;
                case "--game-file" when !probe: gameFile = Next() ?? ""; if (gameFile.Length == 0) return Fail(output, "--game-file needs a file"); break;
                case "--business-id" when !probe:
                    biz = Next() ?? "";
                    if (!BusinessIdSource.IsStock(biz)) return Fail(output, "--business-id is not the game's stock value (32 lowercase hex characters, exactly)");
                    break;
                case "--help" or "-h": output.WriteLine(Usage); exitCode = 0; return false;
                default: return Fail(output, $"unknown option '{a}' for {cmd}");
            }
        }
        options = probe
            ? new CliOptions(new ProbeOptions(outDir, lang, reprobe, dry), null)
            : new CliOptions(null, new GuestOptions(cmd == "login" ? GuestCommand.Login : GuestCommand.Check, outDir, lang, dry, biz, gameFile));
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
