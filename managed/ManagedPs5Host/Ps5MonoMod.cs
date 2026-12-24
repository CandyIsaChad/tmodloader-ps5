using Mono.Cecil.Cil;
using MonoMod.Core;
using MonoMod.Core.Platforms;
using MonoMod.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedProbe;

internal static unsafe class Ps5NativeHost
{
    private static readonly delegate* unmanaged[Cdecl]<nuint, IntPtr> s_allocRwx;
    private static readonly delegate* unmanaged[Cdecl]<nuint, nuint, nuint, IntPtr> s_allocRwxInRange;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, nuint, void> s_freeRwx;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, nuint, byte, IntPtr, byte> s_patchData;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, nuint, nuint> s_readableSize;

    static Ps5NativeHost()
    {
        IntPtr main = NativeLibrary.GetMainProgramHandle();
        s_allocRwx = (delegate* unmanaged[Cdecl]<nuint, IntPtr>)
            NativeLibrary.GetExport(main, "tml_ps5_alloc_rwx");
        s_allocRwxInRange = (delegate* unmanaged[Cdecl]<nuint, nuint, nuint, IntPtr>)
            NativeLibrary.GetExport(main, "tml_ps5_alloc_rwx_in_range");
        s_freeRwx = (delegate* unmanaged[Cdecl]<IntPtr, nuint, void>)
            NativeLibrary.GetExport(main, "tml_ps5_free_rwx");
        s_patchData = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, nuint, byte, IntPtr, byte>)
            NativeLibrary.GetExport(main, "tml_ps5_patch_data");
        s_readableSize = (delegate* unmanaged[Cdecl]<IntPtr, nuint, nuint>)
            NativeLibrary.GetExport(main, "tml_ps5_readable_size");
    }

    public static IntPtr AllocRwx(nuint size) => s_allocRwx(size);

    public static IntPtr AllocRwxInRange(nuint low, nuint high, nuint size)
        => s_allocRwxInRange(low, high, size);

    public static void FreeRwx(IntPtr addr, nuint size) => s_freeRwx(addr, size);

    public static bool PatchData(IntPtr target, IntPtr data, nuint len, bool isExec, IntPtr backup)
        => s_patchData(target, data, len, isExec ? (byte)1 : (byte)0, backup) != 0;

    public static nuint GetReadableSize(IntPtr start, nuint guess)
        => s_readableSize(start, guess);
}

internal sealed unsafe class Ps5DirectMemoryAllocator : IMemoryAllocator
{
    private const nuint SlabSize = 2 * 1024 * 1024; // 2 MiB RWX direct-memory slab per region
    private readonly object _lock = new();
    private readonly List<Slab> _slabs = new();

    private sealed class Slab
    {
        public nuint Base;
        public nuint Size;
        public nuint Cursor;
    }

    public int MaxSize => 1024 * 1024;

