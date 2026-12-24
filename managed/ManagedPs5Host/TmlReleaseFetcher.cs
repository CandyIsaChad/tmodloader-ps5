using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ManagedProbe;

internal sealed record TmlInstallStatus(
    bool Installed,
    string Tag,
    bool TmlDllExists,
    bool FnaDllExists,
    bool ReLogicDllExists,
    string InstallDir,
    string? DownloadedAtUtc
);

internal sealed class TmlInstallMeta
{
    public string Tag { get; set; } = string.Empty;
    public string DownloadedAtUtc { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public long ArchiveBytes { get; set; }
    public int ExtractedFiles { get; set; }
}

internal static class TmlReleaseFetcher
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/tModLoader/tModLoader/releases/latest";
    private const string FallbackTag = "v2026.10.3.1";
    private const string FallbackZipUrl = "https://github.com/tModLoader/tModLoader/releases/download/v2026.10.3.1/tModLoader.zip";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static string GetInstallDir(string docsDir)
        => Path.Combine(docsDir, "tModLoader");

    public static TmlInstallStatus GetStatus(string docsDir)
    {
        string installDir = GetInstallDir(docsDir);
        bool tmlExists = File.Exists(Path.Combine(installDir, "tModLoader.dll"));
        bool fnaExists = HasAssembly(installDir, "FNA.dll");
        bool relogicExists = HasAssembly(installDir, "ReLogic.dll");

        string tag = string.Empty;
        string? downloadedAt = null;
        string metaPath = Path.Combine(installDir, "tml_install_meta.json");
        if (File.Exists(metaPath))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<TmlInstallMeta>(File.ReadAllText(metaPath), s_jsonOptions);
                if (meta != null)
                {
                    tag = meta.Tag ?? string.Empty;
                    downloadedAt = meta.DownloadedAtUtc;
                }
            }
            catch
            {
                // Ignore corrupt/partial metadata; file presence still reflects install state.
            }
        }

        return new TmlInstallStatus(
            Installed: tmlExists && fnaExists && relogicExists,
            Tag: tag,
            TmlDllExists: tmlExists,
            FnaDllExists: fnaExists,
            ReLogicDllExists: relogicExists,
            InstallDir: installDir,
            DownloadedAtUtc: downloadedAt
        );
    }

    private static bool HasAssembly(string installDir, string fileName)
    {
        if (!Directory.Exists(installDir))
        {
            return false;
        }
        if (File.Exists(Path.Combine(installDir, fileName)))
        {
            return true;
        }
        string subName = Path.GetFileNameWithoutExtension(fileName);
        if (File.Exists(Path.Combine(installDir, "Libraries", subName, "1.0.0", fileName)))
        {
            return true;
        }
        string libsDir = Path.Combine(installDir, "Libraries");
        if (!Directory.Exists(libsDir))
        {
            return false;
        }
        try
        {
            return Directory.EnumerateFiles(libsDir, fileName, SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    }

    public static async Task<TmlInstallStatus> DownloadAndInstallLatestAsync(
        string docsDir,
        Action<string> log,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        string installDir = GetInstallDir(docsDir);
        string downloadsDir = Path.Combine(installDir, "_downloads");
        string zipPath = Path.Combine(downloadsDir, "tModLoader.zip");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(downloadsDir);

        using HttpClient http = IosHttpHelper.CreateHttpClient(
            allowDecompression: true,
            connectTimeout: TimeSpan.FromSeconds(15),
            totalTimeout: TimeSpan.FromMinutes(10),
            userAgentProduct: "tModLoader-iOS",
            userAgentVersion: "0.3"
        );
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        string tag = FallbackTag;
        string downloadUrl = FallbackZipUrl;

        onProgress(0.0, "Querying latest official tModLoader release...");
        log($"[TML] Checking {LatestReleaseApiUrl}...");

        try
        {
            using var apiReq = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            using HttpResponseMessage apiResp = await http.SendAsync(apiReq, ct).ConfigureAwait(false);
            if (apiResp.IsSuccessStatusCode)
            {
                string json = await apiResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("tag_name", out JsonElement tagEl) &&
                    tagEl.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(tagEl.GetString()))
                {
                    tag = tagEl.GetString()!;
                }

                if (root.TryGetProperty("assets", out JsonElement assetsEl) &&
                    assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement asset in assetsEl.EnumerateArray())
                    {
                        string? name = asset.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() : null;
                        string? url = asset.TryGetProperty("browser_download_url", out JsonElement uEl) ? uEl.GetString() : null;
                        if (string.Equals(name, "tModLoader.zip", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(url))
                        {
                            downloadUrl = url!;
                            break;
                        }
                    }
                }

                log($"[TML] Resolved release {tag}: {downloadUrl}");
            }
            else
            {
                log($"[TML] GitHub API returned {(int)apiResp.StatusCode}; falling back to {FallbackTag}");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"[TML] GitHub API query failed ({ex.Message}); falling back to {FallbackTag}");
        }

        try
        {
            long archiveBytes = 0;
            using (var dlReq = new HttpRequestMessage(HttpMethod.Get, downloadUrl))
            using (HttpResponseMessage dlResp = await http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                dlResp.EnsureSuccessStatusCode();
                long totalBytes = dlResp.Content.Headers.ContentLength ?? -1L;

                await using Stream netStream = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[65536];
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    archiveBytes += read;

                    long elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastReportMs >= 200)
                    {
                        lastReportMs = elapsedMs;
                        double speedMbps = elapsedMs > 0 ? (archiveBytes / (1024.0 * 1024.0)) / (elapsedMs / 1000.0) : 0.0;
                        double dlMb = archiveBytes / (1024.0 * 1024.0);
                        if (totalBytes > 0)
                        {
                            double frac = Math.Clamp((double)archiveBytes / totalBytes, 0.0, 1.0);
                            double totalMb = totalBytes / (1024.0 * 1024.0);
                            onProgress(0.75 * frac, $"Downloading tModLoader {tag}: {dlMb:F1} / {totalMb:F1} MiB ({speedMbps:F1} MiB/s)");
                        }
                        else
                        {
                            onProgress(0.35, $"Downloading tModLoader {tag}: {dlMb:F1} MiB ({speedMbps:F1} MiB/s)");
                        }
                    }
                }
            }

            log($"[TML] Downloaded tModLoader.zip ({archiveBytes / (1024.0 * 1024.0):F2} MiB). Extracting...");
            onProgress(0.75, $"Extracting tModLoader {tag}...");

            int extractedFiles = await Task.Run(() => ExtractZipSafely(zipPath, installDir, tag, onProgress, ct), ct).ConfigureAwait(false);

            var meta = new TmlInstallMeta
            {
                Tag = tag,
                DownloadedAtUtc = DateTime.UtcNow.ToString("O"),
                SourceUrl = downloadUrl,
                ArchiveBytes = archiveBytes,
                ExtractedFiles = extractedFiles,
            };
            File.WriteAllText(Path.Combine(installDir, "tml_install_meta.json"), JsonSerializer.Serialize(meta, s_jsonOptions));

            log($"[TML] Wrote tml_install_meta.json ({extractedFiles} files). Verifying install...");
            TmlInstallStatus status = GetStatus(docsDir);
            log($"[TML] Verification: installed={status.Installed} tml={status.TmlDllExists} fna={status.FnaDllExists} relogic={status.ReLogicDllExists}");
            if (!status.Installed)
            {
                throw new InvalidOperationException(
                    $"Extracted tModLoader archive, but expected assemblies missing (tModLoader={status.TmlDllExists}, FNA={status.FnaDllExists}, ReLogic={status.ReLogicDllExists})."
                );
            }

            onProgress(1.0, $"tModLoader {tag} ready ({extractedFiles} files)");
            log($"[TML] Installed tModLoader {tag} to {installDir} ({extractedFiles} files).");
            return status;
        }
        finally
        {
            try
            {
                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }
                if (Directory.Exists(downloadsDir) && !Directory.EnumerateFileSystemEntries(downloadsDir).Any())
                {
                    Directory.Delete(downloadsDir);
                }
            }
            catch
            {
                // Best-effort cleanup of temp download directory.
            }
        }
    }

    private static int ExtractZipSafely(
        string zipPath,
        string installDir,
        string tag,
        Action<double, string> onProgress,
        CancellationToken ct)
    {
        string fullRoot = Path.GetFullPath(installDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        int totalEntries = Math.Max(1, archive.Entries.Count);
        int processed = 0;
        int extractedFiles = 0;
        long lastReportTick = Environment.TickCount64;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            processed++;

            string rel = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(rel))
            {
                continue;
            }

            string destPath = Path.GetFullPath(Path.Combine(fullRoot, rel));
            if (!destPath.StartsWith(rootWithSep, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Blocked unsafe zip entry path: {entry.FullName}");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using Stream src = entry.Open();
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            src.CopyTo(dst);
            extractedFiles++;

            long nowTick = Environment.TickCount64;
            if (nowTick - lastReportTick >= 200)
            {
                lastReportTick = nowTick;
                double frac = (double)processed / totalEntries;
                onProgress(0.75 + 0.25 * frac, $"Extracting tModLoader {tag}: {processed}/{totalEntries}");
            }
        }

        return extractedFiles;
    }
}
