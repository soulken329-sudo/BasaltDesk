using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BasaltDesk;

internal sealed record ReleasePackage(string Name, string Url, long Size, string Sha256)
{
    internal string Destination => Path.Combine(ReleaseUpdates.DownloadRoot, Sha256, Name);
    internal string DisplaySize => Size >= 1L << 30 ? $"{Size / 1073741824d:F1} GiB" : $"{Size / 1048576d:F1} MiB";
}

internal sealed record UpdateItem(Caption Text, ReleasePackage? Download = null);
internal sealed record TransferProgress(long Bytes, long Total, bool Verifying = false, double? SpeedMBps = null);

internal sealed class ReleaseUpdates : IDisposable
{
    internal const string DefaultProxy = "http://127.0.0.1:7897";
    internal static readonly string DownloadRoot = Path.Combine(ModelConfig.Root, "downloads", "updates");
    internal static readonly string ProxyFile = Path.Combine(ModelConfig.Root, "runtime", "desktop-update-proxy.txt");
    internal static readonly string SpeedFile = Path.Combine(ModelConfig.Root, "runtime", "desktop-update-speed.txt");
    private const string Repo = "jesdga95/basalt";
    private const string ModelRepo = "jesdga/Qwen4-35B-A3B-Basalt";
    private const string ModelName = "Qwen4-35B-A3B-NVFP4.basalt";
    private readonly HttpClient client;

