using Cnr.Core;
using Cnr.Patcher.Steps;

namespace Cnr.Patcher;

public static class Program
{
    private const string Usage = """
        cnr-patch: turns your own copy of Cops N Robbers 18.6.0 into an offline build.

        usage: cnr-patch --input <game.xapk | folder of APKs | base.apk split.apk ...> --ff-late <folder or zip> [options]

          --input, -i <path>     your copy of the game (repeatable). An .xapk/.apks file, a folder holding
                                 base.apk + split_config.arm64_v8a.apk (from adb pull), or the APK files.
          --ff-late <path>       the fast-follow asset pack copied from your phone
                                 (Android/data/... or files/assetpacks/ff_late/...), as a folder or a zip.
          --skip-asset-packs     do not merge the asset pack (its content stays missing: a re-signed app
                                 cannot get it from Google Play).
          --server <url>         address the game is pointed at (default http://127.0.0.1:15030).
          --out <dir>            output folder (default ./deliver).
          --key-dir <dir>        signing key folder (default ~/.config/CNR or $CNR_SIGNING_DIR).
          --no-sign              leave the APKs unsigned (for inspection only; they will not install).
          --no-nav               do not add the generated bot navigation assets (bots stay on maps 1 and 33).
                                 Use it if the navigation step fails on your copy.
          --no-nav-pools         keep every bot match on map 33 instead of picking random maps from the generated
                                 ones (per-mode pools, on by default); the generated maps can still be forced for
                                 tests (files/cnr_mapsel_force). --nav-pools (the default) is still accepted.
          --nav-regen-stock      also replace the game's own navigation assets of maps 1 and 33 with generated ones.
          --nav-maps <a,b,...>   device tests: add the generated assets of these maps only (all are still checked).
          --version              print the build number.
        """;

    private static HashSet<int> ParseMaps(string s)
    {
        var maps = new HashSet<int>();
        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var m) || m < 1 || m > 64)
                throw new ArgumentException($"--nav-maps: '{part}' is not a system map id (1..64)");
            maps.Add(m);
        }
        return maps.Count > 0 ? maps : throw new ArgumentException("--nav-maps needs at least one map id");
    }

    public static int Main(string[] args)
    {
        var o = new PatchOptions();
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "-i": case "--input": o.Inputs.Add(Next()); break;
                    case "--ff-late": o.FastFollowSource = Next(); break;
                    case "--skip-asset-packs": o.SkipAssetPacks = true; break;
                    case "--server": o.ServerUrl = Next(); break;
                    case "--out": o.OutDir = Next(); break;
                    case "--key-dir": o.KeyDir = Next(); break;
                    case "--no-sign": o.Sign = false; break;
                    case "--no-nav": o.NavAssets = false; break;
                    case "--nav-regen-stock": o.NavRegenerateStock = true; break;
                    case "--nav-pools": o.NavPools = true; break;
                    case "--no-nav-pools": o.NavPools = false; break;
                    case "--nav-maps": o.NavMaps = ParseMaps(Next()); break;
                    case "--version": Console.WriteLine($"cnr-patch build {BuildInfo.Build:00} ({BuildInfo.Name})"); return 0;
                    case "-h": case "--help": Console.WriteLine(Usage); return 0;
                    default:
                        if (args[i].StartsWith('-')) throw new ArgumentException($"unknown option {args[i]}");
                        o.Inputs.Add(args[i]);
                        break;
                }
            }
            if (o.Inputs.Count == 0) throw new ArgumentException("no input given");
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}\n\n{Usage}");
            return 2;
        }

        try
        {
            new ApkPatcher(o, Console.WriteLine).Run();
            Console.WriteLine("done.");
            return 0;
        }
        catch (Exception ex) when (ex is PatchFailedException or SigningException or Zip.ZipFormatException
                                       or AssetPackException or InvalidDataException or FileNotFoundException or IOException
                                       or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            Console.Error.WriteLine("Nothing was written to the output folder.");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: unexpected {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine("Nothing was written to the output folder. Please report this with the message above.");
            return 1;
        }
    }
}
