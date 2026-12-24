using System.Globalization;
using System.Reflection;

namespace ManagedProbe;

public static partial class IosDebugMenu
{
    private enum EditorPaneView
    {
        Inventory = 0,
        Equip = 1,
        Banks = 2,
    }

    // =========================================================================
    // Item Editor Reflection Handles
    // =========================================================================
    private static FieldInfo? s_itemKnockBackField;
    private static FieldInfo? s_itemUseTimeField;
    private static FieldInfo? s_itemUseAnimField;
    private static FieldInfo? s_itemShootField;
    private static FieldInfo? s_itemShootSpeedField;
    private static FieldInfo? s_itemScaleField;
    private static FieldInfo? s_itemManaField;
    private static FieldInfo? s_itemValueField;
    private static FieldInfo? s_itemBuffTypeField;
    private static FieldInfo? s_itemBuffTimeField;
    private static FieldInfo? s_itemAutoReuseField;
    private static FieldInfo? s_itemChannelField;
    private static FieldInfo? s_itemNoMeleeField;
    private static FieldInfo? s_itemNoUseGraphicField;
    private static FieldInfo? s_itemFavoritedField;

    // =========================================================================
    // Item Editor UI State (Terrasavr-style Visual Grid + Stat Inspector)
    // =========================================================================
    private static EditorPaneView s_editorView = EditorPaneView.Inventory;
    private static EditorContainer s_editorBank = EditorContainer.Bank1;
    private static EditorContainer s_editorContainer = EditorContainer.Inventory;
    private static int s_editorSlot = -1; // -1 with Inventory = follow currently held slot
    private static int s_editorScroll;
    private static long s_clearSavedConfirmUntilMs;

    // Shared text input state (also reused by IosDebugMenu.Tiles.cs)
    private static string? s_editorFocusedKey;
    private static string s_editorInputBuf = string.Empty;
    private static bool s_editorSelectAll;
    private static Action<string>? s_editorCommitCallback;

    // Hovered slot tooltip state (drawn last on top of both panes)
    private static object? s_edHoverItem;
    private static EditorContainer s_edHoverContainer;
    private static int s_edHoverSlot;
    private static int s_edHoverX;
    private static int s_edHoverY;

    private static void ResolveItemEditorHandles(Type? itemType)
    {
        if (itemType == null) return;
        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        s_itemKnockBackField = itemType.GetField("knockBack", BFI);
        s_itemUseTimeField = itemType.GetField("useTime", BFI);
        s_itemUseAnimField = itemType.GetField("useAnimation", BFI);
        s_itemShootField = itemType.GetField("shoot", BFI);
        s_itemShootSpeedField = itemType.GetField("shootSpeed", BFI);
        s_itemScaleField = itemType.GetField("scale", BFI);
        s_itemManaField = itemType.GetField("mana", BFI);
        s_itemValueField = itemType.GetField("value", BFI);
        s_itemBuffTypeField = itemType.GetField("buffType", BFI);
        s_itemBuffTimeField = itemType.GetField("buffTime", BFI);
        s_itemAutoReuseField = itemType.GetField("autoReuse", BFI);
        s_itemChannelField = itemType.GetField("channel", BFI);
        s_itemNoMeleeField = itemType.GetField("noMelee", BFI);
        s_itemNoUseGraphicField = itemType.GetField("noUseGraphic", BFI);
        s_itemFavoritedField = itemType.GetField("favorited", BFI);
    }

    // Hooks called by unified text input in IosDebugMenu.cs
    private static bool IsEditorFieldFocused() => s_editorFocusedKey != null;
    private static string GetEditorFieldText() => s_editorInputBuf;
    private static bool GetEditorFieldSelectAll() => s_editorSelectAll;

    private static void SetEditorFieldText(string value, bool selectAll)
    {
        s_editorInputBuf = value;
        s_editorSelectAll = selectAll;
    }

    private static void CancelEditorFieldFocus()
    {
        s_editorFocusedKey = null;
        s_editorInputBuf = string.Empty;
        s_editorSelectAll = false;
        s_editorCommitCallback = null;
    }

    private static void CommitFocusedEditorField()
    {
        Action<string>? cb = s_editorCommitCallback;
        string buf = s_editorInputBuf;
        CancelEditorFieldFocus();
        cb?.Invoke(buf);
    }

    private static (object? item, EditorContainer container, int slot) GetEditorTargetItem()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return (null, s_editorContainer, 0);

        EditorContainer c = s_editorContainer;
        int slot = s_editorSlot;
        if (c == EditorContainer.Inventory && slot < 0)
        {
            slot = (int)(s_plSelectedItemField?.GetValue(player) ?? 0);
        }
        if (c == EditorContainer.Trash) slot = 0;