    public bool TryAllocate(AllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
    {
        if (request.Size <= 0 || request.Size > MaxSize)
        {
            allocated = null;
            return false;
        }

        if (!request.Executable)
        {
            nuint align = (nuint)Math.Max(8, request.Alignment);
            void* mem = NativeMemory.AlignedAlloc((nuint)request.Size, align);
            if (mem == null)
            {
                allocated = null;
                return false;
            }
            new Span<byte>(mem, request.Size).Clear();
            allocated = new HeapAllocatedMemory((IntPtr)mem, request.Size);
            return true;
        }

        nuint reqAlign = (nuint)Math.Max(16, request.Alignment);
        nuint reqSize = (nuint)request.Size;

        lock (_lock)
        {
            foreach (Slab slab in _slabs)
            {
                nuint aligned = (slab.Cursor + reqAlign - 1) & ~(reqAlign - 1);
                if (aligned + reqSize <= slab.Base + slab.Size)
                {
                    slab.Cursor = aligned + reqSize;
                    allocated = new RwxSlabMemory((IntPtr)aligned, request.Size);
                    return true;
                }
            }

            nuint allocBytes = Math.Max(SlabSize, (reqSize + reqAlign + 0xFFFFu) & ~(nuint)0xFFFFu);
            IntPtr p = Ps5NativeHost.AllocRwx(allocBytes);
            if (p == IntPtr.Zero)
            {
                allocated = null;
                return false;
            }

            var newSlab = new Slab { Base = (nuint)(nint)p, Size = allocBytes, Cursor = (nuint)(nint)p };
            _slabs.Add(newSlab);
            nuint start = (newSlab.Cursor + reqAlign - 1) & ~(reqAlign - 1);
            newSlab.Cursor = start + reqSize;
            allocated = new RwxSlabMemory((IntPtr)start, request.Size);
            return true;
        }
    }

    public bool TryAllocateInRange(PositionedAllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
    {
        if (request.Base.Size <= 0 || request.Base.Size > MaxSize)
        {
            allocated = null;
            return false;
        }

        if (!request.Base.Executable)
        {
            return TryAllocate(request.Base, out allocated);
        }

        nuint low = (nuint)request.LowBound;
        nuint high = (nuint)request.HighBound;
        nuint reqAlign = (nuint)Math.Max(16, request.Base.Alignment);
        nuint reqSize = (nuint)request.Base.Size;

        lock (_lock)
        {
            foreach (Slab slab in _slabs)
            {
                nuint aligned = (slab.Cursor + reqAlign - 1) & ~(reqAlign - 1);
                nuint end = aligned + reqSize;
                if (end <= slab.Base + slab.Size && aligned >= low && end <= high)
                {
                    slab.Cursor = end;
                    allocated = new RwxSlabMemory((IntPtr)aligned, request.Base.Size);
                    return true;
                }
            }

            nuint allocBytes = Math.Max(SlabSize, (reqSize + reqAlign + 0xFFFFu) & ~(nuint)0xFFFFu);
            if (high > low && high - low < allocBytes)
            {
                allocBytes = Math.Max((nuint)0x10000u, (reqSize + reqAlign + 0xFFFFu) & ~(nuint)0xFFFFu);
            }

            IntPtr p = Ps5NativeHost.AllocRwxInRange(low, high, allocBytes);
            if (p == IntPtr.Zero)
            {
                allocated = null;
                return false;
            }

            var newSlab = new Slab { Base = (nuint)(nint)p, Size = allocBytes, Cursor = (nuint)(nint)p };
            _slabs.Add(newSlab);
            nuint start = (newSlab.Cursor + reqAlign - 1) & ~(reqAlign - 1);
            nuint endAddr = start + reqSize;
            if (start < low || endAddr > high)
            {
                allocated = null;
                return false;
            }
            newSlab.Cursor = endAddr;
            allocated = new RwxSlabMemory((IntPtr)start, request.Base.Size);
            return true;
        }
    }

    private sealed class RwxSlabMemory : IAllocatedMemory
    {
        public bool IsExecutable => true;
        public IntPtr BaseAddress { get; }
        public int Size { get; }

        public RwxSlabMemory(IntPtr baseAddress, int size)
        {
            BaseAddress = baseAddress;
            Size = size;
        }

        public Span<byte> Memory => new Span<byte>((void*)BaseAddress, Size);

        public void Dispose()
        {
            // Slab-backed RWX trampolines remain mapped for the process lifetime.
        }
    }

    private sealed class HeapAllocatedMemory : IAllocatedMemory
    {
        private int _disposed;

        public bool IsExecutable => false;
        public IntPtr BaseAddress { get; }
        public int Size { get; }

        public HeapAllocatedMemory(IntPtr baseAddress, int size)
        {
            BaseAddress = baseAddress;
            Size = size;
        }

        public Span<byte> Memory => new Span<byte>((void*)BaseAddress, Size);

        ~HeapAllocatedMemory() => Dispose();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && BaseAddress != IntPtr.Zero)
            {
                NativeMemory.AlignedFree((void*)BaseAddress);
            }
            GC.SuppressFinalize(this);
        }
    }
}

internal sealed unsafe class Ps5NativeSystem : ISystem
{
    public OSKind Target => OSKind.FreeBSD;

    public SystemFeature Features => SystemFeature.RWXPages;

    public Abi? DefaultAbi { get; } = new Abi(
        new[]
        {
            SpecialArgumentKind.ReturnBuffer,
            SpecialArgumentKind.ThisPointer,
            SpecialArgumentKind.UserArguments,
        },
        ClassifyAmd64SysV,
        ReturnsReturnBuffer: true
    );

