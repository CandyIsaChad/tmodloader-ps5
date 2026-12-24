using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;

namespace ManagedProbe;

/// <summary>
/// Compatibility hooks for .NET Process APIs that throw PlatformNotSupportedException on iOS.
/// Public so ILHooks injected into System.Diagnostics.Process can call CreateFakeProcessInfo directly.
/// </summary>
public static class IosPlatformCompat
{
    private static readonly object s_lock = new();
    private static readonly List<Hook> s_hooks = new();
    private static readonly List<ILHook> s_ilHooks = new();
    private static readonly DateTime s_startTimeLocal = DateTime.Now;
    private static readonly DateTime s_startTimeUtc = DateTime.UtcNow;

    private static readonly Type? s_processInfoType =
        typeof(Process).Assembly.GetType("System.Diagnostics.ProcessInfo", throwOnError: false);

    private static readonly ConstructorInfo? s_processInfoCtor =
        s_processInfoType?.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            Type.EmptyTypes,
            modifiers: null);

    private static readonly Dictionary<string, PropertyInfo?> s_processInfoProps = BuildProcessInfoPropertyMap();
    private static readonly ConcurrentDictionary<(Type TargetType, MethodInfo BaseMethod), MethodInfo> s_virtualOverrideCache = new();
    private static readonly FieldInfo? s_delegateHelperObjectField =
        typeof(Delegate).GetField("_helperObject", BindingFlags.Instance | BindingFlags.NonPublic);
    private static bool s_applied;

    public static void EnsureApplied(Action<string> log)
    {
        lock (s_lock)
        {
            if (s_applied)
            {
                return;
            }

            log("[Compat] PS5 native OpenSSL + RWX Direct Memory JIT mode");
            Ps5MonoMod.EnsureInitialized(log);

            InstallProcessManagerIlHooks(log);
            InstallProcessPropertyHooks(log);
            InstallHook(
                typeof(Delegate).GetMethod("GetMethodImpl", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null),
                HookGetMethodImpl,
                "Delegate.GetMethodImpl",
                log);
            // Also hook GetMethodImplUncached: RyuJIT 12 inlines the 57-byte Delegate.GetMethodImpl()
            // into hot/generic callers (like tML's LoaderUtils.MethodOverrideQuery<T>.HasOverride),
            // calling GetMethodImplUncached() directly and bypassing the GetMethodImpl() detour.
            InstallHook(
                typeof(Delegate).GetMethod("GetMethodImplUncached", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null),
                HookGetMethodImplUncached,
                "Delegate.GetMethodImplUncached",
                log);
            InstallInvariantIcuCollationFix(log);

            s_applied = true;
        }

        // Verify outside the JIT compilation frame of EnsureApplied so short Process getters
        // (which RyuJIT inlines on first tiering) hit the freshly patched methods cleanly.
        VerifyProcessHooks(log);
        VerifyDelegateVirtualOverrideFix(log);
        VerifyIcuCollationFix(log);
    }

    public static object CreateFakeProcessInfo(int pid)
    {
        if (s_processInfoType == null)
        {
            throw new InvalidOperationException("System.Diagnostics.ProcessInfo type not found.");
        }

        object info = s_processInfoCtor != null
            ? s_processInfoCtor.Invoke(null)
            : RuntimeHelpers.GetUninitializedObject(s_processInfoType);

        if (s_processInfoCtor == null)
        {
            FieldInfo? threadListField = s_processInfoType.GetField("_threadInfoList", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (threadListField != null && threadListField.GetValue(info) == null)
            {
                try
                {
                    object? threadList = Activator.CreateInstance(threadListField.FieldType);
                    if (threadList != null)
                    {
                        threadListField.SetValue(info, threadList);
                    }
                }
                catch
                {
                    // Best-effort initialization for uninitialized ProcessInfo fallback.
                }
            }
        }

        long mem = GetEstimatedMemoryBytes();

        SetProcessInfoProp(info, "ProcessId", pid);
        SetProcessInfoProp(info, "ProcessName", "tModLoader");
        SetProcessInfoProp(info, "PrivateBytes", mem);
        SetProcessInfoProp(info, "WorkingSet", mem);
        SetProcessInfoProp(info, "WorkingSetPeak", mem);
        SetProcessInfoProp(info, "VirtualBytes", mem);
        SetProcessInfoProp(info, "VirtualBytesPeak", mem);
        SetProcessInfoProp(info, "PageFileBytes", mem);
        SetProcessInfoProp(info, "PageFileBytesPeak", mem);
        SetProcessInfoProp(info, "PoolPagedBytes", 0L);
        SetProcessInfoProp(info, "PoolNonPagedBytes", 0L);
        SetProcessInfoProp(info, "BasePriority", 8);
        SetProcessInfoProp(info, "SessionId", 0);
        SetProcessInfoProp(info, "HandleCount", 64);

        return info;
    }

    private static Dictionary<string, PropertyInfo?> BuildProcessInfoPropertyMap()
    {
        string[] propNames =
        {
            "ProcessId",
            "ProcessName",
            "PrivateBytes",
            "WorkingSet",
            "WorkingSetPeak",
            "VirtualBytes",
            "VirtualBytesPeak",
            "PageFileBytes",
            "PageFileBytesPeak",
            "PoolPagedBytes",
            "PoolNonPagedBytes",
            "BasePriority",
            "SessionId",
            "HandleCount",
        };

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var map = new Dictionary<string, PropertyInfo?>(propNames.Length, StringComparer.Ordinal);
        foreach (string name in propNames)
        {
            map[name] = s_processInfoType?.GetProperty(name, flags);
        }
        return map;
    }

    private static void SetProcessInfoProp(object info, string propName, object value)
    {
        if (s_processInfoProps.TryGetValue(propName, out PropertyInfo? prop) && prop != null)
        {
            prop.SetValue(info, value);
        }
    }

    private static void InstallProcessManagerIlHooks(Action<string> log)
    {
        Type? pmType = typeof(Process).Assembly.GetType("System.Diagnostics.ProcessManager", throwOnError: false);
        MethodInfo? createFakeInfo = typeof(IosPlatformCompat).GetMethod(
            nameof(CreateFakeProcessInfo),
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            new[] { typeof(int) },
            modifiers: null);

        if (pmType == null || s_processInfoType == null || createFakeInfo == null)
        {
            log($"[Compat] Warning: Could not locate System.Diagnostics.ProcessManager/ProcessInfo metadata (pm={pmType != null} pi={s_processInfoType != null} ctor={s_processInfoCtor != null} helper={createFakeInfo != null}).");
            return;
        }

        const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        // Replace throwing iOS stubs at the ProcessManager root so callers cannot bypass via inlined Process getters.
        MethodInfo? createProcessInfo = pmType.GetMethod("CreateProcessInfo", staticFlags, null, new[] { typeof(int) }, null);
        MethodInfo? getProcessInfo = pmType.GetMethod("GetProcessInfo", staticFlags, null, new[] { typeof(int), typeof(string), typeof(bool) }, null);

        foreach ((MethodInfo? target, string label) in new[]
        {
            (createProcessInfo, "ProcessManager.CreateProcessInfo(int)"),
            (getProcessInfo, "ProcessManager.GetProcessInfo(int, string, bool)"),
        })
        {
            InstallIlHook(target, il =>
            {
                var c = new ILCursor(il);
                c.Emit(OpCodes.Ldarg_0);
                c.Emit(OpCodes.Call, createFakeInfo);
                c.Emit(OpCodes.Castclass, il.Import(s_processInfoType));
                c.Emit(OpCodes.Ret);
            }, label, log);
        }

        MethodInfo? getProcessName = pmType
            .GetMethods(staticFlags)
            .FirstOrDefault(m => string.Equals(m.Name, "GetProcessName", StringComparison.Ordinal) && m.GetParameters().Length == 4);

        InstallIlHook(getProcessName, il =>
        {
            var c = new ILCursor(il);
            c.Emit(OpCodes.Ldstr, "tModLoader");
            c.Emit(OpCodes.Ret);
        }, "ProcessManager.GetProcessName(int, string, bool, ref ProcessInfo)", log);
    }

    private static void InstallProcessPropertyHooks(Action<string> log)
    {
        const BindingFlags instancePublic = BindingFlags.Public | BindingFlags.Instance;
        const BindingFlags staticAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        var hooks = new (MethodBase? Target, Delegate Detour, string Label)[]
        {
            (typeof(Process).GetProperty(nameof(Process.StartTime), instancePublic)?.GetGetMethod(), HookStartTime, "Process.get_StartTime"),
            (typeof(Process).GetProperty("StartTimeCore", staticAll)?.GetGetMethod(nonPublic: true), HookStartTimeCore, "Process.get_StartTimeCore"),
            (typeof(Process).GetProperty(nameof(Process.ProcessName), instancePublic)?.GetGetMethod(), HookProcessName, "Process.get_ProcessName"),
            (typeof(Process).GetProperty(nameof(Process.TotalProcessorTime), instancePublic)?.GetGetMethod(), HookTotalProcessorTime, "Process.get_TotalProcessorTime"),
            (typeof(Process).GetProperty(nameof(Process.UserProcessorTime), instancePublic)?.GetGetMethod(), HookTotalProcessorTime, "Process.get_UserProcessorTime"),
            (typeof(Process).GetProperty(nameof(Process.PrivilegedProcessorTime), instancePublic)?.GetGetMethod(), HookPrivilegedProcessorTime, "Process.get_PrivilegedProcessorTime"),
            (typeof(Process).GetProperty(nameof(Process.PrivateMemorySize64), instancePublic)?.GetGetMethod(), HookEstimatedMemoryBytes, "Process.get_PrivateMemorySize64"),
            (typeof(Process).GetProperty(nameof(Process.WorkingSet64), instancePublic)?.GetGetMethod(), HookEstimatedMemoryBytes, "Process.get_WorkingSet64"),
            (typeof(Process).GetProperty(nameof(Process.VirtualMemorySize64), instancePublic)?.GetGetMethod(), HookEstimatedMemoryBytes, "Process.get_VirtualMemorySize64"),
            (typeof(Process).GetProperty(nameof(Process.PagedMemorySize64), instancePublic)?.GetGetMethod(), HookEstimatedMemoryBytes, "Process.get_PagedMemorySize64"),
        };

        foreach ((MethodBase? target, Delegate detour, string label) in hooks)
        {
            InstallHook(target, detour, label, log);
        }
    }

    private static void InstallHook(MethodBase? target, Delegate replacement, string label, Action<string> log)
    {
        if (target == null)
        {
            log($"[Compat] Warning: Could not locate {label}");
            return;
        }
        try
        {
            s_hooks.Add(new Hook(target, replacement));
        }
        catch (Exception ex)
        {
            log($"[Compat] Warning: Hook failed for {label}: {ex.Message}");
        }
    }

    private static void InstallIlHook(MethodBase? target, ILContext.Manipulator manipulator, string label, Action<string> log)
    {
        if (target == null)
        {
            log($"[Compat] Warning: Could not locate {label}");
            return;
        }
        try
        {
            s_ilHooks.Add(new ILHook(target, manipulator));
        }
        catch (Exception ex)
        {
            log($"[Compat] Warning: ILHook failed for {label}: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyProcessHooks(Action<string> log)
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            DateTime st = proc.StartTime;
            string name = proc.ProcessName;
            long privMb = proc.PrivateMemorySize64 / (1024 * 1024);
            long wsMb = proc.WorkingSet64 / (1024 * 1024);
            log($"[Compat] Process hooks active: pid={proc.Id} name={name} start={st:HH:mm:ss} priv={privMb}MB ws={wsMb}MB");
        }
        catch (Exception ex)
        {
            log($"[Compat] Process hook verification failed (non-fatal): {ex.Message}");
        }
    }

    private static DateTime HookStartTime(Func<Process, DateTime> orig, Process self)
        => s_startTimeLocal;

    private static DateTime HookStartTimeCore(Func<DateTime> orig)
        => s_startTimeLocal;

    private static string HookProcessName(Func<Process, string> orig, Process self)
        => "tModLoader";

    private static TimeSpan HookTotalProcessorTime(Func<Process, TimeSpan> orig, Process self)
    {
        TimeSpan elapsed = DateTime.UtcNow - s_startTimeUtc;
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    private static TimeSpan HookPrivilegedProcessorTime(Func<Process, TimeSpan> orig, Process self)
        => TimeSpan.Zero;

    private static long GetEstimatedMemoryBytes()
        => Math.Max(GC.GetTotalMemory(false), GC.GetGCMemoryInfo().HeapSizeBytes);

    private static long HookEstimatedMemoryBytes(Func<Process, long> orig, Process self)
        => GetEstimatedMemoryBytes();

    // .NET 12's COMDelegate::BindToMethod stores the base MethodDesc* in _extraData even when
    // virtualizing methodPtr for closed delegates, so Delegate.Method returns the base MethodInfo.
    private static MethodInfo HookGetMethodImpl(Func<Delegate, MethodInfo> orig, Delegate self)
    {
        MethodInfo result = orig(self);
        MethodInfo resolved = FixVirtualDelegateMethod(self, result);
        if (!ReferenceEquals(resolved, result) && s_delegateHelperObjectField != null)
        {
            s_delegateHelperObjectField.SetValue(self, resolved);
        }
        return resolved;
    }

    private static MethodInfo HookGetMethodImplUncached(Func<Delegate, MethodInfo> orig, Delegate self)
    {
        MethodInfo result = orig(self);
        MethodInfo resolved = FixVirtualDelegateMethod(self, result);
        if (!ReferenceEquals(resolved, result) && s_delegateHelperObjectField != null)
        {
            s_delegateHelperObjectField.SetValue(self, resolved);
        }
        return resolved;
    }

    private static MethodInfo FixVirtualDelegateMethod(Delegate self, MethodInfo result)
    {
        if (result == null || !result.IsVirtual || result.IsStatic || result.DeclaringType == null)
        {
            return result!;
        }

        object? target = self.Target;
        if (target == null)
        {
            return result;
        }

        Type targetType = target.GetType();
        if (result.DeclaringType == targetType)
        {
            return result;
        }

        return ResolveVirtualOverride(targetType, result);
    }

    private static MethodInfo ResolveVirtualOverride(Type targetType, MethodInfo method)
    {
        return s_virtualOverrideCache.GetOrAdd((targetType, method), static key =>
        {
            (Type tType, MethodInfo baseMethod) = key;
            Type? declaringType = baseMethod.DeclaringType;
            if (declaringType == null)
            {
                return baseMethod;
            }

            if (declaringType.IsInterface)
            {
                if (!declaringType.IsAssignableFrom(tType))
                {
                    return baseMethod;
                }

                InterfaceMapping map = tType.GetInterfaceMap(declaringType);
                for (int i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    MethodInfo ifaceMethod = map.InterfaceMethods[i];
                    if (ifaceMethod == baseMethod ||
                        (ifaceMethod.Module == baseMethod.Module && ifaceMethod.MetadataToken == baseMethod.MetadataToken))
                    {
                        return map.TargetMethods[i];
                    }
                }
                return baseMethod;
            }

            MethodInfo rootDef = (baseMethod.IsGenericMethod && !baseMethod.IsGenericMethodDefinition
                ? baseMethod.GetGenericMethodDefinition()
                : baseMethod).GetBaseDefinition();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            // Walk strict subclasses only with DeclaredOnly so inherited non-overridden methods keep
            // ReflectedType == DeclaringType and compare equal to baseMethod in LoaderUtils.HasOverride.
            for (Type? cur = tType; cur != null && cur != declaringType; cur = cur.BaseType)
            {
                foreach (MethodInfo candidate in cur.GetMethods(flags))
                {
                    if (!candidate.IsVirtual ||
                        candidate.IsGenericMethodDefinition != baseMethod.IsGenericMethod ||
                        !string.Equals(candidate.Name, rootDef.Name, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    MethodInfo candBase = candidate.GetBaseDefinition();
                    if (candBase != rootDef &&
                        (candBase.Module != rootDef.Module || candBase.MetadataToken != rootDef.MetadataToken))
                    {
                        continue;
                    }

                    if (!baseMethod.IsGenericMethod)
                    {
                        return candidate;
                    }

                    try
                    {
                        return candidate.MakeGenericMethod(baseMethod.GetGenericArguments());
                    }
                    catch
                    {
                        // Continue searching if arity/constraints do not match.
                    }
                }
            }

            return baseMethod;
        });
    }

    private delegate string RefOverloadDelegate(ref int a, ref int b);

    private class VirtualBaseProbe
    {
        public virtual void Ping() { }
        public virtual string Value(ref int a) => "";
        public virtual string Value(ref int a, ref int b) => "";
    }

    private class VirtualDerivedProbe : VirtualBaseProbe
    {
        public override void Ping() { }
        public override string Value(ref int a, ref int b) => "ok";
    }

    private sealed class VirtualNonOverrideProbe : VirtualBaseProbe
    {
    }

    private sealed class VirtualGrandChildProbe : VirtualDerivedProbe
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    private static bool CheckInlinedDelegateMethod(Delegate d, MethodInfo baseMethod)
    {
        return d.Method != baseMethod;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyDelegateVirtualOverrideFix(Action<string> log)
    {
        try
        {
            MethodInfo ping = typeof(VirtualBaseProbe).GetMethod(nameof(VirtualBaseProbe.Ping))!;
            MethodInfo val2 = typeof(VirtualBaseProbe).GetMethod(
                nameof(VirtualBaseProbe.Value),
                new[] { typeof(int).MakeByRefType(), typeof(int).MakeByRefType() })!;

            Delegate dOverride = ping.CreateDelegate(typeof(Action), new VirtualDerivedProbe());
            Delegate dNonOverride = ping.CreateDelegate(typeof(Action), new VirtualNonOverrideProbe());
            Delegate dGrandChild = ping.CreateDelegate(typeof(Action), new VirtualGrandChildProbe());

            MethodInfo resolvedOverride = dOverride.Method;
            MethodInfo resolvedNonOverride = dNonOverride.Method;
            MethodInfo resolvedGrandChild = dGrandChild.Method;
            bool inlinedOk = true;
            for (int i = 0; i < 64; i++)
            {
                Delegate dLoop = val2.CreateDelegate(typeof(RefOverloadDelegate), new VirtualDerivedProbe());
                if (!CheckInlinedDelegateMethod(dLoop, val2))
                {
                    inlinedOk = false;
                    break;
                }
            }

            bool overrideOk = resolvedOverride != ping &&
                resolvedOverride.DeclaringType == typeof(VirtualDerivedProbe) &&
                resolvedOverride.ReflectedType == typeof(VirtualDerivedProbe);
            bool nonOverrideOk = resolvedNonOverride == ping;
            bool inheritedOk = resolvedGrandChild != ping &&
                resolvedGrandChild.DeclaringType == typeof(VirtualDerivedProbe) &&
                resolvedGrandChild.ReflectedType == typeof(VirtualDerivedProbe);
            bool pass = overrideOk && nonOverrideOk && inheritedOk && inlinedOk;

            log($"[Compat] Delegate.Method virtual override fix: {(pass ? "PASS" : "FAIL")} (override={overrideOk}, nonOverrideSame={nonOverrideOk}, inherited={inheritedOk}, inlinedRef={inlinedOk})");
        }
        catch (Exception ex)
        {
            log($"[Compat] Delegate.Method virtual override verification failed: {ex.Message}");
        }
    }

    // Exact ICU InvariantCulture / en-US UCA primary ordering for printable ASCII (0x20..0x7E).
    // In DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 mode, .NET falls back to ASCII ordinal sort
    // ('V'=86 < 'a'=97), which sorts "CalValEX" before "CalamityMod"/"CalamityHunt"/"CalamityBardHealer"
    // and scrambles tModLoader's ModOrganizer load order, WorldIO.ReceiveModData indices,
    // GlobalProjectile ExtraAI order, and WrathMultiplayerCompat content hashes relative to ICU servers.
    private static readonly ushort[] s_icuAsciiPrimary = BuildIcuAsciiPrimaryTable();
    private static readonly byte[] s_icuAsciiTertiary = BuildIcuAsciiTertiaryTable();

    private static ushort[] BuildIcuAsciiPrimaryTable()
    {
        var tbl = new ushort[128];
        for (int i = 0; i < 128; i++) tbl[i] = (ushort)i;
        const string order = " _-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$0123456789abcdefghijklmnopqrstuvwxyz";
        for (int i = 0; i < order.Length; i++)
        {
            char c = order[i];
            ushort w = (ushort)(0x20 + i);
            tbl[c] = w;
            if (c >= 'a' && c <= 'z')
            {
                tbl[c - 'a' + 'A'] = w;
            }
        }
        return tbl;
    }

    private static byte[] BuildIcuAsciiTertiaryTable()
    {
        var tbl = new byte[128];
        for (int c = 'A'; c <= 'Z'; c++) tbl[c] = 1;
        return tbl;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetIcuPrimary(char c)
        => c < 128 ? s_icuAsciiPrimary[c] : (0x100 + char.ToLowerInvariant(c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetIcuTertiary(char c)
        => c < 128 ? s_icuAsciiTertiary[c] : (char.IsUpper(c) ? 1 : 0);

    private static int CompareIcuSpan(ReadOnlySpan<char> a, ReadOnlySpan<char> b, bool ignoreCase)
    {
        int minLen = a.Length < b.Length ? a.Length : b.Length;
        for (int i = 0; i < minLen; i++)
        {
            char ca = a[i];
            char cb = b[i];
            if (ca == cb) continue;
            int pa = GetIcuPrimary(ca);
            int pb = GetIcuPrimary(cb);
            if (pa != pb) return pa - pb;
        }
        if (a.Length != b.Length) return a.Length - b.Length;
        if (ignoreCase) return 0;
        for (int i = 0; i < minLen; i++)
        {
            char ca = a[i];
            char cb = b[i];
            if (ca == cb) continue;
            int ta = GetIcuTertiary(ca);
            int tb = GetIcuTertiary(cb);
            if (ta != tb) return ta - tb;
            return ca - cb;
        }
        return 0;
    }

    private static int HookCompareInfoCompare2(Func<CompareInfo, string?, string?, int> orig, CompareInfo self, string? s1, string? s2)
    {
        if (ReferenceEquals(s1, s2)) return 0;
        if (s1 == null) return -1;
        if (s2 == null) return 1;
        return CompareIcuSpan(s1.AsSpan(), s2.AsSpan(), ignoreCase: false);
    }

    private static int HookCompareInfoCompare3(Func<CompareInfo, string?, string?, CompareOptions, int> orig, CompareInfo self, string? s1, string? s2, CompareOptions options)
    {
        if ((options & (CompareOptions.Ordinal | CompareOptions.OrdinalIgnoreCase)) != 0)
        {
            return orig(self, s1, s2, options);
        }
        if (ReferenceEquals(s1, s2)) return 0;
        if (s1 == null) return -1;
        if (s2 == null) return 1;
        bool ignoreCase = (options & CompareOptions.IgnoreCase) != 0;
        return CompareIcuSpan(s1.AsSpan(), s2.AsSpan(), ignoreCase);
    }

    private delegate int CompareSpanOrig(CompareInfo self, ReadOnlySpan<char> s1, ReadOnlySpan<char> s2, CompareOptions options);
    private delegate int CompareSpanHook(CompareSpanOrig orig, CompareInfo self, ReadOnlySpan<char> s1, ReadOnlySpan<char> s2, CompareOptions options);

    private static int HookCompareInfoCompareSpan(CompareSpanOrig orig, CompareInfo self, ReadOnlySpan<char> s1, ReadOnlySpan<char> s2, CompareOptions options)
    {
        if ((options & (CompareOptions.Ordinal | CompareOptions.OrdinalIgnoreCase)) != 0)
        {
            return orig(self, s1, s2, options);
        }
        bool ignoreCase = (options & CompareOptions.IgnoreCase) != 0;
        return CompareIcuSpan(s1, s2, ignoreCase);
    }

    private static int HookCompareInfoCompare7(Func<CompareInfo, string?, int, int, string?, int, int, CompareOptions, int> orig, CompareInfo self, string? s1, int off1, int len1, string? s2, int off2, int len2, CompareOptions options)
    {
        if ((options & (CompareOptions.Ordinal | CompareOptions.OrdinalIgnoreCase)) != 0)
        {
            return orig(self, s1, off1, len1, s2, off2, len2, options);
        }
        if (s1 == null) return s2 == null ? 0 : -1;
        if (s2 == null) return 1;
        bool ignoreCase = (options & CompareOptions.IgnoreCase) != 0;
        return CompareIcuSpan(s1.AsSpan(off1, len1), s2.AsSpan(off2, len2), ignoreCase);
    }

    private static void InstallInvariantIcuCollationFix(Action<string> log)
    {
        // Only needed when running in Globalization Invariant mode (no ICU).
        if (CultureInfo.InvariantCulture.CompareInfo.Compare("CalValEX", "CalamityMod", CompareOptions.None) > 0)
        {
            return;
        }

        Type ci = typeof(CompareInfo);
        const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        InstallHook(
            ci.GetMethod("Compare", bf, null, new[] { typeof(string), typeof(string) }, null),
            HookCompareInfoCompare2,
            "CompareInfo.Compare(string, string)",
            log);
        InstallHook(
            ci.GetMethod("Compare", bf, null, new[] { typeof(string), typeof(string), typeof(CompareOptions) }, null),
            HookCompareInfoCompare3,
            "CompareInfo.Compare(string, string, CompareOptions)",
            log);
        InstallHook(
            ci.GetMethod("Compare", bf, null, new[] { typeof(ReadOnlySpan<char>), typeof(ReadOnlySpan<char>), typeof(CompareOptions) }, null),
            (CompareSpanHook)HookCompareInfoCompareSpan,
            "CompareInfo.Compare(ReadOnlySpan<char>, ReadOnlySpan<char>, CompareOptions)",
            log);
        InstallHook(
            ci.GetMethod("Compare", bf, null, new[] { typeof(string), typeof(int), typeof(int), typeof(string), typeof(int), typeof(int), typeof(CompareOptions) }, null),
            HookCompareInfoCompare7,
            "CompareInfo.Compare(string, int, int, string, int, int, CompareOptions)",
            log);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyIcuCollationFix(Action<string> log)
    {
        try
        {
            bool invCmp = StringComparer.InvariantCulture.Compare("CalValEX", "CalamityMod") > 0;
            bool curCmp = StringComparer.CurrentCulture.Compare("CalValEX", "CalamityMod") > 0;
            bool strInv = string.Compare("CalValEX", "CalamityMod", StringComparison.InvariantCulture) > 0;
            bool strCur = string.Compare("CalValEX", "CalamityMod", StringComparison.CurrentCulture) > 0;
            bool cmpTo = "CalValEX".CompareTo("CalamityMod") > 0;
            bool caseTie = string.Compare("a", "A", StringComparison.InvariantCulture) < 0 &&
                           string.Compare("aa", "aA", StringComparison.InvariantCulture) < 0 &&
                           string.Compare("aA", "Aa", StringComparison.InvariantCulture) < 0;
            bool ordOk = string.Compare("CalValEX", "CalamityMod", StringComparison.Ordinal) < 0;
            bool pass = invCmp && curCmp && strInv && strCur && cmpTo && caseTie && ordOk;
            log($"[Compat] ICU collation fix (Invariant mode): {(pass ? "PASS" : "FAIL")} (inv={invCmp}, cur={curCmp}, strInv={strInv}, strCur={strCur}, cmpTo={cmpTo}, tie={caseTie}, ord={ordOk})");
        }
        catch (Exception ex)
        {
            log($"[Compat] ICU collation verification failed: {ex.Message}");
        }
    }
}