        return (GetContainerItem(player, c, slot), c, slot);
    }

    // =========================================================================
    // Main Terrasavr-Style Split Editor Entry Point
    // =========================================================================
    private static void DrawItemEditorTab(
        object sb,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool leftDown,
        bool justLeft,
        int scrollDelta)
    {
        s_edHoverItem = null;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null)
        {
            DrawTextCentered(sb, "Enter a world to edit items.", x, y, w, h, ColMuted, 0.82f);
            return;
        }

        int gap = 8;
        int leftW = Math.Clamp((int)(w * 0.45f), 268, 424);
        int rightX = x + leftW + gap;
        int rightW = Math.Max(260, w - leftW - gap);

        DrawEditorLeftSlotPane(sb, player, x, y, leftW, h, mx, my, justLeft);
        DrawEditorRightInspector(sb, player, rightX, y, rightW, h, mx, my, leftDown, justLeft, scrollDelta);

        // Draw floating hover tooltip last so it appears above both panes
        if (s_edHoverItem != null)
        {
            int screenW = (int)(s_mainScreenWField?.GetValue(null) ?? 1280);
            int screenH = (int)(s_mainScreenHField?.GetValue(null) ?? 800);
            DrawEditorSlotTooltip(sb, s_edHoverItem, s_edHoverContainer, s_edHoverSlot, s_edHoverX, s_edHoverY, screenW, screenH);
        }
    }

    // =========================================================================
    // Left Pane: Visual Terrasavr Inventory / Equipment / Banks Grid
    // =========================================================================
    private static void DrawEditorLeftSlotPane(
        object sb,
        object player,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft)
    {
        DrawFilledRect(sb, x, y, w, h, ColInputBg);
        DrawBorder(sb, x, y, w, h, ColBorder);

        // Top container view switcher: [Inv] [Equip] [Banks] [Held]
        int topY = y + 6;
        int padX = 7;
        int innerW = w - padX * 2;
        int heldW = 48;
        int vGap = 4;
        int vW = (innerW - heldW - vGap * 3) / 3;

        DrawEditorPaneTab(sb, "Inv", EditorPaneView.Inventory, x + padX, topY, vW, 22, mx, my, justLeft);
        DrawEditorPaneTab(sb, "Equip", EditorPaneView.Equip, x + padX + (vW + vGap), topY, vW, 22, mx, my, justLeft);
        DrawEditorPaneTab(sb, "Banks", EditorPaneView.Banks, x + padX + (vW + vGap) * 2, topY, vW, 22, mx, my, justLeft);

        bool followingHeld = s_editorContainer == EditorContainer.Inventory && s_editorSlot < 0;
        if (DrawButton(sb, "Held", x + w - padX - heldW, topY, heldW, 22, mx, my, justLeft,
            followingHeld ? ColAccentDim : ColBtn, ColAccent, 0.66f))
        {
            s_editorView = EditorPaneView.Inventory;
            s_editorContainer = EditorContainer.Inventory;
            s_editorSlot = -1;
            CancelEditorFieldFocus();
        }

        // Persistence footer anchored at bottom of left pane
        int footH = 30;
        int footY = y + h - footH;
        int bodyY = topY + 28;
        int bodyH = footY - bodyY - 4;

        switch (s_editorView)
        {
            case EditorPaneView.Inventory:
                DrawEditorInventoryGrid(sb, player, x + padX, bodyY, innerW, bodyH, mx, my, justLeft);
                break;
            case EditorPaneView.Equip:
                DrawEditorEquipGrid(sb, player, x + padX, bodyY, innerW, bodyH, mx, my, justLeft);
                break;
            case EditorPaneView.Banks:
                DrawEditorBanksGrid(sb, player, x + padX, bodyY, innerW, bodyH, mx, my, justLeft);
                break;
        }

        // Persistence Footer
        DrawFilledRect(sb, x + 1, footY, w - 2, footH - 1, ColTitleBg);
        DrawFilledRect(sb, x + 1, footY, w - 2, 1, ColBorder);

        int saveBtnW = 86;
        if (DrawToggleButton(sb, s_persistEnabled ? "Persist: ON" : "Persist: OFF", s_persistEnabled,
            x + 6, footY + 4, saveBtnW, 22, mx, my, justLeft))
        {
            s_persistEnabled = !s_persistEnabled;
            SetToast(s_persistEnabled ? "Auto-persist ON (saves edits per character)" : "Auto-persist OFF");
        }

        int savedCount = GetSavedOverrideCount();
        DrawText(sb, $"Saved: {savedCount}", x + 98, footY + 7, savedCount > 0 ? ColSpBadge : ColMuted, 0.68f);

        bool confirming = Environment.TickCount64 < s_clearSavedConfirmUntilMs;
        int clrW = confirming ? 78 : 66;
        if (DrawButton(sb, confirming ? "Sure?" : "Clear All", x + w - clrW - 6, footY + 4, clrW, 22, mx, my, justLeft,
            confirming ? ColDangerHover : ColBtn, ColDangerHover, 0.66f) && savedCount > 0)
        {
            if (confirming || IsShiftDown())
            {
                ClearAllSavedOverrides();
                s_clearSavedConfirmUntilMs = 0;
                SetToast("Cleared all persisted item edits");
            }
            else
            {
                s_clearSavedConfirmUntilMs = Environment.TickCount64 + 3000;
                SetToast("Click again within 3s (or Shift+Click) to wipe all saved edits");
            }
        }
    }

    private static void DrawEditorPaneTab(object sb, string label, EditorPaneView view, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        bool active = s_editorView == view;
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        uint bg = active ? ColAccent : (hover ? ColBtnHover : ColBtn);
        DrawFilledRect(sb, x, y, w, h, bg);
        DrawBorder(sb, x, y, w, h, active ? ColAccent : ColBorder);
        DrawTextCentered(sb, label, x, y, w, h, ColText, 0.70f);
        if (hover && justLeft)
        {
            s_editorView = view;
        }
    }

    private static void DrawEditorInventoryGrid(object sb, object player, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        const int cellGap = 2;
        int cell = Math.Clamp((w - cellGap * 9) / 10, 22, 38);
        int gridW = cell * 10 + cellGap * 9;
        int startX = x + Math.Max(0, (w - gridW) / 2);
        int heldIdx = (int)(s_plSelectedItemField?.GetValue(player) ?? 0);

        DrawText(sb, "Hotbar (1-10) & Main Inventory (11-50)", startX, y, ColMuted, 0.64f);
        int gy = y + 16;

        for (int row = 0; row < 5; row++)
        {
            for (int col = 0; col < 10; col++)
            {
                int slot = row * 10 + col;
                int sx = startX + col * (cell + cellGap);
                int sy = gy + row * (cell + cellGap);
                bool isHotbar = row == 0;
                uint tint = isHotbar ? Rgba(34, 44, 62, 235) : ColTileBg;
                DrawEditorSlotCell(sb, player, EditorContainer.Inventory, slot, sx, sy, cell, tint, mx, my, justLeft,
                    badgeBottomLeft: isHotbar && slot == heldIdx ? "H" : null);
            }
        }

        // Coins (50..53), Ammo (54..57), Trash
        int subY = gy + 5 * (cell + cellGap) + 12;
        if (subY + cell + 14 > y + h)
        {
            subY = gy + 5 * (cell + cellGap) + 6;
        }

        int coinX = startX;
        DrawText(sb, "Coins", coinX, subY - 12, Rgba(251, 191, 36), 0.60f);
        for (int i = 0; i < 4; i++)
        {
            DrawEditorSlotCell(sb, player, EditorContainer.Inventory, 50 + i,
                coinX + i * (cell + cellGap), subY, cell, Rgba(46, 38, 22, 235), mx, my, justLeft);
        }

        int ammoX = coinX + 4 * (cell + cellGap) + 8;
        if (ammoX + 4 * (cell + cellGap) <= startX + gridW + 2)
        {
            DrawText(sb, "Ammo", ammoX, subY - 12, Rgba(125, 190, 255), 0.60f);
            for (int i = 0; i < 4; i++)
            {
                DrawEditorSlotCell(sb, player, EditorContainer.Inventory, 54 + i,
                    ammoX + i * (cell + cellGap), subY, cell, Rgba(26, 38, 52, 235), mx, my, justLeft);
            }
        }

        int trashX = startX + gridW - cell;
        DrawText(sb, "Trash", trashX - 2, subY - 12, Rgba(248, 113, 113), 0.60f);
        DrawEditorSlotCell(sb, player, EditorContainer.Trash, 0, trashX, subY, cell, Rgba(52, 24, 28, 235), mx, my, justLeft);

        // Quick legend
        int legY = subY + cell + 8;
        if (legY + 14 < y + h)
        {
            DrawFilledRect(sb, startX, legY + 3, 6, 6, ColSpBadge);
            DrawText(sb, "Persisted edit   H = Held slot   Click any slot to edit", startX + 10, legY, ColMuted, 0.58f);
        }
    }

    private static void DrawEditorEquipGrid(object sb, object player, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        const int cellGap = 3;
        int cell = Math.Clamp((h - 46) / 10 - cellGap, 20, 32);
        int leftGroupX = x + 36;
        int miscLabelX = leftGroupX + 3 * (cell + cellGap) + 20;
        bool showLabels = w >= 285;
        if (!showLabels)
        {
            leftGroupX = x + 4;
            miscLabelX = leftGroupX + 3 * (cell + cellGap) + 12;
        }

        // Column Headers
        DrawText(sb, "Equip", leftGroupX, y, ColMuted, 0.58f);
        DrawText(sb, "Vanity", leftGroupX + (cell + cellGap), y, ColMuted, 0.58f);
        DrawText(sb, "Dye", leftGroupX + (cell + cellGap) * 2 + 2, y, ColMuted, 0.58f);

        DrawText(sb, "Misc", miscLabelX, y, ColMuted, 0.58f);
        DrawText(sb, "Dye", miscLabelX + (cell + cellGap) + 2, y, ColMuted, 0.58f);

        int gy = y + 15;
        ReadOnlySpan<string> armorNames = new[] { "Head", "Body", "Legs" };
        for (int i = 0; i < 3; i++)
        {
            int sy = gy + i * (cell + cellGap);
            if (showLabels) DrawText(sb, armorNames[i], x, sy + (cell - 12) / 2, ColMuted, 0.60f);
            DrawEditorSlotCell(sb, player, EditorContainer.Armor, i, leftGroupX, sy, cell, Rgba(34, 46, 62, 235), mx, my, justLeft);
            DrawEditorSlotCell(sb, player, EditorContainer.Armor, 10 + i, leftGroupX + (cell + cellGap), sy, cell, Rgba(40, 36, 56, 235), mx, my, justLeft);
            DrawEditorSlotCell(sb, player, EditorContainer.Dye, i, leftGroupX + (cell + cellGap) * 2, sy, cell, Rgba(44, 40, 48, 235), mx, my, justLeft);
        }

        int accStartY = gy + 3 * (cell + cellGap) + 6;
        DrawFilledRect(sb, x, accStartY - 4, leftGroupX + 3 * (cell + cellGap) - x, 1, ColBorder);

        for (int i = 0; i < 7; i++)
        {
            int slot = 3 + i;
            int sy = accStartY + i * (cell + cellGap);
            if (showLabels) DrawText(sb, $"Acc{i + 1}", x, sy + (cell - 12) / 2, ColMuted, 0.60f);
            DrawEditorSlotCell(sb, player, EditorContainer.Armor, slot, leftGroupX, sy, cell, Rgba(28, 42, 54, 235), mx, my, justLeft);
            DrawEditorSlotCell(sb, player, EditorContainer.Armor, 10 + slot, leftGroupX + (cell + cellGap), sy, cell, Rgba(38, 34, 52, 235), mx, my, justLeft);
            DrawEditorSlotCell(sb, player, EditorContainer.Dye, slot, leftGroupX + (cell + cellGap) * 2, sy, cell, Rgba(42, 38, 46, 235), mx, my, justLeft);
        }

        // Misc Equips (Pet, Light, Cart, Mount, Hook)
        ReadOnlySpan<string> miscNames = new[] { "Pet", "Light", "Cart", "Mount", "Hook" };
        for (int i = 0; i < 5; i++)
        {
            int sy = gy + i * (cell + cellGap);
            DrawEditorSlotCell(sb, player, EditorContainer.MiscEquips, i, miscLabelX, sy, cell, Rgba(30, 44, 44, 235), mx, my, justLeft);
            DrawEditorSlotCell(sb, player, EditorContainer.MiscDyes, i, miscLabelX + (cell + cellGap), sy, cell, Rgba(42, 38, 46, 235), mx, my, justLeft);
            int labelX = miscLabelX + (cell + cellGap) * 2 + 4;
            if (labelX + 26 <= x + w)
            {
                DrawText(sb, miscNames[i], labelX, sy + (cell - 12) / 2, ColMuted, 0.58f);
            }
        }
    }

    private static void DrawEditorBanksGrid(object sb, object player, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        int bGap = 4;
        int bw = (w - bGap * 3) / 4;
        ReadOnlySpan<(string name, EditorContainer c)> banks = new[]
        {
            ("Piggy", EditorContainer.Bank1),
            ("Safe", EditorContainer.Bank2),
            ("Forge", EditorContainer.Bank3),
            ("Void", EditorContainer.Bank4),
        };
        for (int i = 0; i < banks.Length; i++)
        {
            bool active = s_editorBank == banks[i].c;
            uint bg = active ? ColAccentDim : ColBtn;
            if (DrawButton(sb, banks[i].name, x + i * (bw + bGap), y, bw, 22, mx, my, justLeft, bg, ColAccent, 0.68f))
            {
                s_editorBank = banks[i].c;
            }
        }

        const int cellGap = 2;
        int cell = Math.Clamp((w - cellGap * 9) / 10, 22, 38);
        int gridW = cell * 10 + cellGap * 9;
        int startX = x + Math.Max(0, (w - gridW) / 2);
        int gy = y + 32;

        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 10; col++)
            {
                int slot = row * 10 + col;
                int sx = startX + col * (cell + cellGap);
                int sy = gy + row * (cell + cellGap);
                DrawEditorSlotCell(sb, player, s_editorBank, slot, sx, sy, cell, ColTileBg, mx, my, justLeft);
            }
        }

        int legY = gy + 4 * (cell + cellGap) + 10;
        if (legY + 14 < y + h)
        {
            DrawText(sb, "Edit Piggy, Safe, Forge, or Void items without holding them.", startX, legY, ColMuted, 0.60f);
        }
    }

    private static void DrawEditorSlotCell(
        object sb,
        object player,
        EditorContainer container,
        int slot,
        int sx,
        int sy,
        int size,
        uint bgNormal,
        int mx,
        int my,
        bool justLeft,
        string? badgeBottomLeft = null)
    {
        object? item = GetContainerItem(player, container, slot);
        int itemType = item != null ? (int)(s_itemTypeField?.GetValue(item) ?? 0) : 0;
        int stack = item != null ? (int)(s_itemStackField?.GetValue(item) ?? 0) : 0;
        bool hasItem = item != null && itemType > 0;
        bool hasPersist = hasItem && GetOverrideForItem(item) != null;

        int effSelSlot = (s_editorContainer == EditorContainer.Inventory && s_editorSlot < 0)
            ? (int)(s_plSelectedItemField?.GetValue(player) ?? 0)
            : s_editorSlot;
        bool selected = s_editorContainer == container && (container == EditorContainer.Trash || effSelSlot == slot);
        bool hover = mx >= sx && mx <= sx + size && my >= sy && my <= sy + size;

        uint bg = selected ? Rgba(45, 72, 120, 245) : (hover ? ColTileHover : bgNormal);
        uint border = selected ? ColAccent : (hasPersist ? ColSpBadge : (hover ? Rgba(125, 175, 255) : ColBorder));
        DrawFilledRect(sb, sx, sy, size, size, bg);
        DrawBorder(sb, sx, sy, size, size, border);

        if (hasItem)
        {
            int pad = Math.Max(2, size / 8);
            DrawItemIcon(sb, itemType, sx + pad, sy + pad, size - pad * 2);

            if (hasPersist)
            {
                DrawFilledRect(sb, sx + 2, sy + 2, 5, 5, ColSpBadge);
            }

            if (stack > 1 && size >= 24)
            {
                string st = stack >= 10000 ? $"{stack / 1000}k" : stack.ToString();
                DrawTextRight(sb, st, sx + size - 1, sy + size - 11, ColText, 0.50f);
            }
        }

        if (!string.IsNullOrEmpty(badgeBottomLeft) && size >= 24)
        {
            DrawText(sb, badgeBottomLeft, sx + 2, sy + size - 11, Rgba(251, 191, 36), 0.50f);
        }

        if (hover)
        {
            if (hasItem)
            {
                s_edHoverItem = item;
                s_edHoverContainer = container;
                s_edHoverSlot = slot;
                s_edHoverX = mx;
                s_edHoverY = my;
            }
            if (justLeft)
            {
                s_editorContainer = container;
                s_editorSlot = container == EditorContainer.Trash ? 0 : slot;
                CancelEditorFieldFocus();
            }
        }
    }

    private static void DrawEditorSlotTooltip(
        object sb,
        object item,
        EditorContainer container,
        int slot,
        int mx,
        int my,
        int screenW,
        int screenH)
    {
        int type = (int)(s_itemTypeField?.GetValue(item) ?? 0);
        if (type <= 0) return;

        string name = (s_langGetItemNameMethod?.Invoke(null, new object[] { type }) as string) ?? $"Item #{type}";
        string mod = GetModDisplayName(s_getModItemMethod, ref s_modPropOnItem, type);
        int rare = (int)(s_itemRareField?.GetValue(item) ?? 0);
        int stk = (int)(s_itemStackField?.GetValue(item) ?? 1);
        int def = (int)(s_itemDefenseField?.GetValue(item) ?? 0);
        int dmg = (int)(s_itemDamageField?.GetValue(item) ?? 0);
        ItemOverrideRecord? ov = GetOverrideForItem(item);

        string l1 = $"{name}  (#{type})";
        string l2 = $"{GetContainerLabel(container, slot)}  |  [{mod}]  |  x{stk}";
        string l3 = dmg > 0 || def > 0 ? $"Dmg: {dmg}   Def: {def}" : "Click to inspect & edit";
        string? l4 = ov != null ? $"Persisted: {ov.Summary()}" : null;

        int pad = 7;
        int lineH = 16;
        float maxW = 200f;
        maxW = Math.Max(maxW, MeasureTextWidth(l1, 0.74f));
        maxW = Math.Max(maxW, MeasureTextWidth(l2, 0.64f));
        maxW = Math.Max(maxW, MeasureTextWidth(l3, 0.64f));
        if (l4 != null) maxW = Math.Max(maxW, MeasureTextWidth(FitText(l4, 340, 0.62f), 0.62f));

        int tipW = (int)MathF.Ceiling(maxW) + pad * 2 + 4;
        int tipH = pad * 2 + (l4 != null ? 4 : 3) * lineH;

        int tx = mx + 16;
        int ty = my + 16;
        if (tx + tipW > screenW - 8) tx = Math.Max(8, mx - tipW - 10);
        if (ty + tipH > screenH - 8) ty = Math.Max(8, my - tipH - 10);

        DrawFilledRect(sb, tx, ty, tipW, tipH, ColTooltipBg);
        DrawBorder(sb, tx, ty, tipW, tipH, ov != null ? ColSpBadge : ColAccent);
        DrawText(sb, l1, tx + pad, ty + pad, GetRarityColor(rare), 0.74f);
        DrawText(sb, l2, tx + pad, ty + pad + lineH, ColMuted, 0.64f);
        DrawText(sb, l3, tx + pad, ty + pad + lineH * 2, ColText, 0.64f);
        if (l4 != null)
        {
            DrawText(sb, FitText(l4, tipW - pad * 2, 0.62f), tx + pad, ty + pad + lineH * 3, ColSpBadge, 0.62f);
        }
    }

    // =========================================================================
    // Right Pane: Categorized Stat Inspector & Persistence Controls
    // =========================================================================
    private static void DrawEditorRightInspector(
        object sb,
        object player,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool leftDown,
        bool justLeft,
        int scrollDelta)
    {
        (object? item, EditorContainer container, int slot) = GetEditorTargetItem();
        int itemType = item != null ? (int)(s_itemTypeField?.GetValue(item) ?? 0) : 0;
        bool hasItem = item != null && itemType > 0;
        ItemOverrideRecord? ov = hasItem ? GetOverrideForItem(item) : null;
        string containerLabel = GetContainerLabel(container, slot);

        // --- Header Card ---
        int cardH = 74;
        DrawFilledRect(sb, x, y, w, cardH, ColHeaderBg);
        DrawBorder(sb, x, y, w, cardH, ov != null ? ColSpBadge : ColBorder);

        DrawFilledRect(sb, x + 7, y + 7, 44, 44, ColTileBg);
        DrawBorder(sb, x + 7, y + 7, 44, 44, ov != null ? ColSpBadge : (hasItem ? ColAccent : ColBorder));
        if (hasItem)
        {
            DrawItemIcon(sb, itemType, x + 11, y + 11, 36);
            string itemName = (s_langGetItemNameMethod?.Invoke(null, new object[] { itemType }) as string) ?? $"Item #{itemType}";
            string modName = GetModDisplayName(s_getModItemMethod, ref s_modPropOnItem, itemType);
            int pfx = Convert.ToInt32(s_itemPrefixField?.GetValue(item!) ?? 0);
            int rare = (int)(s_itemRareField?.GetValue(item!) ?? 0);

            int badgeW = ov != null ? 72 : 58;
            int titleMaxW = Math.Max(80, w - 62 - badgeW - 14);
            DrawText(sb, FitText($"{itemName} (#{itemType})", titleMaxW, 0.78f), x + 57, y + 6, GetRarityColor(rare), 0.78f);
            DrawText(sb, FitText($"{containerLabel}  |  [{modName}]  |  Pfx:{pfx}", titleMaxW + 4, 0.65f), x + 57, y + 25, ColMuted, 0.65f);

            int bx = x + w - badgeW - 7;
            DrawFilledRect(sb, bx, y + 7, badgeW, 18, ov != null ? ColActiveGreen : ColBtn);
            DrawBorder(sb, bx, y + 7, badgeW, 18, ov != null ? ColSpBadge : ColBorder);
            DrawTextCentered(sb, ov != null ? "Persisted" : "Default", bx, y + 7, badgeW, 18, ColText, 0.60f);
        }
        else
        {
            DrawText(sb, $"{containerLabel} — Empty", x + 57, y + 10, ColText, 0.76f);
            DrawText(sb, "Pick a filled slot on the left or spawn an item below.", x + 57, y + 28, ColMuted, 0.64f);
        }

        // Action Buttons Row inside Header Card
        int actY = y + 48;
        int actGap = 3;
        int actCount = ov != null ? 6 : 5;
        int actW = (w - 14 - actGap * (actCount - 1)) / actCount;
        int ax = x + 7;

        if (DrawButton(sb, "OP", ax, actY, actW, 20, mx, my, justLeft, ColAccentDim, ColAccent, 0.66f) && hasItem)
            ApplyOpItemPreset(item!, container, slot);
        ax += actW + actGap;
        if (DrawButton(sb, "Dup", ax, actY, actW, 20, mx, my, justLeft, ColBtn, ColBtnHover, 0.66f) && hasItem)
            DuplicateEditorItem(item!);
        ax += actW + actGap;
        if (DrawButton(sb, "Max", ax, actY, actW, 20, mx, my, justLeft, ColBtn, ColBtnHover, 0.66f) && hasItem)
        {
            int maxStk = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(item!) ?? 1));
            s_itemStackField?.SetValue(item!, maxStk);
            SyncContainerSlotIfMp(container, slot, item!);
            SetToast($"Stack -> {maxStk}");
        }
        ax += actW + actGap;
        if (ov != null)
        {
            if (DrawButton(sb, "Forget", ax, actY, actW, 20, mx, my, justLeft, Rgba(120, 82, 24, 235), Rgba(175, 118, 30, 245), 0.64f))
            {
                RemoveOverrideForItem(item, container, slot);
                SetToast($"Removed persistence for {containerLabel}");
                ov = null;
            }
            ax += actW + actGap;
        }
        if (DrawButton(sb, "Reset", ax, actY, actW, 20, mx, my, justLeft, ColBtn, ColBtnHover, 0.66f) && hasItem)
        {
            int curStack = (int)(s_itemStackField?.GetValue(item!) ?? 1);
            RemoveOverrideForItem(item, container, slot);
            InvokeWithDefaults(s_itemSetDefaultsMethod, item!, itemType);
            int maxStk = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(item!) ?? 1));
            s_itemStackField?.SetValue(item!, Math.Clamp(curStack, 1, maxStk));
            SyncContainerSlotIfMp(container, slot, item!);
            SetToast("Reset item to defaults & cleared saved edits");
        }
        ax += actW + actGap;
        if (DrawButton(sb, "Clear", ax, actY, x + w - 7 - ax, 20, mx, my, justLeft, ColDanger, ColDangerHover, 0.66f) && hasItem)
        {
            RemoveOverrideForItem(item, container, slot);
            InvokeWithDefaults(s_itemTurnToAirMethod, item!);
            SyncContainerSlotIfMp(container, slot, item!);
            SetToast($"Cleared {containerLabel}");
            return;
        }

        // --- Scrollable Stat Inspector Body ---
        int bodyY = y + cardH + 6;
        int bodyH = h - cardH - 6;
        DrawFilledRect(sb, x, bodyY, w, bodyH, ColInputBg);
        DrawBorder(sb, x, bodyY, w, bodyH, ColBorder);

        if (!hasItem)
        {
            DrawTextCentered(sb, "Empty slot — click any item in Inv / Equip / Banks", x, bodyY, w, bodyH - 42, ColMuted, 0.74f);
            int spawnBtnW = Math.Min(250, w - 24);
            if (DrawButton(sb, "Spawn Item #1 Into This Slot", x + (w - spawnBtnW) / 2, bodyY + bodyH / 2 + 2, spawnBtnW, 28, mx, my, justLeft, ColAccentDim, ColAccent, 0.72f))
            {
                if (item == null && s_itemType != null)
                {
                    item = Activator.CreateInstance(s_itemType);
                    if (item != null) SetContainerItem(player, container, slot, item);
                }
                if (item != null)
                {
                    InvokeWithDefaults(s_itemSetDefaultsMethod, item, 1);
                    SyncContainerSlotIfMp(container, slot, item);
                    SetToast($"Spawned Iron Pickaxe in {containerLabel}");
                }
            }
            return;
        }

        bool twoCol = w >= 430;
        bool shift = IsShiftDown();
        int scrollW = 10;
        int innerW = w - scrollW - 10;

        // Build clean virtual list of inspector rows
        var rows = BuildInspectorRows(twoCol);
        const int rowH = 26;
        int visibleRows = Math.Max(1, (bodyH - 6) / rowH);
        int maxScroll = Math.Max(0, rows.Count - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= bodyY && my <= bodyY + bodyH)
        {
            s_editorScroll += scrollDelta > 0 ? -2 : 2;
        }
        s_editorScroll = Math.Clamp(s_editorScroll, 0, maxScroll);

        int col1X = x + 6;
        int colW = twoCol ? (innerW - 8) / 2 : innerW;
        int col2X = col1X + colW + 8;

        for (int vis = 0; vis < visibleRows; vis++)
        {
            int rIdx = s_editorScroll + vis;
            if (rIdx >= rows.Count) break;
            int ry = bodyY + 4 + vis * rowH;

            switch (rows[rIdx])
            {
                case "hdr_id": DrawSectionHeader(sb, "IDENTITY & STACK", col1X, ry + 3, innerW); break;
                case "hdr_combat": DrawSectionHeader(sb, "COMBAT & SPEED", col1X, ry + 3, innerW); break;
                case "hdr_def": DrawSectionHeader(sb, "DEFENSE & TOOLS", col1X, ry + 3, innerW); break;
                case "hdr_place": DrawSectionHeader(sb, "BUFFS & PLACEMENT", col1X, ry + 3, innerW); break;
                case "hdr_prefix": DrawSectionHeader(sb, "PREFIX", col1X, ry + 3, innerW); break;
                case "hdr_flags": DrawSectionHeader(sb, "FLAGS", col1X, ry + 3, innerW); break;

                case "id_pair":
                    DrawMorphIdRow(sb, item!, container, slot, itemType, shift, col1X, ry, colW, mx, my, justLeft);
                    DrawRawTypeRow(sb, item!, container, slot, itemType, shift, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "id_morph": DrawMorphIdRow(sb, item!, container, slot, itemType, shift, col1X, ry, colW, mx, my, justLeft); break;
                case "id_raw": DrawRawTypeRow(sb, item!, container, slot, itemType, shift, col1X, ry, colW, mx, my, justLeft); break;

                case "stack_pair":
                    DrawIntFieldRow(sb, "stack", "Stack", s_itemStackField, item!, container, slot, shift ? 100 : 1, 1, 999999, false, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "maxStack", "Max Stack", s_itemMaxStackField, item!, container, slot, shift ? 100 : 10, 1, 999999, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "stack": DrawIntFieldRow(sb, "stack", "Stack", s_itemStackField, item!, container, slot, shift ? 100 : 1, 1, 999999, false, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "maxStack": DrawIntFieldRow(sb, "maxStack", "Max Stack", s_itemMaxStackField, item!, container, slot, shift ? 100 : 10, 1, 999999, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "val_pair":
                    DrawIntFieldRow(sb, "rare", "Rarity", s_itemRareField, item!, container, slot, 1, -13, 20, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "value", "Value (cp)", s_itemValueField, item!, container, slot, shift ? 100000 : 10000, 0, int.MaxValue / 2, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "rare": DrawIntFieldRow(sb, "rare", "Rarity", s_itemRareField, item!, container, slot, 1, -13, 20, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "value": DrawIntFieldRow(sb, "value", "Value (Copper)", s_itemValueField, item!, container, slot, shift ? 100000 : 10000, 0, int.MaxValue / 2, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "dmg_pair":
                    DrawIntFieldRow(sb, "damage", "Damage", s_itemDamageField, item!, container, slot, shift ? 100 : 10, -1, 999999, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "crit", "Crit %", s_itemCritField, item!, container, slot, shift ? 25 : 5, 0, 1000, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "damage": DrawIntFieldRow(sb, "damage", "Damage", s_itemDamageField, item!, container, slot, shift ? 100 : 10, -1, 999999, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "crit": DrawIntFieldRow(sb, "crit", "Crit Bonus %", s_itemCritField, item!, container, slot, shift ? 25 : 5, 0, 1000, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "use_pair":
                    DrawIntFieldRow(sb, "useTime", "Use Time", s_itemUseTimeField, item!, container, slot, shift ? 5 : 1, 1, 600, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "useAnimation", "Use Anim", s_itemUseAnimField, item!, container, slot, shift ? 5 : 1, 1, 600, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "useTime": DrawIntFieldRow(sb, "useTime", "Use Time", s_itemUseTimeField, item!, container, slot, shift ? 5 : 1, 1, 600, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "useAnim": DrawIntFieldRow(sb, "useAnimation", "Use Animation", s_itemUseAnimField, item!, container, slot, shift ? 5 : 1, 1, 600, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "scale_pair":
                    DrawFloatFieldRow(sb, "scale", "Scale", s_itemScaleField, item!, container, slot, shift ? 1f : 0.25f, 0.1f, 25f, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawFloatFieldRow(sb, "knockBack", "Knockback", s_itemKnockBackField, item!, container, slot, shift ? 5f : 1f, 0f, 100f, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "scale": DrawFloatFieldRow(sb, "scale", "Scale", s_itemScaleField, item!, container, slot, shift ? 1f : 0.25f, 0.1f, 25f, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "knockBack": DrawFloatFieldRow(sb, "knockBack", "Knockback", s_itemKnockBackField, item!, container, slot, shift ? 5f : 1f, 0f, 100f, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "shoot_pair":
                    DrawIntFieldRow(sb, "shoot", "Shoot Proj", s_itemShootField, item!, container, slot, shift ? 50 : 1, 0, 99999, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawFloatFieldRow(sb, "shootSpeed", "Shoot Speed", s_itemShootSpeedField, item!, container, slot, shift ? 10f : 1f, 0f, 100f, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "shoot": DrawIntFieldRow(sb, "shoot", "Shoot Proj ID", s_itemShootField, item!, container, slot, shift ? 50 : 1, 0, 99999, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "shootSpeed": DrawFloatFieldRow(sb, "shootSpeed", "Shoot Speed", s_itemShootSpeedField, item!, container, slot, shift ? 10f : 1f, 0f, 100f, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "def_pair":
                    DrawIntFieldRow(sb, "defense", "Defense", s_itemDefenseField, item!, container, slot, shift ? 25 : 5, 0, 9999, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "mana", "Mana Cost", s_itemManaField, item!, container, slot, shift ? 10 : 1, 0, 9999, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "defense": DrawIntFieldRow(sb, "defense", "Defense", s_itemDefenseField, item!, container, slot, shift ? 25 : 5, 0, 9999, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "mana": DrawIntFieldRow(sb, "mana", "Mana Cost", s_itemManaField, item!, container, slot, shift ? 10 : 1, 0, 9999, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "tool_pair":
                    DrawIntFieldRow(sb, "pick", "Pick %", s_itemPickField, item!, container, slot, shift ? 100 : 25, 0, 5000, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "axe", "Axe (x5%)", s_itemAxeField, item!, container, slot, shift ? 20 : 5, 0, 1000, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "pick": DrawIntFieldRow(sb, "pick", "Pick Power %", s_itemPickField, item!, container, slot, shift ? 100 : 25, 0, 5000, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "axe": DrawIntFieldRow(sb, "axe", "Axe (x5%)", s_itemAxeField, item!, container, slot, shift ? 20 : 5, 0, 1000, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "hammer_pair":
                    DrawIntFieldRow(sb, "hammer", "Hammer %", s_itemHammerField, item!, container, slot, shift ? 50 : 10, 0, 5000, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "healLife", "Heal Life", s_itemHealLifeField, item!, container, slot, shift ? 100 : 25, 0, 99999, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "hammer": DrawIntFieldRow(sb, "hammer", "Hammer Power", s_itemHammerField, item!, container, slot, shift ? 50 : 10, 0, 5000, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "healLife": DrawIntFieldRow(sb, "healLife", "Heal Life", s_itemHealLifeField, item!, container, slot, shift ? 100 : 25, 0, 99999, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "healMana": DrawIntFieldRow(sb, "healMana", "Heal Mana", s_itemHealManaField, item!, container, slot, shift ? 100 : 25, 0, 99999, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "buff_pair":
                    DrawIntFieldRow(sb, "buffType", "Buff ID", s_itemBuffTypeField, item!, container, slot, shift ? 10 : 1, 0, 99999, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawBuffSecRow(sb, item!, container, slot, shift, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "buffType": DrawIntFieldRow(sb, "buffType", "Buff ID", s_itemBuffTypeField, item!, container, slot, shift ? 10 : 1, 0, 99999, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "buffSec": DrawBuffSecRow(sb, item!, container, slot, shift, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "tile_pair":
                    DrawIntFieldRow(sb, "createTile", "Create Tile", s_itemCreateTileField, item!, container, slot, shift ? 20 : 1, -1, 99999, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "createWall", "Create Wall", s_itemCreateWallField, item!, container, slot, shift ? 20 : 1, -1, 99999, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "createTile": DrawIntFieldRow(sb, "createTile", "Create Tile ID", s_itemCreateTileField, item!, container, slot, shift ? 20 : 1, -1, 99999, true, ov, col1X, ry, colW, mx, my, justLeft); break;
                case "createWall": DrawIntFieldRow(sb, "createWall", "Create Wall ID", s_itemCreateWallField, item!, container, slot, shift ? 20 : 1, -1, 99999, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "style_mana_pair":
                    DrawIntFieldRow(sb, "placeStyle", "Place Style", s_itemPlaceStyleField, item!, container, slot, 1, 0, 999, true, ov, col1X, ry, colW, mx, my, justLeft);
                    DrawIntFieldRow(sb, "healMana", "Heal Mana", s_itemHealManaField, item!, container, slot, shift ? 100 : 25, 0, 99999, true, ov, col2X, ry, colW, mx, my, justLeft);
                    break;
                case "placeStyle": DrawIntFieldRow(sb, "placeStyle", "Place Style", s_itemPlaceStyleField, item!, container, slot, 1, 0, 999, true, ov, col1X, ry, colW, mx, my, justLeft); break;

                case "prefix_num":
                {
                    int curPfx = Convert.ToInt32(s_itemPrefixField?.GetValue(item!) ?? 0);
                    DrawIntEditorRow(sb, "prefix", "Prefix ID", curPfx, 0, 1, 0, 255, HasOverrideField(ov, "prefix"), col1X, ry, innerW, mx, my, justLeft, v =>
                    {
                        ApplyExactPrefix(item!, container, slot, v);
                    });
                    break;
                }
                case "prefix_bar1":
                    DrawPrefixQuickBar(sb, item!, container, slot, col1X, ry, innerW, mx, my, justLeft, firstHalf: true);
                    break;
                case "prefix_bar2":
                    DrawPrefixQuickBar(sb, item!, container, slot, col1X, ry, innerW, mx, my, justLeft, firstHalf: false);
                    break;

                case "flags1":
                    DrawBoolFlagRow(sb, col1X, ry, innerW, mx, my, justLeft, item!, container, slot, ov,
                        ("AutoReuse", "autoReuse", s_itemAutoReuseField, true),
                        ("Consumable", "consumable", s_itemConsumableField, true),
                        ("Accessory", "accessory", s_itemAccessoryField, true),
                        ("Material", "material", s_itemMaterialField, true));
                    break;
                case "flags2":
                    DrawBoolFlagRow(sb, col1X, ry, innerW, mx, my, justLeft, item!, container, slot, ov,
                        ("Channel", "channel", s_itemChannelField, true),
                        ("NoMelee", "noMelee", s_itemNoMeleeField, true),
                        ("NoUseGfx", "noUseGraphic", s_itemNoUseGraphicField, true),
                        ("Favorited", "favorited", s_itemFavoritedField, false));
                    break;
            }
        }

        s_editorScroll = DrawInteractiveScrollbar(
            sb, x + w - scrollW - 2, bodyY + 2, scrollW, bodyH - 4,
            s_editorScroll, visibleRows, rows.Count, mx, my, leftDown, justLeft);
    }

    private static List<string> BuildInspectorRows(bool twoCol)
    {
        if (twoCol)
        {
            return new List<string>
            {
                "hdr_id", "id_pair", "stack_pair", "val_pair",
                "hdr_combat", "dmg_pair", "use_pair", "scale_pair", "shoot_pair",
                "hdr_def", "def_pair", "tool_pair", "hammer_pair",
                "hdr_place", "buff_pair", "tile_pair", "style_mana_pair",
                "hdr_prefix", "prefix_num", "prefix_bar1", "prefix_bar2",
                "hdr_flags", "flags1", "flags2",
            };
        }

        return new List<string>
        {
            "hdr_id", "id_morph", "id_raw", "stack", "maxStack", "rare", "value",
            "hdr_combat", "damage", "crit", "useTime", "useAnim", "scale", "knockBack", "shoot", "shootSpeed",
            "hdr_def", "defense", "mana", "pick", "axe", "hammer", "healLife", "healMana",
            "hdr_place", "buffType", "buffSec", "createTile", "createWall", "placeStyle",
            "hdr_prefix", "prefix_num", "prefix_bar1", "prefix_bar2",
            "hdr_flags", "flags1", "flags2",
        };
    }

    private static void DrawMorphIdRow(object sb, object item, EditorContainer container, int slot, int itemType, bool shift, int x, int y, int w, int mx, int my, bool justLeft)
    {
        DrawIntEditorRow(sb, "id_morph", "Morph ID", itemType, 1, shift ? 100 : 1, 1, 999999, false, x, y, w, mx, my, justLeft, v =>
        {
            RemoveOverrideForItem(item, container, slot);
            InvokeWithDefaults(s_itemSetDefaultsMethod, item, v);
            SyncContainerSlotIfMp(container, slot, item);
            SetToast($"Morphed into item #{v}");
        });
    }

    private static void DrawRawTypeRow(object sb, object item, EditorContainer container, int slot, int itemType, bool shift, int x, int y, int w, int mx, int my, bool justLeft)
    {
        DrawIntEditorRow(sb, "raw_type", "Raw Type", itemType, 1, shift ? 100 : 1, 0, 999999, false, x, y, w, mx, my, justLeft, v =>
        {
            s_itemTypeField?.SetValue(item, v);
            SyncContainerSlotIfMp(container, slot, item);
            SetToast($"Raw type -> {v}");
        });
    }

    private static void DrawBuffSecRow(object sb, object item, EditorContainer container, int slot, bool shift, ItemOverrideRecord? ov, int x, int y, int w, int mx, int my, bool justLeft)
    {
        int curTicks = (int)(s_itemBuffTimeField?.GetValue(item) ?? 0);
        DrawIntEditorRow(sb, "buffTime", "Buff (sec)", curTicks / 60, 0, shift ? 300 : 60, 0, 360000, HasOverrideField(ov, "buffTime"), x, y, w, mx, my, justLeft, sec =>
        {
            int ticks = sec * 60;
            s_itemBuffTimeField?.SetValue(item, ticks);
            RecordIntOverride(item, container, slot, "buffTime", ticks);
            SetToast($"Buff duration -> {sec}s");
        });
    }

    private static void DrawPrefixQuickBar(object sb, object item, EditorContainer container, int slot, int x, int y, int w, int mx, int my, bool justLeft, bool firstHalf)
    {
        ReadOnlySpan<(string name, int id)> prefixes = firstHalf
            ? new[] { ("None", 0), ("Legend", 81), ("Mythic", 83), ("Unreal", 82), ("Godly", 59) }
            : new[] { ("Ward", 65), ("Menace", 69), ("Lucky", 68), ("Quick", 71), ("Rand", -2) };

        int gap = 4;
        int pw = (w - (prefixes.Length - 1) * gap) / prefixes.Length;
        int curPfx = Convert.ToInt32(s_itemPrefixField?.GetValue(item) ?? 0);

        for (int i = 0; i < prefixes.Length; i++)
        {
            bool active = prefixes[i].id >= 0 && curPfx == prefixes[i].id;
            if (DrawButton(sb, prefixes[i].name, x + i * (pw + gap), y + 2, pw, 21, mx, my, justLeft, active ? ColAccent : ColBtn, ColBtnHover, 0.66f))
            {
                ApplyExactPrefix(item, container, slot, prefixes[i].id);
            }
        }
    }

    private static void ApplyExactPrefix(object item, EditorContainer container, int slot, int prefixId)
    {
        if (prefixId == 0)
        {
            if (s_itemPrefixField != null)
            {
                s_itemPrefixField.SetValue(item, s_itemPrefixField.FieldType == typeof(byte) ? (object)(byte)0 : 0);
            }
            RecordIntOverride(item, container, slot, "prefix", 0);
            SyncContainerSlotIfMp(container, slot, item);
            SetToast("Prefix cleared");
            return;
        }

        object? ok = InvokeWithDefaults(s_itemPrefixMethod, item, prefixId);
        if (ok is bool b && b)
        {
            int actual = Convert.ToInt32(s_itemPrefixField?.GetValue(item) ?? prefixId);
            RecordIntOverride(item, container, slot, "prefix", actual);
            SyncContainerSlotIfMp(container, slot, item);
            SetToast($"Applied prefix #{actual}");
        }
        else if (prefixId > 0 && s_itemPrefixField != null)
        {
            object val = s_itemPrefixField.FieldType == typeof(byte) ? (byte)Math.Clamp(prefixId, 0, 255) : prefixId;
            s_itemPrefixField.SetValue(item, val);
            RecordIntOverride(item, container, slot, "prefix", prefixId);
            SyncContainerSlotIfMp(container, slot, item);
            SetToast($"Forced prefix #{prefixId} (persisted)");
        }
        else
        {
            SetToast("Item rejected random prefix");
        }
    }

    private static void DrawBoolFlagRow(
        object sb,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft,
        object item,
        EditorContainer container,
        int slot,
        ItemOverrideRecord? ov,
        params (string label, string key, FieldInfo? field, bool persist)[] flags)
    {
        int bw = (w - (flags.Length - 1) * 4) / flags.Length;
        for (int i = 0; i < flags.Length; i++)
        {
            FieldInfo? f = flags[i].field;
            bool cur = f != null && (bool)(f.GetValue(item) ?? false);
            bool modified = flags[i].persist && HasOverrideField(ov, flags[i].key);
            int bx = x + i * (bw + 4);
            string lbl = modified ? $"*{flags[i].label}" : flags[i].label;
            if (DrawToggleButton(sb, lbl, cur, bx, y + 1, bw, 22, mx, my, justLeft) && f != null)
            {
                bool next = !cur;
                f.SetValue(item, next);
                if (flags[i].persist) RecordBoolOverride(item, container, slot, flags[i].key, next);
                SyncContainerSlotIfMp(container, slot, item);
                SetToast($"{flags[i].label} -> {(next ? "ON" : "OFF")}");
            }
        }
    }

    private static void DrawIntFieldRow(
        object sb,
        string key,
        string label,
        FieldInfo? field,
        object item,
        EditorContainer container,
        int slot,
        int step,
        int min,
        int max,
        bool persist,
        ItemOverrideRecord? ov,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft)
    {
        int cur = field != null ? Convert.ToInt32(field.GetValue(item) ?? 0) : 0;
        bool modified = persist && HasOverrideField(ov, key);
        DrawIntEditorRow(sb, key, label, cur, min, step, min, max, modified, x, y, w, mx, my, justLeft, v =>
        {
            if (field == null) return;
            object boxed = field.FieldType == typeof(byte) ? (byte)Math.Clamp(v, 0, 255)
                : field.FieldType == typeof(short) ? (short)Math.Clamp(v, short.MinValue, short.MaxValue)
                : field.FieldType == typeof(ushort) ? (ushort)Math.Clamp(v, 0, ushort.MaxValue)
                : v;
            field.SetValue(item, boxed);
            bool saved = persist && s_persistEnabled && RecordIntOverride(item, container, slot, key, v);
            SyncContainerSlotIfMp(container, slot, item);
            string tag = (persist && s_persistEnabled)
                ? (saved ? " [Saved]" : $" [SAVE ERR: {GetLastPersistErrorShort()}]")
                : "";
            SetToast($"{label} -> {v}{tag}");
        });
    }

    private static void DrawIntEditorRow(
        object sb,
        string key,
        string label,
        int value,
        int defaultVal,
        int step,
        int min,
        int max,
        bool modified,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft,
        Action<int> onSet)
    {
        _ = defaultVal;
        int labelW = Math.Clamp((int)(w * 0.44f), 64, 118);
        int ctrlX = x + labelW;
        int ctrlW = w - labelW;
        int stepW = 20;
        int boxW = Math.Max(36, ctrlW - stepW * 2 - 4);

        string shownLbl = modified ? $"*{label}" : label;
        DrawText(sb, FitText(shownLbl, labelW - 3, 0.68f), x + 2, y + 5, modified ? ColSpBadge : ColText, 0.68f);

        if (DrawButton(sb, "-", ctrlX, y + 2, stepW, 21, mx, my, justLeft, ColBtn, ColBtnHover, 0.72f))
        {
            CancelEditorFieldFocus();
            onSet(Math.Clamp(value - step, min, max));
        }

        int boxX = ctrlX + stepW + 2;
        bool focused = s_editorFocusedKey == key;
        bool hoverBox = mx >= boxX && mx <= boxX + boxW && my >= y + 2 && my <= y + 23;

        if (justLeft && hoverBox)
        {
            if (s_editorFocusedKey != null && s_editorFocusedKey != key)
            {
                CommitFocusedEditorField();
            }
            s_searchFocused = false;
            s_searchSelectAll = false;
            s_editorFocusedKey = key;
            s_editorInputBuf = value.ToString(CultureInfo.InvariantCulture);
            s_editorSelectAll = true;
            s_editorCommitCallback = raw =>
            {
                if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    onSet(Math.Clamp(parsed, min, max));
                }
            };
        }

        DrawFilledRect(sb, boxX, y + 2, boxW, 21, ColTileBg);
        DrawBorder(sb, boxX, y + 2, boxW, 21, focused ? ColAccent : (modified ? ColSpBadge : (hoverBox ? ColBtnHover : ColBorder)));

        string shown = focused ? s_editorInputBuf : value.ToString(CultureInfo.InvariantCulture);
        if (focused && s_editorSelectAll && shown.Length > 0)
        {
            float sw = MeasureTextWidth(shown, 0.68f);
            DrawFilledRect(sb, boxX + 3, y + 4, Math.Clamp((int)sw + 4, 6, boxW - 6), 17, ColSelectBg);
        }
        if (focused && !s_editorSelectAll && (Environment.TickCount64 / 450) % 2 == 0)
        {
            shown += "|";
        }
        DrawText(sb, FitText(shown, boxW - 6, 0.68f), boxX + 4, y + 5, ColText, 0.68f);

        int plusX = boxX + boxW + 2;
        if (DrawButton(sb, "+", plusX, y + 2, stepW, 21, mx, my, justLeft, ColBtn, ColBtnHover, 0.72f))
        {
            CancelEditorFieldFocus();
            onSet(Math.Clamp(value + step, min, max));
        }
    }

    private static void DrawFloatFieldRow(
        object sb,
        string key,
        string label,
        FieldInfo? field,
        object item,
        EditorContainer container,
        int slot,
        float step,
        float min,
        float max,
        ItemOverrideRecord? ov,
        int x,
        int y,
        int w,
        int mx,
        int my,
        bool justLeft)
    {
        float value = field != null ? Convert.ToSingle(field.GetValue(item) ?? 0f) : 0f;
        bool modified = HasOverrideField(ov, key);
        int labelW = Math.Clamp((int)(w * 0.44f), 64, 118);
        int ctrlX = x + labelW;
        int ctrlW = w - labelW;
        int stepW = 20;
        int boxW = Math.Max(36, ctrlW - stepW * 2 - 4);

        void Apply(float v)
        {
            if (field == null) return;
            float clamped = Math.Clamp(v, min, max);
            field.SetValue(item, clamped);
            bool saved = s_persistEnabled && RecordFloatOverride(item, container, slot, key, clamped);
            SyncContainerSlotIfMp(container, slot, item);
            string tag = s_persistEnabled
                ? (saved ? " [Saved]" : $" [SAVE ERR: {GetLastPersistErrorShort()}]")
                : "";
            SetToast($"{label} -> {clamped:0.##}{tag}");
        }

        string shownLbl = modified ? $"*{label}" : label;
        DrawText(sb, FitText(shownLbl, labelW - 3, 0.68f), x + 2, y + 5, modified ? ColSpBadge : ColText, 0.68f);

        if (DrawButton(sb, "-", ctrlX, y + 2, stepW, 21, mx, my, justLeft, ColBtn, ColBtnHover, 0.72f))
        {
            CancelEditorFieldFocus();
            Apply(value - step);
        }

        int boxX = ctrlX + stepW + 2;
        bool focused = s_editorFocusedKey == key;
        bool hoverBox = mx >= boxX && mx <= boxX + boxW && my >= y + 2 && my <= y + 23;

        if (justLeft && hoverBox)
        {
            if (s_editorFocusedKey != null && s_editorFocusedKey != key)
            {
                CommitFocusedEditorField();
            }
            s_searchFocused = false;
            s_searchSelectAll = false;
            s_editorFocusedKey = key;
            s_editorInputBuf = value.ToString("0.##", CultureInfo.InvariantCulture);
            s_editorSelectAll = true;
            s_editorCommitCallback = raw =>
            {
                if (float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                {
                    Apply(parsed);
                }
            };
        }

        DrawFilledRect(sb, boxX, y + 2, boxW, 21, ColTileBg);
        DrawBorder(sb, boxX, y + 2, boxW, 21, focused ? ColAccent : (modified ? ColSpBadge : (hoverBox ? ColBtnHover : ColBorder)));

        string shown = focused ? s_editorInputBuf : value.ToString("0.##", CultureInfo.InvariantCulture);
        if (focused && s_editorSelectAll && shown.Length > 0)
        {
            float sw = MeasureTextWidth(shown, 0.68f);
            DrawFilledRect(sb, boxX + 3, y + 4, Math.Clamp((int)sw + 4, 6, boxW - 6), 17, ColSelectBg);
        }
        if (focused && !s_editorSelectAll && (Environment.TickCount64 / 450) % 2 == 0)
        {
            shown += "|";
        }
        DrawText(sb, FitText(shown, boxW - 6, 0.68f), boxX + 4, y + 5, ColText, 0.68f);

        int plusX = boxX + boxW + 2;
        if (DrawButton(sb, "+", plusX, y + 2, stepW, 21, mx, my, justLeft, ColBtn, ColBtnHover, 0.72f))
        {
            CancelEditorFieldFocus();
            Apply(value + step);
        }
    }

    private static void ApplyOpItemPreset(object item, EditorContainer container, int slot)
    {
        try
        {
            int curDmg = (int)(s_itemDamageField?.GetValue(item) ?? 0);
            int curUse = (int)(s_itemUseTimeField?.GetValue(item) ?? 20);
            int curAnim = (int)(s_itemUseAnimField?.GetValue(item) ?? 20);
            int newUse = Math.Clamp(Math.Min(curUse, 6), 1, 6);
            int newAnim = Math.Clamp(Math.Min(curAnim, 6), 1, 6);

            int nd = curDmg > 0 ? Math.Max(curDmg * 5, 500) : 0;
            int curPick = (int)(s_itemPickField?.GetValue(item) ?? 0);
            int np = curPick > 0 ? Math.Max(curPick, 500) : 0;

            if (curDmg > 0) s_itemDamageField?.SetValue(item, nd);
            s_itemCritField?.SetValue(item, 100);
            s_itemUseTimeField?.SetValue(item, newUse);
            s_itemUseAnimField?.SetValue(item, newAnim);
            s_itemAutoReuseField?.SetValue(item, true);
            s_itemManaField?.SetValue(item, 0);
            s_itemConsumableField?.SetValue(item, false);
            if (curPick > 0) s_itemPickField?.SetValue(item, np);

            bool saved = false;
            if (s_persistEnabled)
            {
                if (curDmg > 0) saved |= RecordIntOverride(item, container, slot, "damage", nd);
                saved |= RecordIntOverride(item, container, slot, "crit", 100);
                saved |= RecordIntOverride(item, container, slot, "useTime", newUse);
                saved |= RecordIntOverride(item, container, slot, "useAnimation", newAnim);
                saved |= RecordBoolOverride(item, container, slot, "autoReuse", true);
                saved |= RecordIntOverride(item, container, slot, "mana", 0);
                saved |= RecordBoolOverride(item, container, slot, "consumable", false);
                if (curPick > 0) saved |= RecordIntOverride(item, container, slot, "pick", np);
            }

            SyncContainerSlotIfMp(container, slot, item);
            PlayGrabSound();
            string tag = s_persistEnabled
                ? (saved ? " [Saved]" : $" [SAVE ERR: {GetLastPersistErrorShort()}]")
                : "";
            SetToast($"Applied OP Preset{tag}!");
        }
        catch (Exception ex)
        {
            SetToast($"OP Preset failed: {ex.Message}");
        }
    }

    private static void DuplicateEditorItem(object sourceItem)
    {
        try
        {
            object? player = s_mainLocalPlayerProp?.GetValue(null);
            Array? inv = s_plInventoryField?.GetValue(player) as Array;
            if (player == null || inv == null) return;

            int limit = Math.Min(50, inv.Length);
            for (int i = 0; i < limit; i++)
            {
                object? slotObj = inv.GetValue(i);
                bool isAir = slotObj == null || (s_itemIsAirProp != null
                    ? (bool)(s_itemIsAirProp.GetValue(slotObj) ?? false)
                    : ((int)(s_itemTypeField?.GetValue(slotObj) ?? 0) <= 0));
                if (!isAir) continue;

                object? clone = s_itemCloneMethod?.Invoke(sourceItem, null);
                if (clone == null) return;
                inv.SetValue(clone, i);
                CloneOverrideIfPresent(sourceItem, clone, EditorContainer.Inventory, i);
                SyncContainerSlotIfMp(EditorContainer.Inventory, i, clone);
                PlayGrabSound();
                SetToast($"Duplicated item into Inv #{i + 1}");
                return;
            }
            SetToast("Inventory full!");
        }
        catch (Exception ex)
        {
            SetToast($"Duplicate failed: {ex.Message}");
        }
    }
}
