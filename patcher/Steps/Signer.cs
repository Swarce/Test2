using System.Diagnostics;
using System.Security.Cryptography;

namespace Cnr.Patcher.Steps;

public sealed class SigningException(string message) : Exception(message);

/// <summary>
/// Signs APKs with the player's own key, kept outside the repository (default <c>~/.config/CNR/</c>).
/// The same key must be used for every build so that a new APK installs over the old one and keeps the save.
/// Uses <c>apksigner</c> and <c>keytool</c> from the Android build tools / a JDK.
/// </summary>
public sealed class Signer
{
    public const string Alias = "cnr";
    public string KeyStore { get; }
    public string PassFile { get; }
    private readonly string apksigner;
    private readonly Action<string> log;

    private Signer(string keyStore, string passFile, string apksigner, Action<string> log)
    {
        KeyStore = keyStore;
        PassFile = passFile;
        this.apksigner = apksigner;
        this.log = log;
    }

    public static string DefaultKeyDir() =>
        Environment.GetEnvironmentVariable("CNR_SIGNING_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "CNR");

    /// <summary>Opens the signing key in <paramref name="keyDir"/>, creating it the first time.</summary>
    public static Signer Open(string keyDir, Action<string> log)
    {
        var apksigner = Tools.Find("apksigner") ?? throw new SigningException(
            "apksigner not found. Install the Android SDK build-tools (or the 'apksigner' package) and put it on PATH, or set ANDROID_HOME.");
        var keyStore = Path.Combine(keyDir, "cnr-signing.p12");
        var passFile = Path.Combine(keyDir, "cnr-signing.pass");
        if (File.Exists(keyStore) != File.Exists(passFile))
            throw new SigningException($"found only one of {keyStore} and {passFile}; restore the missing file from your backup. " +
                                       "A new key would stop updates from installing over your current install.");
        if (!File.Exists(keyStore))
        {
            var keytool = Tools.Find("keytool") ?? throw new SigningException("keytool not found. Install a JDK (17 or newer) and put it on PATH.");
            CreateKey(keytool, keyDir, keyStore, passFile);
            log($"created a new signing key: {keyStore}");
            log("BACK UP this folder. Every future build must be signed with this key to install over this one.");
        }
        return new Signer(keyStore, passFile, apksigner, log);
    }

    /// <summary>
    /// Creates the key under temporary names and renames both files only when keytool succeeded, so an
    /// interrupted first run leaves nothing behind that would later look like a half-lost key.
    /// </summary>
    private static void CreateKey(string keytool, string keyDir, string keyStore, string passFile)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(keyDir);
        else Directory.CreateDirectory(keyDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var suffix = $".new-{Environment.ProcessId}";
        var tmpStore = keyStore + suffix;
        var tmpPass = passFile + suffix;
        try
        {
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var w = new StreamWriter(tmpPass, options)) w.Write(password + "\n");
            Tools.Run(keytool, ["-genkeypair", "-noprompt", "-keystore", tmpStore, "-storetype", "PKCS12",
                "-storepass:file", tmpPass, "-keypass:file", tmpPass, "-alias", Alias, "-keyalg", "RSA", "-keysize", "3072",
                "-validity", "36500", "-dname", "CN=CNR offline preservation (player key)"]);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmpStore, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmpPass, passFile);
            File.Move(tmpStore, keyStore);
        }
        finally
        {
            File.Delete(tmpPass);
            File.Delete(tmpStore);
        }
    }

    public void Sign(string input, string output)
    {
        Tools.Run(apksigner, ["sign", "--ks", KeyStore, "--ks-type", "PKCS12", "--ks-key-alias", Alias,
            "--ks-pass", "file:" + PassFile, // PKCS12: the key password is the store password
            "--v1-signing-enabled", "true", "--v2-signing-enabled", "true", "--v3-signing-enabled", "true",
            "--out", output, input]);
        File.Delete(output + ".idsig");
    }

    /// <summary>Verifies the signature and returns the signer certificate's SHA-256 digest.</summary>
    public string Verify(string apk)
    {
        var text = Tools.Run(apksigner, ["verify", "--verbose", "--print-certs", apk]);
        if (!text.Contains("Verifies", StringComparison.Ordinal))
            throw new SigningException($"apksigner could not verify {apk}:\n{text}");
        var line = text.Split('\n').FirstOrDefault(l => l.Contains("certificate SHA-256 digest:", StringComparison.Ordinal));
        return line?.Split(':', 2)[1].Trim() ?? "unknown";
    }

    public void Log(string msg) => log(msg);
}

public static class Tools
{
    /// <summary>Finds an executable on PATH, in ANDROID_HOME/ANDROID_SDK_ROOT build-tools, or in JAVA_HOME/bin.</summary>
    public static string? Find(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".bat", ".exe", ".cmd", "" } : new[] { "" };
        IEnumerable<string> dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var sdkVar in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            if (Environment.GetEnvironmentVariable(sdkVar) is { Length: > 0 } sdk && Directory.Exists(Path.Combine(sdk, "build-tools")))
                dirs = dirs.Concat(Directory.GetDirectories(Path.Combine(sdk, "build-tools")).OrderDescending(StringComparer.Ordinal));
        if (Environment.GetEnvironmentVariable("JAVA_HOME") is { Length: > 0 } jh) dirs = dirs.Append(Path.Combine(jh, "bin"));
        foreach (var d in dirs)
            foreach (var ext in exts)
            {
                var p = Path.Combine(d, name + ext);
                if (File.Exists(p)) return p;
            }
        return null;
    }

    public static string Run(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new SigningException($"could not start {exe}");
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        var err = string.Join('\n', stderr.Result.Split('\n').Where(l => !l.StartsWith("Picked up ", StringComparison.Ordinal)));
        if (p.ExitCode != 0)
            throw new SigningException($"{Path.GetFileName(exe)} failed (exit {p.ExitCode}):\n{stdout}{err}".TrimEnd());
        return stdout + err;
    }
}
