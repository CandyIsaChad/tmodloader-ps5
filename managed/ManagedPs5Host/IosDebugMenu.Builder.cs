using System.Linq.Expressions;
using System.Reflection;

namespace ManagedProbe;

public static partial class IosDebugMenu
{
    private enum BuilderToolMode
    {
        Off = 0,
        BrushExcavate = 1,
        BrushPlaceTile = 2,
        BrushPlaceWall = 3,
        BrushClearWall = 4,
        BrushFillLiquid = 5,
        BrushDrainLiquid = 6,
        BoxExcavate = 7,
        BoxFillTile = 8,
        BoxHollowFrame = 9,
        BoxFillLiquid = 10,
        BoxFillWall = 11,
        BoxClearWall = 12,
        BoxDrainLiquid = 13,
    }

    // =========================================================================
    // Builder Reflection & Fast Tile Delegates
    // =========================================================================
    private static FieldInfo? s_mainTileField;
    private static MethodInfo? s_wgKillTileMethod;
    private static MethodInfo? s_wgPlaceTileMethod;
    private static MethodInfo? s_wgKillWallMethod;
    private static MethodInfo? s_wgPlaceWallMethod;
    private static MethodInfo? s_wgSquareTileFrameMethod;
    private static MethodInfo? s_netSendTileSquareMethod;
    private static MethodInfo? s_liquidAddWaterMethod;

    private static Action<int, int, byte, int>? s_setTileLiquidFn;
    private static Func<int, int, bool>? s_getTileHasTileFn;

    // =========================================================================
    // Builder UI State
    // =========================================================================
    private static BuilderToolMode s_builderMode = BuilderToolMode.Off;
    private static int s_brushSize = 5; // 1, 3, 5, 9, 15
    private static int s_liquidType = 0; // 0=Water, 1=Lava, 2=Honey, 3=Shimmer
    private static bool s_boxDragging;
    private static int s_boxStartX;
    private static int s_boxStartY;
    private static int s_lastBrushTx = int.MinValue;
    private static int s_lastBrushTy = int.MinValue;

    private static bool IsBuilderToolActive() => s_builderMode != BuilderToolMode.Off;
    private static bool IsBoxTool(BuilderToolMode m) => (int)m >= (int)BuilderToolMode.BoxExcavate;

    private static void ClearBuilderState()
    {
        s_builderMode = BuilderToolMode.Off;
        s_boxDragging = false;
        s_lastBrushTx = int.MinValue;
        s_lastBrushTy = int.MinValue;
    }

    private static void ResolveBuilderHandles(Assembly tml)
    {
        const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        Type? wgType = tml.GetType("Terraria.WorldGen", throwOnError: false);
        Type? liqType = tml.GetType("Terraria.Liquid", throwOnError: false);

        s_wgKillTileMethod = FindMethodByPrefix(wgType, "KillTile", BF, typeof(int), typeof(int));
        s_wgPlaceTileMethod = FindMethodByPrefix(wgType, "PlaceTile", BF, typeof(int), typeof(int), typeof(int));
        s_wgKillWallMethod = FindMethodByPrefix(wgType, "KillWall", BF, typeof(int), typeof(int));
        s_wgPlaceWallMethod = FindMethodByPrefix(wgType, "PlaceWall", BF, typeof(int), typeof(int), typeof(int));
        s_wgSquareTileFrameMethod = FindMethodByPrefix(wgType, "SquareTileFrame", BF, typeof(int), typeof(int));
        s_netSendTileSquareMethod = FindMethodByPrefix(s_netMessageType, "SendTileSquare", BF, typeof(int), typeof(int), typeof(int), typeof(int), typeof(int));
        s_liquidAddWaterMethod = FindMethodByPrefix(liqType, "AddWater", BF, typeof(int), typeof(int));

        s_mainTileField = s_mainType?.GetField("tile", BF);
        if (s_mainTileField == null) return;

        try
        {
            Type tilemapType = s_mainTileField.FieldType;
            PropertyInfo? indexer = tilemapType.GetProperty("Item", BFI, null, null, new[] { typeof(int), typeof(int) }, null);
            if (indexer == null) return;

            Type tileType = indexer.PropertyType;
            PropertyInfo? liqAmtProp = tileType.GetProperty("LiquidAmount", BFI);
            PropertyInfo? liqTypeProp = tileType.GetProperty("LiquidType", BFI);
            PropertyInfo? hasTileProp = tileType.GetProperty("HasTile", BFI);

            if (liqAmtProp != null && liqTypeProp != null)
            {
                var xP = Expression.Parameter(typeof(int), "x");
                var yP = Expression.Parameter(typeof(int), "y");
                var amtP = Expression.Parameter(typeof(byte), "amt");
                var typeP = Expression.Parameter(typeof(int), "ltype");
                var tileVar = Expression.Variable(tileType, "t");

                var block = Expression.Block(
                    new[] { tileVar },
                    Expression.Assign(tileVar, Expression.Property(Expression.Field(null, s_mainTileField), indexer, xP, yP)),
                    Expression.Assign(Expression.Property(tileVar, liqAmtProp), amtP),
                    Expression.Assign(Expression.Property(tileVar, liqTypeProp), typeP)
                );
                s_setTileLiquidFn = Expression.Lambda<Action<int, int, byte, int>>(block, xP, yP, amtP, typeP).Compile();
            }

            if (hasTileProp != null)
            {
                var xP = Expression.Parameter(typeof(int), "x");
                var yP = Expression.Parameter(typeof(int), "y");
                var expr = Expression.Property(
                    Expression.Property(Expression.Field(null, s_mainTileField), indexer, xP, yP),
                    hasTileProp);
                s_getTileHasTileFn = Expression.Lambda<Func<int, int, bool>>(expr, xP, yP).Compile();
            }
        }
        catch (Exception ex)
        {
            s_log?.Invoke($"[DebugMenu] Warning: Builder tile delegate setup failed: {ex.Message}");
        }
    }

