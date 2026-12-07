using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BasaltDesk;

internal static class EngineInstaller
{
    private static readonly string Receipt = Path.Combine(ModelConfig.Root, "runtime", "desktop-downloaded-engine.json");
    internal static bool IsReleaseTag(string tag) => Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z")
        && Version.TryParse(tag[1..], out var v) && tag == "v" + v;

    internal static string Tag(ReleasePackage package)
    {
        const string prefix = "basalt-", suffix = "-windows-x64.zip";
        if (string.IsNullOrEmpty(package.Name) || string.IsNullOrEmpty(package.Sha256)
            || !package.Name.StartsWith(prefix, StringComparison.Ordinal) || !package.Name.EndsWith(suffix, StringComparison.Ordinal)
            || package.Name.Length <= prefix.Length + suffix.Length || package.Size <= 0
            || !Regex.IsMatch(package.Sha256, @"\A[0-9a-f]{64}\z"))
            throw new InvalidDataException(T("InvalidPackage"));
        string tag = package.Name[prefix.Length..^suffix.Length];
        if (!IsReleaseTag(tag) || package.Url != $"https://github.com/jesdga95/basalt/releases/download/{tag}/{package.Name}")
            throw new InvalidDataException(T("InvalidSource"));
        return tag;
    }

    internal static bool OnDisk(ReleasePackage p)
    {
        var file = new FileInfo(p.Destination);
        return file.Exists && file.Length == p.Size;
    }

    internal static void Remember(ReleasePackage p)
    {
        Tag(p);
        var text = JsonSerializer.Serialize(new { p.Name, p.Url, p.Size, p.Sha256 });
        if (File.Exists(Receipt) && File.ReadAllText(Receipt) == text) return;
        WriteAtomic(Receipt, text);
    }

    internal static ReleasePackage? LastDownload()
    {
        try
        {
            if (!File.Exists(Receipt)) return null;
            var p = JsonSerializer.Deserialize<ReleasePackage>(File.ReadAllText(Receipt));
            if (p == null) return null;
            Tag(p);
            return OnDisk(p) ? p : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static void WriteAtomic(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, value, new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static async Task InstallAsync(ReleasePackage package, string proxy, DownloadLimit limit,
        Action checkIdle, IProgress<Caption> progress, CancellationToken ct)
    {
        string tag = Tag(package);
        string previous = ModelConfig.EngineTag;
        if (Version.Parse(tag[1..]) <= Version.Parse(previous[1..]))
            throw new IOException(T("AlreadyInstalled"));
        checkIdle();
        progress.Report(T("VerifyPackage"));
        using var input = new FileStream(package.Destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != package.Size || Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct)) != package.Sha256)
            throw new InvalidDataException(T("PackageHashMismatch"));
        input.Position = 0;
        string folder = Path.GetFileNameWithoutExtension(package.Name);
        string root = Path.Combine(ModelConfig.Root, "engine", folder);
        string sourcePython = Path.Combine(ModelConfig.Root, ModelConfig.EngineDir, ".venv", "Scripts", "python.exe");
        if (!File.Exists(sourcePython)) throw new FileNotFoundException(T("MissingPython"), sourcePython);
        string receipt = Path.Combine(root, ".desktop-source-sha256");
        if (Directory.Exists(root))
        {
            if (!File.Exists(receipt) || File.ReadAllText(receipt).Trim() != package.Sha256)
                throw new IOException(T("ExistingDirectory") + root);
        }
        else
        {
            Directory.CreateDirectory(root);
            WriteAtomic(receipt, package.Sha256);
        }
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(T("ReparsePoint"));
        progress.Report(T("Extracting") + tag + "…");
        using (var archive = new ZipArchive(input, ZipArchiveMode.Read, true))
        {
            foreach (string required in new[] { "bin/basalt.exe", "requirements.txt", "serve/server.py" })
                if (archive.GetEntry(folder + "/" + required) == null) throw new InvalidDataException(T("MissingEntry") + required);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!entry.FullName.StartsWith(folder + "/", StringComparison.Ordinal)) throw new InvalidDataException(T("InvalidArchiveDirectory"));
                var rel = entry.FullName[(folder.Length + 1)..].TrimEnd('/');
                if (rel.Length == 0) continue;
                if (rel.Split('/').Any(part => part is "." or ".." or "" || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidDataException(T("InvalidArchivePath"));
                string path = Path.GetFullPath(rel, root);
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(T("OutsideDirectory"));
                if (entry.Name.Length == 0) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var src = entry.Open();
                using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                await src.CopyToAsync(dst, ct);
            }
        }
        progress.Report(T("PreparingPython"));
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("BasaltDesk.prepare_engine.py")!;
        using var reader = new StreamReader(resource);
        var info = new ProcessStartInfo(sourcePython) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = root
        };
        foreach (string arg in new[] { "-I", "-X", "utf8", "-c", await reader.ReadToEndAsync(ct), root, proxy,
            limit.BytesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            info.ArgumentList.Add(arg);
        using var python = Process.Start(info) ?? throw new IOException(T("CannotStartPython"));
        try
        {
            var stdout = python.StandardOutput.ReadToEndAsync(ct);
            var stderr = python.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(stdout, stderr, python.WaitForExitAsync(ct));
            if (python.ExitCode != 0)
            {
                string message = (await stderr).Trim();
                if (message.Length > 1200) message = message[^1200..];
                throw new IOException(T("PythonFailed") + message);
            }
        }
        finally { if (!python.HasExited) python.Kill(entireProcessTree: true); }
        string installed = await ReleaseUpdates.ReadEngineVersionAsync(Path.Combine(root, "bin", "basalt.exe"), ct);
        if (installed != tag) throw new InvalidDataException(T("VersionMismatch", installed, tag));
        ct.ThrowIfCancellationRequested();
        checkIdle();
        if (ModelConfig.EngineTag != previous) throw new IOException(T("SelectionChanged"));
        WriteAtomic(ModelConfig.EngineSelection, tag + Environment.NewLine);
    }
}
