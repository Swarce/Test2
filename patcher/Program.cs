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
          --skip-asset-packs     do not merge the asset pack (the game keeps downloading it from Play).
          --server <url>         address the game is pointed at (default http://127.0.0.1:15030).
          --out <dir>            output folder (default ./deliver).
          --key-dir <dir>        signing key folder (default ~/.config/CNR or $CNR_SIGNING_DIR).
          --no-sign              leave the APKs unsigned (for inspection only; they will not install).
          --version              print the build number.
        """;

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
