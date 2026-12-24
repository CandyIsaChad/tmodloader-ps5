using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;

namespace ManagedProbe;

public static partial class IosDebugMenu
{
    private enum TilePlaceMode
    {
        Off = 0,
        Object = 1,   // WorldGen.PlaceObject (runs anchors/TileObjectData/HookPostPlace) + SendTileSquare
        Stamp = 2,    // Forced W x H raw multi-tile stamp (bypasses anchors!) + SendTileSquare
        Raw = 3,      // Single individual tile with exact (TileID, FrameX, FrameY) + SendTileSquare
        Inspect = 4,  // Eyedropper: hover/click world tile to inspect & copy ID/FrameX/FrameY/Wall
    }

    private enum TileFilter
    {
        All = 0,
        Modded = 1,
        Multi = 2,
        Door = 3,
        Vanilla = 4,
    }

    private sealed class TileEntry
    {
        public int Id;
        public string Name = string.Empty;
        public string FullName = string.Empty;
        public string ModName = "Vanilla";
        public bool IsModded;
        public bool FrameImportant;
        public bool IsSolid;
        public int Width = 1;
        public int Height = 1;
        public int OriginX;
        public int OriginY;
        public int CoordWidth = 16;
        public int CoordPad = 2;
        public int[] CoordHeights = new[] { 16 };
        public bool StyleHorizontal = true;
        public int StyleWrapLimit;
        public bool IsDoorLike;
        public string SearchBlob = string.Empty;
    }

    private struct RawTileSnapshot
    {
        public bool HasTile;
        public ushort TileType;
        public short FrameX;
        public short FrameY;
        public ushort WallType;
        public bool IsActuated;
        public bool IsHalfBlock;
        public byte LiquidAmount;
        public int LiquidType;
    }

    // =========================================================================
    // Tile Placer Reflection Handles & Fast Delegates
    // =========================================================================
    private static Type? s_tileLoaderType;
    private static Type? s_todType;

    private static PropertyInfo? s_tileCountProp;
    private static FieldInfo? s_tileCountField;
    private static MethodInfo? s_getModTileMethod;
    private static PropertyInfo? s_modPropOnTile;
    private static PropertyInfo? s_modTileNameProp;
    private static PropertyInfo? s_modTileFullNameProp;

    private static MethodInfo? s_tileIdSearchGetNameMethod;
    private static MethodInfo? s_wallIdSearchGetNameMethod;
    private static FieldInfo? s_mainTileFrameImpField;
    private static FieldInfo? s_mainTileSolidField;
    private static FieldInfo? s_tileTexArrayField;
    private static MethodInfo? s_mainLoadTilesMethod;

    private static MethodInfo? s_wgPlaceObjectMethod;
    private static MethodInfo? s_todGetTileDataMethod;

    private static PropertyInfo? s_todWidthProp;
    private static FieldInfo? s_todWidthField;
    private static PropertyInfo? s_todHeightProp;
    private static FieldInfo? s_todHeightField;
    private static PropertyInfo? s_todOriginProp;
    private static FieldInfo? s_todOriginField;
    private static PropertyInfo? s_todCoordWProp;
    private static FieldInfo? s_todCoordWField;
    private static PropertyInfo? s_todCoordPadProp;
    private static FieldInfo? s_todCoordPadField;
    private static PropertyInfo? s_todCoordHeightsProp;
    private static FieldInfo? s_todCoordHeightsField;
    private static PropertyInfo? s_todStyleHorizProp;
    private static FieldInfo? s_todStyleHorizField;
    private static PropertyInfo? s_todStyleWrapProp;
    private static FieldInfo? s_todStyleWrapField;

    private static Action<int, int, bool, ushort, short, short, bool>? s_writeRawTileFn;
    private static Action<int, int, ushort>? s_writeTileWallFn;
    private static Action<int, int>? s_clearSingleTileFn;
    private static Func<int, int, RawTileSnapshot>? s_readRawTileFn;

    private static bool s_tileRawDelegatesReady;

    // =========================================================================
    // Tile Placer UI State
    // =========================================================================
    private static TilePlaceMode s_tilePlaceMode = TilePlaceMode.Off;
    private static TilePlaceMode s_tileSelectedMode = TilePlaceMode.Object;
    private static TileFilter s_tileFilter = TileFilter.All;
    private static string s_tileSearch = string.Empty;
    private static int s_tileScroll;

    private static int s_selectedTileId = 10; // Vanilla ClosedDoor by default
    private static int s_tileStyle;
    private static int s_tileDir = 1; // 1 or -1
    private static int s_tileFrameX;
    private static int s_tileFrameY;
    private static int s_tileWallId;
    private static bool s_tileApplyWall;
    private static bool s_tileSquareFrame = true; // Auto SquareTileFrame for non-FrameImportant single tiles
    private static int s_stampOverrideW; // 0 = use TileObjectData width
    private static int s_stampOverrideH; // 0 = use TileObjectData height

    private static List<TileEntry>? s_allTiles;
    private static List<TileEntry>? s_filteredTiles;
    private static Dictionary<int, TileEntry>? s_tileById;
    private static string s_lastTileQueryKey = string.Empty;

    private static bool IsTilePlacerToolActive() => s_tilePlaceMode != TilePlaceMode.Off;

    private static void ClearTilePlacerState()
    {
        s_tilePlaceMode = TilePlaceMode.Off;
    }

    private static void ClearTileCatalog()
    {
        s_allTiles = null;
        s_filteredTiles = null;
        s_tileById = null;
        s_lastTileQueryKey = string.Empty;
    }

    // =========================================================================
    // Reflection Setup & Ref-Safe Tile Read/Write Delegates
    // =========================================================================
    private static void ResolveTilePlacerHandles(Assembly tml)
    {
        const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        s_tileLoaderType = tml.GetType("Terraria.ModLoader.TileLoader", throwOnError: false);
        s_todType = tml.GetType("Terraria.ObjectData.TileObjectData", throwOnError: false);
        Type? tileIdType = tml.GetType("Terraria.ID.TileID", throwOnError: false);
        Type? wallIdType = tml.GetType("Terraria.ID.WallID", throwOnError: false);
        Type? texAssetsType = tml.GetType("Terraria.GameContent.TextureAssets", throwOnError: false);
        Type? wgType = tml.GetType("Terraria.WorldGen", throwOnError: false);

        s_tileCountProp = s_tileLoaderType?.GetProperty("TileCount", BF);
        s_tileCountField = s_tileLoaderType?.GetField("TileCount", BF);
        s_getModTileMethod = FindMethodByPrefix(s_tileLoaderType, "GetTile", BF, typeof(int));

        FieldInfo? tileSearchField = tileIdType?.GetField("Search", BF);
        if (tileSearchField != null)
        {
            s_tileIdSearchGetNameMethod = tileSearchField.FieldType.GetMethod("GetName", BFI, null, new[] { typeof(int) }, null);
        }
        FieldInfo? wallSearchField = wallIdType?.GetField("Search", BF);
        if (wallSearchField != null)
        {
            s_wallIdSearchGetNameMethod = wallSearchField.FieldType.GetMethod("GetName", BFI, null, new[] { typeof(int) }, null);
        }

        s_mainTileFrameImpField = s_mainType?.GetField("tileFrameImportant", BF);
        s_mainTileSolidField = s_mainType?.GetField("tileSolid", BF);
        s_tileTexArrayField = texAssetsType?.GetField("Tile", BF);
        s_mainLoadTilesMethod =
            FindMethodByPrefix(s_mainType, "LoadTiles", BFI, typeof(int))
            ?? FindMethodByPrefix(s_mainType, "LoadTile", BFI, typeof(int));

        s_wgPlaceObjectMethod = FindMethodByPrefix(wgType, "PlaceObject", BF, typeof(int), typeof(int), typeof(int));

        if (s_todType != null)
        {
            s_todGetTileDataMethod = FindMethodByPrefix(s_todType, "GetTileData", BF, typeof(int), typeof(int));
            s_todWidthProp = s_todType.GetProperty("Width", BFI);
            s_todWidthField = s_todType.GetField("Width", BFI);
            s_todHeightProp = s_todType.GetProperty("Height", BFI);
            s_todHeightField = s_todType.GetField("Height", BFI);
            s_todOriginProp = s_todType.GetProperty("Origin", BFI);
            s_todOriginField = s_todType.GetField("Origin", BFI);
            s_todCoordWProp = s_todType.GetProperty("CoordinateWidth", BFI);
            s_todCoordWField = s_todType.GetField("CoordinateWidth", BFI);
            s_todCoordPadProp = s_todType.GetProperty("CoordinatePadding", BFI);
            s_todCoordPadField = s_todType.GetField("CoordinatePadding", BFI);
            s_todCoordHeightsProp = s_todType.GetProperty("CoordinateHeights", BFI);
            s_todCoordHeightsField = s_todType.GetField("CoordinateHeights", BFI);
            s_todStyleHorizProp = s_todType.GetProperty("StyleHorizontal", BFI);
            s_todStyleHorizField = s_todType.GetField("StyleHorizontal", BFI);
            s_todStyleWrapProp = s_todType.GetProperty("StyleWrapLimit", BFI);
            s_todStyleWrapField = s_todType.GetField("StyleWrapLimit", BFI);
        }

        CompileRawTileDelegates();
    }