    internal ReleaseUpdates(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var proxy) ||
            proxy.Scheme is not ("http" or "https" or "socks5") || proxy.Host.Length == 0 ||
            proxy.AbsolutePath != "/" || proxy.UserInfo.Length != 0 || proxy.Query.Length != 0 || proxy.Fragment.Length != 0)
            throw new ArgumentException(T("EnterProxy"));
        // An explicit proxy also covers all HTTPS redirects to the release and model CDNs.
        client = new HttpClient(new SocketsHttpHandler {
            UseProxy = true, Proxy = new WebProxy(proxy, false), UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10), MaxAutomaticRedirections = 8
        }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BasaltDesk/1.1");
    }

    internal static async Task<string> InstalledEngineAsync(CancellationToken ct)
    {
        var exe = Path.Combine(ModelConfig.Root, ModelConfig.EngineDir, "bin", "basalt.exe");
        return await ReadEngineVersionAsync(exe, ct);
    }

    internal static async Task<string> ReadEngineVersionAsync(string exe, CancellationToken ct)
    {
        var info = new ProcessStartInfo(exe, "--version") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var process = Process.Start(info) ?? throw new IOException(T("CannotReadVersion"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token));
            var version = ((await stdout) + " " + (await stderr)).Trim();
            if (process.ExitCode != 0 || !Version.TryParse(version.TrimStart('v'), out _))
                throw new InvalidDataException(T("UnrecognizedVersion"));
            return version;
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private async Task<JsonDocument> MetadataAsync(string url, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        return JsonDocument.Parse(await client.GetByteArrayAsync(url, deadline.Token));
    }
    private static ReleasePackage Package(string name, string url, long size, string? digest)
    {
        if (size < 1 || digest == null || !Regex.IsMatch(digest, "^[0-9a-fA-F]{64}$"))
            throw new InvalidDataException(T("NoChecksum"));
        return new(name, url, size, digest.ToLowerInvariant());
    }

    internal async Task<UpdateItem> EngineAsync(string? installed, CancellationToken ct)
    {
        using var json = await MetadataAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct);
        var root = json.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (root.GetProperty("prerelease").GetBoolean() || root.GetProperty("draft").GetBoolean() ||
            !Version.TryParse(tag.TrimStart('v'), out var remote) || tag != "v" + remote)
            throw new InvalidDataException(T("InvalidStableTag"));
        bool known = Version.TryParse(installed?.TrimStart('v'), out var local);
        Caption versions = T("EngineVersions", installed is { } knownVersion ? (Caption)knownVersion : T("Unknown"), tag);
        if (known && local >= remote) return new(versions + (local == remote ? T("UpToDate") : T("LocalNewer")));
        string name = $"basalt-{tag}-windows-x64.zip";
        var asset = root.GetProperty("assets").EnumerateArray().FirstOrDefault(a => a.GetProperty("name").GetString() == name);
        if (asset.ValueKind == JsonValueKind.Undefined) return new(versions + T("NoWindowsBuild"));
        var item = Package(name, $"https://github.com/{Repo}/releases/download/{tag}/{name}",
            asset.GetProperty("size").GetInt64(), asset.GetProperty("digest").GetString()?.Replace("sha256:", ""));
        return new(versions + (known ? T("UpdateAvailable") : T("Available")), item);
    }

    internal async Task<UpdateItem> ModelAsync(string? path, CancellationToken ct)
    {
        using var json = await MetadataAsync($"https://huggingface.co/api/models/{ModelRepo}?blobs=true", ct);
        var root = json.RootElement;
        var rev = root.GetProperty("sha").GetString() ?? "";
        if (!Regex.IsMatch(rev, "^[0-9a-f]{40}$")) throw new InvalidDataException(T("InvalidRevision"));
        var asset = root.GetProperty("siblings").EnumerateArray().First(a => a.GetProperty("rfilename").GetString() == ModelName);
        var item = Package(ModelName, $"https://huggingface.co/{ModelRepo}/resolve/{rev}/{ModelName}",
            asset.GetProperty("size").GetInt64(), asset.GetProperty("lfs").GetProperty("sha256").GetString());
        Caption prefix = T("OfficialRevision", rev[..8], item.DisplaySize);
        if (path == null) return new(prefix + T("CannotReadModelConfig"));
        if (!File.Exists(path)) return new(prefix + T("MissingLocalModel"), item);
        if (new FileInfo(path).Length == item.Size)
        {
            // A v2 pack's header includes the SHA-256 of each section. It identifies the build without a 34 GB scan.
            const int header = 65536;
            byte[] local = new byte[header], remote = new byte[header];
            using var file = File.OpenRead(path);
            await file.ReadExactlyAsync(local, ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            using var request = new HttpRequestMessage(HttpMethod.Get, item.Url);
            request.Headers.Range = new RangeHeaderValue(0, header - 1);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != 0 || range.To != header - 1 || range.Length != item.Size)
                throw new IOException(T("ModelHeaderUnavailable"));
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            await stream.ReadExactlyAsync(remote, deadline.Token);
            if (!remote.AsSpan(0, 8).SequenceEqual("BASALTMF"u8)) throw new InvalidDataException(T("InvalidHeader"));
            if (local.AsSpan().SequenceEqual(remote)) return new(prefix + T("ModelMatches"));
        }
        return new(prefix + T("ModelDiffers"), item);
    }

    internal async Task<string> DownloadAsync(ReleasePackage item, DownloadLimit limit, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        string target = item.Destination;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
        {
            using var existing = File.OpenRead(target);
            progress.Report(new(item.Size, item.Size, true));
            if (existing.Length == item.Size && await MatchesAsync(existing, item, ct)) return target;
            throw new IOException(T("BadExistingFile"));
        }
        string partial = target + ".part";
        using (var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 131072, true))
        {
            if (file.Length > item.Size) file.SetLength(0);
            long offset = file.Length;
            progress.Report(new(offset, item.Size));
            if (offset < item.Size)
            {
                using var inactivity = CancellationTokenSource.CreateLinkedTokenSource(ct);
                inactivity.CancelAfter(TimeSpan.FromSeconds(45));
                using var request = new HttpRequestMessage(HttpMethod.Get, item.Url);
                if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, inactivity.Token);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (range?.From != offset || range.To != item.Size - 1 || range.Length != item.Size)
                        throw new InvalidDataException(T("RangeMismatch"));
                }
                else if (response.StatusCode == HttpStatusCode.OK) offset = 0;
                else throw new InvalidDataException(T("NoFile"));
                if (response.Content.Headers.ContentLength is long count && count != item.Size - offset)
                    throw new InvalidDataException(T("SizeMismatch"));
                if (new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace < item.Size - file.Length)
                    throw new IOException(T("DiskFull"));
                file.SetLength(offset);
                file.Position = offset;
                using var stream = await response.Content.ReadAsStreamAsync(inactivity.Token);
                var buffer = new byte[131072];
                var pacer = new DownloadPacer(limit);
                var update = Stopwatch.StartNew();
                long lastBytes = offset;
                while (true)
                {
                    int permitted = await pacer.AllowAsync(buffer.Length, ct);
                    inactivity.CancelAfter(TimeSpan.FromSeconds(45));
                    int n = await stream.ReadAsync(buffer.AsMemory(0, permitted), inactivity.Token);
                    if (n == 0) break;
                    pacer.Charge(n);
                    if (file.Position + n > item.Size) throw new InvalidDataException(T("ResponseTooLarge"));
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    if (update.ElapsedMilliseconds >= 750)
                    {
                        double speed = (file.Position - lastBytes) / 1_000_000d / update.Elapsed.TotalSeconds;
                        progress.Report(new(file.Position, item.Size, SpeedMBps: speed));
                        lastBytes = file.Position;
                        update.Restart();
                    }
                }
                if (file.Length != item.Size) throw new EndOfStreamException(T("EarlyEnd"));
            }
            await file.FlushAsync(ct);
            progress.Report(new(item.Size, item.Size, true));
            file.Position = 0;
            if (!await MatchesAsync(file, item, ct))
            {
                file.SetLength(0);
                throw new InvalidDataException(T("ChecksumFailed"));
            }
        }
        ct.ThrowIfCancellationRequested();
        File.Move(partial, target);
        return target;
    }
    private static async Task<bool> MatchesAsync(Stream stream, ReleasePackage item, CancellationToken ct) =>
        Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)) == item.Sha256;
    public void Dispose() => client.Dispose();
}