    // =========================================================================
    // Tab 3: Build & Terraforming UI
    // =========================================================================
    private static void DrawBuildTab(object sb, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        // --- 1. Builder Toggles (work in both SP & MP) ---
        DrawSectionHeader(sb, "Builder Toggles (Works in SP & MP)", x, y, w);
        int cy = y + 21;
        int t3W = (w - 16) / 3;
        int btnH = 28;

        if (DrawToggleButton(sb, "Infinite Reach (65t)", s_infReach, x, cy, t3W, btnH, mx, my, justLeft))
        {
            s_infReach = !s_infReach;
            if (!s_infReach)
            {
                s_plTileRangeXField?.SetValue(null, 5);
                s_plTileRangeYField?.SetValue(null, 4);
            }
            SetToast(s_infReach ? "Infinite Reach ON (SP & MP)" : "Infinite Reach OFF");
        }
        if (DrawToggleButton(sb, "Fast Build & Mine", s_fastBuildMine, x + t3W + 8, cy, t3W, btnH, mx, my, justLeft))
        {
            s_fastBuildMine = !s_fastBuildMine;
            SetToast(s_fastBuildMine ? "Fast Build & Mine ON" : "Fast Build & Mine OFF");
        }
        if (DrawToggleButton(sb, "Infinite Blocks", s_infMaterials, x + (t3W + 8) * 2, cy, w - (t3W + 8) * 2, btnH, mx, my, justLeft))
        {
            s_infMaterials = !s_infMaterials;
            SetToast(s_infMaterials ? "Infinite Blocks ON" : "Infinite Blocks OFF");
        }

        // --- 2. Brush & Liquid Settings ---
        cy += btnH + 10;
        DrawSectionHeader(sb, "World Brush & Box Settings (Uses Held Block / Wall)", x, cy, w);
        cy += 21;

        int setW = (w - 16) / 3;
        if (DrawButton(sb, $"Brush Size: {s_brushSize}x{s_brushSize}", x, cy, setW, 26, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_brushSize = s_brushSize switch { 1 => 3, 3 => 5, 5 => 9, 9 => 15, _ => 1 };
        }
        string liqName = GetLiquidName(s_liquidType);
        if (DrawButton(sb, $"Liquid: {liqName}", x + setW + 8, cy, setW, 26, mx, my, justLeft, ColAccentDim, ColAccent, 0.74f))
        {
            s_liquidType = (s_liquidType + 1) % 4;
        }
        (int heldTile, _, int heldWall, string heldLabel) = GetHeldBuildMaterial();
        DrawFilledRect(sb, x + (setW + 8) * 2, cy, w - (setW + 8) * 2, 26, ColInputBg);
        DrawBorder(sb, x + (setW + 8) * 2, cy, w - (setW + 8) * 2, 26, ColBorder);
        DrawTextCentered(sb, FitText($"Held: {heldLabel}", w - (setW + 8) * 2 - 8, 0.68f), x + (setW + 8) * 2, cy, w - (setW + 8) * 2, 26, ColText, 0.68f);
        _ = heldTile;
        _ = heldWall;

        // --- 3. Interactive Brush Tools ---
        cy += 32;
        int b3W = (w - 16) / 3;
        DrawToolPickButton(sb, "Brush: Excavate", BuilderToolMode.BrushExcavate, x, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, "Brush: Place Block", BuilderToolMode.BrushPlaceTile, x + b3W + 8, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, "Brush: Place Wall", BuilderToolMode.BrushPlaceWall, x + (b3W + 8) * 2, cy, w - (b3W + 8) * 2, 26, mx, my, justLeft);

        cy += 31;
        DrawToolPickButton(sb, "Brush: Clear Wall", BuilderToolMode.BrushClearWall, x, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, $"Brush: Fill {liqName}", BuilderToolMode.BrushFillLiquid, x + b3W + 8, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, "Brush: Drain Liquid", BuilderToolMode.BrushDrainLiquid, x + (b3W + 8) * 2, cy, w - (b3W + 8) * 2, 26, mx, my, justLeft);

        // --- 4. Drag-Box Selection Tools ---
        cy += 34;
        DrawSectionHeader(sb, "2-Corner Drag Box Tools (Click & Drag Rectangle in World)", x, cy, w);
        cy += 21;

        DrawToolPickButton(sb, "Box: Excavate Area", BuilderToolMode.BoxExcavate, x, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, "Box: Fill Block", BuilderToolMode.BoxFillTile, x + b3W + 8, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, "Box: Hollow Frame", BuilderToolMode.BoxHollowFrame, x + (b3W + 8) * 2, cy, w - (b3W + 8) * 2, 26, mx, my, justLeft);

        cy += 31;
        DrawToolPickButton(sb, $"Box: Fill {liqName}", BuilderToolMode.BoxFillLiquid, x, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, "Box: Fill Wall", BuilderToolMode.BoxFillWall, x + b3W + 8, cy, b3W, 26, mx, my, justLeft);
        DrawToolPickButton(sb, "Box: Clear Wall / Drain", BuilderToolMode.BoxDrainLiquid, x + (b3W + 8) * 2, cy, w - (b3W + 8) * 2, 26, mx, my, justLeft);

        // --- 5. Instant One-Click Presets (Fishing Pond, Biome Pad, Arena Bridge, House) ---
        cy += 36;
        DrawSectionHeader(sb, "One-Click Instant Presets (Syncs in MP)", x, cy, w);
        cy += 21;

        int p2W = (w - 10) / 2;
        if (DrawButton(sb, $"Instant Fishing Pond (30x14 {liqName})", x, cy, p2W, 30, mx, my, justLeft, ColAccentDim, ColAccent, 0.74f))
        {
            BuildFishingPondPreset();
        }
        if (DrawButton(sb, "Biome Block Pad (30x10 = 300 Held Blocks)", x + p2W + 10, cy, p2W, 30, mx, my, justLeft, ColBtn, ColBtnHover, 0.72f))
        {
            BuildBiomePadPreset();
        }

        cy += 35;
        if (DrawButton(sb, "Arena Platform Bridge (120w)", x, cy, p2W, 30, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            BuildArenaBridgePreset();
        }
        if (DrawButton(sb, "NPC House Shell (12x8)", x + p2W + 10, cy, p2W, 30, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            BuildNpcHousePreset();
        }

        cy += 35;
        if (DrawButton(sb, "Clear Cavern Around Me (28x16)", x, cy, p2W, 28, mx, my, justLeft, ColDanger, ColDangerHover, 0.74f))
        {
            ClearCavernAroundPlayerPreset();
        }
        if (DrawButton(sb, "Drain All Liquid Around Me (30x20)", x + p2W + 10, cy, p2W, 28, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            DrainAroundPlayerPreset();
        }
    }

    private static void DrawToolPickButton(object sb, string label, BuilderToolMode mode, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        bool active = s_builderMode == mode;
        if (DrawToggleButton(sb, label, active, x, y, w, h, mx, my, justLeft))
        {
            if (active)
            {
                ClearBuilderState();
                SetToast("Builder tool OFF");
            }
            else
            {
                ClearTilePlacerState();
                s_builderMode = mode;
                s_boxDragging = false;
                s_visible = false;
                UnfocusAllTextInputs();
                SetToast($"{label} active (Esc to stop, F10 for menu)");
            }
        }
    }

    // =========================================================================
    // Live World-Space Builder Overlay (Brush & 2-Corner Box Drag)
    // =========================================================================
    private static void DrawBuilderWorldOverlay(
        object sb,
        int screenW,
        int screenH,
        int mx,
        int my,
        bool leftDown,
        bool justLeft,
        bool justRight)
    {
        // Compact floating HUD bar at top-center
        int hudW = 540;
        int hudH = 30;
        int hx = Math.Max(8, (screenW - hudW) / 2);
        int hy = 14;
        bool overHud = mx >= hx && mx <= hx + hudW && my >= hy && my <= hy + hudH;

        DrawFilledRect(sb, hx, hy, hudW, hudH, ColTitleBg);
        DrawBorder(sb, hx, hy, hudW, hudH, ColAccent);

        string toolLabel = GetBuilderModeLabel(s_builderMode);
        DrawText(sb, FitText($"[BUILD] {toolLabel}", hudW - 140, 0.74f), hx + 10, hy + 6, ColText, 0.74f);

        if (DrawButton(sb, "Menu", hx + hudW - 122, hy + 4, 56, 22, mx, my, justLeft, ColBtn, ColBtnHover, 0.70f))
        {
            s_visible = true;
            s_tab = DebugTab.Build;
            s_boxDragging = false;
            return;
        }
        if (DrawButton(sb, "Stop", hx + hudW - 62, hy + 4, 56, 22, mx, my, justLeft, ColDanger, ColDangerHover, 0.70f))
        {
            ClearBuilderState();
            return;
        }

        if (overHud) return;

        (float wx, float wy) = GetCursorWorldCoords();
        int tx = (int)MathF.Floor(wx / 16f);
        int ty = (int)MathF.Floor(wy / 16f);

        if (IsBoxTool(s_builderMode))
        {
            if (justRight && s_boxDragging)
            {
                s_boxDragging = false;
                return;
            }
            if (justLeft)
            {
                s_boxDragging = true;
                s_boxStartX = tx;
                s_boxStartY = ty;
            }

            int x1 = s_boxDragging ? Math.Min(s_boxStartX, tx) : tx;
            int y1 = s_boxDragging ? Math.Min(s_boxStartY, ty) : ty;
            int x2 = s_boxDragging ? Math.Max(s_boxStartX, tx) : tx;
            int y2 = s_boxDragging ? Math.Max(s_boxStartY, ty) : ty;

            // Clamp preview & action to 80x50 max tiles per box to stay instant & MP-safe
            if (x2 - x1 >= 80) x2 = x1 + 79;
            if (y2 - y1 >= 50) y2 = y1 + 49;

            DrawWorldTileRectPreview(sb, x1, y1, x2, y2, screenW, screenH, s_boxDragging ? Rgba(59, 130, 246, 85) : Rgba(16, 185, 129, 70), ColAccent);

            int bw = x2 - x1 + 1;
            int bh = y2 - y1 + 1;
            DrawText(sb, $"{bw}x{bh} ({bw * bh}t)", mx + 16, my - 18, ColText, 0.76f);

            if (s_boxDragging && !leftDown)
            {
                s_boxDragging = false;
                ApplyBoxTool(s_builderMode, x1, y1, x2, y2);
            }
        }
        else
        {
            int half = s_brushSize / 2;
            int x1 = tx - half;
            int y1 = ty - half;
            int x2 = x1 + s_brushSize - 1;
            int y2 = y1 + s_brushSize - 1;

            uint fillCol = s_builderMode == BuilderToolMode.BrushExcavate || s_builderMode == BuilderToolMode.BrushClearWall
                ? Rgba(220, 72, 72, 75)
                : Rgba(59, 130, 246, 80);
            DrawWorldTileRectPreview(sb, x1, y1, x2, y2, screenW, screenH, fillCol, ColAccent);

            if (leftDown)
            {
                if (justLeft || tx != s_lastBrushTx || ty != s_lastBrushTy)
                {
                    s_lastBrushTx = tx;
                    s_lastBrushTy = ty;
                    ApplyBrushTool(s_builderMode, x1, y1, x2, y2);
                }
            }
            else
            {
                s_lastBrushTx = int.MinValue;
                s_lastBrushTy = int.MinValue;
            }
        }
    }

    private static void DrawWorldTileRectPreview(object sb, int x1, int y1, int x2, int y2, int screenW, int screenH, uint fill, uint border)
    {
        (int sx1, int sy1) = WorldToUiScreen(x1 * 16f, y1 * 16f, screenW, screenH);
        (int sx2, int sy2) = WorldToUiScreen((x2 + 1) * 16f, (y2 + 1) * 16f, screenW, screenH);
        int rw = Math.Max(2, sx2 - sx1);
        int rh = Math.Max(2, sy2 - sy1);
        DrawFilledRect(sb, sx1, sy1, rw, rh, fill);
        DrawBorder(sb, sx1, sy1, rw, rh, border);
    }

    private static string GetBuilderModeLabel(BuilderToolMode m)
    {
        string liq = GetLiquidName(s_liquidType);
        return m switch
        {
            BuilderToolMode.BrushExcavate => $"Brush Excavate ({s_brushSize}x{s_brushSize})",
            BuilderToolMode.BrushPlaceTile => $"Brush Place Block ({s_brushSize}x{s_brushSize})",
            BuilderToolMode.BrushPlaceWall => $"Brush Place Wall ({s_brushSize}x{s_brushSize})",
            BuilderToolMode.BrushClearWall => $"Brush Clear Wall ({s_brushSize}x{s_brushSize})",
            BuilderToolMode.BrushFillLiquid => $"Brush Fill {liq} ({s_brushSize}x{s_brushSize})",
            BuilderToolMode.BrushDrainLiquid => $"Brush Drain Liquid ({s_brushSize}x{s_brushSize})",
            BuilderToolMode.BoxExcavate => "Box Excavate (Drag 2 corners)",
            BuilderToolMode.BoxFillTile => "Box Fill Held Block (Drag)",
            BuilderToolMode.BoxHollowFrame => "Box Hollow Frame (Drag)",
            BuilderToolMode.BoxFillLiquid => $"Box Fill {liq} Basin (Drag)",
            BuilderToolMode.BoxFillWall => "Box Fill Held Wall (Drag)",
            BuilderToolMode.BoxClearWall => "Box Clear Walls (Drag)",
            BuilderToolMode.BoxDrainLiquid => "Box Drain & Clear Walls (Drag)",
            _ => "Off",
        };
    }

    private static string GetLiquidName(int type) => type switch
    {
        1 => "Lava",
        2 => "Honey",
        3 => "Shimmer",
        _ => "Water",
    };

    // =========================================================================
    // Tile/Wall/Liquid Primitives (SP + MP Sync via NetMessage 17 & 48)
    // =========================================================================
    private static bool InSafeWorldBounds(int x, int y)
    {
        int maxX = (int)(s_mainMaxTilesXField?.GetValue(null) ?? 0);
        int maxY = (int)(s_mainMaxTilesYField?.GetValue(null) ?? 0);
        return x >= 5 && y >= 5 && x < maxX - 5 && y < maxY - 5;
    }

    private static void KillTileSafe(int x, int y)
    {
        if (!InSafeWorldBounds(x, y)) return;
        if (s_getTileHasTileFn != null && !s_getTileHasTileFn(x, y)) return;

        InvokeWithDefaults(s_wgKillTileMethod, null, x, y, false, false, true);
        if (IsMultiplayer() && s_netSendDataMethod != null)
        {
            InvokeWithDefaults(s_netSendDataMethod, null, 17, -1, -1, null, 4, (float)x, (float)y, 0f, 0);
        }
    }

    private static void PlaceTileSafe(int x, int y, int tileType, int style = 0)
    {
        if (!InSafeWorldBounds(x, y) || tileType < 0) return;
        if (s_getTileHasTileFn != null && s_getTileHasTileFn(x, y))
        {
            KillTileSafe(x, y);
        }

        InvokeWithDefaults(s_wgPlaceTileMethod, null, x, y, tileType, true, true, -1, style);
        if (IsMultiplayer() && s_netSendDataMethod != null)
        {
            InvokeWithDefaults(s_netSendDataMethod, null, 17, -1, -1, null, 1, (float)x, (float)y, (float)tileType, style);
        }
    }

    private static void KillWallSafe(int x, int y)
    {
        if (!InSafeWorldBounds(x, y)) return;
        InvokeWithDefaults(s_wgKillWallMethod, null, x, y, false);
        if (IsMultiplayer() && s_netSendDataMethod != null)
        {
            InvokeWithDefaults(s_netSendDataMethod, null, 17, -1, -1, null, 2, (float)x, (float)y, 0f, 0);
        }
    }

    private static void PlaceWallSafe(int x, int y, int wallType)
    {
        if (!InSafeWorldBounds(x, y) || wallType <= 0) return;
        InvokeWithDefaults(s_wgPlaceWallMethod, null, x, y, wallType, true);
        if (IsMultiplayer() && s_netSendDataMethod != null)
        {
            InvokeWithDefaults(s_netSendDataMethod, null, 17, -1, -1, null, 3, (float)x, (float)y, (float)wallType, 0);
        }
    }

    private static void SetLiquidSafe(int x, int y, byte amount, int liquidType)
    {
        if (!InSafeWorldBounds(x, y) || s_setTileLiquidFn == null) return;
        s_setTileLiquidFn(x, y, amount, liquidType);
        if (IsMultiplayer() && s_netSendDataMethod != null)
        {
            InvokeWithDefaults(s_netSendDataMethod, null, 48, -1, -1, null, x, (float)y);
        }
        else
        {
            InvokeWithDefaults(s_liquidAddWaterMethod, null, x, y);
        }
    }

    private static void ReframeRegion(int x1, int y1, int x2, int y2)
    {
        for (int x = x1 - 1; x <= x2 + 1; x++)
        {
            for (int y = y1 - 1; y <= y2 + 1; y++)
            {
                if (!InSafeWorldBounds(x, y)) continue;
                InvokeWithDefaults(s_wgSquareTileFrameMethod, null, x, y, true);
            }
        }

        // Send chunked TileSquare (MessageID 20) in MP so floating blocks/platforms/walls/liquids sync 100% cleanly
        if (IsMultiplayer() && s_netSendTileSquareMethod != null)
        {
            int maxX = (int)(s_mainMaxTilesXField?.GetValue(null) ?? 0);
            int maxY = (int)(s_mainMaxTilesYField?.GetValue(null) ?? 0);
            int cx1 = Math.Clamp(x1, 5, Math.Max(5, maxX - 6));
            int cy1 = Math.Clamp(y1, 5, Math.Max(5, maxY - 6));
            int cx2 = Math.Clamp(x2, 5, Math.Max(5, maxX - 6));
            int cy2 = Math.Clamp(y2, 5, Math.Max(5, maxY - 6));
            const int chunk = 16;
            for (int bx = cx1; bx <= cx2; bx += chunk)
            {
                int cw = Math.Min(chunk, cx2 - bx + 1);
                for (int by = cy1; by <= cy2; by += chunk)
                {
                    int ch = Math.Min(chunk, cy2 - by + 1);
                    InvokeWithDefaults(s_netSendTileSquareMethod, null, -1, bx, by, cw, ch);
                }
            }
        }
    }

    private static (int tileType, int style, int wallType, string label) GetHeldBuildMaterial()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        object? held = player != null ? s_plHeldItemProp?.GetValue(player) : null;
        if (held != null)
        {
            int itemType = (int)(s_itemTypeField?.GetValue(held) ?? 0);
            int cTile = (int)(s_itemCreateTileField?.GetValue(held) ?? -1);
            int style = (int)(s_itemPlaceStyleField?.GetValue(held) ?? 0);
            int cWall = (int)(s_itemCreateWallField?.GetValue(held) ?? -1);
            string name = itemType > 0
                ? ((s_langGetItemNameMethod?.Invoke(null, new object[] { itemType }) as string) ?? $"#{itemType}")
                : "Stone/Wood";
            if (cTile >= 0 || cWall > 0)
            {
                return (cTile, style, cWall, name);
            }
        }
        return (1, 0, 4, "Stone / Wood Wall");
    }

    private static void ApplyBrushTool(BuilderToolMode mode, int x1, int y1, int x2, int y2)
    {
        (int heldTile, int heldStyle, int heldWall, _) = GetHeldBuildMaterial();
        int tileToPlace = heldTile >= 0 ? heldTile : 1; // Stone fallback
        int wallToPlace = heldWall > 0 ? heldWall : 4;  // Wood Wall fallback
        bool clearBlocksForLiquid = IsShiftDown();

        for (int x = x1; x <= x2; x++)
        {
            for (int y = y1; y <= y2; y++)
            {
                switch (mode)
                {
                    case BuilderToolMode.BrushExcavate:
                        KillTileSafe(x, y);
                        break;
                    case BuilderToolMode.BrushPlaceTile:
                        PlaceTileSafe(x, y, tileToPlace, heldStyle);
                        break;
                    case BuilderToolMode.BrushPlaceWall:
                        PlaceWallSafe(x, y, wallToPlace);
                        break;
                    case BuilderToolMode.BrushClearWall:
                        KillWallSafe(x, y);
                        break;
                    case BuilderToolMode.BrushFillLiquid:
                        if (clearBlocksForLiquid) KillTileSafe(x, y);
                        SetLiquidSafe(x, y, 255, s_liquidType);
                        break;
                    case BuilderToolMode.BrushDrainLiquid:
                        SetLiquidSafe(x, y, 0, 0);
                        break;
                }
            }
        }

        ReframeRegion(x1, y1, x2, y2);
    }

    private static void ApplyBoxTool(BuilderToolMode mode, int x1, int y1, int x2, int y2)
    {
        (int heldTile, int heldStyle, int heldWall, _) = GetHeldBuildMaterial();
        int tileToPlace = heldTile >= 0 ? heldTile : 1;
        int wallToPlace = heldWall > 0 ? heldWall : 4;

        for (int x = x1; x <= x2; x++)
        {
            for (int y = y1; y <= y2; y++)
            {
                bool onEdge = x == x1 || x == x2 || y == y1 || y == y2;
                switch (mode)
                {
                    case BuilderToolMode.BoxExcavate:
                        KillTileSafe(x, y);
                        SetLiquidSafe(x, y, 0, 0);
                        break;
                    case BuilderToolMode.BoxFillTile:
                        PlaceTileSafe(x, y, tileToPlace, heldStyle);
                        break;
                    case BuilderToolMode.BoxHollowFrame:
                        if (onEdge) PlaceTileSafe(x, y, tileToPlace, heldStyle);
                        else KillTileSafe(x, y);
                        break;
                    case BuilderToolMode.BoxFillLiquid:
                        KillTileSafe(x, y);
                        SetLiquidSafe(x, y, 255, s_liquidType);
                        break;
                    case BuilderToolMode.BoxFillWall:
                        PlaceWallSafe(x, y, wallToPlace);
                        break;
                    case BuilderToolMode.BoxClearWall:
                        KillWallSafe(x, y);
                        break;
                    case BuilderToolMode.BoxDrainLiquid:
                        KillWallSafe(x, y);
                        SetLiquidSafe(x, y, 0, 0);
                        break;
                }
            }
        }

        ReframeRegion(x1, y1, x2, y2);
        PlayGrabSound();
    }

    // =========================================================================
    // One-Click Terraforming & Fishing Presets
    // =========================================================================
    private static (int footX, int footY) GetPlayerFootTile()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plPositionField == null || s_vec2XField == null || s_vec2YField == null)
        {
            return GetPlayerTileCoords();
        }
        object? pos = s_plPositionField.GetValue(player);
        if (pos == null) return GetPlayerTileCoords();
        float px = Convert.ToSingle(s_vec2XField.GetValue(pos));
        float py = Convert.ToSingle(s_vec2YField.GetValue(pos));
        int pw = (int)(s_plWidthField?.GetValue(player) ?? 20);
        int ph = (int)(s_plHeightField?.GetValue(player) ?? 42);
        return ((int)((px + pw * 0.5f) / 16f), (int)((py + ph) / 16f));
    }

    /// <summary>
    /// Builds a 30x13 liquid fishing basin (390 tiles > 300 max fishing power cap!) right beneath the player's feet,
    /// lined with the held solid block (or Stone), topped with a fishing platform walkway, and cleared 6 tiles above.
    /// </summary>
    private static void BuildFishingPondPreset()
    {
        (int fx, int fy) = GetPlayerFootTile();
        (int heldTile, int heldStyle, _, string label) = GetHeldBuildMaterial();
        int shellTile = (heldTile >= 0 && heldTile != 19) ? heldTile : 1; // avoid using Platforms as the basin shell
        int shellStyle = (heldTile >= 0 && heldTile != 19) ? heldStyle : 0;
        const int platTile = 19; // TileID.Platforms = 19
        int platStyle = heldTile == 19 ? heldStyle : 0;

        int innerW = 30;
        int innerH = 13; // 30 * 13 = 390 water tiles -> zero fishing penalty!
        int left = fx - innerW / 2;
        int right = left + innerW - 1;
        int topWater = fy + 1;
        int botWater = topWater + innerH - 1;

        // 1. Clear headroom above walkway (6 tiles high) so you can cast freely
        for (int x = left - 1; x <= right + 1; x++)
        {
            for (int y = fy - 6; y < fy; y++)
            {
                KillTileSafe(x, y);
            }
        }

        // 2. Build 1-tile basin shell FIRST (left wall, right wall, bottom floor) so platforms anchor cleanly
        for (int y = topWater; y <= botWater + 1; y++)
        {
            PlaceTileSafe(left - 1, y, shellTile, shellStyle);
            PlaceTileSafe(right + 1, y, shellTile, shellStyle);
        }
        for (int x = left - 1; x <= right + 1; x++)
        {
            PlaceTileSafe(x, botWater + 1, shellTile, shellStyle);
        }

        // 3. Place horizontal fishing platform walkway at player's feet
        for (int x = left - 1; x <= right + 1; x++)
        {
            PlaceTileSafe(x, fy, platTile, platStyle);
        }

        // 4. Excavate interior & fill completely with chosen liquid (Water/Lava/Honey/Shimmer)
        for (int x = left; x <= right; x++)
        {
            for (int y = topWater; y <= botWater; y++)
            {
                KillTileSafe(x, y);
                SetLiquidSafe(x, y, 255, s_liquidType);
            }
        }

        ReframeRegion(left - 1, fy - 6, right + 1, botWater + 1);
        PlayGrabSound();
        SetToast($"Built 30x13 {GetLiquidName(s_liquidType)} Fishing Pond (390t, {label})!");
    }

    /// <summary>
    /// Places a solid 30x10 (300-tile) artificial biome pad of your held block beneath the player.
    /// </summary>
    private static void BuildBiomePadPreset()
    {
        (int fx, int fy) = GetPlayerFootTile();
        (int heldTile, int heldStyle, _, string label) = GetHeldBuildMaterial();
        int blockTile = heldTile >= 0 ? heldTile : 147; // Snow Block default if not holding a block!
        int blockStyle = heldTile >= 0 ? heldStyle : 0;

        int x1 = fx - 15;
        int x2 = x1 + 29;
        int y1 = fy + 2;
        int y2 = y1 + 9;

        for (int x = x1; x <= x2; x++)
        {
            for (int y = y1; y <= y2; y++)
            {
                PlaceTileSafe(x, y, blockTile, blockStyle);
            }
        }

        ReframeRegion(x1, y1, x2, y2);
        PlayGrabSound();
        SetToast($"Placed 30x10 (300t) biome pad of {label}!");
    }

    private static void BuildArenaBridgePreset()
    {
        (int fx, int fy) = GetPlayerFootTile();
        (int heldTile, int heldStyle, _, _) = GetHeldBuildMaterial();
        const int platTile = 19;
        int platStyle = heldTile == 19 ? heldStyle : 0;

        int x1 = fx - 60;
        int x2 = fx + 59;
        for (int x = x1; x <= x2; x++)
        {
            KillTileSafe(x, fy - 1);
            KillTileSafe(x, fy - 2);
            KillTileSafe(x, fy - 3);
            PlaceTileSafe(x, fy, platTile, platStyle);
        }

        ReframeRegion(x1, fy - 3, x2, fy);
        PlayGrabSound();
        SetToast("Built 120-tile Arena Platform Bridge!");
    }

    private static void BuildNpcHousePreset()
    {
        (int fx, int fy) = GetPlayerFootTile();
        (int heldTile, int heldStyle, int heldWall, _) = GetHeldBuildMaterial();
        int blockTile = (heldTile >= 0 && heldTile != 19) ? heldTile : 30; // Wood default
        int blockStyle = (heldTile >= 0 && heldTile != 19) ? heldStyle : 0;
        int wallType = heldWall > 0 ? heldWall : 4; // Wood Wall default

        int x1 = fx - 6;
        int x2 = x1 + 11; // 12 wide
        int y2 = fy;
        int y1 = fy - 7;  // 8 tall

        for (int x = x1; x <= x2; x++)
        {
            for (int y = y1; y <= y2; y++)
            {
                bool onEdge = x == x1 || x == x2 || y == y1 || y == y2;
                if (onEdge)
                {
                    if (y == y2 && x >= fx - 1 && x <= fx + 1)
                    {
                        PlaceTileSafe(x, y, 19, 0); // Platform entrance in floor
                    }
                    else
                    {
                        PlaceTileSafe(x, y, blockTile, blockStyle);
                    }
                }
                else
                {
                    KillTileSafe(x, y);
                    PlaceWallSafe(x, y, wallType);
                }
            }
        }

        ReframeRegion(x1, y1, x2, y2);
        PlayGrabSound();
        SetToast("Built 12x8 NPC House Shell!");
    }

    private static void ClearCavernAroundPlayerPreset()
    {
        (int fx, int fy) = GetPlayerFootTile();
        int x1 = fx - 14;
        int x2 = fx + 13;
        int y1 = fy - 15;
        int y2 = fy - 1; // Keep floor under player's feet intact

        for (int x = x1; x <= x2; x++)
        {
            for (int y = y1; y <= y2; y++)
            {
                KillTileSafe(x, y);
                SetLiquidSafe(x, y, 0, 0);
            }
        }

        ReframeRegion(x1, y1, x2, y2);
        PlayGrabSound();
        SetToast("Cleared 28x15 cavern around player!");
    }

    private static void DrainAroundPlayerPreset()
    {
        (int fx, int fy) = GetPlayerFootTile();
        int x1 = fx - 15;
        int x2 = fx + 14;
        int y1 = fy - 10;
        int y2 = fy + 9;

        for (int x = x1; x <= x2; x++)
        {
            for (int y = y1; y <= y2; y++)
            {
                SetLiquidSafe(x, y, 0, 0);
            }
        }

        PlayGrabSound();
        SetToast("Drained 30x20 liquid area!");
    }
}
