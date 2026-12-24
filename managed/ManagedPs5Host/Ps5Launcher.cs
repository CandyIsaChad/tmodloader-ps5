using System.Runtime.InteropServices;
using System.Text;
using ManagedProbe;

namespace ManagedPs5Host;

/// <summary>
/// Interactive native PS5 launcher controller wired to SteamManager (SteamKit2)
/// and the native SDL3/RADV Vulkan UI (src/ps5_launcher_ui.c).
/// </summary>
internal static class Ps5Launcher
{
    private const int ActionNone = 0;
    private const int ActionSteamQr = 1;
    private const int ActionSteamCreds = 2;
    private const int ActionSteamGuard = 3;
    private const int ActionDownloadTerr = 4;
    private const int ActionDownloadTml = 5;
    private const int ActionLaunch = 6;
    private const int ActionSteamLogout = 7;
    private const int ActionCancel = 8;
    private const int ActionQuit = 9;

    private const int FlagSteamLoggedIn = 1 << 0;
    private const int FlagTerrariaInstalled = 1 << 1;
    private const int FlagTmlInstalled = 1 << 2;
    private const int FlagBusy = 1 << 3;
    private const int FlagQrActive = 1 << 4;
    private const int FlagCredsModal = 1 << 5;
    private const int FlagGuardModal = 1 << 6;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int UiOpenFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UiCloseFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UiSetStateFn(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string steamStatus,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string terrariaStatus,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string tmlStatus,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string actionMsg,
        float progress,
        int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UiSetQrFn(IntPtr modules, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UiPushLogFn([MarshalAs(UnmanagedType.LPUTF8Str)] string line);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int UiPollActionFn(IntPtr outBuf, int bufSz);

    private static UiOpenFn? s_uiOpen;
    private static UiCloseFn? s_uiClose;
    private static UiSetStateFn? s_uiSetState;
    private static UiSetQrFn? s_uiSetQr;
    private static UiPushLogFn? s_uiPushLog;
    private static UiPollActionFn? s_uiPollAction;

    private static readonly object s_stateLock = new();
    private static string s_steamStatus = "Signed out";
    private static string s_terrariaStatus = "Not installed";
    private static string s_tmlStatus = "Not installed";
    private static string s_actionMsg = "Ready.";
    private static float s_progress;
    private static bool s_steamLoggedIn;
    private static bool s_terrariaOk;
    private static bool s_tmlOk;
    private static bool s_busy;
    private static bool s_qrActive;
    private static bool s_credsModal;
    private static bool s_guardModal;

    private static CancellationTokenSource? s_opCts;
    private static TaskCompletionSource<string?>? s_guardTcs;
    private static SteamManager? s_steam;
    private static Action<string> s_hostLog = _ => { };
    private static int s_lastLoggedPct = -1;

    private static bool BindNativeUi()
    {
        try
        {
            IntPtr main = NativeLibrary.GetMainProgramHandle();
            if (!NativeLibrary.TryGetExport(main, "tml_ui_open", out IntPtr pOpen) ||
                !NativeLibrary.TryGetExport(main, "tml_ui_close", out IntPtr pClose) ||
                !NativeLibrary.TryGetExport(main, "tml_ui_set_state", out IntPtr pState) ||
                !NativeLibrary.TryGetExport(main, "tml_ui_set_qr", out IntPtr pQr) ||
                !NativeLibrary.TryGetExport(main, "tml_ui_push_log", out IntPtr pLog) ||
                !NativeLibrary.TryGetExport(main, "tml_ui_poll_action", out IntPtr pPoll))
            {
                return false;
            }
            s_uiOpen = Marshal.GetDelegateForFunctionPointer<UiOpenFn>(pOpen);
            s_uiClose = Marshal.GetDelegateForFunctionPointer<UiCloseFn>(pClose);
            s_uiSetState = Marshal.GetDelegateForFunctionPointer<UiSetStateFn>(pState);
            s_uiSetQr = Marshal.GetDelegateForFunctionPointer<UiSetQrFn>(pQr);
            s_uiPushLog = Marshal.GetDelegateForFunctionPointer<UiPushLogFn>(pLog);
            s_uiPollAction = Marshal.GetDelegateForFunctionPointer<UiPollActionFn>(pPoll);
            return true;
        }
        catch (Exception ex)
        {
            s_hostLog($"[Launcher] Native UI bind error: {ex.Message}");
            return false;
        }
    }

    private static void Log(string msg)
    {
        s_hostLog(msg);
        s_uiPushLog?.Invoke(msg);
    }

    private static void PushState()
    {
        if (s_uiSetState == null) return;
        lock (s_stateLock)
        {
            int flags = 0;
            if (s_steamLoggedIn) flags |= FlagSteamLoggedIn;
            if (s_terrariaOk) flags |= FlagTerrariaInstalled;
            if (s_tmlOk) flags |= FlagTmlInstalled;
            if (s_busy) flags |= FlagBusy;
            if (s_qrActive) flags |= FlagQrActive;
            if (s_credsModal) flags |= FlagCredsModal;
            if (s_guardModal) flags |= FlagGuardModal;
            s_uiSetState(s_steamStatus, s_terrariaStatus, s_tmlStatus, s_actionMsg, s_progress, flags);
        }
    }

    private static void RefreshInstallStatus(string dataDir)
    {
        string contentDir = Path.Combine(dataDir, "Terraria", "Content");
        string metaTerrPath = Path.Combine(dataDir, "Terraria", "terraria_install_meta.json");
        string canary981 = Path.Combine(contentDir, "Images", "Projectile_981.xnb");
        bool hasContent = false;
        string terrLabel = "Not installed (Sign in & press [3])";
        try
        {
            if (File.Exists(metaTerrPath) && File.Exists(canary981))
            {
                hasContent = true;
                terrLabel = "Ready (verified from Steam)";
            }
            else if (File.Exists(canary981))
            {
                hasContent = true;
                terrLabel = "Ready (Content/Images verified)";
            }
            else if (Directory.Exists(Path.Combine(contentDir, "Images")))
            {
                terrLabel = "Incomplete — press [3] to resume download";
            }
        }
        catch (Exception ex)
        {
            Log($"[Launcher] Terraria check note: {ex.Message}");
        }

        // Fast-path exact known files before falling back to recursive scan
        string tmlDir = Path.Combine(dataDir, "tModLoader");
        bool tmlDll = File.Exists(Path.Combine(tmlDir, "tModLoader.dll"));
        bool fnaDll = File.Exists(Path.Combine(tmlDir, "Libraries", "FNA", "1.0.0", "FNA.dll")) ||
                      File.Exists(Path.Combine(tmlDir, "FNA.dll"));
        bool relogicDll = File.Exists(Path.Combine(tmlDir, "Libraries", "ReLogic", "1.0.0", "ReLogic.dll")) ||
                          File.Exists(Path.Combine(tmlDir, "ReLogic.dll"));
        string tmlTag = string.Empty;
        string metaPath = Path.Combine(tmlDir, "tml_install_meta.json");
        if (File.Exists(metaPath))
        {
            try
            {
                string txt = File.ReadAllText(metaPath);
                int idx = txt.IndexOf("\"tag\"", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    int q1 = txt.IndexOf('"', txt.IndexOf(':', idx) + 1);
                    int q2 = q1 >= 0 ? txt.IndexOf('"', q1 + 1) : -1;
                    if (q1 >= 0 && q2 > q1) tmlTag = txt.Substring(q1 + 1, q2 - q1 - 1);
                }
            }
            catch { }
        }

        bool hasTml = tmlDll && fnaDll && relogicDll;
        Log($"[Launcher] Status check: tmlDll={tmlDll} fnaDll={fnaDll} relogicDll={relogicDll} terraria={hasContent}");
        string tmlLabel = hasTml
            ? $"Ready ({(string.IsNullOrEmpty(tmlTag) ? "installed" : tmlTag)})"
            : (tmlDll ? "Incomplete (press [4] to repair)" : "Not installed (press [4])");

        lock (s_stateLock)
        {
            s_terrariaOk = hasContent;
            s_terrariaStatus = terrLabel;
            s_tmlOk = hasTml;
            s_tmlStatus = tmlLabel;
        }
        PushState();
    }

    private static unsafe void SetQrMatrix(byte[]? modules, int size)
    {
        if (s_uiSetQr == null) return;
        if (modules == null || size <= 0)
        {
            s_uiSetQr(IntPtr.Zero, 0);
            return;
        }
        fixed (byte* p = modules)
        {
            s_uiSetQr((IntPtr)p, size);
        }
    }

    private static void CancelActiveOperation()
    {
        try
        {
            s_guardTcs?.TrySetResult(null);
            s_opCts?.Cancel();
        }
        catch { }
        lock (s_stateLock)
        {
            s_qrActive = false;
            s_credsModal = false;
            s_guardModal = false;
            s_busy = false;
            s_progress = 0f;
            s_actionMsg = "Cancelled.";
        }
        SetQrMatrix(null, 0);
        PushState();
    }

    private static void StartBackgroundOp(string initialMsg, bool isQr, Func<CancellationToken, Task> work)
    {
        CancelActiveOperation();
        s_lastLoggedPct = -1;
        var cts = new CancellationTokenSource();
        s_opCts = cts;
        lock (s_stateLock)
        {
            s_busy = true;
            s_qrActive = isQr;
            s_credsModal = false;
            s_guardModal = false;
            s_progress = 0f;
            s_actionMsg = initialMsg;
        }
        PushState();

        _ = Task.Run(async () =>
        {
            try
            {
                await work(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log("[Launcher] Operation cancelled.");
            }
            catch (Exception ex)
            {
                Log($"[Launcher] Error: {ex.Message}");
                lock (s_stateLock)
                {
                    s_actionMsg = $"Error: {ex.Message}";
                }
            }
            finally
            {
                if (ReferenceEquals(s_opCts, cts))
                {
                    lock (s_stateLock)
                    {
                        s_busy = false;
                        s_qrActive = false;
                        s_guardModal = false;
                    }
                    SetQrMatrix(null, 0);
                    PushState();
                }
                cts.Dispose();
            }
        });
    }

    /// <summary>
    /// Runs the interactive PS5 launcher UI. Returns true if the user wants to launch tModLoader.
    /// </summary>
    public static bool Run(string dataDir, Action<string> hostLog)
    {
        s_hostLog = hostLog;
        if (!BindNativeUi() || s_uiOpen == null || s_uiClose == null || s_uiPollAction == null)
        {
            hostLog("[Launcher] Native UI symbols unavailable; skipping launcher UI.");
            return true;
        }

        if (s_uiOpen() != 0)
        {
            hostLog("[Launcher] Failed to open native SDL3 launcher window.");
            return true;
        }

        try
        {
            s_steam = new SteamManager(
                docsDir: dataDir,
                log: msg =>
                {
                    // Avoid flooding ring buffer with noisy SK2 lines
                    if (msg.Contains("[SK2:", StringComparison.Ordinal) &&
                        !msg.Contains("error", StringComparison.OrdinalIgnoreCase) &&
                        !msg.Contains("fail", StringComparison.OrdinalIgnoreCase))
                    {
                        s_hostLog(msg);
                        return;
                    }
                    Log(msg);
                },
                onAuthChanged: status =>
                {
                    lock (s_stateLock)
                    {
                        s_steamLoggedIn = status.LoggedOn;
                        s_steamStatus = status.LoggedOn && !string.IsNullOrEmpty(status.AccountName)
                            ? $"Signed in as {status.AccountName}"
                            : status.StateText;
                    }
                    PushState();
                },
                onProgress: p =>
                {
                    int pct = (int)Math.Clamp(p.Fraction * 100.0, 0.0, 100.0);
                    int bucket = pct / 5;
                    if (bucket != s_lastLoggedPct && (pct == 0 || pct == 100 || bucket > s_lastLoggedPct))
                    {
                        s_lastLoggedPct = bucket;
                        s_hostLog($"[DL] {pct}% {p.Message}");
                    }
                    lock (s_stateLock)
                    {
                        s_progress = (float)Math.Clamp(p.Fraction, 0.0, 1.0);
                        s_actionMsg = p.Message;
                    }
                    PushState();
                }
            );

            // Share SteamManager instance with in-game Mod Browser if needed
            Log($"[Launcher] Data dir: {dataDir}");
            RefreshInstallStatus(dataDir);

            string autoLaunchFlag = Path.Combine(dataDir, ".autolaunch_once");
            if (s_terrariaOk && s_tmlOk && File.Exists(autoLaunchFlag))
            {
                try { File.Delete(autoLaunchFlag); } catch { }
                Log("[Launcher] One-shot autolaunch trigger found; handing off to tModLoader...");
                return true;
            }

            // Auto-restore saved Steam session in background if present
            if (File.Exists(s_steam.SessionPath))
            {
                StartBackgroundOp("Restoring saved Steam session...", false, async ct =>
                {
                    bool ok = await s_steam!.TryAutoLoginAsync(ct).ConfigureAwait(false);
                    if (ok && !s_terrariaOk && Directory.Exists(Path.Combine(dataDir, "Terraria", "Content", "Images")))
                    {
                        Log("[Launcher] Resuming interrupted Terraria Content download automatically...");
                        await s_steam!.DownloadTerrariaContentAsync(ct).ConfigureAwait(false);
                        RefreshInstallStatus(dataDir);
                        lock (s_stateLock)
                        {
                            s_progress = 1f;
                            s_actionMsg = "Terraria ready! Press [5] to launch tModLoader.";
                        }
                        return;
                    }
                    lock (s_stateLock)
                    {
                        s_actionMsg = ok
                            ? (s_terrariaOk ? "Steam restored! Press [5] to launch." : "Steam restored! Press [3] to download Terraria.")
                            : "Saved Steam session expired. Press [1] for QR sign-in.";
                    }
                });
            }
            // Auto-download tModLoader if missing (with live visual progress bar!)
            else if (!s_tmlOk)
            {
                StartBackgroundOp("Downloading official tModLoader release...", false, async ct =>
                {
                    await TmlReleaseFetcher.DownloadAndInstallLatestAsync(
                        dataDir,
                        Log,
                        (frac, msg) =>
                        {
                            lock (s_stateLock)
                            {
                                s_progress = (float)Math.Clamp(frac, 0.0, 1.0);
                                s_actionMsg = msg;
                            }
                            PushState();
                        },
                        ct).ConfigureAwait(false);
                    RefreshInstallStatus(dataDir);
                    lock (s_stateLock)
                    {
                        s_progress = 1f;
                        s_actionMsg = "tModLoader ready! Now sign in to Steam to download Terraria.";
                    }
                });
            }
            else if (!s_terrariaOk)
            {
                lock (s_stateLock)
                {
                    s_actionMsg = "tModLoader is ready! Press [1] to sign in with Steam QR code.";
                }
                PushState();
            }
            else
            {
                lock (s_stateLock)
                {
                    s_actionMsg = "Everything is ready! Press [5] / Launch tModLoader to play.";
                }
                PushState();
            }

            const int bufSz = 512;
            IntPtr buf = Marshal.AllocHGlobal(bufSz);
            try
            {
                while (true)
                {
                    int act = s_uiPollAction(buf, bufSz);
                    if (act == ActionNone)
                    {
                        Thread.Sleep(16);
                        continue;
                    }

                    string payload = Marshal.PtrToStringUTF8(buf) ?? string.Empty;

                    if (act == ActionQuit)
                    {
                        CancelActiveOperation();
                        return false;
                    }
                    if (act == ActionCancel)
                    {
                        CancelActiveOperation();
                        continue;
                    }
                    if (act == ActionLaunch)
                    {
                        RefreshInstallStatus(dataDir);
                        if (!s_terrariaOk || !s_tmlOk)
                        {
                            lock (s_stateLock)
                            {
                                s_actionMsg = !s_tmlOk
                                    ? "Download tModLoader first ([4])."
                                    : "Sign in to Steam ([1]/[2]) and download Terraria ([3]) first.";
                            }
                            PushState();
                            continue;
                        }
                        CancelActiveOperation();
                        Log("[Launcher] Handing off to tModLoader...");
                        return true;
                    }
                    if (act == ActionSteamLogout)
                    {
                        CancelActiveOperation();
                        _ = s_steam.LogoutAsync();
                        lock (s_stateLock) { s_actionMsg = "Signed out of Steam."; }
                        PushState();
                        continue;
                    }
                    if (act == ActionSteamQr)
                    {
                        StartBackgroundOp("Connecting to Steam for QR code...", true, async ct =>
                        {
                            await s_steam!.LoginWithQrAsync(
                                onQrUrl: url =>
                                {
                                    Log($"[STEAM] QR URL ready ({url.Length} chars)");
                                    try
                                    {
                                        var (bits, sz) = QrCodeGenerator.Encode(url);
                                        SetQrMatrix(bits, sz);
                                        lock (s_stateLock)
                                        {
                                            s_qrActive = true;
                                            s_actionMsg = "Scan the QR code with your Steam Mobile App!";
                                        }
                                        PushState();
                                    }
                                    catch (Exception ex)
                                    {
                                        Log($"[QR] Encode failed: {ex.Message}");
                                    }
                                },
                                onAuthStatus: msg =>
                                {
                                    lock (s_stateLock) { s_actionMsg = msg; }
                                    PushState();
                                },
                                ct: ct).ConfigureAwait(false);
                            lock (s_stateLock)
                            {
                                s_progress = 1f;
                                s_actionMsg = "Signed in to Steam! Press [3] to download Terraria.";
                            }
                            Log("[STEAM] QR sign-in complete!");
                        });
                        continue;
                    }
                    if (act == ActionSteamCreds)
                    {
                        if (string.IsNullOrEmpty(payload))
                        {
                            // Open modal form
                            lock (s_stateLock)
                            {
                                s_credsModal = true;
                                s_qrActive = false;
                                s_guardModal = false;
                                s_actionMsg = "Enter your Steam username and password.";
                            }
                            PushState();
                            continue;
                        }
                        int nl = payload.IndexOf('\n');
                        string user = nl >= 0 ? payload[..nl].Trim() : payload.Trim();
                        string pass = nl >= 0 ? payload[(nl + 1)..] : string.Empty;
                        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                        {
                            lock (s_stateLock) { s_actionMsg = "Username and password are required."; }
                            PushState();
                            continue;
                        }
                        StartBackgroundOp($"Signing in as '{user}'...", false, async ct =>
                        {
                            await s_steam!.LoginWithCredentialsAsync(
                                username: user,
                                password: pass,
                                remember: true,
                                promptCodeAsync: (title, desc) =>
                                {
                                    var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                                    s_guardTcs = tcs;
                                    lock (s_stateLock)
                                    {
                                        s_guardModal = true;
                                        s_credsModal = false;
                                        s_actionMsg = $"{title}: {desc}";
                                    }
                                    PushState();
                                    return tcs.Task;
                                },
                                onAuthStatus: msg =>
                                {
                                    lock (s_stateLock) { s_actionMsg = msg; }
                                    PushState();
                                },
                                ct: ct).ConfigureAwait(false);
                            lock (s_stateLock)
                            {
                                s_progress = 1f;
                                s_actionMsg = "Signed in to Steam! Press [3] to download Terraria.";
                            }
                        });
                        continue;
                    }
                    if (act == ActionSteamGuard)
                    {
                        string code = payload.Trim();
                        lock (s_stateLock)
                        {
                            s_guardModal = false;
                            s_actionMsg = "Verifying Steam Guard code...";
                        }
                        PushState();
                        s_guardTcs?.TrySetResult(string.IsNullOrEmpty(code) ? null : code);
                        continue;
                    }
                    if (act == ActionDownloadTerr)
                    {
                        if (!s_steamLoggedIn)
                        {
                            lock (s_stateLock) { s_actionMsg = "Sign in to Steam first ([1] QR or [2] Password)."; }
                            PushState();
                            continue;
                        }
                        StartBackgroundOp("Downloading Terraria Content from Steam...", false, async ct =>
                        {
                            await s_steam!.DownloadTerrariaContentAsync(ct).ConfigureAwait(false);
                            RefreshInstallStatus(dataDir);
                            lock (s_stateLock)
                            {
                                s_progress = 1f;
                                s_actionMsg = "Terraria ready! Press [5] to launch tModLoader.";
                            }
                        });
                        continue;
                    }
                    if (act == ActionDownloadTml)
                    {
                        StartBackgroundOp("Downloading tModLoader release...", false, async ct =>
                        {
                            await TmlReleaseFetcher.DownloadAndInstallLatestAsync(
                                dataDir,
                                Log,
                                (frac, msg) =>
                                {
                                    lock (s_stateLock)
                                    {
                                        s_progress = (float)Math.Clamp(frac, 0.0, 1.0);
                                        s_actionMsg = msg;
                                    }
                                    PushState();
                                },
                                ct).ConfigureAwait(false);
                            RefreshInstallStatus(dataDir);
                            lock (s_stateLock)
                            {
                                s_progress = 1f;
                                s_actionMsg = "tModLoader installed and ready!";
                            }
                        });
                        continue;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            s_uiClose();
        }
    }
}
