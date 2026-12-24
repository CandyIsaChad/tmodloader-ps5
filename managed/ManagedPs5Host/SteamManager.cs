using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;
using SteamKit2.Discovery;
using SteamKit2.Internal;

namespace ManagedProbe;

internal sealed record SteamAuthStatus(
    bool Connected,
    bool LoggedOn,
    string? AccountName,
    string? SteamId,
    string StateText
);

internal sealed record TerrariaInstallStatus(
    bool Installed,
    uint DepotId,
    ulong ManifestId,
    int FileCount,
    long TotalBytes,
    string ContentDir,
    string? DownloadedAtUtc
);

internal sealed record WorkshopSearchResultDto(
    string Id,
    string Title,
    uint Subscriptions,
    long FileSize,
    uint TimeUpdated,
    string ShortDescription
);

internal sealed record InstalledModDto(
    string FileName,
    long SizeBytes,
    string? WorkshopId,
    string? Title,
    string? ModVersionFolder,
    string? UpdatedAtUtc
);

internal sealed record DownloadProgressDto(
    double Fraction,
    string Message,
    long CompletedBytes,
    long TotalBytes,
    double SpeedMbps,
    int FilesDone,
    int TotalFiles
);

internal sealed class SteamSessionData
{
    public string? AccountName { get; set; }
    public string? RefreshToken { get; set; }
    public string? GuardData { get; set; }
}

internal sealed class TerrariaInstallMeta
{
    public uint DepotId { get; set; }
    public ulong ManifestId { get; set; }
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public string DownloadedAtUtc { get; set; } = string.Empty;
}

internal sealed class InstalledModMeta
{
    public string FileName { get; set; } = string.Empty;
    public string? WorkshopId { get; set; }
    public string? Title { get; set; }
    public string? ModVersionFolder { get; set; }
    public long SizeBytes { get; set; }
    public string? UpdatedAtUtc { get; set; }
}

internal sealed partial class SteamManager
{
    public const uint TerrariaAppId = 105600u;
    public const uint TmlAppId = 1281930u;

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan s_logOnTimeout = TimeSpan.FromSeconds(25);

    private static int s_debugLogHooked;
    private static Action<string>? s_debugLogSink;
    private static volatile string? s_lastSk2Error;
    private static long s_lastCdnDebugLogTick = -2000;

    private readonly uint _loginId;
    private readonly string _docsDir;
    private volatile Action<string> _log;
    private volatile Action<SteamAuthStatus> _onAuthChanged;
    private volatile Action<DownloadProgressDto> _onProgress;

    private readonly object _clientLock = new();
    private readonly SemaphoreSlim _browserConnectLock = new(1, 1);
    private SteamClient? _steamClient;
    private CallbackManager? _callbackManager;
    private SteamUser? _steamUser;
    private SteamApps? _steamApps;
    private SteamContent? _steamContent;
    private SteamUnifiedMessages? _steamUnifiedMessages;
    private PublishedFile? _publishedFile;

    private Thread? _pumpThread;
    private volatile bool _pumpRunning;

    private TaskCompletionSource<bool>? _connectTcs;
    private TaskCompletionSource<SteamUser.LoggedOnCallback>? _logOnTcs;

    private readonly ConcurrentDictionary<(uint DepotId, string Host), string> _cdnAuthTokens = new();
    private readonly ConcurrentDictionary<uint, byte[]> _depotKeyCache = new();
    private bool _tmlFreeLicenseRequested;

    private volatile bool _connected;
    private volatile bool _loggedOn;
    private string? _accountName;
    private string? _steamId;
    private string _stateText = "Signed out";

