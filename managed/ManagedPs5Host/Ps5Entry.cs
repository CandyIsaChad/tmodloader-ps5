using System.Runtime.InteropServices;

namespace ManagedPs5Host;

public static class Ps5Entry
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeLogDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string msg);

    public static int RunMain(IntPtr dataDirPtr, IntPtr appDirPtr, IntPtr logFnPtr)
    {
        NativeLogDelegate? logCb = logFnPtr != IntPtr.Zero
            ? Marshal.GetDelegateForFunctionPointer<NativeLogDelegate>(logFnPtr)
            : null;
        Action<string> log = msg => logCb?.Invoke(msg);

        try
        {
            string dataDir = Marshal.PtrToStringUTF8(dataDirPtr) ?? "/data/tmodloader";
            string appDir = Marshal.PtrToStringUTF8(appDirPtr) ?? "/app0";
            string tmlDir = Path.Combine(dataDir, "tModLoader");
            string contentDir = Path.Combine(dataDir, "Terraria", "Content");

            log($"[Ps5Entry] Starting tModLoader PS5 (dataDir={dataDir}, appDir={appDir})");

            // 1. Show native on-screen PS5 launcher UI (Steam QR / Password login + Terraria & tML downloads)
            bool shouldLaunch = Ps5Launcher.Run(dataDir, log);
            if (!shouldLaunch)
            {
                log("[Ps5Entry] User exited launcher.");
                return 0;
            }

            // 2. Fallback check if UI was skipped
            string tmlDll = Path.Combine(tmlDir, "tModLoader.dll");
            if (!File.Exists(tmlDll))
            {
                log("[Ps5Entry] tModLoader.dll missing; downloading official tModLoader release...");
                ManagedProbe.TmlReleaseFetcher.DownloadAndInstallLatestAsync(
                    dataDir,
                    log,
                    (frac, msg) => log($"[TmlFetch] {(int)(frac * 100)}% {msg}"),
                    CancellationToken.None
                ).GetAwaiter().GetResult();
            }

            if (!Directory.Exists(contentDir) || !Directory.EnumerateFileSystemEntries(contentDir).Any())
            {
                log($"[Ps5Entry] ERROR: Terraria Content still not found at {contentDir}.");
                return 1;
            }

            // 3. Prepare & launch tModLoader natively!
            int prep = ManagedProbe.TmlIosHost.Prepare(dataDirPtr, appDirPtr, logFnPtr);
            if (prep != 0)
            {
                log($"[Ps5Entry] Prepare returned error {prep}");
                return prep;
            }

            return ManagedProbe.TmlIosHost.RunOnMainThread();
        }
        catch (Exception ex)
        {
            log($"[Ps5Entry] FATAL EXCEPTION: {ex}");
            return -1;
        }
    }
}