    private static void CompileRawTileDelegates()
    {
        s_tileRawDelegatesReady = false;
        if (s_mainTileField == null) return;

        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        try
        {
            Type tilemapType = s_mainTileField.FieldType;
            PropertyInfo? indexer = tilemapType.GetProperty("Item", BFI, null, null, new[] { typeof(int), typeof(int) }, null);
            MethodInfo? indexerGet = indexer?.GetGetMethod(true);
            if (indexer == null || indexerGet == null) return;

            Type tileType = indexer.PropertyType;
            // Read/write helpers handle both regular { get; set; } AND tML 1.4.4 `ref T Prop { get; }` properties!
            Func<object, bool>? getHasTile = BuildTileBoolGetter(tileType, "HasTile");
            Action<object, bool>? setHasTile = BuildTileBoolSetter(tileType, "HasTile");
            Func<object, bool>? getActuated = BuildTileBoolGetter(tileType, "IsActuated");
            Action<object, bool>? setActuated = BuildTileBoolSetter(tileType, "IsActuated");
            Func<object, bool>? getHalf = BuildTileBoolGetter(tileType, "IsHalfBlock");
            Action<object, bool>? setHalf = BuildTileBoolSetter(tileType, "IsHalfBlock");

            Func<object, ushort>? getTileType = BuildTileUShortGetter(tileType, "TileType");
            Action<object, ushort>? setTileType = BuildTileUShortSetter(tileType, "TileType");
            Func<object, short>? getFrameX = BuildTileShortGetter(tileType, "TileFrameX");
            Action<object, short>? setFrameX = BuildTileShortSetter(tileType, "TileFrameX");
            Func<object, short>? getFrameY = BuildTileShortGetter(tileType, "TileFrameY");
            Action<object, short>? setFrameY = BuildTileShortSetter(tileType, "TileFrameY");
            Func<object, ushort>? getWallType = BuildTileUShortGetter(tileType, "WallType");
            Action<object, ushort>? setWallType = BuildTileUShortSetter(tileType, "WallType");

            Func<object, byte>? getLiqAmt = BuildTileByteGetter(tileType, "LiquidAmount");
            Func<object, int>? getLiqType = BuildTileIntGetter(tileType, "LiquidType");
            PropertyInfo? slopeProp = tileType.GetProperty("Slope", BFI);
            Action<object>? resetSlope = BuildSlopeReset(tileType, slopeProp);

            // Cache indexer invocation via Expression (avoids boxing Main.tile twice? Wait: Tile is a lightweight 4-byte TileId struct!)
            var gx = Expression.Parameter(typeof(int), "x");
            var gy = Expression.Parameter(typeof(int), "y");
            Func<int, int, object> getBoxedTile = Expression.Lambda<Func<int, int, object>>(
                Expression.Convert(
                    Expression.Property(Expression.Field(null, s_mainTileField), indexer, gx, gy),
                    typeof(object)),
                gx, gy
            ).Compile();

            if (setHasTile != null && setTileType != null && setFrameX != null && setFrameY != null)
            {
                s_writeRawTileFn = (x, y, hasTile, type, fx, fy, resetShape) =>
                {
                    object t = getBoxedTile(x, y);
                    setHasTile(t, hasTile);
                    setTileType(t, type);
                    setFrameX(t, fx);
                    setFrameY(t, fy);
                    if (resetShape)
                    {
                        setActuated?.Invoke(t, false);
                        setHalf?.Invoke(t, false);
                        resetSlope?.Invoke(t);
                    }
                };

                s_clearSingleTileFn = (x, y) =>
                {
                    object t = getBoxedTile(x, y);
                    setHasTile(t, false);
                    setTileType(t, 0);
                    setFrameX(t, 0);
                    setFrameY(t, 0);
                    setActuated?.Invoke(t, false);
                    setHalf?.Invoke(t, false);
                    resetSlope?.Invoke(t);
                };

                s_tileRawDelegatesReady = true;
            }

            if (setWallType != null)
            {
                s_writeTileWallFn = (x, y, wallType) =>
                {
                    object t = getBoxedTile(x, y);
                    setWallType(t, wallType);
                };
            }

            s_readRawTileFn = (x, y) =>
            {
                object t = getBoxedTile(x, y);
                return new RawTileSnapshot
                {
                    HasTile = getHasTile?.Invoke(t) ?? false,
                    TileType = getTileType?.Invoke(t) ?? 0,
                    FrameX = getFrameX?.Invoke(t) ?? 0,
                    FrameY = getFrameY?.Invoke(t) ?? 0,
                    WallType = getWallType?.Invoke(t) ?? 0,
                    IsActuated = getActuated?.Invoke(t) ?? false,
                    IsHalfBlock = getHalf?.Invoke(t) ?? false,
                    LiquidAmount = getLiqAmt?.Invoke(t) ?? 0,
                    LiquidType = getLiqType?.Invoke(t) ?? 0,
                };
            };

            s_log?.Invoke($"[DebugMenu] Tile Placer ready (raw={s_tileRawDelegatesReady}, read={s_readRawTileFn != null}, wall={s_writeTileWallFn != null}, placeObj={s_wgPlaceObjectMethod != null}, sendSq={s_netSendTileSquareMethod != null}).");
        }
        catch (Exception ex)
        {
            s_log?.Invoke($"[DebugMenu] Warning: Tile Placer delegate setup failed: {ex.Message}");
        }
    }

