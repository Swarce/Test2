using System.Diagnostics;
using System.Globalization;
using Cnr.NavGen;
using Cnr.NavGen.Nav;

namespace Cnr.NavGen.Cli;

public static class Program
{
    private const string Usage = """
        cnr-navgen: dev CLI for the bot navigation generator (tools/navgen). Reads the player's own copy of the game;
        everything it writes is game-derived and goes under a git-ignored build/ folder.

        usage: cnr-navgen <command> [--game <xapk | apk | folder>] [options]

          report               generate and validate every system map (or --map ...) and print the per-map report
          assets               build the bundle + patched catalog.json + report into --out (what cnr-patch adds)
          tiles                write the VAND tiles of --map ... into --out (<id>/<x>_<y>.bin)

          --game <path>        the game copy (default: $CNR_XAPK)
          --map <id>           restrict report/tiles to these maps (repeatable)
          --maps <a,b,...>     assets: deliver only these maps (all are still generated and validated)
          --regen-stock        assets: re-point the stock nav keys (maps 1, 33) to the generated assets
          --out <dir>          output folder (default build/nav); must be outside a git work tree or under build/
        """;

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help") { Console.WriteLine(Usage); return args.Length == 0 ? 2 : 0; }
        var cmd = args[0];
        string? game = Environment.GetEnvironmentVariable("CNR_XAPK");
        var maps = new List<int>();
        HashSet<int>? deliver = null;
        var regen = false;
        var outDir = Path.Combine("build", "nav");
        try
        {
            for (var i = 1; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "--game": game = Next(); break;
                    case "--map": maps.Add(int.Parse(Next(), CultureInfo.InvariantCulture)); break;
                    case "--maps": deliver = Next().Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToHashSet(); break;
                    case "--regen-stock": regen = true; break;
                    case "--out": outDir = Next(); break;
                    default: throw new ArgumentException($"unknown option {args[i]}");
                }
            }
            if (string.IsNullOrEmpty(game)) throw new ArgumentException("no game copy: pass --game or set CNR_XAPK");
            if (cmd is not ("report" or "assets" or "tiles")) throw new ArgumentException($"unknown command {cmd}");
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine($"error: {e.Message}\n\n{Usage}");
            return 2;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            using var src = GameSource.Open(game!);
            var inputs = NavInputs.Load(src);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"inputs read in {sw.Elapsed.TotalSeconds:0.0} s"));
            var options = new NavAssetOptions { RegenerateStockMaps = regen, DeliverOnly = deliver };
            switch (cmd)
            {
                case "report":
                    {
                        var ids = maps.Count > 0 ? maps : inputs.SystemMaps.ToList();
                        var results = new MapReport[ids.Count];
                        Parallel.For(0, ids.Count, k => results[k] = NavAssetBuilder.GenerateMap(inputs, ids[k], options).Report);
                        foreach (var r in results) Console.WriteLine(r.Line());
                        break;
                    }
                case "tiles":
                    {
                        var dir = SafeOut(outDir);
                        foreach (var id in maps.Count > 0 ? maps : inputs.SystemMaps.ToList())
                        {
                            var nav = NavGenerator.Generate(inputs, id, options.Generation);
                            var md = Directory.CreateDirectory(Path.Combine(dir, id.ToString(CultureInfo.InvariantCulture))).FullName;
                            for (var t = 0; t < nav.Tiles.Count; t++)
                                File.WriteAllBytes(Path.Combine(md, $"{nav.Tiles[t].X}_{nav.Tiles[t].Y}.bin"), nav.Blobs[t]);
                            Console.WriteLine($"map {id}: {nav.Tiles.Count} tiles, {nav.Errors.Count} errors -> {md}");
                        }
                        break;
                    }
                case "assets":
                    {
                        var dir = SafeOut(outDir);
                        var r = NavAssetBuilder.Build(inputs, src.Read(src.Find(GameAssets.GuideBundle())), src.Read(GameAssets.CatalogJson), options, Console.WriteLine);
                        File.WriteAllBytes(Path.Combine(dir, r.FileName), r.Bundle);
                        File.WriteAllBytes(Path.Combine(dir, "catalog.json"), r.Catalog);
                        File.WriteAllLines(Path.Combine(dir, "nav-report.txt"), r.Report);
                        Console.WriteLine($"wrote {r.FileName}, catalog.json and nav-report.txt to {dir}");
                        break;
                    }
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"done in {sw.Elapsed.TotalSeconds:0.0} s"));
            return 0;
        }
        catch (Exception e) when (e is NavGenException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }

    /// <summary>Creates the output folder, refusing a folder inside a git work tree unless it is under a build/ folder
    /// there (git-ignored): generated assets are game-derived and must never be committed.</summary>
    private static string SafeOut(string outDir)
    {
        var full = Path.GetFullPath(outDir);
        for (var d = new DirectoryInfo(full); d is not null; d = d.Parent)
        {
            if (!Directory.Exists(Path.Combine(d.FullName, ".git")) && !File.Exists(Path.Combine(d.FullName, ".git"))) continue;
            var rel = Path.GetRelativePath(d.FullName, full).Split(Path.DirectorySeparatorChar);
            if (!rel.Contains("build")) throw new InvalidOperationException($"{full} is inside the git work tree {d.FullName} but not under build/; refusing to write game-derived files there");
            break;
        }
        return Directory.CreateDirectory(full).FullName;
    }
}
