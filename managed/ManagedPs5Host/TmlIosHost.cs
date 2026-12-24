using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using System.Collections;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace ManagedProbe;

public static class TmlIosHost
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeLogDelegate([MarshalAs(UnmanagedType.LPUTF8Str)] string msg);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeMemoryPressureDelegate(int level);

    private static readonly ConcurrentDictionary<(MethodBase Target, MethodInfo Manipulator), byte> s_seenIlHooks = new();
    private static readonly ConcurrentDictionary<string, byte[]> s_mlcAssemblyBytes = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim s_fileOpenGate = new(24, 24);

    private static readonly object s_lock = new();
    private static readonly List<Hook> s_hooks = new();
    private static readonly List<ILHook> s_ilHooks = new();
    private static readonly Dictionary<string, string> s_managedAssemblyMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IntPtr> s_nativeLibCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> s_loggedNativeResolves = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> s_pinnedMonoModAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "MonoMod.RuntimeDetour",
        "MonoMod.Core",
        "MonoMod.Utils",
        "MonoMod.Backports",
        "MonoMod.ILHelpers",
        "MonoMod.Iced",
        "Mono.Cecil",
        "Mono.Cecil.Mdb",
        "Mono.Cecil.Pdb",
        "Mono.Cecil.Rocks",
    };

    private static NativeLogDelegate? s_logCb;
    private static string s_docsDir = string.Empty;
    private static string s_tmlDir = string.Empty;
    private static string s_terrariaContentDir = string.Empty;
    private static string s_frameworksDir = string.Empty;
    private static Assembly? s_tmlAssembly;
    private static bool s_resolversInstalled;
    private static bool s_prepared;

    private static int s_nativeScreenW = 1920;
    private static int s_nativeScreenH = 1200;
    private static float s_nativeScreenScale = 2.0f;

    private static Type? s_mainType;
    private static Type? s_displayModeType;
    private static ConstructorInfo? s_displayModeCtor;
    private static object? s_surfaceFormatColor;
    private static PropertyInfo? s_adapterSupportedModesProp;
    private static FieldInfo? s_displayModeCollectionModesField;
    private static PropertyInfo? s_displayModeWidthProp;
    private static PropertyInfo? s_displayModeHeightProp;

    [ThreadStatic]
    private static bool s_suppressFatalExit;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeGetScreenPixelsDelegate(out int w, out int h, out float scale);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeGetAvailableMemoryMbDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeTrimMemoryDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeRegisterMemoryPressureDelegate(NativeMemoryPressureDelegate cb);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NativeAutoreleasePushDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeAutoreleasePopDelegate(IntPtr pool);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeBc3ScopeDelegate(int delta);

    private static NativeGetScreenPixelsDelegate? s_getScreenPixelsFn;
    private static NativeGetAvailableMemoryMbDelegate? s_getAvailMemMbFn;
    private static NativeTrimMemoryDelegate? s_trimNativeMemFn;
    private static NativeBc3ScopeDelegate? s_bc3StaticScopeFn;

    private static void ResolveMainBinaryExports()
    {
        try
        {
            IntPtr main = NativeLibrary.GetMainProgramHandle();
            if (s_getScreenPixelsFn == null && NativeLibrary.TryGetExport(main, "tml_get_native_screen_pixels", out IntPtr pScreen))
            {
                s_getScreenPixelsFn = Marshal.GetDelegateForFunctionPointer<NativeGetScreenPixelsDelegate>(pScreen);
            }
            if (s_getAvailMemMbFn == null && NativeLibrary.TryGetExport(main, "tml_get_available_memory_mb", out IntPtr pAvail))
            {
                s_getAvailMemMbFn = Marshal.GetDelegateForFunctionPointer<NativeGetAvailableMemoryMbDelegate>(pAvail);
            }
            if (s_trimNativeMemFn == null && NativeLibrary.TryGetExport(main, "tml_trim_native_memory", out IntPtr pTrim))
            {
                s_trimNativeMemFn = Marshal.GetDelegateForFunctionPointer<NativeTrimMemoryDelegate>(pTrim);
            }
            if (s_bc3StaticScopeFn == null && NativeLibrary.TryGetExport(main, "ps5_bc3_set_static_scope", out IntPtr pBc3))
            {
                s_bc3StaticScopeFn = Marshal.GetDelegateForFunctionPointer<NativeBc3ScopeDelegate>(pBc3);
            }
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: ResolveMainBinaryExports failed: {ex.Message}");
        }
    }

    public static int Prepare(IntPtr docsDirPtr, IntPtr frameworksDirPtr, IntPtr logFnPtr)
    {
        lock (s_lock)
        {
            if (logFnPtr != IntPtr.Zero)
            {
                s_logCb = Marshal.GetDelegateForFunctionPointer<NativeLogDelegate>(logFnPtr);
            }

            if (s_prepared)
            {
                Log("[TmlHost] Already prepared.");
                return 0;
            }

            try
            {
                s_docsDir = Marshal.PtrToStringUTF8(docsDirPtr) ?? string.Empty;
                s_frameworksDir = Marshal.PtrToStringUTF8(frameworksDirPtr) ?? string.Empty;
                s_tmlDir = Path.Combine(s_docsDir, "tModLoader");
                s_terrariaContentDir = Path.Combine(s_docsDir, "Terraria", "Content");

                IosPlatformCompat.EnsureApplied(Log);
                ResolveMainBinaryExports();

                try
                {
                    if (s_getScreenPixelsFn != null)
                    {
                        s_getScreenPixelsFn(out int nw, out int nh, out float nscale);
                        if (nw >= 800 && nh >= 600)
                        {
                            s_nativeScreenW = nw;
                            s_nativeScreenH = nh;
                            s_nativeScreenScale = nscale > 0f ? nscale : 1.0f;
                        }
                    }
                    else
                    {
                        Log("[TmlHost] Warning: tml_get_native_screen_pixels export not found in main binary.");
                    }
                }
                catch (Exception ex)
                {
                    Log($"[TmlHost] Warning: tml_get_native_screen_pixels failed: {ex.Message}");
                }
                Log($"[TmlHost] Native PS5 display pixels: {s_nativeScreenW}x{s_nativeScreenH} (scale={s_nativeScreenScale:0.##}x)");

                string tmlDllPath = Path.Combine(s_tmlDir, "tModLoader.dll");
                if (!File.Exists(tmlDllPath))
                {
                    Log($"[TmlHost] ERROR: tModLoader.dll not found at '{tmlDllPath}'. Download tModLoader 1.4.5 first.");
                    return -1;
                }

                if (!Directory.Exists(s_terrariaContentDir) ||
                    !Directory.EnumerateFiles(s_terrariaContentDir, "*", SearchOption.AllDirectories).Any())
                {
                    Log($"[TmlHost] ERROR: Terraria Content directory missing or empty at '{s_terrariaContentDir}'. Download Terraria Content first.");
                    return -1;
                }

                string canary981 = Path.Combine(s_terrariaContentDir, "Images", "Projectile_981.xnb");
                if (!File.Exists(canary981))
                {
                    Log($"[TmlHost] Warning: Canary file '{canary981}' not found; Content/ may be incomplete.");
                }

                string[] requiredGameLibs =
                {
                    "SDL3",
                    "SDL2",
                    "FNA3D",
                    "FAudio",
                };

                foreach (string libFile in requiredGameLibs)
                {
                    IntPtr handle = NativeLibrary.Load(libFile);
                    s_nativeLibCache[libFile] = handle;
                    Log($"[TmlHost] Bound static PS5 module {libFile} = 0x{handle.ToInt64():X}");
                }

                IndexManagedAssemblies();
                InstallResolvers();

                Log($"[TmlHost] Loading {tmlDllPath}...");
                s_tmlAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(tmlDllPath);

                InstallTmlHooks();

                s_prepared = true;
                Log($"[TmlHost] Prepared tModLoader 1.4.5 successfully ({s_hooks.Count} hooks, {s_ilHooks.Count} IL hooks active).");
                return 0;
            }
            catch (Exception ex)
            {
                Log($"[TmlHost] Prepare failed: {ex}");
                return -1;
            }
        }
    }

    public static int RunOnMainThread()
    {
        if (!s_prepared || s_tmlAssembly == null)
        {
            Log("[TmlHost] ERROR: RunOnMainThread called before Prepare succeeded.");
            return -1;
        }

        try
        {
            Directory.SetCurrentDirectory(s_tmlDir);

            Environment.SetEnvironmentVariable("FNA3D_FORCE_DRIVER", "SDL");
            Environment.SetEnvironmentVariable("SDL_GPU_DRIVER", "vulkan");
            Environment.SetEnvironmentVariable("SDL_VIDEO_DRIVER", "ps5");
            Environment.SetEnvironmentVariable("SDL_VIDEODRIVER", "ps5");
            Environment.SetEnvironmentVariable("SDL_AUDIO_DRIVER", "ps5");
            Environment.SetEnvironmentVariable("SDL_AUDIODRIVER", "ps5");
            Environment.SetEnvironmentVariable("FNA_WORKAROUND_WINDOW_RESIZABLE", "1");

            Type? programType = s_tmlAssembly.GetType("Terraria.Program", throwOnError: false);
            MethodInfo? launchGame = programType?.GetMethod(
                "LaunchGame",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(string[]), typeof(bool) },
                modifiers: null
            );
            if (launchGame == null)
            {
                Log("[TmlHost] ERROR: Could not locate Terraria.Program.LaunchGame(string[], bool).");
                return -1;
            }

            string terrariaSaveDir = Path.Combine(s_docsDir, "Terraria");
            string[] args =
            {
                "-savedirectory", terrariaSaveDir,
                "-tmlsavedirectory", s_tmlDir,
            };

            IosModBrowserBackend.AttachLauncherSteamSession();
            Log($"[TmlHost] GC mode: LatencyMode={GCSettings.LatencyMode}, ServerGC={GCSettings.IsServerGC}");

            Log($"[TmlHost] Invoking Terraria.Program.LaunchGame on PS5 main thread (cwd={s_tmlDir}, content={s_terrariaContentDir})...");
            launchGame.Invoke(null, new object[] { args, false });
            Log("[TmlHost] Terraria.Program.LaunchGame exited cleanly.");
            return 0;
        }
        catch (Exception ex)
        {
            Exception actual = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
            Log($"[TmlHost] LaunchGame crashed: {actual}");
            return -1;
        }
    }

    private static void IndexManagedAssemblies()
    {
        s_managedAssemblyMap.Clear();
        var bestByName = new Dictionary<string, (string Path, int Priority, string RelPath)>(StringComparer.OrdinalIgnoreCase);

        void Consider(string path, int defaultPriority)
        {
            string fileName = Path.GetFileName(path);
            if (fileName.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string rel = Path.GetRelativePath(s_tmlDir, path).Replace('\\', '/');
            string lowerRel = "/" + rel.ToLowerInvariant();

            if (lowerRel.Contains("/native/", StringComparison.Ordinal) ||
                lowerRel.Contains("/ref/", StringComparison.Ordinal) ||
                lowerRel.Contains("/buildhost-netcore/", StringComparison.Ordinal) ||
                lowerRel.Contains("/buildhost-net472/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/win/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/win-", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/osx/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/osx-", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/ios/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/ios-", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/browser/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/browser-", StringComparison.Ordinal))
            {
                return;
            }

            int runtimesIdx = lowerRel.IndexOf("/runtimes/", StringComparison.Ordinal);
            if (runtimesIdx >= 0 && !lowerRel.Contains("/lib/", StringComparison.Ordinal))
            {
                return;
            }

            int priority = defaultPriority;
            if (lowerRel.Contains("/runtimes/freebsd/lib/", StringComparison.Ordinal) ||
                lowerRel.Contains("/runtimes/freebsd-x64/lib/", StringComparison.Ordinal))
            {
                priority = 100;
            }
            else if (lowerRel.Contains("/runtimes/unix/lib/", StringComparison.Ordinal))
            {
                priority = 95;
            }
            else if (lowerRel.Contains("/runtimes/linux-x64/lib/", StringComparison.Ordinal) ||
                     lowerRel.Contains("/runtimes/linux/lib/", StringComparison.Ordinal))
            {
                priority = 90;
            }

            string name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name) || s_pinnedMonoModAssemblies.Contains(name))
            {
                return;
            }

            if (!bestByName.TryGetValue(name, out var existing) || priority > existing.Priority)
            {
                bestByName[name] = (path, priority, rel);
            }
        }

        foreach (string dll in Directory.EnumerateFiles(s_tmlDir, "*.dll", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            Consider(dll, 50);
        }

        string libsDir = Path.Combine(s_tmlDir, "Libraries");
        if (Directory.Exists(libsDir))
        {
            foreach (string dll in Directory.EnumerateFiles(libsDir, "*.dll", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                Consider(dll, 40);
            }
        }

        foreach (var kvp in bestByName)
        {
            s_managedAssemblyMap[kvp.Key] = kvp.Value.Path;
        }

        Log($"[TmlHost] Indexed {s_managedAssemblyMap.Count} managed assemblies under {s_tmlDir}");
        if (bestByName.TryGetValue("Steamworks.NET", out var steamworks))
        {
            Log($"[TmlHost] Resolved Steamworks.NET -> {steamworks.RelPath} (priority={steamworks.Priority})");
        }
    }

    private static void InstallResolvers()
    {
        if (s_resolversInstalled)
        {
            return;
        }

        AssemblyLoadContext.Default.Resolving += (alc, asmName) =>
        {
            string? simpleName = asmName.Name;
            if (string.IsNullOrEmpty(simpleName) || s_pinnedMonoModAssemblies.Contains(simpleName))
            {
                return null;
            }

            if (s_managedAssemblyMap.TryGetValue(simpleName, out string? path) && File.Exists(path))
            {
                try
                {
                    return alc.LoadFromAssemblyPath(path);
                }
                catch (Exception ex)
                {
                    Log($"[TmlHost] Managed assembly load failed for '{simpleName}': {ex.Message}");
                }
            }
            return null;
        };

        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (asm, unmanagedDllName) =>
        {
            string? mappedDylib = MapGameNativeLibraryName(unmanagedDllName);
            if (mappedDylib == null)
            {
                return IntPtr.Zero;
            }

            if (s_nativeLibCache.TryGetValue(mappedDylib, out IntPtr cached) && cached != IntPtr.Zero)
            {
                if (s_loggedNativeResolves.TryAdd($"{asm.GetName().Name}:{unmanagedDllName}", 0))
                {
                    Log($"[TmlHost] Native resolve: {asm.GetName().Name} -> '{unmanagedDllName}' => {mappedDylib}");
                }
                return cached;
            }

            string fullPath = Path.Combine(s_frameworksDir, mappedDylib);
            if (File.Exists(fullPath))
            {
                IntPtr handle = NativeLibrary.Load(fullPath);
                s_nativeLibCache[mappedDylib] = handle;
                if (s_loggedNativeResolves.TryAdd($"{asm.GetName().Name}:{unmanagedDllName}", 0))
                {
                    Log($"[TmlHost] Native resolve (loaded): {asm.GetName().Name} -> '{unmanagedDllName}' => {mappedDylib}");
                }
                return handle;
            }

            return IntPtr.Zero;
        };

        s_resolversInstalled = true;
    }

    private static string? MapGameNativeLibraryName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        string file = Path.GetFileName(rawName.Replace('\\', '/')).Trim();
        string norm = file.ToLowerInvariant();
        if (norm.StartsWith("lib", StringComparison.Ordinal))
        {
            norm = norm[3..];
        }
        if (norm.EndsWith(".dll", StringComparison.Ordinal))
        {
            norm = norm[..^4];
        }
        else if (norm.EndsWith(".dylib", StringComparison.Ordinal))
        {
            norm = norm[..^6];
        }
        else
        {
            int soIdx = norm.IndexOf(".so", StringComparison.Ordinal);
            if (soIdx >= 0)
            {
                norm = norm[..soIdx];
            }
        }

        return norm switch
        {
            "sdl2" or "sdl2-2.0" or "sdl2-2.0.0" => "SDL2",
            "sdl3" or "sdl3.0" => "SDL3",
            "fna3d" or "fna3d.0" => "FNA3D",
            "faudio" or "faudio.0" => "FAudio",
            _ => null,
        };
    }

    private static void InstallTmlHooks()
    {
        Assembly tml = s_tmlAssembly!;

        // 1. Assembly.GetEntryAssembly() returns null under coreclr_create_delegate.
        MethodInfo? getEntry = typeof(Assembly).GetMethod(nameof(Assembly.GetEntryAssembly), BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes);
        AddHook(getEntry, new Func<Func<Assembly?>, Assembly?>(orig => s_tmlAssembly ?? orig()), "Assembly.GetEntryAssembly");

        // 2. ErrorReporting hooks so fatal errors always hit boot_trace.log cleanly without desktop dialogs.
        Type? errType = tml.GetType("Terraria.ModLoader.Engine.ErrorReporting", throwOnError: false);
        if (errType != null)
        {
            MethodInfo? fatal1 = errType.GetMethod("FatalExit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
            AddHook(fatal1, new Action<Action<string>, string>((orig, message) =>
            {
                Log($"[TML FATAL] {message}");
                if (s_suppressFatalExit)
                {
                    Log("[TML FATAL suppressed during iOS init]");
                    return;
                }
                orig(message);
            }), "ErrorReporting.FatalExit(string)");

            MethodInfo? fatal2 = errType.GetMethod("FatalExit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string), typeof(Exception) }, null);
            AddHook(fatal2, new Action<Action<string, Exception>, string, Exception>((orig, message, e) =>
            {
                Log($"[TML FATAL] {message}\n{e}");
                if (s_suppressFatalExit)
                {
                    Log("[TML FATAL suppressed during iOS init]");
                    return;
                }
                orig(message, e);
            }), "ErrorReporting.FatalExit(string, Exception)");

            MethodInfo? msgBox = errType.GetMethod("MessageBoxShow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string), typeof(bool) }, null);
            AddHook(msgBox, new Action<Action<string, bool>, string, bool>((orig, message, fatal) =>
            {
                Log($"[TML MSG{(fatal ? " FATAL" : "")}] {message}");
            }), "ErrorReporting.MessageBoxShow");
        }

        // 3. InstallVerifier: bypass desktop Steam/OS checks and route Terraria vanilla content via GoG mode to Documents/Terraria/Content.
        Type? ivType = tml.GetType("Terraria.ModLoader.Engine.InstallVerifier", throwOnError: false);
        if (ivType != null)
        {
            if (ivType.TypeInitializer != null)
            {
                bool ilOk = AddILHook(ivType.TypeInitializer, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Ret);
                }, "InstallVerifier..cctor");

                if (!ilOk)
                {
                    AddHook(ivType.TypeInitializer, new Action<Action>(orig => { }), "InstallVerifier..cctor (Hook fallback)");
                }
            }

            MethodInfo? startupMethod = ivType.GetMethod("Startup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            AddHook(startupMethod, new Action<Action>(orig =>
            {
                ConfigureInstallVerifierForIos(ivType);
            }), "InstallVerifier.Startup");

            // Seed fields immediately so any static access before Startup() also sees valid values.
            s_suppressFatalExit = true;
            try
            {
                ConfigureInstallVerifierForIos(ivType);
            }
            finally
            {
                s_suppressFatalExit = false;
            }
        }

        // 4. SteamedWraps.Initialize: run InitializeModTags() without calling desktop GameServer.Init (steam_api).
        Type? swType = tml.GetType("Terraria.Social.Steam.SteamedWraps", throwOnError: false);
        if (swType != null)
        {
            MethodInfo? swInit = swType.GetMethod("Initialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            MethodInfo? initTags = swType.GetMethod("InitializeModTags", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            AddHook(swInit, new Action<Action>(orig =>
            {
                try
                {
                    initTags?.Invoke(null, null);
                }
                catch (Exception ex)
                {
                    Log($"[TmlHost] SteamedWraps.InitializeModTags note: {ex.Message}");
                }
                Log("[TmlHost] SteamedWraps.Initialize bypassed (iOS).");
            }), "SteamedWraps.Initialize");
        }

        // 5. TerrariaSteamClient: never spawn desktop playtime subprocess.
        Type? tscType = tml.GetType("Terraria.ModLoader.Engine.TerrariaSteamClient", throwOnError: false);
        if (tscType != null)
        {
            MethodInfo? launch = tscType.GetMethod("Launch", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            Type? launchResultType = tscType.GetNestedType("LaunchResult", BindingFlags.Public | BindingFlags.NonPublic);
            if (launch != null && launchResultType != null)
            {
                int okVal = Convert.ToInt32(Enum.Parse(launchResultType, "Ok"));
                AddILHook(launch, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Ldc_I4, okVal);
                    c.Emit(OpCodes.Ret);
                }, "TerrariaSteamClient.Launch");
            }

            MethodInfo? shutdown = tscType.GetMethod("Shutdown", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes);
            AddHook(shutdown, new Action<Action>(orig => { }), "TerrariaSteamClient.Shutdown");
        }

        // 6. Program.AttemptSupportHighDPI & Program.ForceJITOnAssembly.
        Type? progType = tml.GetType("Terraria.Program", throwOnError: false);
        if (progType != null)
        {
            MethodInfo? dpi = progType.GetMethod("AttemptSupportHighDPI", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(bool) }, null);
            AddHook(dpi, new Action<Action<bool>, bool>((orig, isServer) =>
            {
                if (!isServer)
                {
                    Environment.SetEnvironmentVariable("FNA_GRAPHICS_ENABLE_HIGHDPI", "1");
                    Log("[TmlHost] HighDPI enabled (FNA_GRAPHICS_ENABLE_HIGHDPI=1).");
                }
            }), "Program.AttemptSupportHighDPI");

            FieldInfo? thingsToLoadField = progType.GetField("ThingsToLoad", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo? thingsLoadedField = progType.GetField("ThingsLoaded", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo? forceJit = progType.GetMethod("ForceJITOnAssembly", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(IEnumerable<Type>) }, null);
            AddHook(forceJit, new Action<Action<IEnumerable<Type>>, IEnumerable<Type>>((orig, types) =>
            {
                if (thingsToLoadField != null && thingsLoadedField != null)
                {
                    object? targetCount = thingsToLoadField.GetValue(null);
                    if (targetCount != null)
                    {
                        thingsLoadedField.SetValue(null, targetCount);
                    }
                }
                Log("[TmlHost] Skipped eager ForceJITOnAssembly (using on-demand RyuJIT for iOS TXM pool).");
            }), "Program.ForceJITOnAssembly");

            Type? modContentType = tml.GetType("Terraria.ModLoader.ModContent", throwOnError: false);
            MethodInfo? jitModsAsync = modContentType?.GetMethod(
                "JITModsAsync",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(CancellationToken) },
                null
            );
            AddHook(jitModsAsync, new Func<Func<CancellationToken, Task>, CancellationToken, Task>((orig, token) =>
            {
                Log("[TmlHost] Skipped eager ModContent.JITModsAsync (using on-demand RyuJIT for iOS RAM/TXM headroom).");
                return Task.CompletedTask;
            }), "ModContent.JITModsAsync");

            // Reclaim dead Gen2 + LOH staging buffers at the major mod-load allocation cliffs
            // so 30+ mod packs (Calamity + Infernum + Thorium) stay under iPadOS Jetsam limits.
            MethodInfo? resizeArrays = modContentType?.GetMethod(
                "ResizeArrays",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(bool) },
                null
            );
            AddHook(resizeArrays, new Action<Action<bool>, bool>((orig, unloading) =>
            {
                orig(unloading);
                CompactAndTrimManagedHeap(unloading ? "ResizeArrays(unload)" : "ResizeArrays");
            }), "ModContent.ResizeArrays");

            Type? memTrackingType = tml.GetType("Terraria.ModLoader.Core.MemoryTracking", throwOnError: false);
            MethodInfo? memTrackingFinish = memTrackingType?.GetMethod(
                "Finish",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            AddHook(memTrackingFinish, new Action<Action>(orig =>
            {
                orig();
                CompactAndTrimManagedHeap("PostSetupContent");
            }), "MemoryTracking.Finish");

            MethodInfo? setupRecipes = modContentType?.GetMethod(
                "SetupRecipes",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(CancellationToken) },
                null
            );
            AddHook(setupRecipes, new Action<Action<CancellationToken>, CancellationToken>((orig, token) =>
            {
                orig(token);
                CompactAndTrimManagedHeap("SetupRecipes");
            }), "ModContent.SetupRecipes");

            Type? playerHooksType = tml.GetType("Terraria.Player+Hooks", throwOnError: false);
            MethodInfo? enterWorld = playerHooksType?.GetMethod(
                "EnterWorld",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(int) },
                null
            );
            AddHook(enterWorld, new Action<Action<int>, int>((orig, playerIndex) =>
            {
                CompactAndTrimManagedHeap("PreEnterWorld");
                orig(playerIndex);
            }), "Player.Hooks.EnterWorld");

            // Deduplicate repeated MonoModHooks.Modify(MethodBase, ILContext.Manipulator) calls
            // (e.g., RagnarokMod re-hooking Thorium bosses every 30s), preventing TXM JIT/trampoline leaks.
            Type? mmHooksType = tml.GetType("Terraria.ModLoader.MonoModHooks", throwOnError: false);
            MethodInfo? mmModify = mmHooksType?.GetMethod(
                "Modify",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(MethodBase), typeof(ILContext.Manipulator) },
                null
            );
            AddHook(mmModify, new Action<Action<MethodBase, ILContext.Manipulator>, MethodBase, ILContext.Manipulator>((orig, method, callback) =>
            {
                if (method == null || callback == null)
                {
                    return;
                }
                if (!s_seenIlHooks.TryAdd((method, callback.Method), 0))
                {
                    return;
                }
                orig(method, callback);
            }), "MonoModHooks.Modify (dedup)");

            Type? modLoaderType = tml.GetType("Terraria.ModLoader.ModLoader", throwOnError: false);
            MethodInfo? modLoaderUnload = modLoaderType?.GetMethod("Unload", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (modLoaderUnload != null && modLoaderUnload.ReturnType == typeof(bool))
            {
                AddHook(modLoaderUnload, new Func<Func<bool>, bool>(orig =>
                {
                    s_seenIlHooks.Clear();
                    return orig();
                }), "ModLoader.Unload (clear ILHook dedup)");
            }
            else
            {
                AddHook(modLoaderUnload, new Action<Action>(orig =>
                {
                    s_seenIlHooks.Clear();
                    orig();
                }), "ModLoader.Unload (clear ILHook dedup)");
            }

            MethodInfo? forceStaticAsm = progType.GetMethod("ForceStaticInitializers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Assembly) }, null);
            AddHook(forceStaticAsm, new Action<Action<Assembly>, Assembly>((orig, asm) =>
            {
                if (asm != null)
                {
                    RunStaticInitializersSafe(asm.GetTypes());
                }
            }), "Program.ForceStaticInitializers(Assembly)");

            MethodInfo? forceStaticTypes = progType.GetMethod("ForceStaticInitializers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Type[]) }, null);
            AddHook(forceStaticTypes, new Action<Action<Type[]>, Type[]>((orig, types) =>
            {
                if (types != null)
                {
                    RunStaticInitializersSafe(types);
                }
            }), "Program.ForceStaticInitializers(Type[])");
        }

        // 7. Utils.OpenToURL: avoid xdg-open Process.Start crash on iOS.
        Type? utilsType = tml.GetType("Terraria.Utils", throwOnError: false);
        if (utilsType != null)
        {
            MethodInfo? openUrl = utilsType.GetMethod("OpenToURL", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
            AddHook(openUrl, new Action<Action<string>, string>((orig, url) =>
            {
                Log($"[TmlHost] OpenToURL suppressed on iOS: {url}");
            }), "Utils.OpenToURL");
        }

        // 8. MonoLaunch.NativePlatformDir: return "OSX" instead of throwing "Unknown OS." on iOS.
        Type? monoLaunchType = tml.GetType("Terraria.MonoLaunch", throwOnError: false);
        MethodInfo? nativePlatformDirGetter = monoLaunchType
            ?.GetProperty("NativePlatformDir", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?.GetGetMethod(nonPublic: true);
        AddHook(nativePlatformDirGetter, new Func<Func<string>, string>(orig => "Linux"), "MonoLaunch.get_NativePlatformDir");

        // 9. LoaderUtils.ResetStaticMembers: .NET 12 InvokerEmitUtil emits illegal `newobj` for .cctor on non-abstract classes (like ItemID.Sets).
        Type? loaderUtilsType = tml.GetType("Terraria.ModLoader.Core.LoaderUtils", throwOnError: false);
        MethodInfo? resetStatic = loaderUtilsType?.GetMethod("ResetStaticMembers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Type), typeof(bool) }, null);
        AddHook(resetStatic, new Action<Action<Type, bool>, Type, bool>((orig, type, recursive) =>
        {
            ResetStaticMembersSafe(type, recursive);
        }), "LoaderUtils.ResetStaticMembers");

        // 9b. Zero-FD MetadataLoadContext during mod sandboxing (prevents EMFILE on 30-50+ modpacks on PS5).
        InstallMetadataLoadContextFdHooks(tml);

        // 9c. Zero-extra-FD asset streaming for .tmod (RandomAccess.Read/pread) and vanilla .xnb content sources.
        InstallZeroFdAssetStreamingHooks(tml);
        InstallStaticTextureBc3ScopeHooks();

        // 10. Unlock native iPad Retina resolutions via FNA & Main hooks.
        InstallFnaResolutionHooks();

        // 11. Wire in-game "Download Mods" (UIModBrowser / WorkshopBrowserModule) to SteamKit2.
        IosModBrowserBackend.Install(tml, s_docsDir, s_hooks, s_ilHooks, Log);

        // 12. In-game ImGui-style debug/mod menu (F10 key; full SP & MP access).
        IosDebugMenu.Install(tml, s_hooks, s_ilHooks, Log, s_tmlDir);
    }

    private static void InstallMetadataLoadContextFdHooks(Assembly tml)
    {
        try
        {
            Type? asmMgrType = tml.GetType("Terraria.ModLoader.Core.AssemblyManager", throwOnError: false);
            if (asmMgrType == null)
            {
                Log("[TmlHost] Warning: AssemblyManager not found for MetadataLoadContext FD hooks.");
                return;
            }

            MethodInfo? getLoadableTypes = asmMgrType
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "GetLoadableTypes" && m.GetParameters().Length == 2);

            if (getLoadableTypes != null)
            {
                Type mlcType = getLoadableTypes.GetParameters()[1].ParameterType;
                MethodInfo? loadFromPath = mlcType.GetMethod(
                    "LoadFromAssemblyPath",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(string) },
                    null
                );
                MethodInfo? loadFromByteArray = mlcType.GetMethod(
                    "LoadFromByteArray",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(byte[]) },
                    null
                );

                if (loadFromPath != null && loadFromByteArray != null)
                {
                    AddHook(loadFromPath, new Func<Func<object, string, Assembly>, object, string, Assembly>((orig, self, assemblyPath) =>
                    {
                        if (!string.IsNullOrEmpty(assemblyPath))
                        {
                            try
                            {
                                byte[] bytes = s_mlcAssemblyBytes.GetOrAdd(assemblyPath, static p => File.ReadAllBytes(p));
                                if (loadFromByteArray.Invoke(self, new object[] { bytes }) is Assembly loaded)
                                {
                                    return loaded;
                                }
                            }
                            catch
                            {
                                // Fall back to original loader for any edge case.
                            }
                        }
                        return orig(self, assemblyPath);
                    }), "MetadataLoadContext.LoadFromAssemblyPath (zero-FD cache)");
                }

                AddHook(getLoadableTypes, new Func<Func<object, object, Dictionary<Assembly, Type[]>>, object, object, Dictionary<Assembly, Type[]>>((orig, modCtx, mlc) =>
                {
                    try
                    {
                        return orig(modCtx, mlc);
                    }
                    finally
                    {
                        try
                        {
                            (mlc as IDisposable)?.Dispose();
                        }
                        catch
                        {
                            // Ignore dispose errors.
                        }
                    }
                }), "AssemblyManager.GetLoadableTypes (dispose MLC)");
            }

            MethodInfo? instantiateMods = asmMgrType
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "InstantiateMods" && m.GetParameters().Length == 2);

            if (instantiateMods != null)
            {
                AddHook(instantiateMods, new Func<Func<object, CancellationToken, object>, object, CancellationToken, object>((orig, modsToLoad, token) =>
                {
                    try
                    {
                        return orig(modsToLoad, token);
                    }
                    finally
                    {
                        int cached = s_mlcAssemblyBytes.Count;
                        s_mlcAssemblyBytes.Clear();
                        if (cached > 0)
                        {
                            Log($"[TmlHost] Cleared MetadataLoadContext byte cache ({cached} assemblies, 0 held FDs).");
                        }
                    }
                }), "AssemblyManager.InstantiateMods (clear MLC cache)");
            }
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: Failed to install MetadataLoadContext FD hooks: {ex.Message}");
        }
    }

    private static void InstallZeroFdAssetStreamingHooks(Assembly tml)
    {
        try
        {
            Type? tmodFileType = tml.GetType("Terraria.ModLoader.Core.TmodFile", throwOnError: false);
            Type? fileEntryType = tmodFileType?.GetNestedType("FileEntry", BindingFlags.Public | BindingFlags.NonPublic);
            if (tmodFileType != null && fileEntryType != null)
            {
                const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo? fileStreamField = tmodFileType.GetField("fileStream", instFlags);
                FieldInfo? cachedBytesField = fileEntryType.GetField("cachedBytes", instFlags);
                FieldInfo? offsetField = fileEntryType.GetField("<Offset>k__BackingField", instFlags);
                FieldInfo? lengthField = fileEntryType.GetField("<Length>k__BackingField", instFlags);
                FieldInfo? compLenField = fileEntryType.GetField("<CompressedLength>k__BackingField", instFlags);
                MethodInfo? getStream = tmodFileType.GetMethod("GetStream", instFlags, null, new[] { fileEntryType, typeof(bool) }, null);

                if (getStream != null && fileStreamField != null && cachedBytesField != null &&
                    offsetField != null && lengthField != null && compLenField != null)
                {
                    AddHook(getStream, new Func<Func<object, object, bool, Stream>, object, object, bool, Stream>((orig, self, entry, newFileStream) =>
                    {
                        if (newFileStream && entry != null && cachedBytesField.GetValue(entry) == null &&
                            fileStreamField.GetValue(self) is FileStream fs)
                        {
                            try
                            {
                                int offset = (int)offsetField.GetValue(entry)!;
                                int length = (int)lengthField.GetValue(entry)!;
                                int compLen = (int)compLenField.GetValue(entry)!;
                                bool isCompressed = compLen != length;

                                byte[] raw = compLen > 0 ? new byte[compLen] : Array.Empty<byte>();
                                int totalRead = 0;
                                var handle = fs.SafeFileHandle;
                                while (totalRead < compLen)
                                {
                                    int n = RandomAccess.Read(handle, raw.AsSpan(totalRead, compLen - totalRead), (long)offset + totalRead);
                                    if (n <= 0)
                                    {
                                        break;
                                    }
                                    totalRead += n;
                                }

                                Stream ms = new MemoryStream(raw, 0, totalRead, writable: false, publiclyVisible: true);
                                return isCompressed
                                    ? new DeflateStream(ms, CompressionMode.Decompress, leaveOpen: false)
                                    : ms;
                            }
                            catch
                            {
                                // Fall back to upstream path on any handle/disposal edge case.
                            }
                        }
                        return orig(self, entry!, newFileStream);
                    }), "TmodFile.GetStream (zero-FD pread)");
                }
            }

            Assembly? relogicAsm = null;
            try
            {
                relogicAsm = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("ReLogic"));
            }
            catch
            {
                // Ignore if ReLogic is not yet indexed.
            }

            if (relogicAsm != null)
            {
                foreach (string srcTypeName in new[]
                {
                    "ReLogic.Content.Sources.XnaDirectContentSource",
                    "ReLogic.Content.Sources.FileSystemContentSource",
                })
                {
                    Type? srcType = relogicAsm.GetType(srcTypeName, throwOnError: false);
                    MethodInfo? openStream = srcType?.GetMethod(
                        "OpenStream",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null,
                        new[] { typeof(string) },
                        null
                    );
                    if (openStream != null)
                    {
                        AddHook(openStream, new Func<Func<object, string, Stream>, object, string, Stream>((orig, self, assetName) =>
                        {
                            s_fileOpenGate.Wait();
                            try
                            {
                                using Stream fs = orig(self, assetName);
                                if (fs is MemoryStream)
                                {
                                    // Unlikely, but avoid unnecessary copy.
                                    var copy = new MemoryStream();
                                    fs.CopyTo(copy);
                                    copy.Position = 0;
                                    return copy;
                                }
                                int cap = fs.CanSeek && fs.Length > 0 && fs.Length < 64 * 1024 * 1024 ? (int)fs.Length : 4096;
                                var ms = new MemoryStream(cap);
                                fs.CopyTo(ms);
                                ms.Position = 0;
                                return ms;
                            }
                            finally
                            {
                                s_fileOpenGate.Release();
                            }
                        }), $"{srcType!.Name}.OpenStream (zero-held-FD)");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: Failed to install zero-FD asset streaming hooks: {ex.Message}");
        }
    }

    private static volatile bool s_mainLoadContentDone;
    private static void Bc3ScopeEnter() => s_bc3StaticScopeFn?.Invoke(1);
    private static void Bc3ScopeExit() => s_bc3StaticScopeFn?.Invoke(-1);

    private static void InstallStaticTextureBc3ScopeHooks()
    {
        if (s_bc3StaticScopeFn == null) return;
        try
        {
            int hooked = 0;
            Assembly? reLogicAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "ReLogic", StringComparison.OrdinalIgnoreCase));
            Assembly? fnaAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "FNA", StringComparison.OrdinalIgnoreCase));

            // 1. ReLogic.Content.AssetRepository.TransferCompletedAssets() — executes ALL async/mod
            //    static texture creations (RawImgReader, PngReader, NotQuiteNitrate.FastRawimgReader)
            //    on the main thread. Gated on s_mainLoadContentDone so 100% of vanilla Terraria
            //    fonts, UI, cursors, and all dynamic new Texture2D(...) stay lossless RGBA8!
            Type? assetRepoType = reLogicAsm?.GetType("ReLogic.Content.AssetRepository", throwOnError: false);
            if (assetRepoType != null)
            {
                MethodInfo? transferMi = assetRepoType.GetMethod(
                    "TransferCompletedAssets",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
                if (transferMi != null)
                {
                    if (transferMi.ReturnType == typeof(bool))
                    {
                        AddHook(transferMi, new Func<Func<object, bool>, object, bool>((orig, self) =>
                        {
                            if (s_mainLoadContentDone)
                            {
                                Bc3ScopeEnter();
                                try { return orig(self); }
                                finally { Bc3ScopeExit(); }
                            }
                            return orig(self);
                        }), "AssetRepository.TransferCompletedAssets (BC3 scope)");
                    }
                    else
                    {
                        AddHook(transferMi, new Action<Action<object>, object>((orig, self) =>
                        {
                            if (s_mainLoadContentDone)
                            {
                                Bc3ScopeEnter();
                                try { orig(self); }
                                finally { Bc3ScopeExit(); }
                            }
                            else
                            {
                                orig(self);
                            }
                        }), "AssetRepository.TransferCompletedAssets (BC3 scope)");
                    }
                    hooked++;
                }

                // Also wrap synchronous AssetRepository.LoadImmediate / ProcessLoadedAssets if present
                foreach (MethodInfo m in assetRepoType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == "TransferAllAssets" && m.GetParameters().Length == 0 && m.ReturnType == typeof(void))
                    {
                        AddHook(m, new Action<Action<object>, object>((orig, self) =>
                        {
                            if (s_mainLoadContentDone)
                            {
                                Bc3ScopeEnter();
                                try { orig(self); }
                                finally { Bc3ScopeExit(); }
                            }
                            else
                            {
                                orig(self);
                            }
                        }), "AssetRepository.TransferAllAssets (BC3 scope)");
                        hooked++;
                    }
                }
            }

            // 2. Direct Texture2D.FromStream overloads (used by Calamity/Infernum/Wrath of the Gods)
            Type? tex2dType = fnaAsm?.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", throwOnError: false);
            if (tex2dType != null)
            {
                foreach (MethodInfo m in tex2dType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name != "FromStream") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2)
                    {
                        AddHook(m, new Func<Func<object, Stream, object>, object, Stream, object>((orig, gd, stream) =>
                        {
                            if (!s_mainLoadContentDone) return orig(gd, stream);
                            Bc3ScopeEnter();
                            try { return orig(gd, stream); }
                            finally { Bc3ScopeExit(); }
                        }), "Texture2D.FromStream(2) (BC3 scope)");
                        hooked++;
                    }
                    else if (ps.Length == 5)
                    {
                        AddHook(m, new Func<Func<object, Stream, int, int, bool, object>, object, Stream, int, int, bool, object>((orig, gd, stream, w, h, zoom) =>
                        {
                            if (!s_mainLoadContentDone) return orig(gd, stream, w, h, zoom);
                            Bc3ScopeEnter();
                            try { return orig(gd, stream, w, h, zoom); }
                            finally { Bc3ScopeExit(); }
                        }), "Texture2D.FromStream(5) (BC3 scope)");
                        hooked++;
                    }
                }
            }

            Log($"[TmlHost] Installed {hooked} static-texture BC3 scope hooks (AssetRepository + Texture2D.FromStream; fonts & dynamic textures lossless RGBA8).");
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: Failed to install static-texture BC3 scope hooks: {ex.Message}");
        }
    }

    private static void InstallFnaResolutionHooks()
    {
        s_mainType = s_tmlAssembly?.GetType("Terraria.Main", throwOnError: false);
        if (s_mainType != null)
        {
            MethodInfo? loadSettings = s_mainType.GetMethod(
                "LoadSettings",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            MethodInfo? applyMaxRes = typeof(TmlIosHost).GetMethod(nameof(ApplyIosMaxResolutionLimits), BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (loadSettings != null && applyMaxRes != null)
            {
                AddILHook(loadSettings, il =>
                {
                    var c = new ILCursor(il);
                    while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                    {
                        c.Emit(OpCodes.Call, applyMaxRes);
                        c.Index++;
                    }
                }, "Main.LoadSettings");
            }
            else
            {
                Log("[TmlHost] Warning: Could not locate Terraria.Main.LoadSettings() for resolution unlock.");
            }
        }

        Assembly? fnaAsm = null;
        try
        {
            fnaAsm = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("FNA"));
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: Could not load FNA assembly for resolution hooks: {ex.Message}");
            return;
        }

        Type? fnaPlatform = fnaAsm.GetType("Microsoft.Xna.Framework.SDL2_FNAPlatform", throwOnError: false);
        Type? adapterType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.GraphicsAdapter", throwOnError: false);
        s_displayModeType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.DisplayMode", throwOnError: false);
        Type? displayModeCollectionType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.DisplayModeCollection", throwOnError: false);
        Type? surfaceFormatType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.SurfaceFormat", throwOnError: false);

        if (s_displayModeType != null && surfaceFormatType != null)
        {
            s_displayModeCtor = s_displayModeType.GetConstructor(new[] { typeof(int), typeof(int), surfaceFormatType });
            s_surfaceFormatColor = Enum.Parse(surfaceFormatType, "Color");
            s_displayModeWidthProp = s_displayModeType.GetProperty("Width", BindingFlags.Public | BindingFlags.Instance);
            s_displayModeHeightProp = s_displayModeType.GetProperty("Height", BindingFlags.Public | BindingFlags.Instance);
        }

        s_adapterSupportedModesProp = adapterType?.GetProperty("SupportedDisplayModes", BindingFlags.Public | BindingFlags.Instance);
        s_displayModeCollectionModesField = displayModeCollectionType?.GetField("modes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        if (fnaPlatform != null)
        {
            MethodInfo? getAdapters = fnaPlatform.GetMethod("GetGraphicsAdapters", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            MethodInfo? augmentAdapters = typeof(TmlIosHost).GetMethod(nameof(AugmentGraphicsAdapters), BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(object) }, null);
            if (getAdapters != null && augmentAdapters != null)
            {
                AddILHook(getAdapters, il =>
                {
                    var c = new ILCursor(il);
                    while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                    {
                        c.Emit(OpCodes.Dup);
                        c.Emit(OpCodes.Call, augmentAdapters);
                        c.Index++;
                    }
                }, "SDL2_FNAPlatform.GetGraphicsAdapters");
            }

            MethodInfo? getCurrentMode = fnaPlatform.GetMethod("GetCurrentDisplayMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(int) }, null);
            MethodInfo? createNativeMode = typeof(TmlIosHost).GetMethod(nameof(CreateNativeDisplayMode), BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (getCurrentMode != null && createNativeMode != null && s_displayModeType != null && s_displayModeCtor != null)
            {
                AddILHook(getCurrentMode, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Call, createNativeMode);
                    c.Emit(OpCodes.Castclass, il.Import(s_displayModeType));
                    c.Emit(OpCodes.Ret);
                }, "SDL2_FNAPlatform.GetCurrentDisplayMode");
            }
        }
        // Clamp in-game resolution changes cleanly to the PS5's native 1920x1080 VideoOut display.
        MethodInfo? setDisplayMode = s_mainType?.GetMethod(
            "SetDisplayMode",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[] { typeof(int), typeof(int), typeof(bool) },
            null
        );
        if (setDisplayMode != null)
        {
            int lastW = -1, lastH = -1;
            bool lastFs = false;
            AddHook(setDisplayMode, new Action<Action<int, int, bool>, int, int, bool>((orig, w, h, fullscreen) =>
            {
                int cw = Math.Clamp(w, 800, s_nativeScreenW);
                int ch = Math.Clamp(h, 600, s_nativeScreenH);
                // If an iPad-synced config requests an out-of-bounds height (e.g. 1600x1147), snap to crisp 1920x1080.
                if (h > s_nativeScreenH || w > s_nativeScreenW)
                {
                    cw = s_nativeScreenW;
                    ch = s_nativeScreenH;
                }
                // PS5 VideoOut has no desktop window manager; always stay fullscreen to avoid swapchain crashes.
                const bool ps5Fullscreen = true;
                if (cw != lastW || ch != lastH || ps5Fullscreen != lastFs)
                {
                    lastW = cw; lastH = ch; lastFs = ps5Fullscreen;
                    Log($"[TmlHost] SetDisplayMode({cw}x{ch}, fs={ps5Fullscreen} [req={w}x{h}, fs={fullscreen}])");
                }
                try
                {
                    orig(cw, ch, ps5Fullscreen);
                }
                catch (Exception ex)
                {
                    Log($"[TmlHost] SetDisplayMode error: {ex}");
                }
            }), "Main.SetDisplayMode (PS5 clamp)");
        }

        MethodInfo? loadContent = s_mainType?.GetMethod("LoadContent", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (loadContent != null)
        {
            AddHook(loadContent, new Action<Action<object>, object>((orig, self) =>
            {
                long t0 = Environment.TickCount64;
                orig(self);
                s_mainLoadContentDone = true;
                Log($"[TmlHost] Main.LoadContent() completed in {Environment.TickCount64 - t0} ms.");
            }), "Main.LoadContent (timing)");
        }
    }

    public static void ApplyIosMaxResolutionLimits()
    {
        if (s_mainType == null)
        {
            return;
        }

        int maxW = Math.Max(1920, s_nativeScreenW);
        int maxH = Math.Max(1080, s_nativeScreenH);
        int rtMaxSize = maxW + (200 * 2 * maxW / 1920);

        SetStaticMember(s_mainType, "maxScreenW", maxW);
        SetStaticMember(s_mainType, "maxScreenH", maxH);
        SetStaticMember(s_mainType, "_renderTargetMaxSize", rtMaxSize);
        SetStaticMember(s_mainType, "Support4K", true);
        SetStaticMember(s_mainType, "Support8K", true);

        // On first boot (default 800x480/800x720 windowed config), default to crisp native 1920x1080 fullscreen.
        try
        {
            const BindingFlags sFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            FieldInfo? pwField = s_mainType.GetField("PendingResolutionWidth", sFlags);
            FieldInfo? phField = s_mainType.GetField("PendingResolutionHeight", sFlags);
            int curW = pwField != null ? Convert.ToInt32(pwField.GetValue(null)) : 0;
            int curH = phField != null ? Convert.ToInt32(phField.GetValue(null)) : 0;
            if ((curW <= 800 && curH <= 720) || curH > s_nativeScreenH || curW > s_nativeScreenW)
            {
                pwField?.SetValue(null, s_nativeScreenW);
                phField?.SetValue(null, s_nativeScreenH);
                SetStaticMember(s_mainType, "screenWidth", s_nativeScreenW);
                SetStaticMember(s_mainType, "screenHeight", s_nativeScreenH);
                SetStaticMember(s_mainType, "startFullscreen", true);
                FieldInfo? gfxField = s_mainType.GetField("graphics", sFlags);
                object? gfx = gfxField?.GetValue(null);
                if (gfx != null)
                {
                    Type gt = gfx.GetType();
                    gt.GetProperty("PreferredBackBufferWidth")?.SetValue(gfx, s_nativeScreenW);
                    gt.GetProperty("PreferredBackBufferHeight")?.SetValue(gfx, s_nativeScreenH);
                    gt.GetProperty("IsFullScreen")?.SetValue(gfx, true);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Note: default 1080p fullscreen setup skipped: {ex.Message}");
        }

        Log($"[TmlHost] PS5 max resolution configured: {maxW}x{maxH} (rtMax={rtMaxSize})");
    }

    public static object CreateNativeDisplayMode()
    {
        if (s_displayModeCtor == null || s_surfaceFormatColor == null)
        {
            throw new InvalidOperationException("FNA DisplayMode constructor not cached.");
        }
        return s_displayModeCtor.Invoke(new[] { (object)s_nativeScreenW, (object)s_nativeScreenH, s_surfaceFormatColor });
    }

    public static void AugmentGraphicsAdapters(object? adaptersObj)
    {
        if (adaptersObj is not Array adapters ||
            s_adapterSupportedModesProp == null ||
            s_displayModeCollectionModesField == null ||
            s_displayModeCtor == null ||
            s_surfaceFormatColor == null ||
            s_displayModeWidthProp == null ||
            s_displayModeHeightProp == null)
        {
            return;
        }

        var candidates = new List<(int W, int H)>
        {
            (1280, 720),
            (1600, 900),
            (1920, 1080),
        };
        if (s_nativeScreenW >= 1280 && s_nativeScreenH >= 720)
        {
            candidates.Add((s_nativeScreenW, s_nativeScreenH));
        }

        foreach (object? adapter in adapters)
        {
            if (adapter == null)
            {
                continue;
            }
            object? supportedModes = s_adapterSupportedModesProp.GetValue(adapter);
            if (supportedModes == null || s_displayModeCollectionModesField.GetValue(supportedModes) is not IList modeList)
            {
                continue;
            }

            var seen = new HashSet<(int, int)>();
            var allModes = new List<(int W, int H, object Mode)>();
            foreach (object? m in modeList)
            {
                if (m == null)
                {
                    continue;
                }
                int w = Convert.ToInt32(s_displayModeWidthProp.GetValue(m));
                int h = Convert.ToInt32(s_displayModeHeightProp.GetValue(m));
                if (seen.Add((w, h)))
                {
                    allModes.Add((w, h, m));
                }
            }

            foreach ((int cw, int ch) in candidates)
            {
                if (seen.Add((cw, ch)))
                {
                    object newMode = s_displayModeCtor.Invoke(new[] { (object)cw, (object)ch, s_surfaceFormatColor });
                    allModes.Add((cw, ch, newMode));
                }
            }

            allModes.Sort(static (a, b) =>
            {
                int cmp = a.W.CompareTo(b.W);
                return cmp != 0 ? cmp : a.H.CompareTo(b.H);
            });

            modeList.Clear();
            foreach (var entry in allModes)
            {
                modeList.Add(entry.Mode);
            }

            try
            {
                FieldInfo? curModeField =
                    adapter.GetType().GetField("currentDisplayMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) ??
                    adapter.GetType().GetField("<CurrentDisplayMode>k__BackingField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                curModeField?.SetValue(adapter, CreateNativeDisplayMode());
            }
            catch
            {
                // Ignore if FNA GraphicsAdapter computes CurrentDisplayMode dynamically.
            }
        }
    }

    private static void SetStaticMember<T>(Type type, string name, T value)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo? field = type.GetField(name, flags);
        if (field != null)
        {
            field.SetValue(null, value);
            return;
        }
        PropertyInfo? prop = type.GetProperty(name, flags);
        prop?.SetValue(null, value);
    }

    private static void ResetStaticMembersSafe(Type? type, bool recursive)
    {
        if (type == null)
        {
            return;
        }

        ConstructorInfo? cctor = type.TypeInitializer;
        if (cctor != null)
        {
            InvokeStaticConstructorDirect(type, cctor);
        }

        if (recursive)
        {
            foreach (Type nestedType in type.GetNestedTypes())
            {
                ResetStaticMembersSafe(nestedType, recursive);
            }
        }
    }

    private static unsafe void InvokeStaticConstructorDirect(Type type, ConstructorInfo cctor)
    {
        // Ensure CoreCLR initializes static storage and class state before calling .cctor directly.
        RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        RuntimeHelpers.PrepareMethod(cctor.MethodHandle);
        IntPtr fnPtr = cctor.MethodHandle.GetFunctionPointer();
        ((delegate*<void>)fnPtr)();
    }

    private static void RunStaticInitializersSafe(Type[] types)
    {
        int skipped = 0;
        foreach (Type type in types)
        {
            if (type.IsGenericType)
            {
                continue;
            }
            try
            {
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            }
            catch (Exception ex)
            {
                skipped++;
                Exception inner = ex is TypeInitializationException tie && tie.InnerException != null
                    ? tie.InnerException
                    : ex;
                Log($"[TmlHost] ForceStaticInitializers skipped {type.FullName}: {inner.GetType().Name}: {inner.Message}");
            }
        }
        if (skipped > 0)
        {
            Log($"[TmlHost] ForceStaticInitializers completed ({skipped} desktop-only type(s) skipped).");
        }
    }

    private static void ConfigureInstallVerifierForIos(Type ivType)
    {
        FieldInfo? distField = ivType.GetField("DistributionPlatform", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (distField != null)
        {
            object gogVal = Enum.Parse(distField.FieldType, "GoG");
            distField.SetValue(null, gogVal);
        }

        FieldInfo? exePathField = ivType.GetField("vanillaExePath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        exePathField?.SetValue(null, Path.Combine(s_docsDir, "Terraria", "Terraria.exe"));

        Log($"[TmlHost] InstallVerifier set to GoG -> Content={s_terrariaContentDir}");
    }

    private static void AddHook(MethodBase? target, Delegate detour, string label)
    {
        if (target == null)
        {
            Log($"[TmlHost] Warning: Could not locate {label} to hook.");
            return;
        }
        try
        {
            s_hooks.Add(new Hook(target, detour));
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: Hook failed for {label}: {ex.Message}");
        }
    }

    private static bool AddILHook(MethodBase? target, ILContext.Manipulator manipulator, string label)
    {
        if (target == null)
        {
            Log($"[TmlHost] Warning: Could not locate {label} for ILHook.");
            return false;
        }
        try
        {
            s_ilHooks.Add(new ILHook(target, manipulator));
            return true;
        }
        catch (Exception ex)
        {
            Log($"[TmlHost] Warning: ILHook failed for {label}: {ex.Message}");
            return false;
        }
    }

    private static void CompactAndTrimManagedHeap(string stage)
    {
        try
        {
            long beforeHeapMb = GC.GetTotalMemory(false) / (1024 * 1024);
            int beforeAvailMb = SafeGetAvailMemMb();

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            int footprintMb = -1;
            try
            {
                if (s_trimNativeMemFn != null)
                {
                    footprintMb = s_trimNativeMemFn();
                }
            }
            catch
            {
                // Ignore native trim error.
            }

            long afterHeapMb = GC.GetTotalMemory(false) / (1024 * 1024);
            long committedMb = GC.GetGCMemoryInfo().TotalCommittedBytes / (1024 * 1024);
            int afterAvailMb = SafeGetAvailMemMb();
            Log($"[Mem] GC({stage}): heap {beforeHeapMb}->{afterHeapMb} MB (commit={committedMb} MB), footprint={footprintMb} MB, iOS avail {beforeAvailMb}->{afterAvailMb} MB");
        }
        catch
        {
            // Never crash from opportunistic GC logging.
        }
    }

    private static int SafeGetAvailMemMb()
    {
        try
        {
            return s_getAvailMemMbFn != null ? s_getAvailMemMbFn() : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static void Log(string message)
    {
        s_logCb?.Invoke(message);
    }
}