    public IMemoryAllocator MemoryAllocator { get; } = new Ps5DirectMemoryAllocator();

    public INativeExceptionHelper? NativeExceptionHelper => null;

    internal static TypeClassification ClassifyAmd64SysV(Type type, bool isReturn)
    {
        int totalSize = type.GetManagedSize();
        if (totalSize > 16)
        {
            return isReturn ? TypeClassification.ByReference : TypeClassification.OnStack;
        }
        return TypeClassification.InRegister;
    }

    public IEnumerable<LoadedModule> EnumerateLoadedModules()
        => Array.Empty<LoadedModule>();

    public IEnumerable<string?> EnumerateLoadedModuleFiles()
        => Array.Empty<string?>();

    public nint GetSizeOfReadableMemory(IntPtr start, nint guess)
    {
        if (guess <= 0)
        {
            return 0;
        }
        return (nint)Ps5NativeHost.GetReadableSize(start, (nuint)guess);
    }

    public void PatchData(PatchTargetKind targetKind, IntPtr patchTarget, ReadOnlySpan<byte> data, Span<byte> backup)
    {
        if (data.IsEmpty)
        {
            return;
        }

        Span<byte> orig = stackalloc byte[Math.Min(data.Length, 64)];
        byte[]? heapOrig = null;
        if (!backup.IsEmpty)
        {
            if (data.Length > 64)
            {
                heapOrig = new byte[data.Length];
                orig = heapOrig;
            }
            else
            {
                orig = orig.Slice(0, data.Length);
            }
        }
        else
        {
            orig = Span<byte>.Empty;
        }

        bool isExec = targetKind == PatchTargetKind.Executable;
        fixed (byte* dataPtr = data)
        fixed (byte* origPtr = orig)
        {
            if (!Ps5NativeHost.PatchData(patchTarget, (IntPtr)dataPtr, (nuint)data.Length, isExec, (IntPtr)origPtr))
            {
                throw new InvalidOperationException($"tml_ps5_patch_data failed for 0x{patchTarget:X16} len={data.Length} exec={isExec}");
            }
        }

        if (!backup.IsEmpty)
        {
            orig.TryCopyTo(backup);
        }
    }

    public void FlushInstructionCache(IntPtr address, nuint size)
    {
        // x86-64 has coherent instruction/data caches.
    }

    public IntPtr GetNativeJitHookConfig(uint runtimeId, int runtimeMajMin)
        => IntPtr.Zero;
}