    public SteamManager(
        string docsDir,
        Action<string> log,
        Action<SteamAuthStatus> onAuthChanged,
        Action<DownloadProgressDto> onProgress)
    {
        _docsDir = docsDir;
        _loginId = ComputePersistentLoginId(docsDir);
        _log = log;
        _onAuthChanged = onAuthChanged;
        _onProgress = onProgress;

        s_debugLogSink = log;
        if (Interlocked.CompareExchange(ref s_debugLogHooked, 1, 0) == 0)
        {
            SteamKit2.DebugLog.Enabled = true;
            SteamKit2.DebugLog.AddListener((cat, msg) =>
            {
                string line = $"[SK2:{cat}] {msg}";
                if (msg.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("error", StringComparison.OrdinalIgnoreCase))
                {
                    s_lastSk2Error = line;
                }
                if (string.Equals(cat, "CDN", StringComparison.OrdinalIgnoreCase))
                {
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref s_lastCdnDebugLogTick);
                    if (now - prev < 2000 || Interlocked.CompareExchange(ref s_lastCdnDebugLogTick, now, prev) != prev)
                    {
                        return;
                    }
                }
                s_debugLogSink?.Invoke(line);
            });
        }
    }

    public string SessionPath => Path.Combine(_docsDir, "steam_session.json");
    public string TerrariaDir => Path.Combine(_docsDir, "Terraria");
    public string TerrariaContentDir => Path.Combine(TerrariaDir, "Content");
    public string TerrariaMetaPath => Path.Combine(TerrariaDir, "terraria_install_meta.json");
    public string TmlDir => Path.Combine(_docsDir, "tModLoader");
    public string WorkshopRawDir => Path.Combine(TmlDir, "Workshop");
    public string ModsDir => Path.Combine(TmlDir, "Mods");
    public string InstalledModsMetaPath => Path.Combine(TmlDir, "installed_mods.json");

    public SteamAuthStatus GetAuthStatus()
        => new(_connected, _loggedOn, _accountName, _steamId, _stateText);

    public void RebindCallbacks(Action<string> log, Action<SteamAuthStatus>? onAuthChanged, Action<DownloadProgressDto> onProgress)
    {
        _log = log;
        s_debugLogSink = log;
        _onAuthChanged = onAuthChanged ?? (_ => { });
        _onProgress = onProgress;
    }

    public TerrariaInstallStatus GetTerrariaStatus()
    {
        bool dirHasFiles = false;
        if (Directory.Exists(TerrariaContentDir))
        {
            try
            {
                dirHasFiles = Directory.EnumerateFiles(TerrariaContentDir, "*", SearchOption.AllDirectories).Any();
            }
            catch
            {
                dirHasFiles = false;
            }
        }

        if (File.Exists(TerrariaMetaPath))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<TerrariaInstallMeta>(File.ReadAllText(TerrariaMetaPath), s_jsonOptions);
                if (meta != null && dirHasFiles && meta.FileCount > 0)
                {
                    return new TerrariaInstallStatus(
                        Installed: true,
                        DepotId: meta.DepotId,
                        ManifestId: meta.ManifestId,
                        FileCount: meta.FileCount,
                        TotalBytes: meta.TotalBytes,
                        ContentDir: TerrariaContentDir,
                        DownloadedAtUtc: meta.DownloadedAtUtc
                    );
                }
            }
            catch
            {
                // Ignore broken metadata and fall through.
            }
        }

        return new TerrariaInstallStatus(
            Installed: false,
            DepotId: 0,
            ManifestId: 0,
            FileCount: 0,
            TotalBytes: 0,
            ContentDir: TerrariaContentDir,
            DownloadedAtUtc: null
        );
    }

    public List<InstalledModDto> GetInstalledMods()
    {
        Directory.CreateDirectory(ModsDir);
        Dictionary<string, InstalledModMeta> metaMap = LoadInstalledModsMeta();
        var list = new List<InstalledModDto>();

        foreach (string path in Directory.EnumerateFiles(ModsDir, "*.tmod", SearchOption.TopDirectoryOnly).OrderBy(Path.GetFileName))
        {
            var fi = new FileInfo(path);
            metaMap.TryGetValue(fi.Name, out InstalledModMeta? meta);
            list.Add(new InstalledModDto(
                FileName: fi.Name,
                SizeBytes: fi.Length,
                WorkshopId: meta?.WorkshopId,
                Title: meta?.Title,
                ModVersionFolder: meta?.ModVersionFolder,
                UpdatedAtUtc: meta?.UpdatedAtUtc ?? fi.LastWriteTimeUtc.ToString("O")
            ));
        }

        return list;
    }

    public bool DeleteInstalledMod(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Contains(".."))
        {
            throw new ArgumentException("Invalid mod filename.", nameof(fileName));
        }

        string fullPath = Path.GetFullPath(Path.Combine(ModsDir, fileName));
        string rootWithSep = Path.GetFullPath(ModsDir);
        if (!rootWithSep.EndsWith(Path.DirectorySeparatorChar))
        {
            rootWithSep += Path.DirectorySeparatorChar;
        }
        if (!fullPath.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new ArgumentException("Mod path escapes Mods directory.", nameof(fileName));
        }

        bool deleted = false;
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
            deleted = true;
        }

        Dictionary<string, InstalledModMeta> meta = LoadInstalledModsMeta();
        if (meta.Remove(fileName))
        {
            SaveInstalledModsMeta(meta);
        }

        _log($"[MOD] Deleted {fileName}");
        return deleted;
    }

    public async Task<bool> TryAutoLoginAsync(CancellationToken ct)
    {
        SteamSessionData? session = LoadSession();
        if (session == null ||
            string.IsNullOrWhiteSpace(session.AccountName) ||
            string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            SetAuthState(false, false, null, null, "Signed out");
            return false;
        }

        _log($"[STEAM] Restoring saved session for '{session.AccountName}'...");
        SetAuthState(false, false, session.AccountName, null, $"Signing in as {session.AccountName}...");

        try
        {
            await EnsureConnectedAsync(ct).ConfigureAwait(false);
            EResult res = await LogOnWithTokenAsync(session.AccountName, session.RefreshToken, ct).ConfigureAwait(false);
            if (res == EResult.OK)
            {
                return true;
            }

            _log($"[STEAM] Saved session logon failed ({res}).");
            if (IsTokenInvalidResult(res))
            {
                session.RefreshToken = null;
                SaveSession(session);
            }
            SetAuthState(_connected, false, null, null, $"Session expired ({res})");
            return false;
        }
        catch (OperationCanceledException)
        {
            SetAuthState(false, false, null, null, "Sign-in cancelled");
            throw;
        }
        catch (Exception ex)
        {
            _log($"[STEAM] Auto-login failed: {ex.Message}");
            SetAuthState(false, false, null, null, $"Offline / Auto-login failed: {ex.Message}");
            return false;
        }
    }

    public async Task LoginWithQrAsync(
        Action<string> onQrUrl,
        Action<string> onAuthStatus,
        CancellationToken ct)
    {
        onAuthStatus("Connecting to Steam...");
        SetAuthState(false, false, null, null, "Connecting to Steam...");
        await EnsureConnectedAsync(ct).ConfigureAwait(false);

        if (_steamClient == null)
        {
            throw new InvalidOperationException("SteamClient is not initialized.");
        }

        onAuthStatus("Requesting QR login challenge...");
        _log("[STEAM] Starting QR authentication session...");

        var details = new AuthSessionDetails
        {
            DeviceFriendlyName = "tModLoader PS5",
            PlatformType = EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient,
            ClientOSType = EOSType.MacOS15,
            IsPersistentSession = true,
        };

        QrAuthSession authSession = await _steamClient.Authentication.BeginAuthSessionViaQRAsync(details).ConfigureAwait(false);
        authSession.ChallengeURLChanged = () =>
        {
            string? url = authSession.ChallengeURL;
            if (!string.IsNullOrEmpty(url))
            {
                onQrUrl(url);
            }
        };

        if (!string.IsNullOrEmpty(authSession.ChallengeURL))
        {
            onQrUrl(authSession.ChallengeURL);
        }

        onAuthStatus("Scan QR code with Steam Mobile App...");
        AuthPollResult poll = await authSession.PollingWaitForResultAsync(ct).ConfigureAwait(false);

        SaveSession(new SteamSessionData
        {
            AccountName = poll.AccountName,
            RefreshToken = poll.RefreshToken,
            GuardData = poll.NewGuardData ?? LoadSession()?.GuardData,
        });

        onAuthStatus($"Signing in as {poll.AccountName}...");
        EResult logOnRes = await LogOnWithTokenAsync(poll.AccountName, poll.RefreshToken, ct).ConfigureAwait(false);
        if (logOnRes != EResult.OK)
        {
            throw new InvalidOperationException($"Steam LogOn failed after QR auth: {logOnRes}");
        }
    }

    public async Task LoginWithCredentialsAsync(
        string username,
        string password,
        bool remember,
        Func<string, string, Task<string?>> promptCodeAsync,
        Action<string> onAuthStatus,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Steam username and password are required.");
        }

        onAuthStatus("Connecting to Steam...");
        SetAuthState(false, false, username, null, "Connecting to Steam...");
        await EnsureConnectedAsync(ct).ConfigureAwait(false);

        if (_steamClient == null)
        {
            throw new InvalidOperationException("SteamClient is not initialized.");
        }

        SteamSessionData? prev = LoadSession();
        string? savedGuardData = string.Equals(prev?.AccountName, username, StringComparison.OrdinalIgnoreCase)
            ? prev?.GuardData
            : null;

        onAuthStatus($"Authenticating '{username}'...");
        _log($"[STEAM] Starting credentials authentication for '{username}'...");

        var details = new AuthSessionDetails
        {
            Username = username,
            Password = password,
            DeviceFriendlyName = "tModLoader PS5",
            PlatformType = EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient,
            ClientOSType = EOSType.MacOS15,
            IsPersistentSession = remember,
            GuardData = savedGuardData,
            Authenticator = new IosSteamAuthenticator(promptCodeAsync, onAuthStatus),
        };

        CredentialsAuthSession authSession = await _steamClient.Authentication.BeginAuthSessionViaCredentialsAsync(details).ConfigureAwait(false);
        AuthPollResult poll = await authSession.PollingWaitForResultAsync(ct).ConfigureAwait(false);

        var sessionToSave = new SteamSessionData
        {
            AccountName = remember ? poll.AccountName : (poll.NewGuardData != null ? poll.AccountName : prev?.AccountName),
            RefreshToken = remember ? poll.RefreshToken : null,
            GuardData = poll.NewGuardData ?? savedGuardData,
        };
        if (!string.IsNullOrWhiteSpace(sessionToSave.RefreshToken) || !string.IsNullOrWhiteSpace(sessionToSave.GuardData))
        {
            SaveSession(sessionToSave);
        }

        onAuthStatus($"Signing in as {poll.AccountName}...");
        EResult logOnRes = await LogOnWithTokenAsync(poll.AccountName, poll.RefreshToken, ct).ConfigureAwait(false);
        if (logOnRes != EResult.OK)
        {
            throw new InvalidOperationException($"Steam LogOn failed: {logOnRes}");
        }
    }

    public Task LogoutAsync()
    {
        try
        {
            if (File.Exists(SessionPath))
            {
                File.Delete(SessionPath);
            }
        }
        catch (Exception ex)
        {
            _log($"[STEAM] Failed removing session file: {ex.Message}");
        }

        DisconnectClient();
        _depotKeyCache.Clear();
        _cdnAuthTokens.Clear();
        _tmlFreeLicenseRequested = false;
        SetAuthState(false, false, null, null, "Signed out");
        _log("[STEAM] Signed out and cleared saved session.");
        return Task.CompletedTask;
    }

    public async Task<TerrariaInstallStatus> DownloadTerrariaContentAsync(CancellationToken ct)
    {
        EnsureLoggedOn();
        if (_steamApps == null)
        {
            throw new InvalidOperationException("SteamApps handler is unavailable.");
        }

        ReportProgress(0.0, "Fetching Terraria (AppID 105600) product info...", 0, 0, 0, 0, 0);
        _log("[TERRARIA] Requesting PICS access token and app info for AppID 105600...");

        KeyValue depotsSection = await FetchAppDepotsAsync(TerrariaAppId, ct).ConfigureAwait(false);
        (uint depotId, ulong manifestId, string osHint) = SelectTerrariaDepot(depotsSection);
        _log($"[TERRARIA] Selected depot {depotId} ({osHint}), public manifest {manifestId}");

        byte[] depotKey = await GetDepotKeyAsync(TerrariaAppId, depotId, ct).ConfigureAwait(false);

        Directory.CreateDirectory(TerrariaContentDir);

        (int fileCount, long totalBytes) = await DownloadDepotFilesAsync(
            appId: TerrariaAppId,
            depotId: depotId,
            manifestId: manifestId,
            depotKey: depotKey,
            isUgc: false,
            outputRootDir: TerrariaContentDir,
            mapRelativePath: MapTerrariaContentRelativePath,
            label: "Terraria Content",
            ct: ct
        ).ConfigureAwait(false);

        var meta = new TerrariaInstallMeta
        {
            DepotId = depotId,
            ManifestId = manifestId,
            FileCount = fileCount,
            TotalBytes = totalBytes,
            DownloadedAtUtc = DateTime.UtcNow.ToString("O"),
        };
        File.WriteAllText(TerrariaMetaPath, JsonSerializer.Serialize(meta, s_jsonOptions));

        ReportProgress(1.0, $"Terraria Content ready ({fileCount} files, {totalBytes / (1024.0 * 1024.0):F1} MiB)", totalBytes, totalBytes, 0, fileCount, fileCount);
        _log($"[TERRARIA] Completed Content/ sync: {fileCount} files ({totalBytes / (1024.0 * 1024.0):F2} MiB).");
        return GetTerrariaStatus();
    }

    public async Task<List<WorkshopSearchResultDto>> SearchWorkshopAsync(string query, int page, CancellationToken ct)
    {
        EnsureLoggedOn();
        if (_publishedFile == null)
        {
            throw new InvalidOperationException("PublishedFile service is unavailable.");
        }

        string trimmed = (query ?? string.Empty).Trim();
        uint queryType = string.IsNullOrEmpty(trimmed)
            ? (uint)SteamKit2.Internal.EPublishedFileQueryType.k_PublishedFileQueryType_RankedByTotalUniqueSubscriptions
            : (uint)SteamKit2.Internal.EPublishedFileQueryType.k_PublishedFileQueryType_RankedByTextSearch;

        var req = new CPublishedFile_QueryFiles_Request
        {
            appid = TmlAppId,
            page = (uint)Math.Max(1, page),
            numperpage = 20,
            query_type = queryType,
            search_text = trimmed,
            return_short_description = true,
            return_metadata = true,
            strip_description_bbcode = true,
        };

        SteamUnifiedMessages.ServiceMethodResponse<CPublishedFile_QueryFiles_Response> resp =
            await _publishedFile.QueryFiles(req).ToTask().WaitAsync(ct).ConfigureAwait(false);
        if (resp.Result != EResult.OK)
        {
            throw new InvalidOperationException($"Workshop search failed: {resp.Result}");
        }

        var results = new List<WorkshopSearchResultDto>(resp.Body.publishedfiledetails.Count);
        foreach (PublishedFileDetails item in resp.Body.publishedfiledetails)
        {
            if (item.result != (uint)EResult.OK && item.publishedfileid == 0)
            {
                continue;
            }
            if ((EWorkshopFileType)item.file_type == EWorkshopFileType.Collection)
            {
                // Still show collections? Mark clearly so users can distinguish collections from mods.
            }

            string title = string.IsNullOrWhiteSpace(item.title) ? $"Workshop {item.publishedfileid}" : item.title;
            if ((EWorkshopFileType)item.file_type == EWorkshopFileType.Collection)
            {
                title = $"[Collection] {title}";
            }

            string desc = (item.short_description ?? string.Empty)
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
            if (desc.Length > 140)
            {
                desc = desc[..137] + "...";
            }

            results.Add(new WorkshopSearchResultDto(
                Id: item.publishedfileid.ToString(CultureInfo.InvariantCulture),
                Title: title,
                Subscriptions: item.subscriptions,
                FileSize: (long)item.file_size,
                TimeUpdated: item.time_updated,
                ShortDescription: desc
            ));
        }

        _log($"[WORKSHOP] Search '{trimmed}' (page {Math.Max(1, page)}) returned {results.Count} items.");
        return results;
    }

    public async Task EnsureConnectedForBrowserAsync(CancellationToken ct)
    {
        if (_loggedOn && _connected && _publishedFile != null)
        {
            return;
        }

        await _browserConnectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loggedOn && _connected && _publishedFile != null)
            {
                return;
            }

            bool restored = await TryAutoLoginAsync(ct).ConfigureAwait(false);
            if (restored && _loggedOn)
            {
                return;
            }

            _log("[ModBrowser] Connecting to Steam anonymously for Workshop browsing...");
            await EnsureConnectedAsync(ct).ConfigureAwait(false);
            EResult anonRes = await LogOnAnonymousAsync(ct).ConfigureAwait(false);
            if (anonRes != EResult.OK)
            {
                throw new InvalidOperationException($"Steam anonymous logon failed: {anonRes}");
            }
        }
        finally
        {
            _browserConnectLock.Release();
        }
    }

    private async Task<EResult> LogOnAnonymousAsync(CancellationToken ct)
    {
        if (_steamUser == null)
        {
            throw new InvalidOperationException("SteamUser handler not available.");
        }

        var tcs = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        _logOnTcs = tcs;

        _steamUser.LogOnAnonymous();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(s_logOnTimeout);
        SteamUser.LoggedOnCallback cb;
        try
        {
            cb = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for Steam anonymous LogOn response.");
        }

        if (cb.Result == EResult.OK)
        {
            string steamIdStr = cb.ClientSteamID?.ConvertToUInt64().ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            SetAuthState(true, true, "anonymous", steamIdStr, "Connected anonymously");
            _log($"[STEAM] Connected anonymously (SteamID={steamIdStr}, CellID={cb.CellID}).");
        }
        else
        {
            SetAuthState(_connected, false, null, null, $"Anonymous sign-in error: {cb.Result}");
        }

        return cb.Result;
    }

    public async Task<(List<PublishedFileDetails> Items, uint Total)> QueryWorkshopBrowserPageAsync(
        uint page,
        uint numPerPage,
        uint queryType,
        uint days,
        string? searchText,
        IReadOnlyList<string>? requiredTags,
        IReadOnlyList<(string Key, string Value)>? requiredKvTags,
        CancellationToken ct)
    {
        await EnsureConnectedForBrowserAsync(ct).ConfigureAwait(false);
        if (_publishedFile == null)
        {
            throw new InvalidOperationException("PublishedFile service is unavailable.");
        }

        var req = new CPublishedFile_QueryFiles_Request
        {
            appid = TmlAppId,
            page = Math.Max(1u, page),
            numperpage = Math.Clamp(numPerPage, 1u, 50u),
            query_type = queryType,
            search_text = searchText ?? string.Empty,
            return_kv_tags = true,
            return_tags = true,
            return_children = true,
            return_metadata = true,
            return_short_description = true,
            return_previews = true,
        };
        if (days > 0)
        {
            req.days = days;
        }

        if (requiredTags != null)
        {
            foreach (string tag in requiredTags)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    req.requiredtags.Add(tag);
                }
            }
        }

        if (requiredKvTags != null)
        {
            foreach ((string key, string value) in requiredKvTags)
            {
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                {
                    req.required_kv_tags.Add(new CPublishedFile_QueryFiles_Request.KVTag
                    {
                        key = key,
                        value = value,
                    });
                }
            }
        }

        SteamUnifiedMessages.ServiceMethodResponse<CPublishedFile_QueryFiles_Response> resp =
            await _publishedFile.QueryFiles(req).ToTask().WaitAsync(ct).ConfigureAwait(false);
        if (resp.Result != EResult.OK)
        {
            throw new InvalidOperationException($"Workshop query failed: {resp.Result}");
        }

        return (resp.Body.publishedfiledetails, resp.Body.total);
    }

    public async Task<List<PublishedFileDetails>> GetWorkshopDetailsBatchAsync(
        IReadOnlyList<ulong> ids,
        CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new List<PublishedFileDetails>();
        }

        await EnsureConnectedForBrowserAsync(ct).ConfigureAwait(false);
        if (_publishedFile == null)
        {
            throw new InvalidOperationException("PublishedFile service is unavailable.");
        }

        var req = new CPublishedFile_GetDetails_Request
        {
            appid = TmlAppId,
            includechildren = true,
            includekvtags = true,
            includetags = true,
            includemetadata = true,
            short_description = true,
        };
        foreach (ulong id in ids)
        {
            req.publishedfileids.Add(id);
        }

        SteamUnifiedMessages.ServiceMethodResponse<CPublishedFile_GetDetails_Response> resp =
            await _publishedFile.GetDetails(req).ToTask().WaitAsync(ct).ConfigureAwait(false);
        if (resp.Result != EResult.OK)
        {
            throw new InvalidOperationException($"Workshop GetDetails failed: {resp.Result}");
        }

        return resp.Body.publishedfiledetails;
    }

    public async Task<List<InstalledModDto>> InstallWorkshopItemAsync(string input, CancellationToken ct)
    {
        EnsureLoggedOn();
        if (_publishedFile == null || _steamApps == null)
        {
            throw new InvalidOperationException("Steam Workshop services unavailable.");
        }

        ulong rootId = ParseWorkshopId(input);
        _log($"[WORKSHOP] Resolving Workshop item {rootId}...");
        ReportProgress(0.0, $"Resolving Workshop {rootId}...", 0, 0, 0, 0, 0);

        if (!_tmlFreeLicenseRequested)
        {
            try
            {
                await _steamApps.RequestFreeLicense(TmlAppId).ToTask().WaitAsync(ct).ConfigureAwait(false);
                _tmlFreeLicenseRequested = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log($"[WORKSHOP] RequestFreeLicense(1281930) note: {ex.Message}");
            }
        }

        uint workshopDepotId = TmlAppId;
        try
        {
            KeyValue tmlDepots = await FetchAppDepotsAsync(TmlAppId, ct).ConfigureAwait(false);
            uint parsedWorkshopDepot = tmlDepots["workshopdepot"].AsUnsignedInteger();
            if (parsedWorkshopDepot != 0)
            {
                workshopDepotId = parsedWorkshopDepot;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log($"[WORKSHOP] Using default workshop depot {workshopDepotId} ({ex.Message})");
        }

        var itemsToDownload = new List<PublishedFileDetails>();
        var visited = new HashSet<ulong>();
        await ResolveWorkshopTreeAsync(rootId, visited, itemsToDownload, ct).ConfigureAwait(false);

        if (itemsToDownload.Count == 0)
        {
            throw new InvalidOperationException($"No downloadable mod items found for Workshop ID {rootId}.");
        }

        _log($"[WORKSHOP] Resolved {itemsToDownload.Count} item(s) to install (workshop depot {workshopDepotId}).");

        byte[]? workshopDepotKey = null;
        if (itemsToDownload.Any(d => d.hcontent_file > 0))
        {
            workshopDepotKey = await GetDepotKeyAsync(TmlAppId, workshopDepotId, ct).ConfigureAwait(false);
        }

        Directory.CreateDirectory(ModsDir);
        Directory.CreateDirectory(WorkshopRawDir);

        Dictionary<string, InstalledModMeta> modMeta = LoadInstalledModsMeta();
        var installedNow = new List<InstalledModDto>();

        for (int idx = 0; idx < itemsToDownload.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            PublishedFileDetails details = itemsToDownload[idx];
            string itemTitle = string.IsNullOrWhiteSpace(details.title) ? details.publishedfileid.ToString(CultureInfo.InvariantCulture) : details.title;
            string itemDir = Path.Combine(WorkshopRawDir, details.publishedfileid.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(itemDir);

            _log($"[WORKSHOP] ({idx + 1}/{itemsToDownload.Count}) Installing '{itemTitle}' ({details.publishedfileid})...");

            if (!string.IsNullOrWhiteSpace(details.file_url))
            {
                await DownloadWorkshopWebFileAsync(details, itemDir, idx, itemsToDownload.Count, ct).ConfigureAwait(false);
            }
            else if (details.hcontent_file > 0)
            {
                await DownloadWorkshopDepotItemAsync(
                    workshopDepotId,
                    details,
                    workshopDepotKey!,
                    itemDir,
                    ct
                ).ConfigureAwait(false);
            }
            else
            {
                _log($"[WORKSHOP] Skipping {details.publishedfileid} ('{itemTitle}'): no hcontent_file or file_url.");
                continue;
            }

            List<(string FullPath, string? VersionFolder)> selectedTmods = SelectLatestTmodFilesOnDisk(itemDir);
            if (selectedTmods.Count == 0)
            {
                _log($"[WORKSHOP] Warning: No .tmod files found inside downloaded Workshop item {details.publishedfileid}.");
                continue;
            }

            foreach ((string srcTmodPath, string? verFolder) in selectedTmods)
            {
                string fileName = Path.GetFileName(srcTmodPath);
                string dstTmodPath = Path.Combine(ModsDir, fileName);
                File.Copy(srcTmodPath, dstTmodPath, overwrite: true);
                var fi = new FileInfo(dstTmodPath);

                var entry = new InstalledModMeta
                {
                    FileName = fileName,
                    WorkshopId = details.publishedfileid.ToString(CultureInfo.InvariantCulture),
                    Title = itemTitle,
                    ModVersionFolder = verFolder,
                    SizeBytes = fi.Length,
                    UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                };
                modMeta[fileName] = entry;
                installedNow.Add(new InstalledModDto(
                    entry.FileName,
                    entry.SizeBytes,
                    entry.WorkshopId,
                    entry.Title,
                    entry.ModVersionFolder,
                    entry.UpdatedAtUtc
                ));

                _log($"[WORKSHOP] Installed {fileName} ({fi.Length / (1024.0 * 1024.0):F2} MiB, folder={verFolder ?? "root"})");
            }
        }

        SaveInstalledModsMeta(modMeta);
        ReportProgress(1.0, $"Installed {installedNow.Count} mod file(s)", 0, 0, 0, installedNow.Count, installedNow.Count);
        return GetInstalledMods();
    }

    private async Task ResolveWorkshopTreeAsync(
        ulong pubFileId,
        HashSet<ulong> visited,
        List<PublishedFileDetails> output,
        CancellationToken ct)
    {
        if (visited.Count >= 64 || !visited.Add(pubFileId))
        {
            return;
        }

        var req = new CPublishedFile_GetDetails_Request
        {
            appid = TmlAppId,
            includechildren = true,
            includemetadata = true,
        };
        req.publishedfileids.Add(pubFileId);

        SteamUnifiedMessages.ServiceMethodResponse<CPublishedFile_GetDetails_Response> resp =
            await _publishedFile!.GetDetails(req).ToTask().WaitAsync(ct).ConfigureAwait(false);
        if (resp.Result != EResult.OK)
        {
            throw new InvalidOperationException($"PublishedFile.GetDetails failed for {pubFileId}: {resp.Result}");
        }

        PublishedFileDetails? details = resp.Body.publishedfiledetails.FirstOrDefault();
        if (details == null || details.result != (uint)EResult.OK)
        {
            uint err = details?.result ?? 0;
            throw new InvalidOperationException($"Workshop item {pubFileId} not found or inaccessible (EResult={(EResult)err}).");
        }

        var fileType = (EWorkshopFileType)details.file_type;
        if (fileType == EWorkshopFileType.Collection)
        {
            _log($"[WORKSHOP] Expanding collection '{details.title}' ({details.children.Count} items)...");
            foreach (PublishedFileDetails.Child child in details.children)
            {
                await ResolveWorkshopTreeAsync(child.publishedfileid, visited, output, ct).ConfigureAwait(false);
            }
            return;
        }

        // Recurse required mod dependencies listed in children before/alongside the parent mod.
        if (details.children.Count > 0)
        {
            foreach (PublishedFileDetails.Child dep in details.children)
            {
                await ResolveWorkshopTreeAsync(dep.publishedfileid, visited, output, ct).ConfigureAwait(false);
            }
        }

        if (details.consumer_appid != 0 && details.consumer_appid != TmlAppId)
        {
            _log($"[WORKSHOP] Skipping {pubFileId}: belongs to AppID {details.consumer_appid}, not tModLoader ({TmlAppId}).");
            return;
        }

        output.Add(details);
    }

    private async Task DownloadWorkshopDepotItemAsync(
        uint workshopDepotId,
        PublishedFileDetails details,
        byte[] depotKey,
        string itemDir,
        CancellationToken ct)
    {
        string title = string.IsNullOrWhiteSpace(details.title) ? details.publishedfileid.ToString(CultureInfo.InvariantCulture) : details.title;
        string label = $"Mod: {title}";
        CdnServerPool serverPool = await CreateHealthyCdnServerPoolAsync(TmlAppId, label, ct).ConfigureAwait(false);

        using var cdnClient = new SteamKit2.CDN.Client(_steamClient!);
        DepotManifest manifest = await DownloadManifestWithRetryAsync(
            cdnClient,
            serverPool,
            TmlAppId,
            workshopDepotId,
            details.hcontent_file,
            isUgc: true,
            depotKey,
            ct
        ).ConfigureAwait(false);

        List<DepotManifest.FileData> manifestFiles = manifest.Files ?? new List<DepotManifest.FileData>();
        HashSet<string> selectedPaths = SelectLatestTmodRelativePaths(manifestFiles);

        await DownloadManifestSelectedFilesAsync(
            cdnClient,
            serverPool,
            TmlAppId,
            workshopDepotId,
            depotKey,
            manifestFiles,
            itemDir,
            file =>
            {
                string norm = file.FileName.Replace('\\', '/').TrimStart('/');
                if (selectedPaths.Count > 0)
                {
                    return selectedPaths.Contains(norm) ? norm : null;
                }
                return norm;
            },
            label,
            ct
        ).ConfigureAwait(false);
    }

    private async Task DownloadWorkshopWebFileAsync(
        PublishedFileDetails details,
        string itemDir,
        int index,
        int total,
        CancellationToken ct)
    {
        string rawName = string.IsNullOrWhiteSpace(details.filename)
            ? $"{details.publishedfileid}.tmod"
            : Path.GetFileName(details.filename.Replace('\\', '/'));
        string destPath = Path.Combine(itemDir, rawName);
        string tmpPath = destPath + ".tmltmp";

        using HttpClient http = IosHttpHelper.CreateHttpClient(
            allowDecompression: true,
            connectTimeout: TimeSpan.FromSeconds(15),
            totalTimeout: TimeSpan.FromMinutes(10),
            userAgentProduct: "tModLoader-iOS",
            userAgentVersion: "0.3"
        );
        using HttpResponseMessage resp = await http.GetAsync(details.file_url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long totalBytes = resp.Content.Headers.ContentLength ?? (long)details.file_size;

        long done = 0;
        var sw = Stopwatch.StartNew();
        long lastReport = 0;

        await using (Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (true)
                {
                    int read = await src.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }
                    await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;

                    long ms = sw.ElapsedMilliseconds;
                    if (ms - lastReport >= 200)
                    {
                        lastReport = ms;
                        double speed = ms > 0 ? (done / (1024.0 * 1024.0)) / (ms / 1000.0) : 0.0;
                        double frac = totalBytes > 0 ? Math.Clamp((double)done / totalBytes, 0.0, 1.0) : 0.5;
                        ReportProgress(frac, $"Workshop ({index + 1}/{total}) {rawName}: {done / (1024.0 * 1024.0):F1} MiB ({speed:F1} MiB/s)", done, totalBytes, speed, index, total);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        if (File.Exists(destPath))
        {
            File.Delete(destPath);
        }
        File.Move(tmpPath, destPath);
    }

    private async Task<(int FileCount, long TotalBytes)> DownloadDepotFilesAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        byte[] depotKey,
        bool isUgc,
        string outputRootDir,
        Func<DepotManifest.FileData, string?> mapRelativePath,
        string label,
        CancellationToken ct)
    {
        ReportProgress(0.01, $"{label}: Probing Steam CDN servers...", 0, 0, 0, 0, 0);
        CdnServerPool serverPool = await CreateHealthyCdnServerPoolAsync(appId, label, ct).ConfigureAwait(false);

        _log($"[{label}] Using {serverPool.ActiveCount}/{serverPool.TotalCount} CDN servers (primary: {serverPool.PrimaryHost}). Downloading manifest {manifestId}...");
        ReportProgress(0.02, $"{label}: Downloading manifest...", 0, 0, 0, 0, 0);

        using var cdnClient = new SteamKit2.CDN.Client(_steamClient!);
        DepotManifest manifest = await DownloadManifestWithRetryAsync(
            cdnClient,
            serverPool,
            appId,
            depotId,
            manifestId,
            isUgc,
            depotKey,
            ct
        ).ConfigureAwait(false);

        List<DepotManifest.FileData> files = manifest.Files ?? new List<DepotManifest.FileData>();
        return await DownloadManifestSelectedFilesAsync(
            cdnClient,
            serverPool,
            appId,
            depotId,
            depotKey,
            files,
            outputRootDir,
            mapRelativePath,
            label,
            ct
        ).ConfigureAwait(false);
    }

    private async Task<DepotManifest> DownloadManifestWithRetryAsync(
        SteamKit2.CDN.Client cdnClient,
        CdnServerPool serverPool,
        uint appId,
        uint depotId,
        ulong manifestId,
        bool isUgc,
        byte[]? depotKey,
        CancellationToken ct)
    {
        ulong requestCode = 0;
        DateTime requestCodeExpiry = DateTime.MinValue;
        Exception? lastError = null;
        int maxAttempts = Math.Clamp(serverPool.TotalCount * 2, 6, 12);
        var triedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            SteamKit2.CDN.Server server = serverPool.Acquire(triedHosts);

            if (requestCode == 0 || DateTime.UtcNow >= requestCodeExpiry)
            {
                requestCode = await _steamContent!.GetManifestRequestCode(
                    depotId,
                    appId,
                    manifestId,
                    isUgc ? null : "public"
                ).WaitAsync(ct).ConfigureAwait(false);
                requestCodeExpiry = DateTime.UtcNow.AddMinutes(4);
                if (requestCode == 0)
                {
                    throw new InvalidOperationException($"Steam denied manifest request code for depot {depotId} manifest {manifestId} (AppID {appId}).");
                }
            }

            _cdnAuthTokens.TryGetValue((depotId, server.Host ?? string.Empty), out string? cdnToken);

            try
            {
                DepotManifest manifest = await cdnClient.DownloadManifestAsync(
                    depotId,
                    manifestId,
                    requestCode,
                    server,
                    depotKey,
                    null,
                    cdnToken
                ).WaitAsync(ct).ConfigureAwait(false);
                serverPool.ReportSuccess(server);
                return manifest;
            }
            catch (SteamKitWebRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden && server.Host != null && !_cdnAuthTokens.ContainsKey((depotId, server.Host)))
            {
                await RequestCdnAuthTokenAsync(appId, depotId, server.Host, ct).ConfigureAwait(false);
                lastError = ex;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (!string.IsNullOrEmpty(server.Host))
                {
                    triedHosts.Add(server.Host);
                }
                serverPool.ReportFailure(server, quarantine: true);
                lastError = ex;
                _log($"[CDN] Manifest retry {attempt + 1}/{maxAttempts} ({server.Host}): {ex.Message}");
            }
        }

        throw new InvalidOperationException($"Failed to download manifest {manifestId} for depot {depotId}: {lastError?.Message}", lastError);
    }

    private async Task<(int FileCount, long TotalBytes)> DownloadManifestSelectedFilesAsync(
        SteamKit2.CDN.Client cdnClient,
        CdnServerPool serverPool,
        uint appId,
        uint depotId,
        byte[]? depotKey,
        List<DepotManifest.FileData> manifestFiles,
        string outputRootDir,
        Func<DepotManifest.FileData, string?> mapRelativePath,
        string label,
        CancellationToken ct)
    {
        string fullRoot = Path.GetFullPath(outputRootDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        var selected = new List<(DepotManifest.FileData File, string RelPath, string DestPath)>();
        long totalBytes = 0;

        foreach (DepotManifest.FileData file in manifestFiles)
        {
            if (file.Flags.HasFlag(EDepotFileFlag.Directory))
            {
                continue;
            }
            string? rel = mapRelativePath(file);
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }
            rel = rel.Replace('\\', '/').TrimStart('/');
            string dest = Path.GetFullPath(Path.Combine(fullRoot, rel));
            if (!dest.StartsWith(rootWithSep, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Blocked unsafe manifest file path: {file.FileName}");
            }

            selected.Add((file, rel, dest));
            totalBytes += (long)file.TotalSize;
        }

        if (selected.Count == 0)
        {
            return (0, 0);
        }

        int totalFiles = selected.Count;
        int filesDone = 0;
        long bytesCompleted = 0;
        var pending = new List<(DepotManifest.FileData File, string RelPath, string DestPath)>();

        foreach (var entry in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (IsExistingFileValid(entry.DestPath, entry.File))
            {
                filesDone++;
                bytesCompleted += (long)entry.File.TotalSize;
            }
            else
            {
                pending.Add(entry);
            }
        }

        _log($"[{label}] Manifest matched {totalFiles} file(s) ({totalBytes / (1024.0 * 1024.0):F2} MiB); {filesDone} cached, {pending.Count} to download.");

        if (pending.Count == 0)
        {
            ReportProgress(1.0, $"{label}: All {totalFiles} files verified", totalBytes, totalBytes, 0, totalFiles, totalFiles);
            return (totalFiles, totalBytes);
        }

        var sw = Stopwatch.StartNew();
        long lastProgressTick = 0;
        long newlyDownloadedBytes = 0;
        string currentItemName = pending[0].RelPath;
        object progressLock = new();

        void MaybeReport(string itemName, bool force = false)
        {
            lock (progressLock)
            {
                currentItemName = itemName;
                long nowTick = Environment.TickCount64;
                if (!force && nowTick - lastProgressTick < 200)
                {
                    return;
                }
                lastProgressTick = nowTick;
                double elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                double speedMbps = (Volatile.Read(ref newlyDownloadedBytes) / (1024.0 * 1024.0)) / elapsedSec;
                long doneBytes = Math.Min(totalBytes, Volatile.Read(ref bytesCompleted));
                int doneFilesCount = Volatile.Read(ref filesDone);
                double frac = totalBytes > 0 ? Math.Clamp((double)doneBytes / totalBytes, 0.0, 1.0) : (double)doneFilesCount / totalFiles;
                string shortName = Path.GetFileName(currentItemName);
                ReportProgress(
                    frac,
                    $"{label}: {doneFilesCount}/{totalFiles} files ({doneBytes / (1024.0 * 1024.0):F1}/{totalBytes / (1024.0 * 1024.0):F1} MiB, {speedMbps:F1} MiB/s) {shortName}",
                    doneBytes,
                    totalBytes,
                    speedMbps,
                    doneFilesCount,
                    totalFiles
                );
            }
        }

        MaybeReport(pending[0].RelPath, force: true);

        using var chunkLimiter = new SemaphoreSlim(6, 6);

        await Parallel.ForEachAsync(
            pending,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 6,
                CancellationToken = ct,
            },
            async (item, itemCt) =>
            {
                itemCt.ThrowIfCancellationRequested();
                string? parentDir = Path.GetDirectoryName(item.DestPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                string tmpPath = item.DestPath + ".tmltmp";
                if (item.File.TotalSize == 0 || item.File.Chunks.Count == 0)
                {
                    await using var empty = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None);
                }
                else if (item.File.Chunks.Count == 1)
                {
                    DepotManifest.ChunkData chunk = item.File.Chunks[0];
                    await chunkLimiter.WaitAsync(itemCt).ConfigureAwait(false);
                    int bufLen = Math.Max(1, Math.Max((int)chunk.UncompressedLength, (int)chunk.CompressedLength));
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(bufLen);
                    try
                    {
                        int written = await DownloadChunkWithRetryAsync(
                            cdnClient,
                            serverPool,
                            appId,
                            depotId,
                            chunk,
                            buffer,
                            depotKey,
                            itemCt
                        ).ConfigureAwait(false);

                        await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                        {
                            if (chunk.Offset > 0)
                            {
                                fs.Seek((long)chunk.Offset, SeekOrigin.Begin);
                            }
                            await fs.WriteAsync(buffer.AsMemory(0, written), itemCt).ConfigureAwait(false);
                            if ((ulong)written + chunk.Offset < item.File.TotalSize)
                            {
                                fs.SetLength((long)item.File.TotalSize);
                            }
                            await fs.FlushAsync(itemCt).ConfigureAwait(false);
                        }

                        Interlocked.Add(ref bytesCompleted, written);
                        Interlocked.Add(ref newlyDownloadedBytes, written);
                        MaybeReport(item.RelPath);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        chunkLimiter.Release();
                    }
                }
                else
                {
                    await using var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true);
                    fs.SetLength((long)item.File.TotalSize);
                    using var writeLock = new SemaphoreSlim(1, 1);

                    Task[] chunkTasks = new Task[item.File.Chunks.Count];
                    for (int i = 0; i < item.File.Chunks.Count; i++)
                    {
                        DepotManifest.ChunkData chunk = item.File.Chunks[i];
                        chunkTasks[i] = Task.Run(async () =>
                        {
                            await chunkLimiter.WaitAsync(itemCt).ConfigureAwait(false);
                            int bufLen = Math.Max(1, Math.Max((int)chunk.UncompressedLength, (int)chunk.CompressedLength));
                            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufLen);
                            try
                            {
                                int written = await DownloadChunkWithRetryAsync(
                                    cdnClient,
                                    serverPool,
                                    appId,
                                    depotId,
                                    chunk,
                                    buffer,
                                    depotKey,
                                    itemCt
                                ).ConfigureAwait(false);

                                await writeLock.WaitAsync(itemCt).ConfigureAwait(false);
                                try
                                {
                                    fs.Seek((long)chunk.Offset, SeekOrigin.Begin);
                                    await fs.WriteAsync(buffer.AsMemory(0, written), itemCt).ConfigureAwait(false);
                                }
                                finally
                                {
                                    writeLock.Release();
                                }

                                Interlocked.Add(ref bytesCompleted, written);
                                Interlocked.Add(ref newlyDownloadedBytes, written);
                                MaybeReport(item.RelPath);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(buffer);
                                chunkLimiter.Release();
                            }
                        }, itemCt);
                    }

                    await Task.WhenAll(chunkTasks).ConfigureAwait(false);
                    await fs.FlushAsync(itemCt).ConfigureAwait(false);
                }

                if (item.File.FileHash is { Length: 20 })
                {
                    byte[] actualSha1 = ComputeFileSha1(tmpPath);
                    if (!actualSha1.AsSpan().SequenceEqual(item.File.FileHash))
                    {
                        try { File.Delete(tmpPath); } catch { }
                        throw new InvalidDataException($"SHA-1 checksum mismatch for '{item.RelPath}'.");
                    }
                }

                if (File.Exists(item.DestPath))
                {
                    File.Delete(item.DestPath);
                }
                File.Move(tmpPath, item.DestPath);

                Interlocked.Increment(ref filesDone);
                MaybeReport(item.RelPath);
            }
        ).ConfigureAwait(false);

        MaybeReport(pending[^1].RelPath, force: true);
        return (totalFiles, totalBytes);
    }

    private async Task<int> DownloadChunkWithRetryAsync(
        SteamKit2.CDN.Client cdnClient,
        CdnServerPool serverPool,
        uint appId,
        uint depotId,
        DepotManifest.ChunkData chunk,
        byte[] buffer,
        byte[]? depotKey,
        CancellationToken ct)
    {
        Exception? lastErr = null;
        int maxAttempts = Math.Clamp(serverPool.TotalCount, 6, 12);
        var triedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            SteamKit2.CDN.Server server = serverPool.Acquire(triedHosts);
            _cdnAuthTokens.TryGetValue((depotId, server.Host ?? string.Empty), out string? cdnToken);

            try
            {
                int bytesWritten = await cdnClient.DownloadDepotChunkAsync(
                    depotId,
                    chunk,
                    server,
                    buffer,
                    depotKey,
                    null,
                    cdnToken
                ).WaitAsync(ct).ConfigureAwait(false);
                serverPool.ReportSuccess(server);
                return bytesWritten;
            }
            catch (SteamKitWebRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden && server.Host != null && !_cdnAuthTokens.ContainsKey((depotId, server.Host)))
            {
                await RequestCdnAuthTokenAsync(appId, depotId, server.Host, ct).ConfigureAwait(false);
                lastErr = ex;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (!string.IsNullOrEmpty(server.Host))
                {
                    triedHosts.Add(server.Host);
                }
                serverPool.ReportFailure(server, quarantine: true);
                lastErr = ex;
            }
        }

        throw new InvalidOperationException($"Failed to download chunk {Convert.ToHexString(chunk.ChunkID ?? Array.Empty<byte>())} after retries: {lastErr?.Message}", lastErr);
    }

    private async Task RequestCdnAuthTokenAsync(uint appId, uint depotId, string host, CancellationToken ct)
    {
        SteamContent.CDNAuthToken auth = await _steamContent!.GetCDNAuthToken(appId, depotId, host).WaitAsync(ct).ConfigureAwait(false);
        if (auth.Result == EResult.OK && !string.IsNullOrEmpty(auth.Token))
        {
            _cdnAuthTokens[(depotId, host)] = auth.Token;
        }
    }

    private async Task<KeyValue> FetchAppDepotsAsync(uint appId, CancellationToken ct)
    {
        SteamApps.PICSTokensCallback tokens =
            await _steamApps!.PICSGetAccessTokens(appId, null).ToTask().WaitAsync(ct).ConfigureAwait(false);

        ulong accessToken = 0;
        tokens.AppTokens.TryGetValue(appId, out accessToken);

        var req = new SteamApps.PICSRequest(appId, accessToken);
        AsyncJobMultiple<SteamApps.PICSProductInfoCallback>.ResultSet resultSet =
            await _steamApps.PICSGetProductInfo(new[] { req }, Array.Empty<SteamApps.PICSRequest>()).ToTask().WaitAsync(ct).ConfigureAwait(false);

        if (resultSet.Results == null)
        {
            throw new InvalidOperationException($"Empty PICS response for AppID {appId}.");
        }

        foreach (SteamApps.PICSProductInfoCallback cb in resultSet.Results)
        {
            if (cb.Apps.TryGetValue(appId, out SteamApps.PICSProductInfoCallback.PICSProductInfo? appInfo))
            {
                KeyValue depots = appInfo.KeyValues["depots"];
                if (depots != KeyValue.Invalid)
                {
                    return depots;
                }
            }
        }

        throw new InvalidOperationException($"Missing depots section in PICS app info for AppID {appId}.");
    }

    private static (uint DepotId, ulong ManifestId, string OsHint) SelectTerrariaDepot(KeyValue depotsSection)
    {
        (uint DepotId, ulong ManifestId, string OsHint, int Priority)? best = null;

        foreach (KeyValue depot in depotsSection.Children)
        {
            if (!uint.TryParse(depot.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint depotId))
            {
                continue;
            }

            string? gidStr = depot["manifests"]["public"]["gid"].Value;
            if (string.IsNullOrEmpty(gidStr) ||
                !ulong.TryParse(gidStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong manifestId))
            {
                continue;
            }

            string osList = depot["config"]["oslist"].Value ?? string.Empty;
            int priority = 3;
            string osHint = string.IsNullOrEmpty(osList) ? "shared" : osList;
            if (osList.Contains("windows", StringComparison.OrdinalIgnoreCase))
            {
                priority = 0;
            }
            else if (osList.Contains("linux", StringComparison.OrdinalIgnoreCase))
            {
                priority = 1;
            }
            else if (osList.Contains("macos", StringComparison.OrdinalIgnoreCase))
            {
                priority = 2;
            }

            if (best == null || priority < best.Value.Priority)
            {
                best = (depotId, manifestId, osHint, priority);
            }
        }

        if (best == null)
        {
            throw new InvalidOperationException("No public Terraria depot manifest found in PICS info.");
        }

        return (best.Value.DepotId, best.Value.ManifestId, best.Value.OsHint);
    }

    private async Task<byte[]> GetDepotKeyAsync(uint appId, uint depotId, CancellationToken ct)
    {
        if (_depotKeyCache.TryGetValue(depotId, out byte[]? cached))
        {
            return cached;
        }

        SteamApps.DepotKeyCallback keyCb =
            await _steamApps!.GetDepotDecryptionKey(depotId, appId).ToTask().WaitAsync(ct).ConfigureAwait(false);
        if (keyCb.Result != EResult.OK || keyCb.DepotKey == null || keyCb.DepotKey.Length == 0)
        {
            throw new InvalidOperationException(
                $"Failed to obtain decryption key for depot {depotId} / AppID {appId} (EResult={keyCb.Result}). Verify PC Terraria is owned on this Steam account."
            );
        }

        _depotKeyCache[depotId] = keyCb.DepotKey;
        return keyCb.DepotKey;
    }

    private static string? MapTerrariaContentRelativePath(DepotManifest.FileData file)
    {
        string norm = file.FileName.Replace('\\', '/').TrimStart('/');
        if (norm.StartsWith("Content/", StringComparison.OrdinalIgnoreCase))
        {
            return norm["Content/".Length..];
        }
        int idx = norm.IndexOf("/Content/", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            return norm[(idx + "/Content/".Length)..];
        }
        return null;
    }

    private async Task<CdnServerPool> CreateHealthyCdnServerPoolAsync(uint appId, string label, CancellationToken ct)
    {
        IReadOnlyCollection<SteamKit2.CDN.Server> allServers =
            await _steamContent!.GetServersForSteamPipe(_steamClient!.CellID).WaitAsync(ct).ConfigureAwait(false);
        List<SteamKit2.CDN.Server> servers = FilterCdnServers(allServers, appId);
        if (servers.Count == 0)
        {
            throw new InvalidOperationException($"No Steam CDN servers returned for AppID {appId}.");
        }

        var candidates = new List<SteamKit2.CDN.Server>(24);
        var candidateSet = new HashSet<SteamKit2.CDN.Server>();
        foreach (SteamKit2.CDN.Server s in servers.Take(16))
        {
            if (candidateSet.Add(s))
            {
                candidates.Add(s);
            }
        }
        foreach (SteamKit2.CDN.Server s in servers.Where(x => string.Equals(x.Type, "CDN", StringComparison.OrdinalIgnoreCase)))
        {
            if (candidates.Count >= 24)
            {
                break;
            }
            if (candidateSet.Add(s))
            {
                candidates.Add(s);
            }
        }

        var sw = Stopwatch.StartNew();
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int liveFound = 0;

        var probeResults = new (SteamKit2.CDN.Server Server, long LatencyMs)[candidates.Count];
        Task[] probeTasks = new Task[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            int idx = i;
            SteamKit2.CDN.Server s = candidates[idx];
            int port = s.Port > 0
                ? s.Port
                : (s.Protocol == SteamKit2.CDN.Server.ConnectionProtocol.HTTPS ? 443 : 80);

            probeTasks[idx] = Task.Run(async () =>
            {
                long ms = -1;
                try
                {
                    ms = await IosHttpHelper.ProbeTcpLatencyMsAsync(s.Host!, port, TimeSpan.FromMilliseconds(2000), probeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    ms = -1;
                }
                probeResults[idx] = (s, ms);
                if (ms >= 0 && Interlocked.Increment(ref liveFound) == 6)
                {
                    try { probeCts.CancelAfter(250); } catch { }
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(probeTasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var live = probeResults.Where(r => r.LatencyMs >= 0).OrderBy(r => r.LatencyMs).ToList();
        var dead = probeResults.Where(r => r.LatencyMs < 0).Select(r => r.Server).ToList();
        var unprobed = servers.Where(s => !candidateSet.Contains(s)).ToList();

        if (live.Count > 0)
        {
            _log($"[{label}] CDN probe: {live.Count}/{candidates.Count} reachable in {sw.ElapsedMilliseconds} ms (fastest: {live[0].Server.Host} {live[0].LatencyMs} ms; quarantined {dead.Count})");
            return new CdnServerPool(
                live.Select(r => r.Server),
                dead.Concat(unprobed)
            );
        }

        _log($"[{label}] CDN probe: 0/{candidates.Count} reachable in {sw.ElapsedMilliseconds} ms; falling back to all {servers.Count} filtered servers");
        return new CdnServerPool(servers, Array.Empty<SteamKit2.CDN.Server>());
    }

    private static List<SteamKit2.CDN.Server> FilterCdnServers(IReadOnlyCollection<SteamKit2.CDN.Server> servers, uint appId)
    {
        var ordered = servers
            .Where(s =>
                !string.IsNullOrEmpty(s.Host) &&
                !s.SteamChinaOnly &&
                !s.UseAsProxy &&
                (string.Equals(s.Type, "SteamCache", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(s.Type, "CDN", StringComparison.OrdinalIgnoreCase)) &&
                (s.AllowedAppIds.Length == 0 || s.AllowedAppIds.Contains(appId)))
            .OrderBy(s => s.Protocol == SteamKit2.CDN.Server.ConnectionProtocol.HTTPS ? 0 : 1)
            .ThenBy(s => s.WeightedLoad);

        var seen = new HashSet<(string Host, int Port, SteamKit2.CDN.Server.ConnectionProtocol Protocol)>();
        var result = new List<SteamKit2.CDN.Server>();
        foreach (SteamKit2.CDN.Server s in ordered)
        {
            int port = s.Port > 0
                ? s.Port
                : (s.Protocol == SteamKit2.CDN.Server.ConnectionProtocol.HTTPS ? 443 : 80);
            if (seen.Add((s.Host!.ToLowerInvariant(), port, s.Protocol)))
            {
                result.Add(s);
            }
        }
        return result;
    }

    private sealed class CdnServerPool
    {
        private sealed class Entry
        {
            public Entry(SteamKit2.CDN.Server server, long quarantinedUntilTick)
            {
                Server = server;
                QuarantinedUntilTick = quarantinedUntilTick;
            }

            public SteamKit2.CDN.Server Server { get; }
            public long QuarantinedUntilTick;
            public int FailureCount;
        }

        private const long QuarantineDurationMs = 5 * 60 * 1000;
        private readonly object _lock = new();
        private readonly Entry[] _entries;
        private uint _cursor;

        public CdnServerPool(
            IEnumerable<SteamKit2.CDN.Server> activeServers,
            IEnumerable<SteamKit2.CDN.Server> quarantinedServers)
        {
            long until = Environment.TickCount64 + QuarantineDurationMs;
            var list = new List<Entry>();
            foreach (SteamKit2.CDN.Server s in activeServers)
            {
                list.Add(new Entry(s, 0));
            }
            foreach (SteamKit2.CDN.Server s in quarantinedServers)
            {
                list.Add(new Entry(s, until));
            }
            if (list.Count == 0)
            {
                throw new ArgumentException("CDN server pool cannot be empty.");
            }
            _entries = list.ToArray();
        }

        public int TotalCount => _entries.Length;

        public int ActiveCount
        {
            get
            {
                long now = Environment.TickCount64;
                lock (_lock)
                {
                    int count = 0;
                    for (int i = 0; i < _entries.Length; i++)
                    {
                        if (now >= _entries[i].QuarantinedUntilTick)
                        {
                            count++;
                        }
                    }
                    return count;
                }
            }
        }

        public string PrimaryHost => _entries[0].Server.Host ?? string.Empty;

        public SteamKit2.CDN.Server Acquire(HashSet<string>? excludeHosts = null)
        {
            long now = Environment.TickCount64;
            lock (_lock)
            {
                uint n = (uint)_entries.Length;
                int start = (int)(unchecked(_cursor++) % n);

                for (int i = 0; i < _entries.Length; i++)
                {
                    Entry e = _entries[(start + i) % _entries.Length];
                    string host = e.Server.Host ?? string.Empty;
                    if (now >= e.QuarantinedUntilTick && (excludeHosts == null || !excludeHosts.Contains(host)))
                    {
                        return e.Server;
                    }
                }

                for (int i = 0; i < _entries.Length; i++)
                {
                    Entry e = _entries[(start + i) % _entries.Length];
                    if (now >= e.QuarantinedUntilTick)
                    {
                        return e.Server;
                    }
                }

                for (int i = 0; i < _entries.Length; i++)
                {
                    _entries[i].QuarantinedUntilTick = 0;
                }
                return _entries[start].Server;
            }
        }

        public void ReportSuccess(SteamKit2.CDN.Server server)
        {
            lock (_lock)
            {
                for (int i = 0; i < _entries.Length; i++)
                {
                    if (ReferenceEquals(_entries[i].Server, server))
                    {
                        _entries[i].FailureCount = 0;
                        _entries[i].QuarantinedUntilTick = 0;
                        return;
                    }
                }
            }
        }

        public void ReportFailure(SteamKit2.CDN.Server server, bool quarantine)
        {
            long until = Environment.TickCount64 + QuarantineDurationMs;
            lock (_lock)
            {
                for (int i = 0; i < _entries.Length; i++)
                {
                    if (ReferenceEquals(_entries[i].Server, server))
                    {
                        _entries[i].FailureCount++;
                        if (quarantine)
                        {
                            _entries[i].QuarantinedUntilTick = until;
                        }
                        return;
                    }
                }
            }
        }
    }

    private static HashSet<string> SelectLatestTmodRelativePaths(List<DepotManifest.FileData> files)
    {
        var tmodEntries = new List<(string NormPath, string? Folder, (int Major, int Minor, int Patch, int Build) Ver, bool HasVer)>();

        foreach (DepotManifest.FileData f in files)
        {
            if (f.Flags.HasFlag(EDepotFileFlag.Directory))
            {
                continue;
            }
            string norm = f.FileName.Replace('\\', '/').TrimStart('/');
            if (!norm.EndsWith(".tmod", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && TryParseModVersionFolder(parts[0], out var ver))
            {
                tmodEntries.Add((norm, parts[0], ver, true));
            }
            else if (parts.Length >= 2 && TryParseModVersionFolder(parts[^2], out var parentVer))
            {
                tmodEntries.Add((norm, parts[^2], parentVer, true));
            }
            else
            {
                tmodEntries.Add((norm, null, default, false));
            }
        }

        if (tmodEntries.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var versioned = tmodEntries.Where(e => e.HasVer).ToList();
        if (versioned.Count > 0)
        {
            var maxVer = versioned
                .Select(e => e.Ver)
                .OrderByDescending(v => v.Major)
                .ThenByDescending(v => v.Minor)
                .ThenByDescending(v => v.Patch)
                .ThenByDescending(v => v.Build)
                .First();
            return versioned
                .Where(e => e.Ver == maxVer)
                .Select(e => e.NormPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return tmodEntries.Select(e => e.NormPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static List<(string FullPath, string? VersionFolder)> SelectLatestTmodFilesOnDisk(string itemDir)
    {
        string fullRoot = Path.GetFullPath(itemDir);
        string[] all = Directory.EnumerateFiles(fullRoot, "*.tmod", SearchOption.AllDirectories).ToArray();
        if (all.Length == 0)
        {
            return new List<(string, string?)>();
        }

        var candidates = new List<(string FullPath, string? VerFolder, (int Major, int Minor, int Patch, int Build) Ver, bool HasVer)>();
        foreach (string path in all)
        {
            string rel = Path.GetRelativePath(fullRoot, path).Replace('\\', '/');
            string[] parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && TryParseModVersionFolder(parts[0], out var ver))
            {
                candidates.Add((path, parts[0], ver, true));
            }
            else if (parts.Length >= 2 && TryParseModVersionFolder(parts[^2], out var parentVer))
            {
                candidates.Add((path, parts[^2], parentVer, true));
            }
            else
            {
                candidates.Add((path, parts.Length >= 2 ? parts[^2] : null, default, false));
            }
        }

        var versioned = candidates.Where(c => c.HasVer).ToList();
        if (versioned.Count > 0)
        {
            var maxVer = versioned
                .Select(c => c.Ver)
                .OrderByDescending(v => v.Major)
                .ThenByDescending(v => v.Minor)
                .ThenByDescending(v => v.Patch)
                .ThenByDescending(v => v.Build)
                .First();
            return versioned
                .Where(c => c.Ver == maxVer)
                .Select(c => (c.FullPath, c.VerFolder))
                .ToList();
        }

        return candidates.Select(c => (c.FullPath, c.VerFolder)).ToList();
    }

    private static bool TryParseModVersionFolder(string segment, out (int Major, int Minor, int Patch, int Build) ver)
    {
        ver = default;
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        string s = segment.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        string[] parts = s.Split('.');
        if (parts.Length == 0 || parts.Length > 4)
        {
            return false;
        }

        int[] nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]))
            {
                return false;
            }
        }

        ver = (nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    private static ulong ParseWorkshopId(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException("Please enter a Workshop ID or URL.", nameof(input));
        }

        string trimmed = input.Trim();
        if (ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out ulong direct) && direct > 0)
        {
            return direct;
        }

        Match m = WorkshopIdRegex().Match(trimmed);
        if (m.Success && ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong urlId) && urlId > 0)
        {
            return urlId;
        }

        throw new ArgumentException($"Could not parse a Steam Workshop ID from '{trimmed}'.", nameof(input));
    }

    [GeneratedRegex(@"[?&]id=(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex WorkshopIdRegex();

    private static bool IsExistingFileValid(string destPath, DepotManifest.FileData file)
    {
        if (!File.Exists(destPath))
        {
            return false;
        }
        var fi = new FileInfo(destPath);
        return (ulong)fi.Length == file.TotalSize;
    }

    private static byte[] ComputeFileSha1(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        return SHA1.HashData(fs);
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        SteamClient? existing = _steamClient;
        if (existing != null && existing.IsConnected && _pumpRunning)
        {
            _connected = true;
            return;
        }

        await IosHttpHelper.RunNetworkProbeOnceAsync(_log, ct).ConfigureAwait(false);

        s_lastSk2Error = null;
        (ProtocolTypes Protocols, bool AllowDirectoryFetch)[] schedules =
        {
            (ProtocolTypes.WebSocket | ProtocolTypes.Tcp, true),
            (ProtocolTypes.Tcp, true),
            (ProtocolTypes.Tcp, false),
            (ProtocolTypes.WebSocket, false),
        };

        Exception? lastError = null;
        int attemptNum = 0;

        foreach ((ProtocolTypes protocols, bool allowDirectoryFetch) in schedules)
        {
            ct.ThrowIfCancellationRequested();
            attemptNum++;
            _log($"[STEAM] Connect attempt {attemptNum} ({protocols}, dir={allowDirectoryFetch})...");

            TaskCompletionSource<bool> connectTcs;
            lock (_clientLock)
            {
                if (_steamClient != null && _steamClient.IsConnected && _pumpRunning)
                {
                    _connected = true;
                    return;
                }
                CreateClientLocked(protocols, allowDirectoryFetch);
                connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _connectTcs = connectTcs;
                _steamClient!.Connect();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(s_connectTimeout);
            try
            {
                await connectTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                DisconnectClient();
                throw;
            }
            catch (OperationCanceledException)
            {
                lastError = new TimeoutException($"Timed out connecting to Steam CM ({protocols}, dir={allowDirectoryFetch}).");
                _log($"[STEAM] Attempt {attemptNum} timed out.");
                try { _steamClient?.Disconnect(); } catch { }
            }
            catch (Exception ex)
            {
                lastError = ex;
                _log($"[STEAM] Attempt {attemptNum} failed: {ex.Message}");
            }
        }

        DisconnectClient();
        string detail = s_lastSk2Error != null ? $" ({s_lastSk2Error})" : string.Empty;
        throw new InvalidOperationException(
            $"Unable to connect to Steam after {attemptNum} attempts{detail}",
            lastError
        );
    }

    private void CreateClientLocked(ProtocolTypes protocols, bool allowDirectoryFetch)
    {
        StopClientLocked();

        SteamConfiguration cfg = SteamConfiguration.Create(b =>
        {
            b.WithProtocolTypes(protocols)
             .WithDirectoryFetch(allowDirectoryFetch)
             .WithMachineInfoProvider(new IosMachineInfoProvider(_docsDir))
             .WithHttpClientFactory(CreateIosHttpClient);
            if (!allowDirectoryFetch)
            {
                b.WithServerListProvider(new StaticFallbackServerListProvider());
            }
        });
        _steamClient = new SteamClient(cfg);
        _callbackManager = new CallbackManager(_steamClient);
        _steamUser = _steamClient.GetHandler<SteamUser>();
        _steamApps = _steamClient.GetHandler<SteamApps>();
        _steamContent = _steamClient.GetHandler<SteamContent>();
        _steamUnifiedMessages = _steamClient.GetHandler<SteamUnifiedMessages>();
        _publishedFile = _steamUnifiedMessages?.CreateService<PublishedFile>();

        _callbackManager.Subscribe<SteamClient.ConnectedCallback>(OnConnected);
        _callbackManager.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected);
        _callbackManager.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn);
        _callbackManager.Subscribe<SteamUser.LoggedOffCallback>(OnLoggedOff);

        _pumpRunning = true;
        _pumpThread = new Thread(CallbackPumpLoop)
        {
            IsBackground = true,
            Name = "SteamCallbackPump",
        };
        _pumpThread.Start();
    }

    private async Task<EResult> LogOnWithTokenAsync(string accountName, string accessToken, CancellationToken ct)
    {
        if (_steamUser == null)
        {
            throw new InvalidOperationException("SteamUser handler not available.");
        }

        var tcs = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        _logOnTcs = tcs;

        _steamUser.LogOn(new SteamUser.LogOnDetails
        {
            Username = accountName,
            AccessToken = accessToken,
            ShouldRememberPassword = true,
            ClientOSType = EOSType.MacOS15,
            LoginID = _loginId,
        });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(s_logOnTimeout);
        SteamUser.LoggedOnCallback cb;
        try
        {
            cb = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for Steam LogOn response.");
        }

        if (cb.Result == EResult.OK)
        {
            string steamIdStr = cb.ClientSteamID?.ConvertToUInt64().ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            SetAuthState(true, true, accountName, steamIdStr, $"Signed in as {accountName}");
            _log($"[STEAM] Signed in as '{accountName}' (SteamID={steamIdStr}, CellID={cb.CellID}).");
        }
        else
        {
            SetAuthState(_connected, false, null, null, $"Sign-in error: {cb.Result}");
        }

        return cb.Result;
    }

    private void CallbackPumpLoop()
    {
        while (_pumpRunning)
        {
            try
            {
                _callbackManager?.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
            }
            catch (Exception ex)
            {
                _log($"[STEAM] Callback pump error: {ex.Message}");
                Thread.Sleep(250);
            }
        }
    }

    private void OnConnected(SteamClient.ConnectedCallback callback)
    {
        _connected = true;
        _connectTcs?.TrySetResult(true);
    }

    private void OnDisconnected(SteamClient.DisconnectedCallback callback)
    {
        bool wasLoggedOn = _loggedOn;
        _connected = false;
        _loggedOn = false;

        if (!callback.UserInitiated)
        {
            _connectTcs?.TrySetException(new InvalidOperationException("Disconnected from Steam while connecting."));
            _logOnTcs?.TrySetException(new InvalidOperationException("Disconnected from Steam during logon."));
        }

        if (wasLoggedOn && !callback.UserInitiated)
        {
            SetAuthState(false, false, null, null, "Disconnected from Steam");
            _log("[STEAM] Disconnected from Steam unexpectedly.");
        }
    }

    private void OnLoggedOn(SteamUser.LoggedOnCallback callback)
    {
        _logOnTcs?.TrySetResult(callback);
    }

    private void OnLoggedOff(SteamUser.LoggedOffCallback callback)
    {
        _loggedOn = false;
        SetAuthState(_connected, false, null, null, $"Logged off ({callback.Result})");
        _log($"[STEAM] Logged off: {callback.Result}");
    }

    public void DisconnectForGameplay()
    {
        DisconnectClient();
        s_debugLogSink = null;
        SteamKit2.DebugLog.Enabled = false;
    }

    private void DisconnectClient()
    {
        lock (_clientLock)
        {
            StopClientLocked();
        }
    }

    private void StopClientLocked()
    {
        _pumpRunning = false;
        if (_loggedOn && _steamClient is { IsConnected: true })
        {
            try
            {
                _steamUser?.LogOff();
            }
            catch { }
        }
        try
        {
            _steamClient?.Disconnect();
        }
        catch { }

        if (_pumpThread != null && Thread.CurrentThread != _pumpThread)
        {
            _pumpThread.Join(TimeSpan.FromMilliseconds(500));
        }

        _pumpThread = null;
        _callbackManager = null;
        _steamUser = null;
        _steamApps = null;
        _steamContent = null;
        _steamUnifiedMessages = null;
        _publishedFile = null;
        _steamClient = null;
        _connected = false;
        _loggedOn = false;
    }

    private void EnsureLoggedOn()
    {
        if (!_loggedOn || _steamClient == null || !_steamClient.IsConnected)
        {
            throw new InvalidOperationException("Please sign in to Steam first.");
        }
    }

    private void SetAuthState(bool connected, bool loggedOn, string? accountName, string? steamId, string stateText)
    {
        _connected = connected;
        _loggedOn = loggedOn;
        _accountName = accountName;
        _steamId = steamId;
        _stateText = stateText;
        _onAuthChanged(GetAuthStatus());
    }

    private void ReportProgress(double fraction, string message, long doneBytes, long totalBytes, double speedMbps, int filesDone, int totalFiles)
    {
        _onProgress(new DownloadProgressDto(
            Fraction: Math.Clamp(fraction, 0.0, 1.0),
            Message: message,
            CompletedBytes: doneBytes,
            TotalBytes: totalBytes,
            SpeedMbps: speedMbps,
            FilesDone: filesDone,
            TotalFiles: totalFiles
        ));
    }

    private SteamSessionData? LoadSession()
    {
        if (!File.Exists(SessionPath))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<SteamSessionData>(File.ReadAllText(SessionPath), s_jsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void SaveSession(SteamSessionData data)
    {
        Directory.CreateDirectory(_docsDir);
        string json = JsonSerializer.Serialize(data, s_jsonOptions);
        File.WriteAllText(SessionPath, json);
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(SessionPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // Ignore on filesystems that reject chmod.
        }
    }

    private Dictionary<string, InstalledModMeta> LoadInstalledModsMeta()
    {
        if (!File.Exists(InstalledModsMetaPath))
        {
            return new Dictionary<string, InstalledModMeta>(StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, InstalledModMeta>>(File.ReadAllText(InstalledModsMetaPath), s_jsonOptions);
            return dict != null
                ? new Dictionary<string, InstalledModMeta>(dict, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, InstalledModMeta>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, InstalledModMeta>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveInstalledModsMeta(Dictionary<string, InstalledModMeta> map)
    {
        Directory.CreateDirectory(TmlDir);
        File.WriteAllText(InstalledModsMetaPath, JsonSerializer.Serialize(map, s_jsonOptions));
    }

    private static bool IsTokenInvalidResult(EResult res) => res is
        EResult.InvalidPassword or
        EResult.AccessDenied or
        EResult.Expired or
        EResult.AccountLogonDenied or
        EResult.InvalidLoginAuthCode or
        EResult.Revoked;

    private sealed class IosSteamAuthenticator : IAuthenticator
    {
        private readonly Func<string, string, Task<string?>> _promptAsync;
        private readonly Action<string> _onStatus;

        public IosSteamAuthenticator(Func<string, string, Task<string?>> promptAsync, Action<string> onStatus)
        {
            _promptAsync = promptAsync;
            _onStatus = onStatus;
        }

        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            _onStatus("Waiting for approval in Steam Mobile App...");
            return Task.FromResult(true);
        }

        public async Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
        {
            string msg = previousCodeWasIncorrect
                ? "Previous authenticator code was incorrect. Enter current Steam Guard mobile code:"
                : "Enter the 5-character Steam Guard mobile authenticator code:";
            string? code = await _promptAsync("Steam Guard Code", msg).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new OperationCanceledException("Steam Guard code entry cancelled.");
            }
            return code.Trim();
        }

        public async Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
        {
            string msg = previousCodeWasIncorrect
                ? $"Previous code was incorrect. Enter the Steam Guard code sent to {email}:"
                : $"Enter the Steam Guard code sent to {email}:";
            string? code = await _promptAsync("Steam Guard Email Code", msg).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new OperationCanceledException("Steam Guard email code entry cancelled.");
            }
            return code.Trim();
        }
    }

    private static HttpClient CreateIosHttpClient(HttpClientPurpose purpose)
    {
        return IosHttpHelper.CreateHttpClient(
            allowDecompression: purpose != HttpClientPurpose.CMWebSocket,
            connectTimeout: TimeSpan.FromSeconds(15),
            totalTimeout: TimeSpan.FromSeconds(30),
            userAgentProduct: "SteamKit",
            userAgentVersion: "3.5.0"
        );
    }

    private sealed class StaticFallbackServerListProvider : IServerListProvider
    {
        public DateTime LastServerListRefresh => DateTime.UtcNow;

        public Task<IEnumerable<ServerRecord>> FetchServerListAsync()
        {
            IEnumerable<ServerRecord> records = new[]
            {
                ServerRecord.CreateWebSocketServer(SmartCMServerList.DefaultServerWebsocket),
                ServerRecord.CreateDnsSocketServer(SmartCMServerList.DefaultServerNetfilter),
            };
            return Task.FromResult(records);
        }

        public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints)
            => Task.CompletedTask;
    }

    private static uint ComputePersistentLoginId(string docsDir)
    {
        byte[] seed = IosMachineInfoProvider.LoadOrCreateSeedPublic(docsDir);
        uint hash = 2166136261u;
        foreach (byte b in seed)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        // Keep LoginID distinct from default 0 and other devices (tag with 'P' in high byte)
        return (hash & 0x00FFFFFFu) | 0x50000000u;
    }

    private sealed class IosMachineInfoProvider : IMachineInfoProvider
    {
        private readonly byte[] _machineGuid;
        private readonly byte[] _macAddress;
        private readonly byte[] _diskId;

        public IosMachineInfoProvider(string docsDir)
        {
            byte[] seed = LoadOrCreateSeed(docsDir);
            _machineGuid = seed;
            byte[] derived = SHA256.HashData(seed);
            _macAddress = new byte[6];
            Array.Copy(derived, 0, _macAddress, 0, 6);
            _macAddress[0] = (byte)((_macAddress[0] & 0xFE) | 0x02);
            _diskId = new byte[16];
            Array.Copy(derived, 6, _diskId, 0, 16);
        }

        public byte[] GetMachineGuid() => (byte[])_machineGuid.Clone();
        public byte[] GetMacAddress() => (byte[])_macAddress.Clone();
        public byte[] GetDiskId() => (byte[])_diskId.Clone();

        public static byte[] LoadOrCreateSeedPublic(string docsDir) => LoadOrCreateSeed(docsDir);

        private static byte[] LoadOrCreateSeed(string docsDir)
        {
            string idPath = Path.Combine(docsDir, ".steamkit_machine_id");
            try
            {
                if (File.Exists(idPath))
                {
                    byte[] existing = File.ReadAllBytes(idPath);
                    if (existing.Length == 16)
                    {
                        return existing;
                    }
                }
            }
            catch
            {
                // Regenerate below if unreadable.
            }

            byte[] created = Guid.NewGuid().ToByteArray();
            try
            {
                Directory.CreateDirectory(docsDir);
                File.WriteAllBytes(idPath, created);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(idPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch
            {
                // Continue with in-memory ID if filesystem write fails.
            }
            return created;
        }
    }
}