    private static PropertyInfo? FindTileProp(Type tileType, string name)
        => tileType.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private static Func<object, bool>? BuildTileBoolGetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        MethodInfo? gm = p?.GetGetMethod(true);
        if (gm == null) return null;
        var dm = new DynamicMethod($"Get_{name}", typeof(bool), new[] { typeof(object) }, typeof(IosDebugMenu), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, tileType);
        il.Emit(OpCodes.Call, gm);
        if (gm.ReturnType.IsByRef) il.Emit(OpCodes.Ldind_U1);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<object, bool>>();
    }

    private static Action<object, bool>? BuildTileBoolSetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        if (p == null) return null;
        MethodInfo? sm = p.GetSetMethod(true);
        MethodInfo? gm = p.GetGetMethod(true);
        if (sm != null)
        {
            var dm = new DynamicMethod($"Set_{name}", typeof(void), new[] { typeof(object), typeof(bool) }, typeof(IosDebugMenu), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Unbox, tileType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, sm);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<object, bool>>();
        }
        if (gm != null && gm.ReturnType.IsByRef)
        {
            var dm = new DynamicMethod($"SetRef_{name}", typeof(void), new[] { typeof(object), typeof(bool) }, typeof(IosDebugMenu), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Unbox, tileType);
            il.Emit(OpCodes.Call, gm);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stind_I1);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<object, bool>>();
        }
        return null;
    }

    private static Func<object, ushort>? BuildTileUShortGetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        MethodInfo? gm = p?.GetGetMethod(true);
        if (gm == null) return null;
        var dm = new DynamicMethod($"Get_{name}", typeof(ushort), new[] { typeof(object) }, typeof(IosDebugMenu), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, tileType);
        il.Emit(OpCodes.Call, gm);
        if (gm.ReturnType.IsByRef) il.Emit(OpCodes.Ldind_U2);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<object, ushort>>();
    }

    private static Action<object, ushort>? BuildTileUShortSetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        if (p == null) return null;
        MethodInfo? sm = p.GetSetMethod(true);
        MethodInfo? gm = p.GetGetMethod(true);
        if (sm != null)
        {
            var dm = new DynamicMethod($"Set_{name}", typeof(void), new[] { typeof(object), typeof(ushort) }, typeof(IosDebugMenu), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Unbox, tileType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, sm);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<object, ushort>>();
        }
        if (gm != null && gm.ReturnType.IsByRef)
        {
            var dm = new DynamicMethod($"SetRef_{name}", typeof(void), new[] { typeof(object), typeof(ushort) }, typeof(IosDebugMenu), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Unbox, tileType);
            il.Emit(OpCodes.Call, gm);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stind_I2);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<object, ushort>>();
        }
        return null;
    }

    private static Func<object, short>? BuildTileShortGetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        MethodInfo? gm = p?.GetGetMethod(true);
        if (gm == null) return null;
        var dm = new DynamicMethod($"Get_{name}", typeof(short), new[] { typeof(object) }, typeof(IosDebugMenu), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, tileType);
        il.Emit(OpCodes.Call, gm);
        if (gm.ReturnType.IsByRef) il.Emit(OpCodes.Ldind_I2);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<object, short>>();
    }

    private static Action<object, short>? BuildTileShortSetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        if (p == null) return null;
        MethodInfo? sm = p.GetSetMethod(true);
        MethodInfo? gm = p.GetGetMethod(true);
        if (sm != null)
        {
            var dm = new DynamicMethod($"Set_{name}", typeof(void), new[] { typeof(object), typeof(short) }, typeof(IosDebugMenu), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Unbox, tileType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, sm);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<object, short>>();
        }
        if (gm != null && gm.ReturnType.IsByRef)
        {
            var dm = new DynamicMethod($"SetRef_{name}", typeof(void), new[] { typeof(object), typeof(short) }, typeof(IosDebugMenu), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Unbox, tileType);
            il.Emit(OpCodes.Call, gm);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stind_I2);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<object, short>>();
        }
        return null;
    }

    private static Func<object, byte>? BuildTileByteGetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        MethodInfo? gm = p?.GetGetMethod(true);
        if (gm == null) return null;
        var dm = new DynamicMethod($"Get_{name}", typeof(byte), new[] { typeof(object) }, typeof(IosDebugMenu), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, tileType);
        il.Emit(OpCodes.Call, gm);
        if (gm.ReturnType.IsByRef) il.Emit(OpCodes.Ldind_U1);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<object, byte>>();
    }

    private static Func<object, int>? BuildTileIntGetter(Type tileType, string name)
    {
        PropertyInfo? p = FindTileProp(tileType, name);
        MethodInfo? gm = p?.GetGetMethod(true);
        if (gm == null) return null;
        var dm = new DynamicMethod($"Get_{name}", typeof(int), new[] { typeof(object) }, typeof(IosDebugMenu), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, tileType);
        il.Emit(OpCodes.Call, gm);
        if (gm.ReturnType.IsByRef)
        {
            Type elem = gm.ReturnType.GetElementType()!;
            if (elem == typeof(byte)) il.Emit(OpCodes.Ldind_U1);
            else if (elem == typeof(sbyte)) il.Emit(OpCodes.Ldind_I1);
            else if (elem == typeof(ushort)) il.Emit(OpCodes.Ldind_U2);
            else if (elem == typeof(short)) il.Emit(OpCodes.Ldind_I2);
            else il.Emit(OpCodes.Ldind_I4);
        }
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Func<object, int>>();
    }

    private static Action<object>? BuildSlopeReset(Type tileType, PropertyInfo? slopeProp)
    {
        if (slopeProp == null) return null;
        MethodInfo? sm = slopeProp.GetSetMethod(true);
        if (sm == null) return null;
        var dm = new DynamicMethod("Reset_Slope", typeof(void), new[] { typeof(object) }, typeof(IosDebugMenu), true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox, tileType);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, sm);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Action<object>>();
    }

    // =========================================================================
    // Tile Catalog Builder (All Vanilla + Modded Tiles, Even Without Items!)
    // =========================================================================
    private static int ReadIntMember(object obj, PropertyInfo? prop, FieldInfo? field, int fallback)
    {
        try
        {
            if (prop != null) return Convert.ToInt32(prop.GetValue(obj) ?? fallback);
            if (field != null) return Convert.ToInt32(field.GetValue(obj) ?? fallback);
        }
        catch { }
        return fallback;
    }

    private static bool ReadBoolMember(object obj, PropertyInfo? prop, FieldInfo? field, bool fallback)
    {
        try
        {
            if (prop != null) return Convert.ToBoolean(prop.GetValue(obj) ?? fallback);
            if (field != null) return Convert.ToBoolean(field.GetValue(obj) ?? fallback);
        }
        catch { }
        return fallback;
    }

    private static void EnsureTileCatalog()
    {
        if (s_allTiles != null) return;

        int count = (int)(s_tileCountProp?.GetValue(null) ?? s_tileCountField?.GetValue(null) ?? 0);
        if (count <= 1) return;

        bool[]? frameImp = s_mainTileFrameImpField?.GetValue(null) as bool[];
        bool[]? solid = s_mainTileSolidField?.GetValue(null) as bool[];
        object? tileSearchObj = s_tileTypeForSearch();

        var list = new List<TileEntry>(count);
        var byId = new Dictionary<int, TileEntry>(count);

        for (int id = 0; id < count; id++)
        {
            string name = string.Empty;
            string fullName = string.Empty;
            string modName = "Vanilla";
            bool isModded = false;

            try
            {
                object? modTile = s_getModTileMethod?.Invoke(null, new object[] { id });
                if (modTile != null)
                {
                    isModded = true;
                    Type mt = modTile.GetType();
                    s_modTileNameProp ??= mt.GetProperty("Name");
                    s_modTileFullNameProp ??= mt.GetProperty("FullName");
                    name = (s_modTileNameProp?.GetValue(modTile) as string) ?? $"Tile_{id}";
                    fullName = (s_modTileFullNameProp?.GetValue(modTile) as string) ?? name;
                    modName = GetModDisplayName(s_getModTileMethod, ref s_modPropOnTile, id);
                }
                else if (tileSearchObj != null && s_tileIdSearchGetNameMethod != null)
                {
                    name = (s_tileIdSearchGetNameMethod.Invoke(tileSearchObj, new object[] { id }) as string) ?? $"Tile_{id}";
                    fullName = $"Terraria/{name}";
                }
                else
                {
                    name = $"Tile_{id}";
                    fullName = name;
                }
            }
            catch
            {
                name = $"Tile_{id}";
                fullName = name;
            }

            int width = 1, height = 1, originX = 0, originY = 0, coordW = 16, coordPad = 2, styleWrap = 0;
            bool styleHoriz = true;
            int[] coordHeights = new[] { 16 };

            if (s_todGetTileDataMethod != null)
            {
                try
                {
                    object? tod = InvokeWithDefaults(s_todGetTileDataMethod, null, id, 0);
                    if (tod != null)
                    {
                        width = Math.Clamp(ReadIntMember(tod, s_todWidthProp, s_todWidthField, 1), 1, 32);
                        height = Math.Clamp(ReadIntMember(tod, s_todHeightProp, s_todHeightField, 1), 1, 32);
                        coordW = Math.Clamp(ReadIntMember(tod, s_todCoordWProp, s_todCoordWField, 16), 1, 64);
                        coordPad = Math.Clamp(ReadIntMember(tod, s_todCoordPadProp, s_todCoordPadField, 2), 0, 16);
                        styleHoriz = ReadBoolMember(tod, s_todStyleHorizProp, s_todStyleHorizField, true);
                        styleWrap = Math.Max(0, ReadIntMember(tod, s_todStyleWrapProp, s_todStyleWrapField, 0));

                        object? originObj = s_todOriginProp?.GetValue(tod) ?? s_todOriginField?.GetValue(tod);
                        if (originObj != null)
                        {
                            Type ot = originObj.GetType();
                            originX = Convert.ToInt32(ot.GetField("X")?.GetValue(originObj) ?? ot.GetProperty("X")?.GetValue(originObj) ?? 0);
                            originY = Convert.ToInt32(ot.GetField("Y")?.GetValue(originObj) ?? ot.GetProperty("Y")?.GetValue(originObj) ?? 0);
                        }

                        int[]? ch = (s_todCoordHeightsProp?.GetValue(tod) ?? s_todCoordHeightsField?.GetValue(tod)) as int[];
                        if (ch != null && ch.Length > 0)
                        {
                            coordHeights = ch;
                        }
                    }
                }
                catch { }
            }

            bool fi = frameImp != null && id < frameImp.Length && frameImp[id];
            bool isSolid = solid != null && id < solid.Length && solid[id];
            string lowName = $"{name} {fullName}".ToLowerInvariant();
            bool isDoorLike = lowName.Contains("door", StringComparison.Ordinal)
                           || lowName.Contains("gate", StringComparison.Ordinal)
                           || lowName.Contains("lock", StringComparison.Ordinal)
                           || lowName.Contains("portal", StringComparison.Ordinal)
                           || lowName.Contains("keep", StringComparison.Ordinal)
                           || lowName.Contains("vault", StringComparison.Ordinal);

            var entry = new TileEntry
            {
                Id = id,
                Name = name,
                FullName = fullName,
                ModName = modName,
                IsModded = isModded,
                FrameImportant = fi,
                IsSolid = isSolid,
                Width = width,
                Height = height,
                OriginX = originX,
                OriginY = originY,
                CoordWidth = coordW,
                CoordPad = coordPad,
                CoordHeights = coordHeights,
                StyleHorizontal = styleHoriz,
                StyleWrapLimit = styleWrap,
                IsDoorLike = isDoorLike,
                SearchBlob = $"{name} {fullName} {modName} #{id} {id} {width}x{height}".ToLowerInvariant(),
            };
            list.Add(entry);
            byId[id] = entry;
        }

        s_allTiles = list;
        s_tileById = byId;
        s_lastTileQueryKey = string.Empty;
    }

    private static object? s_tileTypeForSearch()
    {
        try
        {
            Type? tileIdType = s_mainType?.Assembly.GetType("Terraria.ID.TileID", throwOnError: false);
            return tileIdType?.GetField("Search", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        }
        catch { return null; }
    }

    private static object? GetWallSearchObj()
    {
        try
        {
            Type? wallIdType = s_mainType?.Assembly.GetType("Terraria.ID.WallID", throwOnError: false);
            return wallIdType?.GetField("Search", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        }
        catch { return null; }
    }

    private static TileEntry? GetSelectedTileEntry()
    {
        EnsureTileCatalog();
        if (s_tileById != null && s_tileById.TryGetValue(s_selectedTileId, out TileEntry? e)) return e;
        return null;
    }

    private static List<TileEntry> GetFilteredTiles()
    {
        if (s_allTiles == null) return new List<TileEntry>();
        string key = $"{s_tileSearch}|{(int)s_tileFilter}";
        if (s_filteredTiles != null && s_lastTileQueryKey == key) return s_filteredTiles;

        string[] tokens = TokenizeQuery(s_tileSearch);
        var res = new List<TileEntry>(tokens.Length == 0 ? s_allTiles.Count : 128);
        foreach (TileEntry t in s_allTiles)
        {
            if (s_tileFilter == TileFilter.Modded && !t.IsModded) continue;
            if (s_tileFilter == TileFilter.Vanilla && t.IsModded) continue;
            if (s_tileFilter == TileFilter.Multi && t.Width == 1 && t.Height == 1) continue;
            if (s_tileFilter == TileFilter.Door && !t.IsDoorLike) continue;
            if (tokens.Length > 0 && !MatchesMultiToken(t.SearchBlob, tokens)) continue;
            res.Add(t);
        }

        s_filteredTiles = res;
        s_lastTileQueryKey = key;
        return res;
    }

    // =========================================================================
    // Tab UI: Tiles (Search ALL Vanilla & Modded Tiles, Force/Object/Raw/Inspect)
    // =========================================================================
    private static void DrawTilesTab(
        object sb,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool leftDown,
        bool justLeft,
        bool justRight,
        int scrollDelta)
    {
        EnsureTileCatalog();

        // Row 1: Search bar + Clear + Mode button
        int barH = 26;
        int clearW = 24;
        int inspectW = 86;
        int searchW = Math.Max(140, w - clearW - inspectW - 8);

        DrawSearchBox(sb, x, y, searchW, barH, s_tileSearch, "Search tiles (door, permafrost, noxus, #id)...", mx, my, justLeft, justRight, () =>
        {
            s_tileSearch = string.Empty;
            s_tileScroll = 0;
        });

        int bx = x + searchW + 4;
        if (DrawButton(sb, "C", bx, y, clearW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_tileSearch = string.Empty;
            s_searchSelectAll = false;
            s_tileScroll = 0;
        }
        bx += clearW + 4;
        if (DrawButton(sb, "Inspect Tile", bx, y, w - (bx - x), barH, mx, my, justLeft, ColAccentDim, ColAccent, 0.72f))
        {
            ClearBuilderState();
            s_tilePlaceMode = TilePlaceMode.Inspect;
            s_visible = false;
            UnfocusAllTextInputs();
            SetToast("Inspect mode ON: L-Click world tile to copy ID/FrameX/FrameY (Esc exits)");
            return;
        }

        // Row 2: Filter pills
        int filY = y + barH + 5;
        int filH = 22;
        ReadOnlySpan<(string label, TileFilter f, int pw)> filters = new[]
        {
            ("All", TileFilter.All, 38),
            ("Modded", TileFilter.Modded, 60),
            ("Doors", TileFilter.Door, 54),
            ("Multi-Tile", TileFilter.Multi, 74),
            ("Vanilla", TileFilter.Vanilla, 58),
        };
        int fx = x;
        for (int i = 0; i < filters.Length; i++)
        {
            bool active = s_tileFilter == filters[i].f;
            bool hover = mx >= fx && mx <= fx + filters[i].pw && my >= filY && my <= filY + filH;
            uint bg = active ? ColAccent : (hover ? ColBtnHover : ColBtn);
            DrawFilledRect(sb, fx, filY, filters[i].pw, filH, bg);
            DrawBorder(sb, fx, filY, filters[i].pw, filH, active ? ColAccent : ColBorder);
            DrawTextCentered(sb, filters[i].label, fx, filY, filters[i].pw, filH, ColText, 0.68f);
            if (hover && justLeft)
            {
                s_tileFilter = filters[i].f;
                s_tileScroll = 0;
            }
            fx += filters[i].pw + 4;
        }

        List<TileEntry> filtered = GetFilteredTiles();
        DrawTextRight(sb, $"{filtered.Count:N0} tiles", x + w - 2, filY + 3, ColMuted, 0.68f);

        // Selected Tile Control Card at the bottom
        int cardH = 122;
        int listY = filY + filH + 6;
        int listH = Math.Max(90, h - (listY - y) - cardH - 6);

        // --- Scrollable Tile List ---
        DrawFilledRect(sb, x, listY, w, listH, ColInputBg);
        DrawBorder(sb, x, listY, w, listH, ColBorder);

        int scrollW = 10;
        int rowW = w - scrollW - 4;
        const int rowH = 30;
        int visibleRows = Math.Max(1, (listH - 4) / rowH);
        int maxScroll = Math.Max(0, filtered.Count - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
        {
            s_tileScroll += scrollDelta > 0 ? -3 : 3;
        }
        s_tileScroll = Math.Clamp(s_tileScroll, 0, maxScroll);

        for (int i = 0; i < visibleRows; i++)
        {
            int idx = s_tileScroll + i;
            if (idx >= filtered.Count) break;

            TileEntry entry = filtered[idx];
            int ry = listY + 2 + i * rowH;
            bool selected = entry.Id == s_selectedTileId;
            bool hover = mx >= x + 2 && mx <= x + 2 + rowW && my >= ry && my < ry + rowH - 1;
            uint rowCol = selected ? ColAccentDim : (hover ? ColBtnHover : (i % 2 == 0 ? ColRowEven : ColRowOdd));

            DrawFilledRect(sb, x + 2, ry, rowW, rowH - 2, rowCol);
            if (selected) DrawBorder(sb, x + 2, ry, rowW, rowH - 2, ColAccent);

            DrawTilePreview(sb, entry, x + 6, ry + 2, 24, 0, 0, 0, true);

            string sizeTag = (entry.Width > 1 || entry.Height > 1) ? $" [{entry.Width}x{entry.Height}]" : "";
            string modTag = $"[{entry.ModName}]";
            int modW = (int)MeasureTextWidth(modTag, 0.68f) + 14;
            string title = $"#{entry.Id}  {entry.Name}{sizeTag}";
            uint nameCol = entry.IsDoorLike ? Rgba(251, 191, 36) : ColText;
            DrawText(sb, FitText(title, Math.Max(90, rowW - 44 - modW), 0.76f), x + 36, ry + 6, nameCol, 0.76f);
            DrawTextRight(sb, modTag, x + rowW - 8, ry + 7, entry.IsModded ? Rgba(196, 181, 253) : Rgba(125, 175, 255), 0.68f);

            if (hover && justLeft)
            {
                s_selectedTileId = entry.Id;
                s_tileStyle = 0;
                s_tileFrameX = 0;
                s_tileFrameY = 0;
                s_stampOverrideW = 0;
                s_stampOverrideH = 0;
                s_tileSelectedMode = (entry.Width > 1 || entry.Height > 1) ? TilePlaceMode.Object : TilePlaceMode.Raw;
                SetToast($"Selected tile #{entry.Id} {entry.Name} ({entry.Width}x{entry.Height})");
            }
            else if (hover && justRight)
            {
                ClearBuilderState();
                s_selectedTileId = entry.Id;
                s_tilePlaceMode = s_tileSelectedMode;
                s_visible = false;
                UnfocusAllTextInputs();
                SetToast($"Placing #{entry.Id} {entry.Name} ({GetTileModeName(s_tilePlaceMode)})");
                return;
            }
        }

        if (filtered.Count == 0)
        {
            DrawTextCentered(sb, "No matching tiles", x, listY, w, listH, ColMuted, 0.85f);
        }
        else
        {
            s_tileScroll = DrawInteractiveScrollbar(
                sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4,
                s_tileScroll, visibleRows, filtered.Count, mx, my, leftDown, justLeft);
        }

        // --- Selected Tile Control Card ---
        int cardY = listY + listH + 6;
        DrawFilledRect(sb, x, cardY, w, cardH, ColHeaderBg);
        DrawBorder(sb, x, cardY, w, cardH, ColBorder);

        TileEntry? sel = GetSelectedTileEntry();
        DrawFilledRect(sb, x + 8, cardY + 8, 52, 52, ColTileBg);
        DrawBorder(sb, x + 8, cardY + 8, 52, 52, ColAccent);
        if (sel != null)
        {
            DrawTilePreview(sb, sel, x + 12, cardY + 12, 44, s_tileStyle, s_tileFrameX, s_tileFrameY, s_tileSelectedMode != TilePlaceMode.Raw);
        }

        string selTitle = sel != null ? $"#{sel.Id} {sel.Name}  ({sel.Width}x{sel.Height})" : $"Tile #{s_selectedTileId}";
        string selSub = sel != null ? $"{sel.FullName} | FrameImp={sel.FrameImportant}" : "Custom tile ID";
        DrawText(sb, FitText(selTitle, w - 210, 0.78f), x + 68, cardY + 7, ColText, 0.78f);
        DrawText(sb, FitText(selSub, w - 210, 0.66f), x + 68, cardY + 26, ColMuted, 0.66f);

        // Activate Placer button (top-right of card)
        int actW = 132;
        if (DrawButton(sb, "Activate Placer", x + w - actW - 8, cardY + 7, actW, 28, mx, my, justLeft, ColActiveGreen, ColSpBadge, 0.76f))
        {
            ClearBuilderState();
            if (s_tileSelectedMode == TilePlaceMode.Off) s_tileSelectedMode = TilePlaceMode.Object;
            s_tilePlaceMode = s_tileSelectedMode;
            s_visible = false;
            UnfocusAllTextInputs();
            SetToast($"Placing #{s_selectedTileId} ({GetTileModeName(s_tilePlaceMode)}) — L-Click: Place | R-Click: Erase | Esc: Stop");
            return;
        }

        // Mode picker pills
        int mRowY = cardY + 42;
        int modeW = 72;
        int mxBtn = x + 68;
        mxBtn += DrawTileModePill(sb, "Object", TilePlaceMode.Object, mxBtn, mRowY, modeW, 22, mx, my, justLeft) + 4;
        mxBtn += DrawTileModePill(sb, "Stamp", TilePlaceMode.Stamp, mxBtn, mRowY, modeW, 22, mx, my, justLeft) + 4;
        mxBtn += DrawTileModePill(sb, "Raw 1x1", TilePlaceMode.Raw, mxBtn, mRowY, modeW, 22, mx, my, justLeft) + 4;
        if (DrawButton(sb, s_tileDir > 0 ? "Dir: R" : "Dir: L", mxBtn, mRowY, 54, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.68f))
        {
            s_tileDir = -s_tileDir;
        }

        // Numeric parameter row 1: TileID, Style, FrameX, FrameY
        int pRowY = cardY + 70;
        int pGap = 6;
        int pW = (w - 16 - pGap * 3) / 4;
        DrawTileNumControl(sb, "TileID", "tile_id", s_selectedTileId, 1, x + 8, pRowY, pW, mx, my, justLeft,
            v => { s_selectedTileId = Math.Max(0, v); });
        DrawTileNumControl(sb, "Style", "tile_style", s_tileStyle, 1, x + 8 + (pW + pGap), pRowY, pW, mx, my, justLeft,
            v => { s_tileStyle = Math.Max(0, v); });
        DrawTileNumControl(sb, "FrameX", "tile_fx", s_tileFrameX, 18, x + 8 + (pW + pGap) * 2, pRowY, pW, mx, my, justLeft,
            v => { s_tileFrameX = Math.Clamp(v, 0, short.MaxValue); });
        DrawTileNumControl(sb, "FrameY", "tile_fy", s_tileFrameY, 18, x + 8 + (pW + pGap) * 3, pRowY, pW, mx, my, justLeft,
            v => { s_tileFrameY = Math.Clamp(v, 0, short.MaxValue); });

        // Numeric parameter row 2: Stamp size override + Wall + Auto-Frame
        int pRow2Y = cardY + 95;
        string ovrLabel = (s_stampOverrideW > 0 && s_stampOverrideH > 0)
            ? $"Stamp: {s_stampOverrideW}x{s_stampOverrideH}"
            : "Stamp: Auto";
        if (DrawButton(sb, ovrLabel, x + 8, pRow2Y, 108, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.68f))
        {
            (s_stampOverrideW, s_stampOverrideH) = (s_stampOverrideW, s_stampOverrideH) switch
            {
                (0, 0) => (1, 3),
                (1, 3) => (2, 3),
                (2, 3) => (2, 4),
                (2, 4) => (3, 3),
                (3, 3) => (3, 4),
                (3, 4) => (1, 1),
                _ => (0, 0),
            };
        }
        if (DrawToggleButton(sb, "Reframe", s_tileSquareFrame, x + 122, pRow2Y, 72, 22, mx, my, justLeft))
        {
            s_tileSquareFrame = !s_tileSquareFrame;
        }
        if (DrawToggleButton(sb, "Set Wall", s_tileApplyWall, x + 200, pRow2Y, 74, 22, mx, my, justLeft))
        {
            s_tileApplyWall = !s_tileApplyWall;
        }
        DrawTileNumControl(sb, "Wall", "tile_wall", s_tileWallId, 1, x + 280, pRow2Y, 128, mx, my, justLeft,
            v => { s_tileWallId = Math.Max(0, v); });

        string modeHint = s_tileSelectedMode switch
        {
            TilePlaceMode.Object => "Real PlaceObject + Sync",
            TilePlaceMode.Stamp => "Bypasses anchors + Sync",
            _ => "Exact single cell + Sync",
        };
        DrawTextRight(sb, modeHint, x + w - 10, pRow2Y + 4, ColSpBadge, 0.68f);
    }

    private static int DrawTileModePill(object sb, string label, TilePlaceMode mode, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        bool active = s_tileSelectedMode == mode;
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        uint bg = active ? ColAccent : (hover ? ColBtnHover : ColBtn);
        DrawFilledRect(sb, x, y, w, h, bg);
        DrawBorder(sb, x, y, w, h, active ? ColAccent : ColBorder);
        DrawTextCentered(sb, label, x, y, w, h, ColText, 0.68f);
        if (hover && justLeft) s_tileSelectedMode = mode;
        return w;
    }

    private static void DrawTileNumControl(
        object sb,
        string label,
        string fieldKey,
        int value,
        int step,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft,
        Action<int> apply)
    {
        const int h = 21;
        int labelW = Math.Min(44, w / 3);
        int btnW = 18;
        int boxX = x + labelW + btnW + 2;
        int boxW = Math.Max(28, w - labelW - btnW * 2 - 4);
        int plusX = boxX + boxW + 2;

        DrawText(sb, label, x, y + 3, ColMuted, 0.66f);

        int effStep = IsShiftDown() ? Math.Max(1, step * 2) : step;
        if (DrawButton(sb, "-", x + labelW, y, btnW, h, mx, my, justLeft, ColBtn, ColBtnHover, 0.70f))
        {
            apply(value - effStep);
        }

        bool focused = s_editorFocusedKey == fieldKey;
        bool hoverBox = mx >= boxX && mx <= boxX + boxW && my >= y && my <= y + h;
        if (justLeft && hoverBox)
        {
            s_searchFocused = false;
            s_searchSelectAll = false;
            s_editorFocusedKey = fieldKey;
            s_editorInputBuf = value.ToString();
            s_editorSelectAll = true;
            s_editorCommitCallback = raw =>
            {
                if (int.TryParse(raw.Trim(), out int parsed))
                {
                    apply(parsed);
                }
            };
            focused = true;
        }

        DrawFilledRect(sb, boxX, y, boxW, h, ColInputBg);
        DrawBorder(sb, boxX, y, boxW, h, focused ? ColAccent : (hoverBox ? ColBtnHover : ColBorder));
        string shown = focused ? s_editorInputBuf : value.ToString();
        if (focused && s_editorSelectAll && shown.Length > 0)
        {
            int sw = Math.Min(boxW - 4, (int)MeasureTextWidth(shown, 0.68f) + 2);
            DrawFilledRect(sb, boxX + 2, y + 2, sw, h - 4, Rgba(59, 130, 246, 150));
        }
        else if (focused && (Environment.TickCount64 / 450) % 2 == 0)
        {
            shown += "|";
        }
        DrawText(sb, FitText(shown, boxW - 4, 0.68f), boxX + 3, y + 3, ColText, 0.68f);

        if (DrawButton(sb, "+", plusX, y, btnW, h, mx, my, justLeft, ColBtn, ColBtnHover, 0.70f))
        {
            apply(value + effStep);
        }
    }

    // =========================================================================
    // Live World-Space Tile Placer & Inspector Overlay
    // =========================================================================
    private static void DrawTilePlacerWorldOverlay(
        object sb,
        int screenW,
        int screenH,
        int mx,
        int my,
        bool leftDown,
        bool justLeft,
        bool justRight)
    {
        _ = leftDown;

        // Top-center floating HUD bar
        int hudW = Math.Min(screenW - 20, 680);
        int hudH = 30;
        int hx = Math.Max(8, (screenW - hudW) / 2);
        int hy = 14;
        bool overHud = mx >= hx && mx <= hx + hudW && my >= hy && my <= hy + hudH;

        DrawFilledRect(sb, hx, hy, hudW, hudH, ColTitleBg);
        DrawBorder(sb, hx, hy, hudW, hudH, ColAccent);

        TileEntry? sel = GetSelectedTileEntry();
        string selName = sel != null ? $"#{sel.Id} {sel.Name}" : $"#{s_selectedTileId}";
        string hudText = s_tilePlaceMode == TilePlaceMode.Inspect
            ? "[INSPECT] L-Click any tile to copy ID/FrameX/FrameY"
            : $"[TILE:{GetTileModeName(s_tilePlaceMode)}] {selName} | St:{s_tileStyle} Fr({s_tileFrameX},{s_tileFrameY})";
        DrawText(sb, FitText(hudText, hudW - 204, 0.72f), hx + 10, hy + 6, ColText, 0.72f);

        if (DrawButton(sb, "Mode", hx + hudW - 188, hy + 4, 58, 22, mx, my, justLeft, ColAccentDim, ColAccent, 0.70f))
        {
            s_tilePlaceMode = s_tilePlaceMode switch
            {
                TilePlaceMode.Object => TilePlaceMode.Stamp,
                TilePlaceMode.Stamp => TilePlaceMode.Raw,
                TilePlaceMode.Raw => TilePlaceMode.Inspect,
                _ => TilePlaceMode.Object,
            };
            if (s_tilePlaceMode != TilePlaceMode.Inspect) s_tileSelectedMode = s_tilePlaceMode;
            return;
        }
        if (DrawButton(sb, "Menu", hx + hudW - 126, hy + 4, 58, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.70f))
        {
            s_visible = true;
            s_tab = DebugTab.Tiles;
            return;
        }
        if (DrawButton(sb, "Stop", hx + hudW - 64, hy + 4, 56, 22, mx, my, justLeft, ColDanger, ColDangerHover, 0.70f))
        {
            ClearTilePlacerState();
            return;
        }

        if (overHud) return;

        (float wx, float wy) = GetCursorWorldCoords();
        int tx = (int)MathF.Floor(wx / 16f);
        int ty = (int)MathF.Floor(wy / 16f);
        if (!InSafeWorldBounds(tx, ty)) return;

        if (s_tilePlaceMode == TilePlaceMode.Inspect)
        {
            DrawWorldTileRectPreview(sb, tx, ty, tx, ty, screenW, screenH, Rgba(251, 191, 36, 70), Rgba(251, 191, 36));
            DrawInspectTooltip(sb, tx, ty, mx, my, screenW, screenH);
            if (justLeft)
            {
                CopyTileAtCursor(tx, ty);
            }
            return;
        }

        // Footprint preview for Object / Stamp / Raw
        (int x1, int y1, int pw, int ph) = GetPlacementFootprint(sel, tx, ty, s_tilePlaceMode);
        DrawWorldTileRectPreview(sb, x1, y1, x1 + pw - 1, y1 + ph - 1, screenW, screenH, Rgba(16, 185, 129, 75), ColSpBadge);

        // Anchor crosshair on exact cursor tile
        DrawWorldTileRectPreview(sb, tx, ty, tx, ty, screenW, screenH, Rgba(59, 130, 246, 55), ColAccent);

        string tip = $"({tx}, {ty}) {pw}x{ph}  L: Place | R: Erase";
        DrawText(sb, tip, mx + 16, my - 20, ColText, 0.72f);

        if (justLeft)
        {
            PlaceSelectedTileAt(tx, ty, sel, s_tilePlaceMode);
        }
        else if (justRight)
        {
            EraseSingleTileAt(tx, ty);
        }
    }

    private static (int topLeftX, int topLeftY, int w, int h) GetPlacementFootprint(TileEntry? sel, int tx, int ty, TilePlaceMode mode)
    {
        if (mode == TilePlaceMode.Raw)
        {
            return (tx, ty, 1, 1);
        }

        if (mode == TilePlaceMode.Stamp && s_stampOverrideW > 0 && s_stampOverrideH > 0)
        {
            return (tx, ty - (s_stampOverrideH - 1), s_stampOverrideW, s_stampOverrideH);
        }

        if (sel != null)
        {
            int ox = Math.Clamp(sel.OriginX, 0, Math.Max(0, sel.Width - 1));
            int oy = Math.Clamp(sel.OriginY, 0, Math.Max(0, sel.Height - 1));
            return (tx - ox, ty - oy, sel.Width, sel.Height);
        }
        return (tx, ty, 1, 1);
    }

    // =========================================================================
    // Tile Placement, Forced Multi-Tile Stamp, Single Erase & Server Sync
    // =========================================================================
    private static void PlaceSelectedTileAt(int tx, int ty, TileEntry? sel, TilePlaceMode mode)
    {
        try
        {
            if (mode == TilePlaceMode.Object)
            {
                bool placed = false;
                if (s_wgPlaceObjectMethod != null)
                {
                    object? res = InvokeWithDefaults(s_wgPlaceObjectMethod, null, tx, ty, s_selectedTileId, true, s_tileStyle, 0, -1, s_tileDir);
                    placed = res is bool b && b;
                }

                if (!placed && (sel == null || (sel.Width == 1 && sel.Height == 1)))
                {
                    PlaceTileSafe(tx, ty, s_selectedTileId, s_tileStyle);
                    placed = true;
                }

                (int x1, int y1, int pw, int ph) = GetPlacementFootprint(sel, tx, ty, TilePlaceMode.Object);
                if (placed)
                {
                    if (s_tileApplyWall && s_tileWallId > 0)
                    {
                        for (int cx = 0; cx < pw; cx++)
                            for (int cy = 0; cy < ph; cy++)
                                s_writeTileWallFn?.Invoke(x1 + cx, y1 + cy, (ushort)s_tileWallId);
                    }
                    SendTileSquareSafe(x1, y1, pw, ph);
                    PlayGrabSound();
                    SetToast($"Placed #{s_selectedTileId} at ({tx},{ty}) {pw}x{ph}{(IsMultiplayer() ? " [Synced MP]" : "")}");
                }
                else
                {
                    SetToast("PlaceObject blocked by anchor! Switch Mode -> Stamp or Raw to force-place.");
                }
                return;
            }

            if (!s_tileRawDelegatesReady || s_writeRawTileFn == null)
            {
                SetToast("Raw tile writer unavailable on this runtime; try Object mode.");
                return;
            }

            if (mode == TilePlaceMode.Stamp)
            {
                (int x1, int y1, int pw, int ph) = GetPlacementFootprint(sel, tx, ty, TilePlaceMode.Stamp);
                int coordW = sel?.CoordWidth ?? 16;
                int coordPad = sel?.CoordPad ?? 2;
                int[] ch = sel?.CoordHeights ?? new[] { 16 };
                bool horiz = sel?.StyleHorizontal ?? true;
                int wrap = sel?.StyleWrapLimit ?? 0;

                int styleCol = horiz ? s_tileStyle : 0;
                int styleRow = horiz ? 0 : s_tileStyle;
                if (wrap > 0)
                {
                    if (horiz)
                    {
                        styleRow = s_tileStyle / wrap;
                        styleCol = s_tileStyle % wrap;
                    }
                    else
                    {
                        styleCol = s_tileStyle / wrap;
                        styleRow = s_tileStyle % wrap;
                    }
                }

                int totalRowStride = 0;
                for (int r = 0; r < ph; r++)
                {
                    int hPx = r < ch.Length ? ch[r] : ch[^1];
                    totalRowStride += hPx + coordPad;
                }
                int colStride = pw * (coordW + coordPad);
                int styleOffX = styleCol * colStride;
                int styleOffY = styleRow * totalRowStride;

                int yAccum = 0;
                for (int cy = 0; cy < ph; cy++)
                {
                    for (int cx = 0; cx < pw; cx++)
                    {
                        int px = x1 + cx;
                        int py = y1 + cy;
                        if (!InSafeWorldBounds(px, py)) continue;

                        short fx = (short)Math.Clamp(s_tileFrameX + styleOffX + cx * (coordW + coordPad), 0, short.MaxValue);
                        short fy = (short)Math.Clamp(s_tileFrameY + styleOffY + yAccum, 0, short.MaxValue);
                        s_writeRawTileFn(px, py, true, (ushort)s_selectedTileId, fx, fy, true);
                        if (s_tileApplyWall && s_tileWallId > 0)
                        {
                            s_writeTileWallFn?.Invoke(px, py, (ushort)s_tileWallId);
                        }
                    }
                    int rowPx = cy < ch.Length ? ch[cy] : ch[^1];
                    yAccum += rowPx + coordPad;
                }

                SendTileSquareSafe(x1, y1, pw, ph);
                PlayGrabSound();
                SetToast($"Stamped #{s_selectedTileId} ({pw}x{ph}) at ({x1},{y1}){(IsMultiplayer() ? " [Synced MP]" : "")}");
                return;
            }

            // Raw 1x1 individual tile
            s_writeRawTileFn(tx, ty, true, (ushort)s_selectedTileId, (short)s_tileFrameX, (short)s_tileFrameY, true);
            if (s_tileApplyWall && s_tileWallId > 0)
            {
                s_writeTileWallFn?.Invoke(tx, ty, (ushort)s_tileWallId);
            }

            bool frameImportant = sel?.FrameImportant ?? true;
            if (s_tileSquareFrame && !frameImportant)
            {
                for (int rx = tx - 1; rx <= tx + 1; rx++)
                    for (int ry = ty - 1; ry <= ty + 1; ry++)
                        if (InSafeWorldBounds(rx, ry))
                            InvokeWithDefaults(s_wgSquareTileFrameMethod, null, rx, ry, true);
                SendTileSquareSafe(tx - 1, ty - 1, 3, 3);
            }
            else
            {
                SendTileSquareSafe(tx, ty, 1, 1);
            }

            PlayGrabSound();
            SetToast($"Set tile ({tx},{ty}) -> #{s_selectedTileId} Fr({s_tileFrameX},{s_tileFrameY}){(IsMultiplayer() ? " [Synced MP]" : "")}");
        }
        catch (Exception ex)
        {
            SetToast($"Place failed: {ex.Message}");
        }
    }

    private static void EraseSingleTileAt(int tx, int ty)
    {
        try
        {
            if (IsShiftDown())
            {
                KillTileSafe(tx, ty);
            }
            else if (s_clearSingleTileFn != null)
            {
                s_clearSingleTileFn(tx, ty);
            }
            else
            {
                KillTileSafe(tx, ty);
            }
            SendTileSquareSafe(tx, ty, 1, 1);
            SetToast($"Cleared tile ({tx},{ty}){(IsMultiplayer() ? " [Synced MP]" : "")}");
        }
        catch (Exception ex)
        {
            SetToast($"Clear failed: {ex.Message}");
        }
    }

    private static void SendTileSquareSafe(int x, int y, int w, int h)
    {
        if (!IsMultiplayer()) return;

        int maxX = (int)(s_mainMaxTilesXField?.GetValue(null) ?? 0);
        int maxY = (int)(s_mainMaxTilesYField?.GetValue(null) ?? 0);
        int cx = Math.Clamp(x, 1, Math.Max(1, maxX - 2));
        int cy = Math.Clamp(y, 1, Math.Max(1, maxY - 2));
        int cw = Math.Clamp(w, 1, Math.Max(1, maxX - cx - 1));
        int ch = Math.Clamp(h, 1, Math.Max(1, maxY - cy - 1));

        if (s_netSendTileSquareMethod != null)
        {
            InvokeWithDefaults(s_netSendTileSquareMethod, null, -1, cx, cy, cw, ch);
        }
        else if (s_netSendDataMethod != null)
        {
            InvokeWithDefaults(s_netSendDataMethod, null, 20, -1, -1, null, cx, (float)cy, (float)cw, (float)ch);
        }
    }

    private static void DrawInspectTooltip(object sb, int tx, int ty, int mx, int my, int screenW, int screenH)
    {
        if (s_readRawTileFn == null) return;
        RawTileSnapshot snap = s_readRawTileFn(tx, ty);
        EnsureTileCatalog();

        string tileDesc = "Empty";
        if (snap.HasTile)
        {
            if (s_tileById != null && s_tileById.TryGetValue(snap.TileType, out TileEntry? te))
                tileDesc = $"#{snap.TileType} {te.Name} [{te.ModName}]";
            else
                tileDesc = $"#{snap.TileType}";
        }

        string wallDesc = snap.WallType > 0 ? GetWallNameSafe(snap.WallType) : "None";
        string line1 = $"Tile ({tx}, {ty}): {tileDesc}";
        string line2 = $"Frame: ({snap.FrameX}, {snap.FrameY})  |  Actuated: {snap.IsActuated}  |  Half: {snap.IsHalfBlock}";
        string line3 = $"Wall: {wallDesc}  |  Liquid: {snap.LiquidAmount} ({GetLiquidName(snap.LiquidType)})";
        string line4 = "L-Click: Copy TileID/FrameX/FrameY/Wall into Placer";

        int pad = 7;
        int lineH = 17;
        float maxW = Math.Max(260f, MeasureTextWidth(line1, 0.72f));
        maxW = Math.Max(maxW, MeasureTextWidth(line2, 0.68f));
        maxW = Math.Max(maxW, MeasureTextWidth(line3, 0.68f));
        maxW = Math.Max(maxW, MeasureTextWidth(line4, 0.66f));
        int tipW = (int)MathF.Ceiling(maxW) + pad * 2 + 4;
        int tipH = pad * 2 + lineH * 4;

        int bx = mx + 18;
        int by = my + 18;
        if (bx + tipW > screenW - 8) bx = Math.Max(8, mx - tipW - 12);
        if (by + tipH > screenH - 8) by = Math.Max(8, my - tipH - 12);

        DrawFilledRect(sb, bx, by, tipW, tipH, ColTooltipBg);
        DrawBorder(sb, bx, by, tipW, tipH, Rgba(251, 191, 36));
        DrawText(sb, line1, bx + pad, by + pad, Rgba(251, 191, 36), 0.72f);
        DrawText(sb, line2, bx + pad, by + pad + lineH, ColText, 0.68f);
        DrawText(sb, line3, bx + pad, by + pad + lineH * 2, ColMuted, 0.68f);
        DrawText(sb, line4, bx + pad, by + pad + lineH * 3, ColSpBadge, 0.66f);
    }

    private static void CopyTileAtCursor(int tx, int ty)
    {
        if (s_readRawTileFn == null) return;
        RawTileSnapshot snap = s_readRawTileFn(tx, ty);
        if (snap.HasTile)
        {
            s_selectedTileId = snap.TileType;
            s_tileFrameX = snap.FrameX;
            s_tileFrameY = snap.FrameY;
            s_tileSelectedMode = TilePlaceMode.Raw;
        }
        if (snap.WallType > 0)
        {
            s_tileWallId = snap.WallType;
        }
        SetToast(snap.HasTile
            ? $"Copied Tile #{snap.TileType} Fr({snap.FrameX},{snap.FrameY}) Wall #{snap.WallType}"
            : $"Copied Wall #{snap.WallType} (empty tile)");
    }

    private static string GetWallNameSafe(ushort wallId)
    {
        try
        {
            object? ws = GetWallSearchObj();
            if (ws != null && s_wallIdSearchGetNameMethod != null)
            {
                string? name = s_wallIdSearchGetNameMethod.Invoke(ws, new object[] { (int)wallId }) as string;
                if (!string.IsNullOrEmpty(name)) return $"#{wallId} {name}";
            }
        }
        catch { }
        return $"#{wallId}";
    }

    private static string GetTileModeName(TilePlaceMode m) => m switch
    {
        TilePlaceMode.Object => "Object",
        TilePlaceMode.Stamp => "Stamp",
        TilePlaceMode.Raw => "Raw",
        TilePlaceMode.Inspect => "Inspect",
        _ => "Off",
    };

    // =========================================================================
    // Tile Texture Preview Helper
    // =========================================================================
    private static void DrawTilePreview(
        object sb,
        TileEntry entry,
        int x,
        int y,
        int boxSize,
        int style,
        int manualFx,
        int manualFy,
        bool wholeObject)
    {
        if (s_drawTexSrcDestFn == null || s_tileTexArrayField == null) return;
        try
        {
            Array? tileAssets = s_tileTexArrayField.GetValue(null) as Array;
            if (tileAssets == null || entry.Id < 0 || entry.Id >= tileAssets.Length) return;
            object? asset = tileAssets.GetValue(entry.Id);
            if (asset == null) return;

            bool loaded = (bool)(s_itemAssetIsLoadedProp?.GetValue(asset) ?? false);
            if (!loaded)
            {
                object? mainInst = s_mainInstanceField?.GetValue(null);
                if (mainInst != null && s_mainLoadTilesMethod != null)
                {
                    s_mainLoadTilesMethod.Invoke(mainInst, new object[] { entry.Id });
                }
                loaded = (bool)(s_itemAssetIsLoadedProp?.GetValue(asset) ?? false);
                if (!loaded) return;
            }

            object? tex = s_itemAssetValueProp?.GetValue(asset);
            if (tex == null) return;

            int texW = (int)(s_texWProp?.GetValue(tex) ?? 0);
            int texH = (int)(s_texHProp?.GetValue(tex) ?? 0);
            if (texW <= 0 || texH <= 0) return;

            int srcX, srcY, srcW, srcH;
            if (wholeObject)
            {
                int objW = entry.Width * (entry.CoordWidth + entry.CoordPad);
                int objH = 0;
                for (int r = 0; r < entry.Height; r++)
                {
                    objH += (r < entry.CoordHeights.Length ? entry.CoordHeights[r] : entry.CoordHeights[^1]) + entry.CoordPad;
                }
                if (objW <= 0) objW = 18;
                if (objH <= 0) objH = 18;

                int styleCol = entry.StyleHorizontal ? style : 0;
                int styleRow = entry.StyleHorizontal ? 0 : style;
                if (entry.StyleWrapLimit > 0)
                {
                    if (entry.StyleHorizontal)
                    {
                        styleRow = style / entry.StyleWrapLimit;
                        styleCol = style % entry.StyleWrapLimit;
                    }
                    else
                    {
                        styleCol = style / entry.StyleWrapLimit;
                        styleRow = style % entry.StyleWrapLimit;
                    }
                }
                srcX = Math.Clamp(manualFx + styleCol * objW, 0, Math.Max(0, texW - 1));
                srcY = Math.Clamp(manualFy + styleRow * objH, 0, Math.Max(0, texH - 1));
                srcW = Math.Clamp(Math.Max(1, objW - entry.CoordPad), 1, texW - srcX);
                srcH = Math.Clamp(Math.Max(1, objH - entry.CoordPad), 1, texH - srcY);
            }
            else
            {
                srcX = Math.Clamp(manualFx, 0, Math.Max(0, texW - 1));
                srcY = Math.Clamp(manualFy, 0, Math.Max(0, texH - 1));
                srcW = Math.Clamp(entry.CoordWidth, 1, texW - srcX);
                int ch0 = entry.CoordHeights.Length > 0 ? entry.CoordHeights[0] : 16;
                srcH = Math.Clamp(ch0, 1, texH - srcY);
            }

            float fit = Math.Min((float)boxSize / srcW, (float)boxSize / srcH);
            int dw = Math.Max(1, (int)MathF.Round(srcW * fit));
            int dh = Math.Max(1, (int)MathF.Round(srcH * fit));
            int dx = x + (boxSize - dw) / 2;
            int dy = y + (boxSize - dh) / 2;

            s_drawTexSrcDestFn(sb, tex, dx, dy, dw, dh, srcX, srcY, srcW, srcH, 0xFFFFFFFFu);
        }
        catch { }
    }
}