internal sealed unsafe class Ps5CoreClrRuntime : IRuntime
{
    private static readonly Type? s_rtDynamicMethod =
        typeof(DynamicMethod).GetNestedType("RTDynamicMethod", BindingFlags.NonPublic);
    private static readonly FieldInfo? s_rtDynamicMethodOwner =
        s_rtDynamicMethod?.GetField("m_owner", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? s_dynamicMethodHandleField =
        typeof(DynamicMethod).GetField("m_method", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo? s_dynamicMethodGetDescriptor =
        typeof(DynamicMethod).GetMethod("GetMethodDescriptor", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo? s_rmhValueField =
        typeof(RuntimeMethodHandle).GetField("m_value", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly Type? s_iRuntimeMethodInfoType =
        typeof(RuntimeMethodHandle).Assembly.GetType("System.IRuntimeMethodInfo");
    private static readonly MethodInfo? s_iRuntimeMethodInfoGetValue =
        s_iRuntimeMethodInfoType?.GetMethod("GetValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        ?? s_iRuntimeMethodInfoType?.GetMethod("get_Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo? s_bclCompileMethod =
        typeof(RuntimeHelpers).GetMethod("_CompileMethod", BindingFlags.NonPublic | BindingFlags.Static)
        ?? typeof(RuntimeHelpers).GetMethod("CompileMethod", BindingFlags.NonPublic | BindingFlags.Static);
    private static readonly string? s_bclCompileFirstParamName =
        s_bclCompileMethod?.GetParameters().FirstOrDefault()?.ParameterType.FullName;

    public RuntimeKind Target => RuntimeKind.CoreCLR;

    public MonoMod.Core.Platforms.RuntimeFeature Features =>
        MonoMod.Core.Platforms.RuntimeFeature.RequiresMethodIdentification |
        MonoMod.Core.Platforms.RuntimeFeature.DisableInlining |
        MonoMod.Core.Platforms.RuntimeFeature.PreciseGC |
        MonoMod.Core.Platforms.RuntimeFeature.RequiresBodyThunkWalking |
        MonoMod.Core.Platforms.RuntimeFeature.GenericSharing |
        MonoMod.Core.Platforms.RuntimeFeature.HasKnownABI |
        MonoMod.Core.Platforms.RuntimeFeature.RequiresCustomMethodCompile;

    public Abi Abi { get; } = new Abi(
        new[]
        {
            SpecialArgumentKind.ReturnBuffer,
            SpecialArgumentKind.ThisPointer,
            SpecialArgumentKind.GenericContext,
            SpecialArgumentKind.UserArguments,
        },
        Ps5NativeSystem.ClassifyAmd64SysV,
        ReturnsReturnBuffer: true
    );

    public event OnMethodCompiledCallback? OnMethodCompiled
    {
        add { }
        remove { }
    }

    public MethodBase GetIdentifiable(MethodBase method)
    {
        if (s_rtDynamicMethodOwner != null && method.GetType() == s_rtDynamicMethod)
        {
            return (MethodBase)s_rtDynamicMethodOwner.GetValue(method)!;
        }
        return method;
    }

    public RuntimeMethodHandle GetMethodHandle(MethodBase method)
    {
        if (method is DynamicMethod dm)
        {
            if (s_dynamicMethodGetDescriptor != null)
            {
                var h = (RuntimeMethodHandle)s_dynamicMethodGetDescriptor.Invoke(dm, null)!;
                if (TryInvokeBclCompileMethod(h))
                {
                    return h;
                }
            }

            try
            {
                dm.CreateDelegate(typeof(MulticastDelegate));
            }
            catch
            {
                // Expected while forcing DynamicMethod compilation.
            }

            if (s_dynamicMethodGetDescriptor != null)
            {
                return (RuntimeMethodHandle)s_dynamicMethodGetDescriptor.Invoke(dm, null)!;
            }
            if (s_dynamicMethodHandleField != null)
            {
                return (RuntimeMethodHandle)s_dynamicMethodHandleField.GetValue(dm)!;
            }
        }

        return method.MethodHandle;
    }

    public MethodAbiFlags GetMethodAbiFlags(MethodAbiUsage usage, MethodBase method, RuntimeMethodHandle handle = default)
        => MethodRequiresGenericContext(method) && usage == MethodAbiUsage.RealMethodBody
            ? MethodAbiFlags.HasGenericContext
            : default;

    public void EmitAbiFixupEpilog(ILProcessor il, MethodAbi abi)
    {
    }

    public void DisableInlining(MethodBase method, RuntimeMethodHandle handle = default)
    {
        if (handle == default)
        {
            handle = GetMethodHandle(GetIdentifiable(method));
        }

        if (handle.Value != IntPtr.Zero)
        {
            // MethodDesc::m_wFlags is at offset +6 in Release CoreCLR builds (mdfNotInline = 0x2000).
            ushort* pwFlags = (ushort*)((byte*)handle.Value + 6);
            *pwFlags |= 0x2000;
        }
    }

    public IDisposable? PinMethodIfNeeded(MethodBase method) => null;

    public IntPtr GetMethodEntryPoint(MethodBase method, RuntimeMethodHandle handle = default)
    {
        method = GetIdentifiable(method);
        if (handle == default)
        {
            handle = GetMethodHandle(method);
        }

        if (method.IsVirtual && (method.DeclaringType?.IsValueType ?? false))
        {
            return method.GetLdftnPointer();
        }

        return handle.GetFunctionPointer();
    }

    public void Compile(MethodBase method, RuntimeMethodHandle handle = default)
    {
        method = GetIdentifiable(method);
        if (handle == default)
        {
            handle = GetMethodHandle(method);
        }

        if (method.IsGenericMethod)
        {
            Type[] typeArgs = method.GetGenericArguments();
            var argHandles = new RuntimeTypeHandle[typeArgs.Length];
            for (int i = 0; i < typeArgs.Length; i++)
            {
                argHandles[i] = typeArgs[i].TypeHandle;
            }
            RuntimeHelpers.PrepareMethod(handle, argHandles);
        }
        else
        {
            RuntimeHelpers.PrepareMethod(handle);
        }

        TryInvokeBclCompileMethod(handle);
    }

    public bool TryGetRuntimeAsyncInfo(MethodBase method, out RuntimeAsyncMethodInfo runtimeAsyncInfo)
    {
        runtimeAsyncInfo = default;
        return false;
    }

    public (MethodInfo Method, RuntimeMethodHandle Variant) GetAsyncVariantRealDetourTarget(
        GetAsyncVariantRealDetourTargetArgs args,
        AbiArgumentMap argumentMap,
        out IDisposable? handle)
        => throw new NotSupportedException();

    private static bool TryInvokeBclCompileMethod(RuntimeMethodHandle handle)
    {
        if (s_bclCompileMethod == null)
        {
            return false;
        }

        if (s_bclCompileFirstParamName == "System.IntPtr")
        {
            s_bclCompileMethod.Invoke(null, new object?[] { handle.Value });
            return true;
        }

        if (s_rmhValueField == null || s_iRuntimeMethodInfoGetValue == null)
        {
            return false;
        }

        object? rtMethodInfo = s_rmhValueField.GetValue(handle);
        if (s_bclCompileFirstParamName == "System.IRuntimeMethodInfo")
        {
            s_bclCompileMethod.Invoke(null, new object?[] { rtMethodInfo });
            return true;
        }

        if (s_bclCompileFirstParamName == "System.RuntimeMethodHandleInternal")
        {
            object? internalHandle = s_iRuntimeMethodInfoGetValue.IsStatic
                ? s_iRuntimeMethodInfoGetValue.Invoke(null, new object?[] { rtMethodInfo })
                : s_iRuntimeMethodInfoGetValue.Invoke(rtMethodInfo, null);
            s_bclCompileMethod.Invoke(null, new object?[] { internalHandle });
            return true;
        }

        return false;
    }

    private static bool MethodRequiresGenericContext(MethodBase method)
    {
        Type declaringType = method.DeclaringType ?? typeof(object);
        if (!method.IsGenericMethod && !declaringType.IsGenericType)
        {
            return false;
        }

        Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
        if (methodArgs.Any(IsGenericSharedType))
        {
            return true;
        }

        bool mayNeedHiddenArg = method.IsGenericMethod
            || method.IsStatic
            || declaringType.IsValueType
            || (declaringType.IsInterface && !method.IsAbstract);
        if (!mayNeedHiddenArg)
        {
            return false;
        }

        Type[] typeArgs = declaringType.IsGenericType ? declaringType.GetGenericArguments() : Type.EmptyTypes;
        return typeArgs.Any(IsGenericSharedType);
    }

    private static bool IsGenericSharedType(Type type)
        => !type.IsPrimitive && (!type.IsValueType || (type.IsGenericType && type.GetGenericArguments().Any(IsGenericSharedType)));
}

internal static class Ps5MonoMod
{
    private static readonly object s_initLock = new();
    private static bool s_initialized;

    public static void EnsureInitialized(Action<string> log)
    {
        lock (s_initLock)
        {
            if (s_initialized)
            {
                return;
            }

            Type pd = typeof(PlatformDetection);
            pd.GetField("os", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, OSKind.FreeBSD);
            pd.GetField("arch", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, ArchitectureKind.x86_64);
            pd.GetField("platInitState", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, 1);
            log($"[MonoMod] PlatformDetection: OS={PlatformDetection.OS} Arch={PlatformDetection.Architecture} Runtime={PlatformDetection.Runtime} Ver={PlatformDetection.RuntimeVersion}");

            var system = new Ps5NativeSystem();
            IArchitecture arch = PlatformTriple.CreateCurrentArchitecture(system);
            var runtime = new Ps5CoreClrRuntime();
            var triple = new PlatformTriple(arch, system, runtime);
            PlatformTriple.SetPlatformTriple(triple);

            s_initialized = true;
            log($"[MonoMod] PlatformTriple initialized: ({triple.HostTriple.Arch}, {triple.HostTriple.OS}, {triple.HostTriple.Runtime})");
        }
    }
}
