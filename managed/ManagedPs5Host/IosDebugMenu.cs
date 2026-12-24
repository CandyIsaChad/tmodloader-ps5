using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;

namespace ManagedProbe;

/// <summary>
/// In-game ImGui-style debug/mod menu toggled with the F10 key (SDL_SCANCODE_F10).
/// Rendered directly in Terraria's SpriteBatch so it works seamlessly with the WiFi KBM bridge,
/// USB/Bluetooth KBM, and touch input. Full access in both Singleplayer and Multiplayer.
///
/// Split across partial files:
/// - IosDebugMenu.cs            (Core hooks, UI shell, Items, Player, World, NPCs, Buffs)
/// - IosDebugMenu.ItemEditor.cs  (Terrasavr-style Visual Slot Grid & Stat Inspector)
/// - IosDebugMenu.Persistence.cs (Per-character Persistent Item Override Sidecar JSON)
/// - IosDebugMenu.Builder.cs     (World Brush, Box Fill/Excavate, Fishing Pond & Arena Presets)
/// - IosDebugMenu.Tiles.cs       (Individual Tile Placer, Multi-Tile Stamp & Tile Inspector)
/// </summary>
public static partial class IosDebugMenu
{
    private enum DebugTab
    {
        Items = 0,
        Editor = 1,
        Build = 2,
        Tiles = 3,
        Player = 4,
        World = 5,
        Npcs = 6,
        Buffs = 7,
    }

    private enum SourceFilter
    {
        All = 0,
        Modded = 1,
        Vanilla = 2,
    }

    private enum ItemCategory
    {
        All = 0,
        Weapons = 1,
        Tools = 2,
        Armor = 3,
        Accessories = 4,
        Consumables = 5,
        Placeables = 6,
        Materials = 7,
    }

    private enum StackPreset
    {
        One = 0,
        Ten = 1,
        Hundred = 2,
        Max = 3,
    }

    private enum NpcFilter
    {
        All = 0,
        Bosses = 1,
        Town = 2,
        Modded = 3,
    }

    private enum BuffFilter
    {
        All = 0,
        Buffs = 1,
        Debuffs = 2,
        Modded = 3,
    }

    private sealed class ItemEntry
    {
        public int Id;
        public string Name = string.Empty;
        public string ModName = "Vanilla";
        public bool IsModded;
        public int MaxStack = 1;
        public int Damage;
        public int Crit;
        public int Defense;
        public int Rare;
        public int Pick;
        public int Axe;
        public int Hammer;
        public int HealLife;
        public int HealMana;
        public bool IsWeapon;
        public bool IsTool;
        public bool IsArmor;
        public bool IsAccessory;
        public bool IsConsumable;
        public bool IsPlaceable;
        public bool IsMaterial;
        public string StatsSummary = string.Empty;
        public string SearchBlob = string.Empty;
    }

    private sealed class NpcEntry
    {
        public int Id;
        public string Name = string.Empty;
        public string ModName = "Vanilla";
        public bool IsModded;
        public bool IsBoss;
        public bool IsTown;
        public int LifeMax;
        public string SearchBlob = string.Empty;
    }

    private sealed class BuffEntry
    {
        public int Id;
        public string Name = string.Empty;
        public string ModName = "Vanilla";
        public bool IsModded;
        public bool IsDebuff;
        public string SearchBlob = string.Empty;
    }

    // =========================================================================
    // UI State
    // =========================================================================
    private static bool s_installed;
    private static bool s_visible;
    private static DebugTab s_tab = DebugTab.Items;

    // Edge-tracked keys & mouse
    private static bool s_prevToggleDown;
    private static bool s_prevEscapeDown;
    private static bool s_prevEnterDown;
    private static bool s_prevADown;
    private static bool s_prevFDown;
    private static bool s_prevUDown;
    private static bool s_prevBackDown;
    private static bool s_prevDeleteDown;
    private static bool s_prevD1Down;
    private static bool s_prevD2Down;
    private static bool s_prevD3Down;
    private static bool s_prevD4Down;
    private static bool s_prevD5Down;
    private static bool s_prevD6Down;
    private static bool s_prevD7Down;
    private static bool s_prevD8Down;
    private static bool s_prevMouseLeft;
    private static bool s_prevMouseRight;

    // Window geometry (UI coordinates, resizable)
    private static int s_winX = -1;
    private static int s_winY = -1;
    private static int s_winW = 790;
    private static int s_winH = 540;
    private static int s_lastDrawMx = -1;
    private static int s_lastDrawMy = -1;
    private const int MinWinW = 620;
    private const int MinWinH = 490;
    private const int TitleH = 30;
    private const int TabBarH = 30;
    private const int FooterH = 26;
    private static bool s_dragging;
    private static bool s_resizing;
    private static int s_dragOffsetX;
    private static int s_dragOffsetY;
    private static int s_resizeStartW;
    private static int s_resizeStartH;
    private static int s_resizeStartMx;
    private static int s_resizeStartMy;
    private static bool s_draggingScroll;

    // Search & list filters
    private static string s_itemSearch = string.Empty;
    private static string s_npcSearch = string.Empty;
    private static string s_buffSearch = string.Empty;
    private static bool s_searchFocused;
    private static bool s_searchSelectAll;
    private static bool s_itemGridView = true;
    private static SourceFilter s_itemSourceFilter = SourceFilter.All;
    private static ItemCategory s_itemCategory = ItemCategory.All;
    private static StackPreset s_stackPreset = StackPreset.One;
    private static NpcFilter s_npcFilter = NpcFilter.All;
    private static int s_npcSpawnQty = 1;
    private static BuffFilter s_buffFilter = BuffFilter.All;
    private static int s_buffDurationMode = 1; // 0=5m, 1=30m, 2=10h
    private static int s_itemScroll;
    private static int s_npcScroll;
    private static int s_buffScroll;

    // Hover tooltip state (drawn last so it renders above all UI)
    private static ItemEntry? s_hoverItem;
    private static int s_hoverX;
    private static int s_hoverY;

    // Cheats & QoL toggles (unlocked in both SP and MP)
    private static bool s_godMode;
    private static bool s_infFlight;
    private static bool s_infMana;
    private static bool s_noClip;
    private static bool s_allSenses;
    private static bool s_infReach;
    private static bool s_fastBuildMine;
    private static bool s_infMaterials;
    private static bool s_instantRespawn;
    private static bool s_autoClearDebuffs;
    private static bool s_noKnockback;
    private static int s_speedMult = 1; // 1, 2, 3, 5
    private static bool s_freezeTime;
    private static double s_frozenTime;
    private static bool s_frozenDayTime = true;
    private static int s_timeSpeedMult = 1; // 1, 5, 20, 60
    private static bool s_pendingCursorTeleport;

    // Status toast
    private static string s_statusText = string.Empty;
    private static long s_statusExpireTickMs;

    // Catalogs (built lazily in-world, cleared on ModLoader.Unload)
    private static readonly Dictionary<object, string> s_modNameCache = new();
    private static List<ItemEntry>? s_allItems;
    private static List<ItemEntry>? s_filteredItems;
    private static string s_lastItemQueryKey = string.Empty;

    private static List<NpcEntry>? s_allNpcs;
    private static List<NpcEntry>? s_filteredNpcs;
    private static string s_lastNpcQueryKey = string.Empty;

    private static List<BuffEntry>? s_allBuffs;
    private static List<BuffEntry>? s_filteredBuffs;
    private static string s_lastBuffQueryKey = string.Empty;

    private static int s_errorCount;
    private static Action<string>? s_log;

    // =========================================================================
    // Reflection & Compiled Fast Delegates
    // =========================================================================
    private static Type? s_mainType;
    private static Type? s_playerType;
    private static Type? s_itemType;
    private static Type? s_npcType;
    private static Type? s_projType;
    private static Type? s_entityType;
    private static Type? s_langType;
    private static Type? s_netMessageType;
    private static Type? s_playerInputType;
    private static Type? s_itemLoaderType;
    private static Type? s_npcLoaderType;
    private static Type? s_buffLoaderType;
    private static Type? s_contentSamplesType;
    private static Type? s_npcIdSetsType;
    private static Type? s_sandstormType;
    private static Type? s_soundEngineType;
    private static Type? s_soundIdType;

    // Main members
    private static FieldInfo? s_mainNetModeField;
    private static FieldInfo? s_mainGameMenuField;
    private static FieldInfo? s_mainGamePausedField;
    private static FieldInfo? s_mainDrawingChatField;
    private static FieldInfo? s_mainMyPlayerField;
    private static PropertyInfo? s_mainLocalPlayerProp;
    private static FieldInfo? s_mainMouseItemField;
    private static FieldInfo? s_mainMouseXField;
    private static FieldInfo? s_mainMouseYField;
    private static FieldInfo? s_mainMouseLeftField;
    private static FieldInfo? s_mainMouseRightField;
    private static FieldInfo? s_mainMouseLeftRelField;
    private static FieldInfo? s_mainMouseRightRelField;
    private static FieldInfo? s_mainScreenWField;
    private static FieldInfo? s_mainScreenHField;
    private static PropertyInfo? s_mainUiScaleProp;
    private static FieldInfo? s_mainUiScaleField;
    private static FieldInfo? s_mainKeyStateField;
    private static FieldInfo? s_mainInstanceField;
    private static FieldInfo? s_mainTimeField;
    private static FieldInfo? s_mainDayTimeField;
    private static FieldInfo? s_mainRainingField;
    private static FieldInfo? s_mainBloodMoonField;
    private static FieldInfo? s_mainEclipseField;
    private static FieldInfo? s_mainSlimeRainField;
    private static FieldInfo? s_mainNpcArrayField;
    private static FieldInfo? s_mainProjArrayField;
    private static FieldInfo? s_mainItemArrayField;
    private static FieldInfo? s_mainDebuffArrayField;
    private static FieldInfo? s_mainItemAnimationsField;
    private static FieldInfo? s_mainMapField;
    private static FieldInfo? s_mainMaxTilesXField;
    private static FieldInfo? s_mainMaxTilesYField;
    private static FieldInfo? s_mainRefreshMapField;
    private static FieldInfo? s_mainUpdateMapField;
    private static FieldInfo? s_mainSpawnTileXField;
    private static FieldInfo? s_mainSpawnTileYField;
    private static FieldInfo? s_mainScreenPosField;
    private static PropertyInfo? s_mainMouseWorldProp;
    private static FieldInfo? s_mainGameViewMatrixField;
    private static PropertyInfo? s_viewMatrixZoomProp;

    private static MethodInfo? s_mainGetInputTextMethod;
    private static MethodInfo? s_mainHandleImeMethod;
    private static MethodInfo? s_mainLoadItemMethod;
    private static MethodInfo? s_mainLoadBuffMethod;
    private static MethodInfo? s_mainStartRainMethod;
    private static MethodInfo? s_mainStopRainMethod;
    private static MethodInfo? s_mainStartSlimeRainMethod;
    private static MethodInfo? s_mainStopSlimeRainMethod;

    // PlayerInput / MouseState
    private static FieldInfo? s_piMouseInfoField;
    private static PropertyInfo? s_piMouseInfoProp;
    private static PropertyInfo? s_msXProp;
    private static PropertyInfo? s_msYProp;
    private static FieldInfo? s_msXField;
    private static FieldInfo? s_msYField;
    private static FieldInfo? s_piMouseXField;
    private static PropertyInfo? s_piMouseXProp;
    private static FieldInfo? s_piMouseYField;
    private static PropertyInfo? s_piMouseYProp;
    private static FieldInfo? s_piScrollWheelUiField;
    private static PropertyInfo? s_piScrollWheelUiProp;
    private static FieldInfo? s_piWritingTextField;
    private static PropertyInfo? s_piWritingTextProp;
    private static MethodInfo? s_piLockScrollMethod;

    // Type-matched Assets / Textures / Fonts
    private static FieldInfo? s_magicPixelField;
    private static FieldInfo? s_itemTexArrayField;
    private static FieldInfo? s_buffTexArrayField;
    private static FieldInfo? s_mouseTextFontField;
    private static PropertyInfo? s_texAssetValueProp;
    private static PropertyInfo? s_texAssetIsLoadedProp;
    private static PropertyInfo? s_itemAssetValueProp;
    private static PropertyInfo? s_itemAssetIsLoadedProp;
    private static PropertyInfo? s_buffAssetValueProp;
    private static PropertyInfo? s_buffAssetIsLoadedProp;
    private static PropertyInfo? s_fontAssetValueProp;
    private static PropertyInfo? s_fontAssetIsLoadedProp;
    private static MethodInfo? s_drawAnimGetFrameMethod;
    private static FieldInfo? s_rectXField;
    private static FieldInfo? s_rectYField;
    private static FieldInfo? s_rectWField;
    private static FieldInfo? s_rectHField;
    private static PropertyInfo? s_texWProp;
    private static PropertyInfo? s_texHProp;

    // Keyboard & Keys
    private static MethodInfo? s_kbIsKeyDownMethod;
    private static object? s_keyToggle;
    private static object? s_keyEscape;
    private static object? s_keyEnter;
    private static object? s_keyShiftLeft;
    private static object? s_keyShiftRight;
    private static object? s_keyCtrlLeft;
    private static object? s_keyCtrlRight;
    private static object? s_keyCmdLeft;
    private static object? s_keyCmdRight;
    private static object? s_keyA;
    private static object? s_keyF;
    private static object? s_keyU;
    private static object? s_keyBack;
    private static object? s_keyDelete;
    private static object? s_keyD1;
    private static object? s_keyD2;
    private static object? s_keyD3;
    private static object? s_keyD4;
    private static object? s_keyD5;
    private static object? s_keyD6;
    private static object? s_keyD7;
    private static object? s_keyD8;

    // Player members
    private static FieldInfo? s_plMouseInterfaceField;
    private static FieldInfo? s_plInventoryField;
    private static FieldInfo? s_plSelectedItemField;
    private static PropertyInfo? s_plHeldItemProp;
    private static PropertyInfo? s_plCenterProp;
    private static FieldInfo? s_plPositionField;
    private static FieldInfo? s_plVelocityField;
    private static FieldInfo? s_plWidthField;
    private static FieldInfo? s_plHeightField;
    private static FieldInfo? s_plStatLifeField;
    private static FieldInfo? s_plStatLifeMax2Field;
    private static FieldInfo? s_plStatManaField;
    private static FieldInfo? s_plStatManaMax2Field;
    private static FieldInfo? s_plImmuneField;
    private static FieldInfo? s_plImmuneTimeField;
    private static FieldInfo? s_plNoFallDmgField;
    private static FieldInfo? s_plFallStartField;
    private static FieldInfo? s_plFallStart2Field;
    private static FieldInfo? s_plBreathField;
    private static FieldInfo? s_plBreathMaxField;
    private static FieldInfo? s_plWingTimeField;
    private static FieldInfo? s_plWingTimeMaxField;
    private static FieldInfo? s_plRocketTimeField;
    private static FieldInfo? s_plRocketTimeMaxField;
    private static FieldInfo? s_plMoveSpeedField;
    private static FieldInfo? s_plMaxRunSpeedField;
    private static FieldInfo? s_plAccRunSpeedField;
    private static FieldInfo? s_plRunAccelField;
    private static FieldInfo? s_plBuffTypeField;
    private static FieldInfo? s_plCtrlUpField;
    private static FieldInfo? s_plCtrlDownField;
    private static FieldInfo? s_plCtrlLeftField;
    private static FieldInfo? s_plCtrlRightField;
    private static FieldInfo? s_plSpawnXField;
    private static FieldInfo? s_plSpawnYField;
    private static FieldInfo? s_plDeadField;
    private static FieldInfo? s_plRespawnTimerField;
    private static FieldInfo? s_plLastDeathPosField;
    private static FieldInfo? s_plShowLastDeathField;
    private static FieldInfo? s_plNightVisionField;
    private static FieldInfo? s_plFindTreasureField;
    private static FieldInfo? s_plDetectCreatureField;
    private static FieldInfo? s_plDangerSenseField;
    private static FieldInfo? s_plBiomeSightField;
    private static FieldInfo? s_plNoKnockbackField;
    private static FieldInfo? s_plTileRangeXField;
    private static FieldInfo? s_plTileRangeYField;
    private static FieldInfo? s_plBlockRangeField;
    private static FieldInfo? s_plTileSpeedField;
    private static FieldInfo? s_plWallSpeedField;
    private static FieldInfo? s_plPickSpeedField;
    private static MethodInfo? s_plDelBuffMethod;
    private static MethodInfo? s_plAddBuffMethod;
    private static MethodInfo? s_plTeleportMethod;
    private static MethodInfo? s_plGetSourceMiscMethod;
    private static MethodInfo? s_entityNaturalSourceMethod;

    // Item / NPC / Proj / Lang / Loader / NetMessage
    private static FieldInfo? s_itemTypeField;
    private static FieldInfo? s_itemStackField;
    private static FieldInfo? s_itemMaxStackField;
    private static FieldInfo? s_itemPrefixField;
    private static FieldInfo? s_itemDamageField;
    private static FieldInfo? s_itemCritField;
    private static FieldInfo? s_itemDefenseField;
    private static FieldInfo? s_itemRareField;
    private static FieldInfo? s_itemPickField;
    private static FieldInfo? s_itemAxeField;
    private static FieldInfo? s_itemHammerField;
    private static FieldInfo? s_itemHealLifeField;
    private static FieldInfo? s_itemHealManaField;
    private static FieldInfo? s_itemAccessoryField;
    private static FieldInfo? s_itemConsumableField;
    private static FieldInfo? s_itemMaterialField;
    private static FieldInfo? s_itemVanityField;
    private static FieldInfo? s_itemAmmoField;
    private static FieldInfo? s_itemCreateTileField;
    private static FieldInfo? s_itemPlaceStyleField;
    private static FieldInfo? s_itemCreateWallField;
    private static FieldInfo? s_itemHeadSlotField;
    private static FieldInfo? s_itemBodySlotField;
    private static FieldInfo? s_itemLegSlotField;
    private static PropertyInfo? s_itemIsAirProp;
    private static MethodInfo? s_itemSetDefaultsMethod;
    private static MethodInfo? s_itemPrefixMethod;
    private static MethodInfo? s_itemTurnToAirMethod;
    private static MethodInfo? s_itemCloneMethod;
    private static FieldInfo? s_entityActiveField;

    private static FieldInfo? s_npcActiveField;
    private static FieldInfo? s_npcFriendlyField;
    private static FieldInfo? s_npcTownField;
    private static FieldInfo? s_npcLifeField;
    private static FieldInfo? s_npcLifeMaxField;
    private static FieldInfo? s_npcBossField;
    private static MethodInfo? s_npcStrikeKillMethod;
    private static MethodInfo? s_npcNewNpcMethod;

    private static FieldInfo? s_projActiveField;

    private static MethodInfo? s_langGetItemNameMethod;
    private static MethodInfo? s_langGetNpcNameMethod;
    private static MethodInfo? s_langGetBuffNameMethod;

    private static PropertyInfo? s_itemCountProp;
    private static FieldInfo? s_itemCountField;
    private static MethodInfo? s_getModItemMethod;
    private static PropertyInfo? s_npcCountProp;
    private static FieldInfo? s_npcCountField;
    private static MethodInfo? s_getModNpcMethod;
    private static PropertyInfo? s_buffCountProp;
    private static FieldInfo? s_buffCountField;
    private static MethodInfo? s_getModBuffMethod;

    private static PropertyInfo? s_modPropOnItem;
    private static PropertyInfo? s_modPropOnNpc;
    private static PropertyInfo? s_modPropOnBuff;
    private static PropertyInfo? s_modDispCleanProp;
    private static PropertyInfo? s_modDispProp;
    private static PropertyInfo? s_modNameProp;

    private static FieldInfo? s_samplesItemsByTypeField;
    private static FieldInfo? s_samplesNpcsByNetIdField;
    private static FieldInfo? s_npcSetBossBestiaryField;
    private static MethodInfo? s_netSendDataMethod;
    private static MethodInfo? s_soundPlayMethod;
    private static object? s_soundGrabValue;

    // Vector2 helpers
    private static FieldInfo? s_vec2XField;
    private static FieldInfo? s_vec2YField;
    private static ConstructorInfo? s_vec2Ctor;

    // Sandstorm
    private static PropertyInfo? s_sandHappeningProp;
    private static FieldInfo? s_sandHappeningField;
    private static MethodInfo? s_sandStartMethod;
    private static MethodInfo? s_sandStopMethod;

    // Compiled rendering & map delegates (zero boxing/Invoke allocations per frame)
    private static Action<object, int, int, int, int, uint>? s_drawRectFn;
    private static Action<object, object, int, int, int, int, int, int, int, int, uint>? s_drawTexSrcDestFn;
    private static Action<object, object, string, float, float, uint, float>? s_drawTextFn;
    private static Func<object, string, float>? s_measureTextWidthFn;
    private static Action<object, int, int, byte>? s_mapUpdateFn;

    private static object? s_cachedMagicPixelTex;
    private static object? s_cachedFont;

    // ImGui-style colors (packed XNA ABGR uint: (A<<24) | (B<<16) | (G<<8) | R)
    private static uint Rgba(byte r, byte g, byte b, byte a = 255)
        => ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;

    private static readonly uint ColWindowBg = Rgba(18, 20, 26, 238);
    private static readonly uint ColTitleBg = Rgba(28, 33, 44, 250);
    private static readonly uint ColHeaderBg = Rgba(24, 28, 38, 245);
    private static readonly uint ColBorder = Rgba(58, 66, 84, 240);
    private static readonly uint ColAccent = Rgba(59, 130, 246, 255);
    private static readonly uint ColAccentDim = Rgba(42, 86, 160, 235);
    private static readonly uint ColSelectBg = Rgba(59, 130, 246, 135);
    private static readonly uint ColBtn = Rgba(38, 44, 58, 235);
    private static readonly uint ColBtnHover = Rgba(54, 64, 86, 248);
    private static readonly uint ColTileBg = Rgba(28, 32, 42, 225);
    private static readonly uint ColTileHover = Rgba(48, 60, 84, 248);
    private static readonly uint ColRowEven = Rgba(25, 28, 36, 195);
    private static readonly uint ColRowOdd = Rgba(30, 34, 44, 195);
    private static readonly uint ColInputBg = Rgba(13, 15, 20, 248);
    private static readonly uint ColTooltipBg = Rgba(14, 16, 23, 248);
    private static readonly uint ColText = Rgba(235, 240, 248, 255);
    private static readonly uint ColMuted = Rgba(156, 163, 175, 255);
    private static readonly uint ColDanger = Rgba(195, 58, 58, 235);
    private static readonly uint ColDangerHover = Rgba(220, 72, 72, 250);
    private static readonly uint ColMpBadge = Rgba(59, 130, 246, 235);
    private static readonly uint ColSpBadge = Rgba(16, 185, 129, 235);
    private static readonly uint ColActiveGreen = Rgba(34, 139, 94, 240);
    private static readonly uint ColModBar = Rgba(139, 92, 246, 220);

    // =========================================================================
    // Public Installation Entry Point
    // =========================================================================
    public static void Install(
        Assembly tml,
        List<Hook> hooks,
        List<ILHook> ilHooks,
        Action<string> log,
        string? saveDir = null)
    {
        if (s_installed) return;
        s_log = log;
        SetPersistenceFallbackDir(saveDir);

        try
        {
            if (!ResolveHandles(tml, log))
            {
                log("[DebugMenu] Warning: Required tML/FNA types not found; F10 menu disabled.");
                return;
            }

            Type? sysLoaderType = tml.GetType("Terraria.ModLoader.SystemLoader", throwOnError: false);
            Type? playerLoaderType = tml.GetType("Terraria.ModLoader.PlayerLoader", throwOnError: false);
            Type? modLoaderType = tml.GetType("Terraria.ModLoader.ModLoader", throwOnError: false);

            // 1. ILHook on SystemLoader.PostDrawInterface(SpriteBatch) -> calls IosDebugMenu.DrawOverlay(object)
            MethodInfo? postDrawInterface = sysLoaderType?.GetMethod(
                "PostDrawInterface",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            );
            MethodInfo? drawOverlayMethod = typeof(IosDebugMenu).GetMethod(
                nameof(DrawOverlay),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(object) },
                null
            );

            if (postDrawInterface == null || drawOverlayMethod == null)
            {
                log("[DebugMenu] Warning: SystemLoader.PostDrawInterface not found; F10 menu disabled.");
                return;
            }

            ilHooks.Add(new ILHook(postDrawInterface, il =>
            {
                var c = new ILCursor(il);
                while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                {
                    c.Emit(OpCodes.Ldarg_0);
                    c.Emit(OpCodes.Call, drawOverlayMethod);
                    c.Index++;
                }
            }));

            // 2. ILHook on PlayerLoader.PostUpdateRunSpeeds(Player)
            // Runs AFTER Player.ResetEffects() & UpdateEquips() and BEFORE ItemCheck()/Movement/Interactions,
            // so Infinite Reach, Fast Build/Mine, All Senses, No Knockback, and Move Speed work cleanly in SP & MP.
            MethodInfo? postUpdateRunSpeeds = playerLoaderType?.GetMethod(
                "PostUpdateRunSpeeds",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
            );
            MethodInfo? onRunSpeedsMethod = typeof(IosDebugMenu).GetMethod(
                nameof(OnPostUpdateRunSpeeds),
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(object) },
                null
            );
            if (postUpdateRunSpeeds != null && onRunSpeedsMethod != null)
            {
                ilHooks.Add(new ILHook(postUpdateRunSpeeds, il =>
                {
                    var c = new ILCursor(il);
                    while (c.TryGotoNext(MoveType.Before, instr => instr.OpCode == OpCodes.Ret))
                    {
                        c.Emit(OpCodes.Ldarg_0);
                        c.Emit(OpCodes.Call, onRunSpeedsMethod);
                        c.Index++;
                    }
                }));
            }

            // 3. Hook SystemLoader.PreUpdatePlayers() to isolate menu/builder/teleport clicks & apply God Mode pre-hit
            MethodInfo? preUpdatePlayers = sysLoaderType?.GetMethod(
                "PreUpdatePlayers",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            if (preUpdatePlayers != null)
            {
                hooks.Add(new Hook(preUpdatePlayers, new Action<Action>(orig =>
                {
                    PreUpdateInputBlock();
                    orig();
                })));
            }

            // 4. Hook SystemLoader.PostUpdateEverything() to poll F10/shortcuts and apply active cheats
            MethodInfo? postUpdateEverything = sysLoaderType?.GetMethod(
                "PostUpdateEverything",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            if (postUpdateEverything != null)
            {
                hooks.Add(new Hook(postUpdateEverything, new Action<Action>(orig =>
                {
                    orig();
                    TickInWorld();
                })));
            }
            else
            {
                log("[DebugMenu] Warning: SystemLoader.PostUpdateEverything not found; menu hotkeys limited.");
            }

            // 5. Hook ModLoader.Unload() to invalidate cached item/NPC/buff catalogs cleanly
            MethodInfo? unloadMethod = modLoaderType?.GetMethod(
                "Unload",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );
            if (unloadMethod != null)
            {
                if (unloadMethod.ReturnType == typeof(bool))
                {
                    hooks.Add(new Hook(unloadMethod, new Func<Func<bool>, bool>(orig =>
                    {
                        ClearCatalogs();
                        return orig();
                    })));
                }
                else
                {
                    hooks.Add(new Hook(unloadMethod, new Action<Action>(orig =>
                    {
                        ClearCatalogs();
                        orig();
                    })));
                }
            }

            // 6. Install per-character item override persistence (EnterWorld + SavePlayer)
            InstallPersistenceHooks(tml, hooks, ilHooks, log);

            s_installed = true;
            log("[DebugMenu] Installed In-Game Debug Menu (press F10 in-world; Items/Editor/Build/Player/World/NPCs/Buffs).");
        }
        catch (Exception ex)
        {
            log($"[DebugMenu] Failed to install debug menu: {ex}");
        }
    }

    // =========================================================================
    // Reflection Setup & Fast Delegate Compilation
    // =========================================================================
    private static MethodInfo? FindMethodByPrefix(Type? type, string name, BindingFlags flags, params Type[] prefixTypes)
    {
        if (type == null) return null;
        return type.GetMethods(flags)
            .Where(m => m.Name == name)
            .Where(m =>
            {
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length < prefixTypes.Length) return false;
                for (int i = 0; i < prefixTypes.Length; i++)
                {
                    if (ps[i].ParameterType != prefixTypes[i]) return false;
                }
                return true;
            })
            .OrderBy(m => m.GetParameters().Length)
            .FirstOrDefault();
    }

    private static object? TryParseEnum(Type enumType, string name)
    {
        try
        {
            return Enum.Parse(enumType, name, ignoreCase: false);
        }
        catch
        {
            return null;
        }
    }

    private static bool ResolveHandles(Assembly tml, Action<string> log)
    {
        s_mainType = tml.GetType("Terraria.Main", throwOnError: false);
        s_playerType = tml.GetType("Terraria.Player", throwOnError: false);
        s_itemType = tml.GetType("Terraria.Item", throwOnError: false);
        s_npcType = tml.GetType("Terraria.NPC", throwOnError: false);
        s_projType = tml.GetType("Terraria.Projectile", throwOnError: false);
        s_entityType = tml.GetType("Terraria.Entity", throwOnError: false);
        s_langType = tml.GetType("Terraria.Lang", throwOnError: false);
        s_netMessageType = tml.GetType("Terraria.NetMessage", throwOnError: false);
        s_playerInputType = tml.GetType("Terraria.GameInput.PlayerInput", throwOnError: false);
        s_itemLoaderType = tml.GetType("Terraria.ModLoader.ItemLoader", throwOnError: false);
        s_npcLoaderType = tml.GetType("Terraria.ModLoader.NPCLoader", throwOnError: false);
        s_buffLoaderType = tml.GetType("Terraria.ModLoader.BuffLoader", throwOnError: false);
        s_contentSamplesType = tml.GetType("Terraria.ID.ContentSamples", throwOnError: false);
        s_npcIdSetsType = tml.GetType("Terraria.ID.NPCID+Sets", throwOnError: false);
        s_sandstormType = tml.GetType("Terraria.GameContent.Events.Sandstorm", throwOnError: false);
        s_soundEngineType = tml.GetType("Terraria.Audio.SoundEngine", throwOnError: false);
        s_soundIdType = tml.GetType("Terraria.ID.SoundID", throwOnError: false);

        Type? texAssetsType = tml.GetType("Terraria.GameContent.TextureAssets", throwOnError: false);
        Type? fontAssetsType = tml.GetType("Terraria.GameContent.FontAssets", throwOnError: false);
        Type? drawAnimType = tml.GetType("Terraria.DataStructures.DrawAnimation", throwOnError: false);

        if (s_mainType == null || s_playerType == null || s_itemType == null ||
            texAssetsType == null || fontAssetsType == null)
        {
            return false;
        }

        const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        s_mainNetModeField = s_mainType.GetField("netMode", BF);
        s_mainGameMenuField = s_mainType.GetField("gameMenu", BF);
        s_mainGamePausedField = s_mainType.GetField("gamePaused", BF);
        s_mainDrawingChatField = s_mainType.GetField("drawingPlayerChat", BF);
        s_mainMyPlayerField = s_mainType.GetField("myPlayer", BF);
        s_mainLocalPlayerProp = s_mainType.GetProperty("LocalPlayer", BF);
        s_mainMouseItemField = s_mainType.GetField("mouseItem", BF);
        s_mainMouseXField = s_mainType.GetField("mouseX", BF);
        s_mainMouseYField = s_mainType.GetField("mouseY", BF);
        s_mainMouseLeftField = s_mainType.GetField("mouseLeft", BF);
        s_mainMouseRightField = s_mainType.GetField("mouseRight", BF);
        s_mainMouseLeftRelField = s_mainType.GetField("mouseLeftRelease", BF);
        s_mainMouseRightRelField = s_mainType.GetField("mouseRightRelease", BF);
        s_mainScreenWField = s_mainType.GetField("screenWidth", BF);
        s_mainScreenHField = s_mainType.GetField("screenHeight", BF);
        s_mainUiScaleProp = s_mainType.GetProperty("UIScale", BF);
        s_mainUiScaleField = s_mainType.GetField("UIScale", BF);
        s_mainKeyStateField = s_mainType.GetField("keyState", BF);
        s_mainInstanceField = s_mainType.GetField("instance", BF);
        s_mainTimeField = s_mainType.GetField("time", BF);
        s_mainDayTimeField = s_mainType.GetField("dayTime", BF);
        s_mainRainingField = s_mainType.GetField("raining", BF);
        s_mainBloodMoonField = s_mainType.GetField("bloodMoon", BF);
        s_mainEclipseField = s_mainType.GetField("eclipse", BF);
        s_mainSlimeRainField = s_mainType.GetField("slimeRain", BF);
        s_mainNpcArrayField = s_mainType.GetField("npc", BF);
        s_mainProjArrayField = s_mainType.GetField("projectile", BF);
        s_mainItemArrayField = s_mainType.GetField("item", BF);
        s_mainDebuffArrayField = s_mainType.GetField("debuff", BF);
        s_mainItemAnimationsField = s_mainType.GetField("itemAnimations", BF);
        s_mainMapField = s_mainType.GetField("Map", BF);
        s_mainMaxTilesXField = s_mainType.GetField("maxTilesX", BF);
        s_mainMaxTilesYField = s_mainType.GetField("maxTilesY", BF);
        s_mainRefreshMapField = s_mainType.GetField("refreshMap", BF);
        s_mainUpdateMapField = s_mainType.GetField("updateMap", BF);
        s_mainSpawnTileXField = s_mainType.GetField("spawnTileX", BF);
        s_mainSpawnTileYField = s_mainType.GetField("spawnTileY", BF);
        s_mainScreenPosField = s_mainType.GetField("screenPosition", BF);
        s_mainMouseWorldProp = s_mainType.GetProperty("MouseWorld", BF);
        s_mainGameViewMatrixField = s_mainType.GetField("GameViewMatrix", BF);
        s_viewMatrixZoomProp = s_mainGameViewMatrixField?.FieldType.GetProperty("Zoom", BFI);

        s_mainGetInputTextMethod = FindMethodByPrefix(s_mainType, "GetInputText", BF, typeof(string));
        s_mainHandleImeMethod = s_mainType.GetMethod("HandleIME", BFI, null, Type.EmptyTypes, null);
        s_mainLoadItemMethod = s_mainType.GetMethod("LoadItem", BFI, null, new[] { typeof(int) }, null);
        s_mainLoadBuffMethod = s_mainType.GetMethod("LoadBuff", BFI, null, new[] { typeof(int) }, null);
        s_mainStartRainMethod = s_mainType.GetMethod("StartRain", BF, null, Type.EmptyTypes, null);
        s_mainStopRainMethod = s_mainType.GetMethod("StopRain", BF, null, Type.EmptyTypes, null);
        s_mainStartSlimeRainMethod = FindMethodByPrefix(s_mainType, "StartSlimeRain", BF);
        s_mainStopSlimeRainMethod = FindMethodByPrefix(s_mainType, "StopSlimeRain", BF);

        if (s_mainKeyStateField == null) return false;

        Assembly fnaAsm = s_mainKeyStateField.FieldType.Assembly;
        Type? spriteBatchType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.SpriteBatch", throwOnError: false);
        Type? tex2dType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.Texture2D", throwOnError: false);
        Type? rectType = fnaAsm.GetType("Microsoft.Xna.Framework.Rectangle", throwOnError: false);
        Type? vec2Type = fnaAsm.GetType("Microsoft.Xna.Framework.Vector2", throwOnError: false);
        Type? colorType = fnaAsm.GetType("Microsoft.Xna.Framework.Color", throwOnError: false);
        Type? spriteFxType = fnaAsm.GetType("Microsoft.Xna.Framework.Graphics.SpriteEffects", throwOnError: false);
        Type? keysType = fnaAsm.GetType("Microsoft.Xna.Framework.Input.Keys", throwOnError: false);

        if (spriteBatchType == null || tex2dType == null || rectType == null ||
            vec2Type == null || colorType == null || keysType == null)
        {
            return false;
        }

        s_kbIsKeyDownMethod = s_mainKeyStateField.FieldType.GetMethod("IsKeyDown", BFI, null, new[] { keysType }, null);
        s_keyToggle = TryParseEnum(keysType, "F10");
        s_keyEscape = TryParseEnum(keysType, "Escape");
        s_keyEnter = TryParseEnum(keysType, "Enter");
        s_keyShiftLeft = TryParseEnum(keysType, "LeftShift");
        s_keyShiftRight = TryParseEnum(keysType, "RightShift");
        s_keyCtrlLeft = TryParseEnum(keysType, "LeftControl");
        s_keyCtrlRight = TryParseEnum(keysType, "RightControl");
        s_keyCmdLeft = TryParseEnum(keysType, "LeftWindows");
        s_keyCmdRight = TryParseEnum(keysType, "RightWindows");
        s_keyA = TryParseEnum(keysType, "A");
        s_keyF = TryParseEnum(keysType, "F");
        s_keyU = TryParseEnum(keysType, "U");
        s_keyBack = TryParseEnum(keysType, "Back");
        s_keyDelete = TryParseEnum(keysType, "Delete");
        s_keyD1 = TryParseEnum(keysType, "D1");
        s_keyD2 = TryParseEnum(keysType, "D2");
        s_keyD3 = TryParseEnum(keysType, "D3");
        s_keyD4 = TryParseEnum(keysType, "D4");
        s_keyD5 = TryParseEnum(keysType, "D5");
        s_keyD6 = TryParseEnum(keysType, "D6");
        s_keyD7 = TryParseEnum(keysType, "D7");
        s_keyD8 = TryParseEnum(keysType, "D8");

        s_vec2XField = vec2Type.GetField("X", BFI);
        s_vec2YField = vec2Type.GetField("Y", BFI);
        s_vec2Ctor = vec2Type.GetConstructor(new[] { typeof(float), typeof(float) });

        s_rectXField = rectType.GetField("X", BFI);
        s_rectYField = rectType.GetField("Y", BFI);
        s_rectWField = rectType.GetField("Width", BFI);
        s_rectHField = rectType.GetField("Height", BFI);
        s_texWProp = tex2dType.GetProperty("Width", BFI);
        s_texHProp = tex2dType.GetProperty("Height", BFI);

        // PlayerInput & MouseState
        if (s_playerInputType != null)
        {
            s_piMouseInfoField = s_playerInputType.GetField("MouseInfo", BF);
            s_piMouseInfoProp = s_playerInputType.GetProperty("MouseInfo", BF);
            Type? msType = s_piMouseInfoField?.FieldType ?? s_piMouseInfoProp?.PropertyType;
            if (msType != null)
            {
                s_msXProp = msType.GetProperty("X", BFI);
                s_msYProp = msType.GetProperty("Y", BFI);
                s_msXField = msType.GetField("X", BFI);
                s_msYField = msType.GetField("Y", BFI);
            }
            s_piMouseXField = s_playerInputType.GetField("MouseX", BF);
            s_piMouseXProp = s_playerInputType.GetProperty("MouseX", BF);
            s_piMouseYField = s_playerInputType.GetField("MouseY", BF);
            s_piMouseYProp = s_playerInputType.GetProperty("MouseY", BF);
            s_piScrollWheelUiField = s_playerInputType.GetField("ScrollWheelDeltaForUI", BF);
            s_piScrollWheelUiProp = s_playerInputType.GetProperty("ScrollWheelDeltaForUI", BF);
            s_piWritingTextField = s_playerInputType.GetField("WritingText", BF);
            s_piWritingTextProp = s_playerInputType.GetProperty("WritingText", BF);
            s_piLockScrollMethod = s_playerInputType.GetMethod("LockVanillaMouseScroll", BF, null, new[] { typeof(string) }, null);
        }

        // Type-matched Assets (Asset<Texture2D> vs Asset<DynamicSpriteFont>)
        s_magicPixelField = texAssetsType.GetField("MagicPixel", BF);
        s_itemTexArrayField = texAssetsType.GetField("Item", BF);
        s_buffTexArrayField = texAssetsType.GetField("Buff", BF);
        s_mouseTextFontField = fontAssetsType.GetField("MouseText", BF);
        if (s_magicPixelField == null || s_mouseTextFontField == null) return false;

        s_texAssetValueProp = s_magicPixelField.FieldType.GetProperty("Value", BFI);
        s_texAssetIsLoadedProp = s_magicPixelField.FieldType.GetProperty("IsLoaded", BFI);

        Type? itemAssetElemType = s_itemTexArrayField?.FieldType.GetElementType();
        s_itemAssetValueProp = itemAssetElemType?.GetProperty("Value", BFI) ?? s_texAssetValueProp;
        s_itemAssetIsLoadedProp = itemAssetElemType?.GetProperty("IsLoaded", BFI) ?? s_texAssetIsLoadedProp;

        Type? buffAssetElemType = s_buffTexArrayField?.FieldType.GetElementType();
        s_buffAssetValueProp = buffAssetElemType?.GetProperty("Value", BFI) ?? s_texAssetValueProp;
        s_buffAssetIsLoadedProp = buffAssetElemType?.GetProperty("IsLoaded", BFI) ?? s_texAssetIsLoadedProp;

        s_fontAssetValueProp = s_mouseTextFontField.FieldType.GetProperty("Value", BFI);
        s_fontAssetIsLoadedProp = s_mouseTextFontField.FieldType.GetProperty("IsLoaded", BFI);

        if (s_texAssetValueProp == null || s_fontAssetValueProp == null) return false;

        s_drawAnimGetFrameMethod = drawAnimType?.GetMethod("GetFrame", BFI, null, new[] { tex2dType, typeof(int) }, null);

        Type? dynFontType = s_mouseTextFontField.FieldType.IsGenericType
            ? s_mouseTextFontField.FieldType.GetGenericArguments()[0]
            : null;
        if (dynFontType == null) return false;

        // Player members
        s_plMouseInterfaceField = s_playerType.GetField("mouseInterface", BFI);
        s_plInventoryField = s_playerType.GetField("inventory", BFI);
        s_plSelectedItemField = s_playerType.GetField("selectedItem", BFI);
        s_plHeldItemProp = s_playerType.GetProperty("HeldItem", BFI);
        s_plCenterProp = s_playerType.GetProperty("Center", BFI);
        s_plPositionField = s_playerType.GetField("position", BFI | BindingFlags.FlattenHierarchy);
        s_plVelocityField = s_playerType.GetField("velocity", BFI | BindingFlags.FlattenHierarchy);
        s_plWidthField = s_playerType.GetField("width", BFI | BindingFlags.FlattenHierarchy);
        s_plHeightField = s_playerType.GetField("height", BFI | BindingFlags.FlattenHierarchy);
        s_plStatLifeField = s_playerType.GetField("statLife", BFI);
        s_plStatLifeMax2Field = s_playerType.GetField("statLifeMax2", BFI);
        s_plStatManaField = s_playerType.GetField("statMana", BFI);
        s_plStatManaMax2Field = s_playerType.GetField("statManaMax2", BFI);
        s_plImmuneField = s_playerType.GetField("immune", BFI);
        s_plImmuneTimeField = s_playerType.GetField("immuneTime", BFI);
        s_plNoFallDmgField = s_playerType.GetField("noFallDmg", BFI);
        s_plFallStartField = s_playerType.GetField("fallStart", BFI);
        s_plFallStart2Field = s_playerType.GetField("fallStart2", BFI);
        s_plBreathField = s_playerType.GetField("breath", BFI);
        s_plBreathMaxField = s_playerType.GetField("breathMax", BFI);
        s_plWingTimeField = s_playerType.GetField("wingTime", BFI);
        s_plWingTimeMaxField = s_playerType.GetField("wingTimeMax", BFI);
        s_plRocketTimeField = s_playerType.GetField("rocketTime", BFI);
        s_plRocketTimeMaxField = s_playerType.GetField("rocketTimeMax", BFI);
        s_plMoveSpeedField = s_playerType.GetField("moveSpeed", BFI);
        s_plMaxRunSpeedField = s_playerType.GetField("maxRunSpeed", BFI);
        s_plAccRunSpeedField = s_playerType.GetField("accRunSpeed", BFI);
        s_plRunAccelField = s_playerType.GetField("runAcceleration", BFI);
        s_plBuffTypeField = s_playerType.GetField("buffType", BFI);
        s_plCtrlUpField = s_playerType.GetField("controlUp", BFI);
        s_plCtrlDownField = s_playerType.GetField("controlDown", BFI);
        s_plCtrlLeftField = s_playerType.GetField("controlLeft", BFI);
        s_plCtrlRightField = s_playerType.GetField("controlRight", BFI);
        s_plSpawnXField = s_playerType.GetField("SpawnX", BFI);
        s_plSpawnYField = s_playerType.GetField("SpawnY", BFI);
        s_plDeadField = s_playerType.GetField("dead", BFI);
        s_plRespawnTimerField = s_playerType.GetField("respawnTimer", BFI);
        s_plLastDeathPosField = s_playerType.GetField("lastDeathPostion", BFI) ?? s_playerType.GetField("lastDeathPosition", BFI);
        s_plShowLastDeathField = s_playerType.GetField("showLastDeath", BFI);
        s_plNightVisionField = s_playerType.GetField("nightVision", BFI);
        s_plFindTreasureField = s_playerType.GetField("findTreasure", BFI);
        s_plDetectCreatureField = s_playerType.GetField("detectCreature", BFI);
        s_plDangerSenseField = s_playerType.GetField("dangerSense", BFI);
        s_plBiomeSightField = s_playerType.GetField("biomeSight", BFI);
        s_plNoKnockbackField = s_playerType.GetField("noKnockback", BFI);
        s_plTileRangeXField = s_playerType.GetField("tileRangeX", BF);
        s_plTileRangeYField = s_playerType.GetField("tileRangeY", BF);
        s_plBlockRangeField = s_playerType.GetField("blockRange", BFI);
        s_plTileSpeedField = s_playerType.GetField("tileSpeed", BFI);
        s_plWallSpeedField = s_playerType.GetField("wallSpeed", BFI);
        s_plPickSpeedField = s_playerType.GetField("pickSpeed", BFI);
        s_plDelBuffMethod = s_playerType.GetMethod("DelBuff", BFI, null, new[] { typeof(int) }, null);
        s_plAddBuffMethod = FindMethodByPrefix(s_playerType, "AddBuff", BFI, typeof(int), typeof(int));
        s_plTeleportMethod = FindMethodByPrefix(s_playerType, "Teleport", BFI, vec2Type);
        s_plGetSourceMiscMethod =
            s_playerType.GetMethod("GetSource_Misc", BFI | BindingFlags.FlattenHierarchy, null, new[] { typeof(string) }, null)
            ?? s_playerType.GetMethod("GetSource_FromThis", BFI | BindingFlags.FlattenHierarchy, null, new[] { typeof(string) }, null);
        s_entityNaturalSourceMethod = s_entityType?.GetMethod("GetSource_NaturalSpawn", BF, null, Type.EmptyTypes, null);

        // Item / NPC / Proj / Loaders
        s_itemTypeField = s_itemType.GetField("type", BFI);
        s_itemStackField = s_itemType.GetField("stack", BFI);
        s_itemMaxStackField = s_itemType.GetField("maxStack", BFI);
        s_itemPrefixField = s_itemType.GetField("prefix", BFI);
        s_itemDamageField = s_itemType.GetField("damage", BFI);
        s_itemCritField = s_itemType.GetField("crit", BFI);
        s_itemDefenseField = s_itemType.GetField("defense", BFI);
        s_itemRareField = s_itemType.GetField("rare", BFI);
        s_itemPickField = s_itemType.GetField("pick", BFI);
        s_itemAxeField = s_itemType.GetField("axe", BFI);
        s_itemHammerField = s_itemType.GetField("hammer", BFI);
        s_itemHealLifeField = s_itemType.GetField("healLife", BFI);
        s_itemHealManaField = s_itemType.GetField("healMana", BFI);
        s_itemAccessoryField = s_itemType.GetField("accessory", BFI);
        s_itemConsumableField = s_itemType.GetField("consumable", BFI);
        s_itemMaterialField = s_itemType.GetField("material", BFI);
        s_itemVanityField = s_itemType.GetField("vanity", BFI);
        s_itemAmmoField = s_itemType.GetField("ammo", BFI);
        s_itemCreateTileField = s_itemType.GetField("createTile", BFI);
        s_itemPlaceStyleField = s_itemType.GetField("placeStyle", BFI);
        s_itemCreateWallField = s_itemType.GetField("createWall", BFI);
        s_itemHeadSlotField = s_itemType.GetField("headSlot", BFI);
        s_itemBodySlotField = s_itemType.GetField("bodySlot", BFI);
        s_itemLegSlotField = s_itemType.GetField("legSlot", BFI);
        s_itemIsAirProp = s_itemType.GetProperty("IsAir", BFI);
        s_itemSetDefaultsMethod = FindMethodByPrefix(s_itemType, "SetDefaults", BFI, typeof(int));
        s_itemPrefixMethod = FindMethodByPrefix(s_itemType, "Prefix", BFI, typeof(int));
        s_itemTurnToAirMethod = FindMethodByPrefix(s_itemType, "TurnToAir", BFI);
        s_itemCloneMethod = s_itemType.GetMethod("Clone", BFI, null, Type.EmptyTypes, null);
        s_entityActiveField = s_itemType.GetField("active", BFI | BindingFlags.FlattenHierarchy)
            ?? s_entityType?.GetField("active", BFI);

        if (s_npcType != null)
        {
            s_npcActiveField = s_npcType.GetField("active", BFI | BindingFlags.FlattenHierarchy);
            s_npcFriendlyField = s_npcType.GetField("friendly", BFI);
            s_npcTownField = s_npcType.GetField("townNPC", BFI);
            s_npcLifeField = s_npcType.GetField("life", BFI);
            s_npcLifeMaxField = s_npcType.GetField("lifeMax", BFI);
            s_npcBossField = s_npcType.GetField("boss", BFI);
            s_npcStrikeKillMethod = s_npcType.GetMethod("StrikeInstantKill", BFI, null, Type.EmptyTypes, null);
            s_npcNewNpcMethod = s_npcType.GetMethods(BF)
                .Where(m => m.Name == "NewNPC")
                .Where(m =>
                {
                    ParameterInfo[] ps = m.GetParameters();
                    return ps.Length >= 4 &&
                           ps[1].ParameterType == typeof(int) &&
                           ps[2].ParameterType == typeof(int) &&
                           ps[3].ParameterType == typeof(int);
                })
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault();
        }

        if (s_projType != null)
        {
            s_projActiveField = s_projType.GetField("active", BFI | BindingFlags.FlattenHierarchy);
        }

        s_langGetItemNameMethod = FindMethodByPrefix(s_langType, "GetItemNameValue", BF, typeof(int));
        s_langGetNpcNameMethod = FindMethodByPrefix(s_langType, "GetNPCNameValue", BF, typeof(int));
        s_langGetBuffNameMethod = FindMethodByPrefix(s_langType, "GetBuffName", BF, typeof(int));

        s_itemCountProp = s_itemLoaderType?.GetProperty("ItemCount", BF);
        s_itemCountField = s_itemLoaderType?.GetField("ItemCount", BF);
        s_getModItemMethod = s_itemLoaderType?.GetMethod("GetItem", BF, null, new[] { typeof(int) }, null);
        s_npcCountProp = s_npcLoaderType?.GetProperty("NPCCount", BF);
        s_npcCountField = s_npcLoaderType?.GetField("NPCCount", BF);
        s_getModNpcMethod = s_npcLoaderType?.GetMethod("GetNPC", BF, null, new[] { typeof(int) }, null);
        s_buffCountProp = s_buffLoaderType?.GetProperty("BuffCount", BF);
        s_buffCountField = s_buffLoaderType?.GetField("BuffCount", BF);
        s_getModBuffMethod = s_buffLoaderType?.GetMethod("GetBuff", BF, null, new[] { typeof(int) }, null);

        s_samplesItemsByTypeField = s_contentSamplesType?.GetField("ItemsByType", BF);
        s_samplesNpcsByNetIdField = s_contentSamplesType?.GetField("NpcsByNetId", BF);
        s_npcSetBossBestiaryField = s_npcIdSetsType?.GetField("ShouldBeCountedAsBossForBestiary", BF);

        s_netSendDataMethod = s_netMessageType?.GetMethods(BF)
            .Where(m => m.Name == "SendData")
            .Where(m =>
            {
                ParameterInfo[] ps = m.GetParameters();
                return ps.Length >= 7 && ps[0].ParameterType == typeof(int) && ps[4].ParameterType == typeof(int);
            })
            .OrderBy(m => m.GetParameters().Length)
            .FirstOrDefault();

        if (s_soundEngineType != null && s_soundIdType != null)
        {
            s_soundGrabValue = s_soundIdType.GetField("Grab", BF)?.GetValue(null);
            if (s_soundGrabValue != null)
            {
                s_soundPlayMethod = s_soundEngineType.GetMethods(BF)
                    .Where(m => m.Name == "PlaySound" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType.Name.Contains("SoundStyle"))
                    .OrderBy(m => m.GetParameters().Length)
                    .FirstOrDefault();
            }
        }

        if (s_sandstormType != null)
        {
            s_sandHappeningProp = s_sandstormType.GetProperty("Happening", BF);
            s_sandHappeningField = s_sandstormType.GetField("Happening", BF);
            s_sandStartMethod = s_sandstormType.GetMethod("StartSandstorm", BF, null, Type.EmptyTypes, null);
            s_sandStopMethod = s_sandstormType.GetMethod("StopSandstorm", BF, null, Type.EmptyTypes, null);
        }

        ResolveItemEditorHandles(s_itemType);
        ResolvePersistenceHandles(tml);
        ResolveBuilderHandles(tml);
        ResolveTilePlacerHandles(tml);

        CompileFastRenderDelegates(spriteBatchType, tex2dType, rectType, vec2Type, colorType, spriteFxType, dynFontType, log);
        return s_drawRectFn != null && s_drawTextFn != null;
    }

    private static void CompileFastRenderDelegates(
        Type spriteBatchType,
        Type tex2dType,
        Type rectType,
        Type vec2Type,
        Type colorType,
        Type? spriteFxType,
        Type dynFontType,
        Action<string> log)
    {
        ConstructorInfo? rectCtor = rectType.GetConstructor(new[] { typeof(int), typeof(int), typeof(int), typeof(int) });
        PropertyInfo? packedValueProp = colorType.GetProperty("PackedValue", BindingFlags.Public | BindingFlags.Instance);
        MethodInfo? sbDrawRect = spriteBatchType.GetMethod("Draw", new[] { tex2dType, rectType, colorType });
        MethodInfo? sbDrawSrcDest = spriteBatchType.GetMethod("Draw", new[] { tex2dType, rectType, typeof(Nullable<>).MakeGenericType(rectType), colorType });

        if (rectCtor == null || packedValueProp == null || sbDrawRect == null)
        {
            log("[DebugMenu] Warning: SpriteBatch.Draw / Rectangle / Color members missing.");
            return;
        }

        if (sbDrawSrcDest != null)
        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var texP = Expression.Parameter(typeof(object), "tex");
            var dx = Expression.Parameter(typeof(int), "dx");
            var dy = Expression.Parameter(typeof(int), "dy");
            var dw = Expression.Parameter(typeof(int), "dw");
            var dh = Expression.Parameter(typeof(int), "dh");
            var sx = Expression.Parameter(typeof(int), "sx");
            var sy = Expression.Parameter(typeof(int), "sy");
            var sw = Expression.Parameter(typeof(int), "sw");
            var sh = Expression.Parameter(typeof(int), "sh");
            var colP = Expression.Parameter(typeof(uint), "packed");

            var colVar = Expression.Variable(colorType, "col");
            var destRect = Expression.New(rectCtor, dx, dy, dw, dh);
            Type nullableRectType = typeof(Nullable<>).MakeGenericType(rectType);
            ConstructorInfo? nullableRectCtor = nullableRectType.GetConstructor(new[] { rectType });
            Expression srcNullable = nullableRectCtor != null
                ? Expression.Condition(
                    Expression.GreaterThan(sw, Expression.Constant(0)),
                    Expression.New(nullableRectCtor, Expression.New(rectCtor, sx, sy, sw, sh)),
                    Expression.Default(nullableRectType))
                : Expression.Default(nullableRectType);

            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    Expression.Convert(sbP, spriteBatchType),
                    sbDrawSrcDest,
                    Expression.Convert(texP, tex2dType),
                    destRect,
                    srcNullable,
                    colVar)
            );
            s_drawTexSrcDestFn = Expression.Lambda<Action<object, object, int, int, int, int, int, int, int, int, uint>>(
                block, sbP, texP, dx, dy, dw, dh, sx, sy, sw, sh, colP
            ).Compile();
        }

        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var xP = Expression.Parameter(typeof(int), "x");
            var yP = Expression.Parameter(typeof(int), "y");
            var wP = Expression.Parameter(typeof(int), "w");
            var hP = Expression.Parameter(typeof(int), "h");
            var colP = Expression.Parameter(typeof(uint), "packed");

            MethodInfo? getPixel = typeof(IosDebugMenu).GetMethod(nameof(GetMagicPixelObject), BindingFlags.NonPublic | BindingFlags.Static);
            var colVar = Expression.Variable(colorType, "col");
            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    Expression.Convert(sbP, spriteBatchType),
                    sbDrawRect,
                    Expression.Convert(Expression.Call(getPixel!), tex2dType),
                    Expression.New(rectCtor, xP, yP, wP, hP),
                    colVar)
            );
            s_drawRectFn = Expression.Lambda<Action<object, int, int, int, int, uint>>(
                block, sbP, xP, yP, wP, hP, colP
            ).Compile();
        }

        Type? fontExtType = dynFontType.Assembly.GetType("ReLogic.Graphics.DynamicSpriteFontExtensionMethods", throwOnError: false);
        MethodInfo? drawString10 = (spriteFxType != null && fontExtType != null)
            ? fontExtType.GetMethod("DrawString", BindingFlags.Public | BindingFlags.Static, null,
                new[] { spriteBatchType, dynFontType, typeof(string), vec2Type, colorType, typeof(float), vec2Type, typeof(float), spriteFxType, typeof(float) }, null)
            : null;
        MethodInfo? drawString5 = fontExtType?.GetMethod("DrawString", BindingFlags.Public | BindingFlags.Static, null,
            new[] { spriteBatchType, dynFontType, typeof(string), vec2Type, colorType }, null);

        if (drawString10 != null && s_vec2Ctor != null)
        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var fontP = Expression.Parameter(typeof(object), "font");
            var textP = Expression.Parameter(typeof(string), "text");
            var xP = Expression.Parameter(typeof(float), "x");
            var yP = Expression.Parameter(typeof(float), "y");
            var colP = Expression.Parameter(typeof(uint), "packed");
            var scaleP = Expression.Parameter(typeof(float), "scale");

            var colVar = Expression.Variable(colorType, "col");
            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    drawString10,
                    Expression.Convert(sbP, spriteBatchType),
                    Expression.Convert(fontP, dynFontType),
                    textP,
                    Expression.New(s_vec2Ctor, xP, yP),
                    colVar,
                    Expression.Constant(0f),
                    Expression.Default(vec2Type),
                    scaleP,
                    Expression.Constant(Enum.ToObject(spriteFxType!, 0), spriteFxType!),
                    Expression.Constant(0f)
                )
            );
            s_drawTextFn = Expression.Lambda<Action<object, object, string, float, float, uint, float>>(
                block, sbP, fontP, textP, xP, yP, colP, scaleP
            ).Compile();
        }
        else if (drawString5 != null && s_vec2Ctor != null)
        {
            var sbP = Expression.Parameter(typeof(object), "sb");
            var fontP = Expression.Parameter(typeof(object), "font");
            var textP = Expression.Parameter(typeof(string), "text");
            var xP = Expression.Parameter(typeof(float), "x");
            var yP = Expression.Parameter(typeof(float), "y");
            var colP = Expression.Parameter(typeof(uint), "packed");
            var scaleP = Expression.Parameter(typeof(float), "scale");

            var colVar = Expression.Variable(colorType, "col");
            var block = Expression.Block(
                new[] { colVar },
                Expression.Assign(colVar, Expression.Default(colorType)),
                Expression.Assign(Expression.Property(colVar, packedValueProp), colP),
                Expression.Call(
                    drawString5,
                    Expression.Convert(sbP, spriteBatchType),
                    Expression.Convert(fontP, dynFontType),
                    textP,
                    Expression.New(s_vec2Ctor, xP, yP),
                    colVar
                )
            );
            s_drawTextFn = Expression.Lambda<Action<object, object, string, float, float, uint, float>>(
                block, sbP, fontP, textP, xP, yP, colP, scaleP
            ).Compile();
        }

        MethodInfo? measureStr = dynFontType.GetMethod("MeasureString", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);
        if (measureStr != null && s_vec2XField != null)
        {
            var fontP = Expression.Parameter(typeof(object), "font");
            var textP = Expression.Parameter(typeof(string), "text");
            var call = Expression.Call(Expression.Convert(fontP, dynFontType), measureStr, textP);
            s_measureTextWidthFn = Expression.Lambda<Func<object, string, float>>(
                Expression.Field(call, s_vec2XField), fontP, textP
            ).Compile();
        }
    }

    private static object? InvokeWithDefaults(MethodInfo? method, object? instance, params object?[] leadingArgs)
    {
        if (method == null) return null;
        ParameterInfo[] ps = method.GetParameters();
        object?[] args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            if (i < leadingArgs.Length)
            {
                args[i] = leadingArgs[i];
            }
            else
            {
                args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
            }
        }
        return method.Invoke(instance, args);
    }

    private static object GetMagicPixelObject()
    {
        if (s_cachedMagicPixelTex != null) return s_cachedMagicPixelTex;
        object? asset = s_magicPixelField?.GetValue(null);
        if (asset == null) return null!;
        if (s_texAssetIsLoadedProp != null && !(bool)(s_texAssetIsLoadedProp.GetValue(asset) ?? false))
        {
            return null!;
        }
        s_cachedMagicPixelTex = s_texAssetValueProp?.GetValue(asset);
        return s_cachedMagicPixelTex!;
    }

    private static object? GetMouseFont()
    {
        if (s_cachedFont != null) return s_cachedFont;
        object? asset = s_mouseTextFontField?.GetValue(null);
        if (asset == null) return null;
        if (s_fontAssetIsLoadedProp != null && !(bool)(s_fontAssetIsLoadedProp.GetValue(asset) ?? false))
        {
            return null;
        }
        s_cachedFont = s_fontAssetValueProp?.GetValue(asset);
        return s_cachedFont;
    }

    // =========================================================================
    // Hotkeys, Shortcuts & Active Cheat Tick
    // =========================================================================
    private static bool IsMultiplayer()
    {
        int netMode = (int)(s_mainNetModeField?.GetValue(null) ?? 0);
        return netMode != 0;
    }

    private static bool IsGameMenu() => (bool)(s_mainGameMenuField?.GetValue(null) ?? true);
    private static bool IsGamePaused() => (bool)(s_mainGamePausedField?.GetValue(null) ?? false);
    private static bool IsDrawingChat() => (bool)(s_mainDrawingChatField?.GetValue(null) ?? false);

    private static bool IsKeyDown(object? key)
    {
        if (key == null || s_mainKeyStateField == null || s_kbIsKeyDownMethod == null) return false;
        object? ks = s_mainKeyStateField.GetValue(null);
        if (ks == null) return false;
        return (bool)(s_kbIsKeyDownMethod.Invoke(ks, new[] { key }) ?? false);
    }

    private static bool IsCtrlOrCmdDown()
        => IsKeyDown(s_keyCtrlLeft) || IsKeyDown(s_keyCtrlRight) || IsKeyDown(s_keyCmdLeft) || IsKeyDown(s_keyCmdRight);

    private static bool IsShiftDown()
        => IsKeyDown(s_keyShiftLeft) || IsKeyDown(s_keyShiftRight);

    private static bool IsAnyTextInputFocused() => s_searchFocused || IsEditorFieldFocused();

    private static void UnfocusAllTextInputs()
    {
        s_searchFocused = false;
        s_searchSelectAll = false;
        CancelEditorFieldFocus();
    }

    private static void PollHotkeys()
    {
        if (IsGameMenu())
        {
            s_visible = false;
            UnfocusAllTextInputs();
            s_dragging = false;
            s_resizing = false;
            s_draggingScroll = false;
            s_pendingCursorTeleport = false;
            ClearBuilderState();
            ClearTilePlacerState();
            s_lastDrawMx = -1;
            s_lastDrawMy = -1;
            s_prevToggleDown = IsKeyDown(s_keyToggle);
            s_prevEscapeDown = IsKeyDown(s_keyEscape);
            s_prevEnterDown = IsKeyDown(s_keyEnter);
            return;
        }

        bool toggleDown = IsKeyDown(s_keyToggle);
        bool escapeDown = IsKeyDown(s_keyEscape);

        // F10 toggles menu anywhere in-world (unless actively typing in vanilla chat)
        if (toggleDown && !s_prevToggleDown && !IsDrawingChat())
        {
            s_pendingCursorTeleport = false;
            s_visible = !s_visible;
            if (!s_visible)
            {
                UnfocusAllTextInputs();
                s_dragging = false;
                s_resizing = false;
                s_draggingScroll = false;
            }
        }

        if (escapeDown && !s_prevEscapeDown)
        {
            if (s_pendingCursorTeleport)
            {
                s_pendingCursorTeleport = false;
                SetToast("Click-Teleport cancelled");
            }
            else if (IsTilePlacerToolActive() && !s_visible)
            {
                ClearTilePlacerState();
                SetToast("Tile Placer deactivated");
            }
            else if (IsBuilderToolActive() && !s_visible)
            {
                ClearBuilderState();
                SetToast("Builder tool deactivated");
            }
            else if (s_visible)
            {
                if (IsAnyTextInputFocused())
                {
                    UnfocusAllTextInputs();
                }
                else
                {
                    s_visible = false;
                    s_dragging = false;
                    s_resizing = false;
                    s_draggingScroll = false;
                }
            }
        }

        // Ctrl+1..8 tab switch & Ctrl+F focus search while menu is open
        if (s_visible && IsCtrlOrCmdDown())
        {
            bool d1 = IsKeyDown(s_keyD1);
            bool d2 = IsKeyDown(s_keyD2);
            bool d3 = IsKeyDown(s_keyD3);
            bool d4 = IsKeyDown(s_keyD4);
            bool d5 = IsKeyDown(s_keyD5);
            bool d6 = IsKeyDown(s_keyD6);
            bool d7 = IsKeyDown(s_keyD7);
            bool d8 = IsKeyDown(s_keyD8);
            bool f = IsKeyDown(s_keyF);

            if (d1 && !s_prevD1Down) SwitchTab(DebugTab.Items);
            else if (d2 && !s_prevD2Down) SwitchTab(DebugTab.Editor);
            else if (d3 && !s_prevD3Down) SwitchTab(DebugTab.Build);
            else if (d4 && !s_prevD4Down) SwitchTab(DebugTab.Tiles);
            else if (d5 && !s_prevD5Down) SwitchTab(DebugTab.Player);
            else if (d6 && !s_prevD6Down) SwitchTab(DebugTab.World);
            else if (d7 && !s_prevD7Down) SwitchTab(DebugTab.Npcs);
            else if (d8 && !s_prevD8Down) SwitchTab(DebugTab.Buffs);
            else if (f && !s_prevFDown)
            {
                CancelEditorFieldFocus();
                if (s_tab != DebugTab.Items && s_tab != DebugTab.Tiles && s_tab != DebugTab.Npcs && s_tab != DebugTab.Buffs)
                {
                    s_tab = DebugTab.Items;
                }
                s_searchFocused = true;
                s_searchSelectAll = GetActiveSearchText().Length > 0;
            }

            s_prevD1Down = d1;
            s_prevD2Down = d2;
            s_prevD3Down = d3;
            s_prevD4Down = d4;
            s_prevD5Down = d5;
            s_prevD6Down = d6;
            s_prevD7Down = d7;
            s_prevD8Down = d8;
            s_prevFDown = f;
        }
        else
        {
            s_prevD1Down = false;
            s_prevD2Down = false;
            s_prevD3Down = false;
            s_prevD4Down = false;
            s_prevD5Down = false;
            s_prevD6Down = false;
            s_prevD7Down = false;
            s_prevD8Down = false;
            s_prevFDown = false;
        }

        s_prevToggleDown = toggleDown;
        s_prevEscapeDown = escapeDown;
    }

    private static void SwitchTab(DebugTab tab)
    {
        s_tab = tab;
        UnfocusAllTextInputs();
        s_draggingScroll = false;
    }

    private static void PreUpdateInputBlock()
    {
        if (IsGameMenu()) return;

        try
        {
            object? player = s_mainLocalPlayerProp?.GetValue(null);
            if (player == null) return;

            if (s_godMode)
            {
                s_plImmuneField?.SetValue(player, true);
                s_plImmuneTimeField?.SetValue(player, 10);
                s_plNoFallDmgField?.SetValue(player, true);
            }

            if (s_pendingCursorTeleport || ((IsBuilderToolActive() || IsTilePlacerToolActive()) && !s_visible))
            {
                s_plMouseInterfaceField?.SetValue(player, true);
            }

            if (!s_visible) return;

            (int mx, int my) = GetPreUpdateUiMouse();
            bool inside = s_winX >= 0 && mx >= s_winX && mx <= s_winX + s_winW && my >= s_winY && my <= s_winY + s_winH;
            if (inside || s_dragging || s_resizing || s_draggingScroll || IsAnyTextInputFocused())
            {
                s_plMouseInterfaceField?.SetValue(player, true);
                s_piLockScrollMethod?.Invoke(null, new object?[] { "IosDebugMenu" });
            }

            if (IsAnyTextInputFocused())
            {
                if (s_piWritingTextProp != null) s_piWritingTextProp.SetValue(null, true);
                else s_piWritingTextField?.SetValue(null, true);
            }
        }
        catch
        {
            // Keep pre-update fault-tolerant
        }
    }

    /// <summary>
    /// Runs inside PlayerLoader.PostUpdateRunSpeeds(Player): AFTER Player.ResetEffects() & UpdateEquips(),
    /// and BEFORE ItemCheck(), tile interaction range checks, and movement. This ensures Infinite Reach,
    /// Fast Build/Mine, All Senses, No Knockback, and Move Speed Boost work reliably in BOTH SP & MP.
    /// </summary>
    public static void OnPostUpdateRunSpeeds(object? playerObj)
    {
        try
        {
            if (playerObj == null || IsGameMenu()) return;
            object? localPlayer = s_mainLocalPlayerProp?.GetValue(null);
            if (!ReferenceEquals(playerObj, localPlayer)) return;

            if (s_infReach)
            {
                s_plTileRangeXField?.SetValue(null, 65);
                s_plTileRangeYField?.SetValue(null, 65);
                if (s_plBlockRangeField != null)
                {
                    int cur = (int)(s_plBlockRangeField.GetValue(playerObj) ?? 0);
                    s_plBlockRangeField.SetValue(playerObj, Math.Max(cur, 65));
                }
            }

            if (s_fastBuildMine)
            {
                if (s_plTileSpeedField != null)
                {
                    float cur = Convert.ToSingle(s_plTileSpeedField.GetValue(playerObj) ?? 1f);
                    s_plTileSpeedField.SetValue(playerObj, Math.Max(cur, 5f));
                }
                if (s_plWallSpeedField != null)
                {
                    float cur = Convert.ToSingle(s_plWallSpeedField.GetValue(playerObj) ?? 1f);
                    s_plWallSpeedField.SetValue(playerObj, Math.Max(cur, 5f));
                }
                if (s_plPickSpeedField != null)
                {
                    float cur = Convert.ToSingle(s_plPickSpeedField.GetValue(playerObj) ?? 1f);
                    s_plPickSpeedField.SetValue(playerObj, Math.Min(cur, 0.12f));
                }
            }

            if (s_allSenses)
            {
                s_plNightVisionField?.SetValue(playerObj, true);
                s_plFindTreasureField?.SetValue(playerObj, true);
                s_plDetectCreatureField?.SetValue(playerObj, true);
                s_plDangerSenseField?.SetValue(playerObj, true);
                s_plBiomeSightField?.SetValue(playerObj, true);
            }

            if (s_noKnockback)
            {
                s_plNoKnockbackField?.SetValue(playerObj, true);
            }

            if (s_speedMult > 1)
            {
                float factor = s_speedMult switch
                {
                    2 => 1.75f,
                    3 => 2.50f,
                    _ => 3.75f,
                };

                if (s_plMaxRunSpeedField != null)
                {
                    float v = Convert.ToSingle(s_plMaxRunSpeedField.GetValue(playerObj) ?? 3f);
                    s_plMaxRunSpeedField.SetValue(playerObj, Math.Max(3f, v) * factor);
                }
                if (s_plAccRunSpeedField != null)
                {
                    float v = Convert.ToSingle(s_plAccRunSpeedField.GetValue(playerObj) ?? 3f);
                    s_plAccRunSpeedField.SetValue(playerObj, Math.Max(3f, v) * factor);
                }
                if (s_plRunAccelField != null)
                {
                    float v = Convert.ToSingle(s_plRunAccelField.GetValue(playerObj) ?? 0.08f);
                    s_plRunAccelField.SetValue(playerObj, Math.Max(0.12f, v) * factor);
                }
                if (s_plMoveSpeedField != null)
                {
                    float v = Convert.ToSingle(s_plMoveSpeedField.GetValue(playerObj) ?? 1f);
                    s_plMoveSpeedField.SetValue(playerObj, v * factor);
                }
            }
        }
        catch
        {
            // Keep player hook fault-tolerant
        }
    }

    private static void TickInWorld()
    {
        try
        {
            PollHotkeys();
            TickPersistence();

            if (!IsGameMenu())
            {
                ApplyActiveCheats();
            }
        }
        catch (Exception ex)
        {
            LogThrottled($"TickInWorld error: {ex.Message}");
        }
    }

    private static void ApplyActiveCheats()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;

        if (s_godMode)
        {
            s_plImmuneField?.SetValue(player, true);
            s_plImmuneTimeField?.SetValue(player, 10);
            s_plNoFallDmgField?.SetValue(player, true);
            int maxHp = (int)(s_plStatLifeMax2Field?.GetValue(player) ?? 100);
            s_plStatLifeField?.SetValue(player, maxHp);
            if (s_plBreathField != null && s_plBreathMaxField != null)
            {
                s_plBreathField.SetValue(player, s_plBreathMaxField.GetValue(player));
            }
        }

        if (s_infFlight)
        {
            if (s_plWingTimeField != null && s_plWingTimeMaxField != null)
            {
                float maxWing = Convert.ToSingle(s_plWingTimeMaxField.GetValue(player) ?? 0f);
                if (maxWing > 0f) s_plWingTimeField.SetValue(player, maxWing);
            }
            if (s_plRocketTimeField != null && s_plRocketTimeMaxField != null)
            {
                int maxRocket = (int)(s_plRocketTimeMaxField.GetValue(player) ?? 0);
                if (maxRocket > 0) s_plRocketTimeField.SetValue(player, maxRocket);
            }
        }

        if (s_infMana && s_plStatManaField != null && s_plStatManaMax2Field != null)
        {
            s_plStatManaField.SetValue(player, s_plStatManaMax2Field.GetValue(player));
        }

        if (s_infMaterials)
        {
            object? held = s_plHeldItemProp?.GetValue(player);
            if (held != null)
            {
                int cTile = (int)(s_itemCreateTileField?.GetValue(held) ?? -1);
                int cWall = (int)(s_itemCreateWallField?.GetValue(held) ?? -1);
                if (cTile >= 0 || cWall >= 0)
                {
                    int maxStk = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(held) ?? 1));
                    int curStk = (int)(s_itemStackField?.GetValue(held) ?? 0);
                    if (maxStk > 1 && curStk > 0 && curStk < Math.Min(999, maxStk))
                    {
                        s_itemStackField?.SetValue(held, maxStk);
                    }
                }
            }
        }

        if (s_instantRespawn && (bool)(s_plDeadField?.GetValue(player) ?? false))
        {
            int timer = (int)(s_plRespawnTimerField?.GetValue(player) ?? 0);
            if (timer > 1) s_plRespawnTimerField?.SetValue(player, 1);
        }

        if (s_autoClearDebuffs)
        {
            ClearPlayerDebuffsSilent(player);
        }

        if (s_noClip && s_plPositionField != null && s_plVelocityField != null && s_vec2XField != null && s_vec2YField != null)
        {
            object? pos = s_plPositionField.GetValue(player);
            if (pos != null)
            {
                float px = Convert.ToSingle(s_vec2XField.GetValue(pos));
                float py = Convert.ToSingle(s_vec2YField.GetValue(pos));
                float speed = IsShiftDown() ? 28f : 12f;

                if ((bool)(s_plCtrlUpField?.GetValue(player) ?? false)) py -= speed;
                if ((bool)(s_plCtrlDownField?.GetValue(player) ?? false)) py += speed;
                if ((bool)(s_plCtrlLeftField?.GetValue(player) ?? false)) px -= speed;
                if ((bool)(s_plCtrlRightField?.GetValue(player) ?? false)) px += speed;

                s_vec2XField.SetValue(pos, px);
                s_vec2YField.SetValue(pos, py);
                s_plPositionField.SetValue(player, pos);

                object zeroVel = s_vec2Ctor != null ? s_vec2Ctor.Invoke(new object[] { 0f, 0f }) : pos;
                s_plVelocityField.SetValue(player, zeroVel);
                s_plNoFallDmgField?.SetValue(player, true);

                int tileY = (int)(py / 16f);
                s_plFallStartField?.SetValue(player, tileY);
                s_plFallStart2Field?.SetValue(player, tileY);
            }
        }

        if (s_freezeTime)
        {
            s_mainTimeField?.SetValue(null, s_frozenTime);
            s_mainDayTimeField?.SetValue(null, s_frozenDayTime);
        }
        else if (s_timeSpeedMult > 1 && s_mainTimeField != null && s_mainDayTimeField != null)
        {
            double t = Convert.ToDouble(s_mainTimeField.GetValue(null) ?? 0.0);
            bool day = (bool)(s_mainDayTimeField.GetValue(null) ?? true);
            t += (s_timeSpeedMult - 1);
            double limit = day ? 54000.0 : 32400.0;
            if (t >= limit)
            {
                t -= limit;
                day = !day;
            }
            s_mainDayTimeField.SetValue(null, day);
            s_mainTimeField.SetValue(null, t);
        }
    }

    // =========================================================================
    // ImGui-Style Overlay Rendering (Called inside SpriteBatch Begin..End)
    // =========================================================================
    public static void DrawOverlay(object? spriteBatch)
    {
        if (spriteBatch == null || IsGameMenu()) return;

        try
        {
            if (IsGamePaused())
            {
                PollHotkeys();
            }

            bool leftDown = (bool)(s_mainMouseLeftField?.GetValue(null) ?? false);
            bool rightDown = (bool)(s_mainMouseRightField?.GetValue(null) ?? false);
            bool justLeft = leftDown && !s_prevMouseLeft;
            bool justRight = rightDown && !s_prevMouseRight;
            s_prevMouseLeft = leftDown;
            s_prevMouseRight = rightDown;

            if (!leftDown)
            {
                s_dragging = false;
                s_resizing = false;
                s_draggingScroll = false;
            }

            int screenW = (int)(s_mainScreenWField?.GetValue(null) ?? 1280);
            int screenH = (int)(s_mainScreenHField?.GetValue(null) ?? 800);
            (int mx, int my) = GetUiMouseInDraw();

            if (s_pendingCursorTeleport)
            {
                int bannerW = 470;
                int bx = Math.Max(8, (screenW - bannerW) / 2);
                int by = 18;
                DrawFilledRect(spriteBatch, bx, by, bannerW, 28, ColTitleBg);
                DrawBorder(spriteBatch, bx, by, bannerW, 28, ColAccent);
                DrawTextCentered(spriteBatch, "Click-Teleport Armed - Click anywhere to teleport (Esc to cancel)", bx, by, bannerW, 28, ColText, 0.75f);

                if (justLeft)
                {
                    s_mainMouseLeftRelField?.SetValue(null, false);
                    ExecuteTeleportToCursor();
                    s_pendingCursorTeleport = false;
                }
                return;
            }

            // World-space Tile Placer / Builder Brush / Box overlay (active when main menu is closed)
            if (!s_visible)
            {
                if (IsTilePlacerToolActive())
                {
                    DrawTilePlacerWorldOverlay(spriteBatch, screenW, screenH, mx, my, leftDown, justLeft, justRight);
                }
                else if (IsBuilderToolActive())
                {
                    DrawBuilderWorldOverlay(spriteBatch, screenW, screenH, mx, my, leftDown, justLeft, justRight);
                }
                return;
            }

            s_hoverItem = null;

            if (s_winX < 0 || s_winY < 0)
            {
                s_winW = Math.Clamp(s_winW, MinWinW, Math.Max(MinWinW, screenW - 24));
                s_winH = Math.Clamp(s_winH, MinWinH, Math.Max(MinWinH, screenH - 24));
                s_winX = Math.Max(8, (screenW - s_winW) / 2);
                s_winY = Math.Max(8, (screenH - s_winH) / 2);
            }

            // Resize grip (bottom-right 18x18)
            bool inResizeGrip = mx >= s_winX + s_winW - 18 && mx <= s_winX + s_winW &&
                                my >= s_winY + s_winH - 18 && my <= s_winY + s_winH;
            if (justLeft && inResizeGrip)
            {
                s_resizing = true;
                s_resizeStartW = s_winW;
                s_resizeStartH = s_winH;
                s_resizeStartMx = mx;
                s_resizeStartMy = my;
            }
            if (s_resizing)
            {
                int maxW = Math.Max(MinWinW, screenW - s_winX - 4);
                int maxH = Math.Max(MinWinH, screenH - s_winY - 4);
                s_winW = Math.Clamp(s_resizeStartW + (mx - s_resizeStartMx), MinWinW, maxW);
                s_winH = Math.Clamp(s_resizeStartH + (my - s_resizeStartMy), MinWinH, maxH);
            }

            // Title-bar dragging
            bool inTitle = !s_resizing && mx >= s_winX && mx <= s_winX + s_winW - 34 && my >= s_winY && my <= s_winY + TitleH;
            if (justLeft && inTitle)
            {
                s_dragging = true;
                s_dragOffsetX = mx - s_winX;
                s_dragOffsetY = my - s_winY;
            }
            if (s_dragging)
            {
                s_winX = mx - s_dragOffsetX;
                s_winY = my - s_dragOffsetY;
            }

            s_winW = Math.Clamp(s_winW, MinWinW, Math.Max(MinWinW, screenW - 8));
            s_winH = Math.Clamp(s_winH, MinWinH, Math.Max(MinWinH, screenH - 8));
            s_winX = Math.Clamp(s_winX, 4, Math.Max(4, screenW - s_winW - 4));
            s_winY = Math.Clamp(s_winY, 4, Math.Max(4, screenH - s_winH - 4));

            bool insideWindow = mx >= s_winX && mx <= s_winX + s_winW && my >= s_winY && my <= s_winY + s_winH;
            int scrollDelta = 0;
            if (insideWindow)
            {
                object? player = s_mainLocalPlayerProp?.GetValue(null);
                if (player != null) s_plMouseInterfaceField?.SetValue(player, true);

                scrollDelta = ReadAndConsumeScrollDelta();
                if (justLeft) s_mainMouseLeftRelField?.SetValue(null, false);
                if (justRight) s_mainMouseRightRelField?.SetValue(null, false);
            }
            else if (justLeft || justRight)
            {
                UnfocusAllTextInputs();
            }

            // Update IME / Text input + Ctrl+A / Ctrl+Backspace / Delete for focused input
            UpdateActiveTextInput();

            // --- Draw Panel Shell ---
            DrawFilledRect(spriteBatch, s_winX, s_winY, s_winW, s_winH, ColWindowBg);
            DrawBorder(spriteBatch, s_winX, s_winY, s_winW, s_winH, ColBorder);

            // Title bar
            DrawFilledRect(spriteBatch, s_winX, s_winY, s_winW, TitleH, ColTitleBg);
            DrawFilledRect(spriteBatch, s_winX, s_winY + TitleH - 1, s_winW, 1, ColBorder);
            DrawText(spriteBatch, "tML iOS Debug Menu [F10]", s_winX + 10, s_winY + 6, ColText, 0.84f);

            bool mp = IsMultiplayer();
            string modeLabel = mp ? "Multiplayer" : "Singleplayer";
            uint modeCol = mp ? ColMpBadge : ColSpBadge;
            int badgeW = 100;
            int badgeX = s_winX + s_winW - 36 - badgeW - 6;
            DrawFilledRect(spriteBatch, badgeX, s_winY + 5, badgeW, 20, modeCol);
            DrawTextCentered(spriteBatch, modeLabel, badgeX, s_winY + 5, badgeW, 20, ColText, 0.70f);

            // Close [X]
            int closeX = s_winX + s_winW - 30;
            int closeY = s_winY + 4;
            if (DrawButton(spriteBatch, "X", closeX, closeY, 24, 22, mx, my, justLeft, ColDanger, ColDangerHover, 0.78f))
            {
                s_visible = false;
                UnfocusAllTextInputs();
                s_dragging = false;
                s_resizing = false;
                return;
            }

            // --- Tab Bar (8 Tabs: Items, Editor, Build, Tiles, Player, World, NPCs, Buffs) ---
            int tabY = s_winY + TitleH;
            DrawFilledRect(spriteBatch, s_winX + 1, tabY, s_winW - 2, TabBarH, ColHeaderBg);
            DrawFilledRect(spriteBatch, s_winX + 1, tabY + TabBarH - 1, s_winW - 2, 1, ColBorder);

            int tx = s_winX + 8;
            tx += DrawTabButton(spriteBatch, "Items", DebugTab.Items, tx, tabY + 4, 56, 22, mx, my, justLeft) + 4;
            tx += DrawTabButton(spriteBatch, "Editor", DebugTab.Editor, tx, tabY + 4, 56, 22, mx, my, justLeft) + 4;
            tx += DrawTabButton(spriteBatch, IsBuilderToolActive() ? "Build*" : "Build", DebugTab.Build, tx, tabY + 4, 54, 22, mx, my, justLeft) + 4;
            tx += DrawTabButton(spriteBatch, IsTilePlacerToolActive() ? "Tiles*" : "Tiles", DebugTab.Tiles, tx, tabY + 4, 54, 22, mx, my, justLeft) + 4;
            tx += DrawTabButton(spriteBatch, "Player", DebugTab.Player, tx, tabY + 4, 56, 22, mx, my, justLeft) + 4;
            tx += DrawTabButton(spriteBatch, "World", DebugTab.World, tx, tabY + 4, 54, 22, mx, my, justLeft) + 4;
            tx += DrawTabButton(spriteBatch, "NPCs", DebugTab.Npcs, tx, tabY + 4, 52, 22, mx, my, justLeft) + 4;
            DrawTabButton(spriteBatch, "Buffs", DebugTab.Buffs, tx, tabY + 4, 52, 22, mx, my, justLeft);

            if (s_winW >= 720)
            {
                DrawTextRight(spriteBatch, "Ctrl+F: Search | Ctrl+1-8: Tabs", s_winX + s_winW - 10, tabY + 7, ColMuted, 0.66f);
            }

            // --- Body Content Area ---
            int bodyX = s_winX + 10;
            int bodyY = tabY + TabBarH + 8;
            int bodyW = s_winW - 20;
            int bodyH = s_winH - TitleH - TabBarH - FooterH - 14;

            switch (s_tab)
            {
                case DebugTab.Items:
                    DrawItemsTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, leftDown, justLeft, justRight, scrollDelta);
                    break;
                case DebugTab.Editor:
                    DrawItemEditorTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, leftDown, justLeft, scrollDelta);
                    break;
                case DebugTab.Build:
                    DrawBuildTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft);
                    break;
                case DebugTab.Tiles:
                    DrawTilesTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, leftDown, justLeft, justRight, scrollDelta);
                    break;
                case DebugTab.Player:
                    DrawPlayerTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft);
                    break;
                case DebugTab.World:
                    DrawWorldTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, justLeft);
                    break;
                case DebugTab.Npcs:
                    DrawNpcsTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, leftDown, justLeft, justRight, scrollDelta);
                    break;
                case DebugTab.Buffs:
                    DrawBuffsTab(spriteBatch, bodyX, bodyY, bodyW, bodyH, mx, my, leftDown, justLeft, justRight, scrollDelta);
                    break;
            }

            // --- Footer Status Bar ---
            int footY = s_winY + s_winH - FooterH;
            DrawFilledRect(spriteBatch, s_winX + 1, footY, s_winW - 2, FooterH - 1, ColTitleBg);
            DrawFilledRect(spriteBatch, s_winX + 1, footY, s_winW - 2, 1, ColBorder);

            bool hasToast = !string.IsNullOrEmpty(s_statusText) && Environment.TickCount64 < s_statusExpireTickMs;
            string footMsg = hasToast
                ? s_statusText
                : s_tab switch
                {
                    DebugTab.Items => "L-Click: Spawn | Shift+L: Max | R-Click: x1 | R-Click Search: Clear",
                    DebugTab.Editor => "Terrasavr Grid: Pick any Inv/Equip/Bank slot | Emerald dot = persisted edit",
                    DebugTab.Build => "Pick a Brush/Box tool -> menu closes so you can paint/drag right in world (Esc exits)",
                    DebugTab.Tiles => "L-Click: Select | R-Click: Quick Place | Object/Stamp/Raw sync to MP server",
                    _ => "F10 / Esc: Close | Drag title bar to move | Drag bottom-right corner to resize",
                };
            uint footCol = hasToast ? ColSpBadge : ColMuted;
            DrawText(spriteBatch, FitText(footMsg, s_winW - 36, 0.70f), s_winX + 10, footY + 5, footCol, 0.70f);

            // Resize grip visual indicator (bottom-right corner)
            uint gripCol = (inResizeGrip || s_resizing) ? ColAccent : ColBorder;
            DrawFilledRect(spriteBatch, s_winX + s_winW - 12, s_winY + s_winH - 4, 9, 2, gripCol);
            DrawFilledRect(spriteBatch, s_winX + s_winW - 8, s_winY + s_winH - 8, 5, 2, gripCol);
            DrawFilledRect(spriteBatch, s_winX + s_winW - 4, s_winY + s_winH - 12, 2, 9, gripCol);

            // --- Floating Item Hover Tooltip (Always On Top) ---
            if (s_hoverItem != null)
            {
                DrawItemTooltip(spriteBatch, s_hoverItem, s_hoverX, s_hoverY, screenW, screenH);
            }
        }
        catch (Exception ex)
        {
            LogThrottled($"DrawOverlay error: {ex.Message}");
        }
    }

    // =========================================================================
    // Tab 1: Items (Tile Grid Default + List Toggle + Categories + Tooltips)
    // =========================================================================
    private static void DrawItemsTab(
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
        EnsureItemCatalog();

        int barH = 26;
        int qtyBtnW = 78;
        int srcBtnW = 72;
        int viewBtnW = 54;
        int clearW = 24;
        int searchW = Math.Max(120, w - qtyBtnW - srcBtnW - viewBtnW - clearW - 16);

        DrawSearchBox(sb, x, y, searchW, barH, s_itemSearch, "Search items (multi-word, mod, #id)...", mx, my, justLeft, justRight, () =>
        {
            s_itemSearch = string.Empty;
            s_itemScroll = 0;
        });

        int bx = x + searchW + 4;
        if (DrawButton(sb, "C", bx, y, clearW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_itemSearch = string.Empty;
            s_searchSelectAll = false;
            s_itemScroll = 0;
        }
        bx += clearW + 4;

        if (DrawButton(sb, s_itemGridView ? "Grid" : "List", bx, y, viewBtnW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_itemGridView = !s_itemGridView;
            s_itemScroll = 0;
        }
        bx += viewBtnW + 4;

        string srcLabel = s_itemSourceFilter switch
        {
            SourceFilter.Modded => "Mod",
            SourceFilter.Vanilla => "Van",
            _ => "All Src"
        };
        if (DrawButton(sb, srcLabel, bx, y, srcBtnW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_itemSourceFilter = (SourceFilter)(((int)s_itemSourceFilter + 1) % 3);
            s_itemScroll = 0;
        }
        bx += srcBtnW + 4;

        string qtyLabel = s_stackPreset switch
        {
            StackPreset.Ten => "Qty: x10",
            StackPreset.Hundred => "Qty: x100",
            StackPreset.Max => "Qty: Max",
            _ => "Qty: x1"
        };
        if (DrawButton(sb, qtyLabel, bx, y, w - (bx - x), barH, mx, my, justLeft, ColAccentDim, ColAccent, 0.74f))
        {
            s_stackPreset = (StackPreset)(((int)s_stackPreset + 1) % 4);
        }

        // Category filter pills + match counter
        int catY = y + barH + 5;
        int catH = 22;
        ReadOnlySpan<(string label, ItemCategory cat, int pw)> cats = new[]
        {
            ("All", ItemCategory.All, 36),
            ("Weapons", ItemCategory.Weapons, 68),
            ("Tools", ItemCategory.Tools, 48),
            ("Armor", ItemCategory.Armor, 52),
            ("Acc", ItemCategory.Accessories, 38),
            ("Use", ItemCategory.Consumables, 40),
            ("Tiles", ItemCategory.Placeables, 46),
            ("Mat", ItemCategory.Materials, 38),
        };
        int cx = x;
        for (int i = 0; i < cats.Length; i++)
        {
            if (cx + cats[i].pw > x + w - 78) break;
            bool active = s_itemCategory == cats[i].cat;
            bool hover = mx >= cx && mx <= cx + cats[i].pw && my >= catY && my <= catY + catH;
            uint bg = active ? ColAccent : (hover ? ColBtnHover : ColBtn);
            DrawFilledRect(sb, cx, catY, cats[i].pw, catH, bg);
            DrawBorder(sb, cx, catY, cats[i].pw, catH, active ? ColAccent : ColBorder);
            DrawTextCentered(sb, cats[i].label, cx, catY, cats[i].pw, catH, ColText, 0.68f);
            if (hover && justLeft)
            {
                s_itemCategory = cats[i].cat;
                s_itemScroll = 0;
            }
            cx += cats[i].pw + 4;
        }

        List<ItemEntry> filtered = GetFilteredItems();
        DrawTextRight(sb, $"{filtered.Count:N0} items", x + w - 2, catY + 3, ColMuted, 0.68f);

        int listY = catY + catH + 6;
        int listH = h - (listY - y);
        DrawFilledRect(sb, x, listY, w, listH, ColInputBg);
        DrawBorder(sb, x, listY, w, listH, ColBorder);

        int scrollW = 10;
        int innerW = w - scrollW - 6;

        if (filtered.Count == 0)
        {
            DrawTextCentered(sb, "No matching items", x, listY, w, listH, ColMuted, 0.85f);
            return;
        }

        bool shiftDown = IsShiftDown();

        if (s_itemGridView)
        {
            const int tileSize = 48;
            const int tileGap = 4;
            const int cellStep = tileSize + tileGap;
            int cols = Math.Max(1, (innerW - 4) / cellStep);
            int totalRows = (filtered.Count + cols - 1) / cols;
            int visibleRows = Math.Max(1, (listH - 6) / cellStep);
            int maxScroll = Math.Max(0, totalRows - visibleRows);

            if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
            {
                s_itemScroll += scrollDelta > 0 ? -2 : 2;
            }
            s_itemScroll = Math.Clamp(s_itemScroll, 0, maxScroll);

            int gridPixelW = cols * cellStep - tileGap;
            int startX = x + 4 + Math.Max(0, (innerW - 4 - gridPixelW) / 2);

            for (int row = 0; row < visibleRows; row++)
            {
                int dataRow = s_itemScroll + row;
                if (dataRow >= totalRows) break;

                int ty = listY + 4 + row * cellStep;
                if (ty + tileSize > listY + listH - 2) break;

                for (int col = 0; col < cols; col++)
                {
                    int idx = dataRow * cols + col;
                    if (idx >= filtered.Count) break;

                    ItemEntry entry = filtered[idx];
                    int tx = startX + col * cellStep;
                    bool hover = mx >= tx && mx <= tx + tileSize && my >= ty && my <= ty + tileSize;

                    DrawFilledRect(sb, tx, ty, tileSize, tileSize, hover ? ColTileHover : ColTileBg);
                    DrawBorder(sb, tx, ty, tileSize, tileSize, hover ? ColAccent : ColBorder);

                    if (entry.IsModded)
                    {
                        DrawFilledRect(sb, tx + 2, ty + tileSize - 3, tileSize - 4, 2, ColModBar);
                    }

                    DrawItemIcon(sb, entry.Id, tx + 7, ty + 6, 34);

                    if (hover)
                    {
                        s_hoverItem = entry;
                        s_hoverX = mx;
                        s_hoverY = my;

                        if (justLeft)
                        {
                            int stack = shiftDown ? entry.MaxStack : GetSelectedStack(entry.MaxStack);
                            SpawnItem(entry.Id, stack);
                        }
                        else if (justRight)
                        {
                            SpawnItem(entry.Id, 1);
                        }
                    }
                }
            }

            s_itemScroll = DrawInteractiveScrollbar(
                sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4,
                s_itemScroll, visibleRows, totalRows, mx, my, leftDown, justLeft);
        }
        else
        {
            const int rowH = 30;
            int visibleRows = Math.Max(1, (listH - 4) / rowH);
            int maxScroll = Math.Max(0, filtered.Count - visibleRows);

            if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
            {
                s_itemScroll += scrollDelta > 0 ? -3 : 3;
            }
            s_itemScroll = Math.Clamp(s_itemScroll, 0, maxScroll);

            int rowW = w - scrollW - 4;
            for (int i = 0; i < visibleRows; i++)
            {
                int idx = s_itemScroll + i;
                if (idx >= filtered.Count) break;

                ItemEntry entry = filtered[idx];
                int ry = listY + 2 + i * rowH;
                bool hover = mx >= x + 2 && mx <= x + 2 + rowW && my >= ry && my < ry + rowH - 1;
                uint rowCol = hover ? ColBtnHover : (i % 2 == 0 ? ColRowEven : ColRowOdd);

                DrawFilledRect(sb, x + 2, ry, rowW, rowH - 2, rowCol);
                DrawItemIcon(sb, entry.Id, x + 6, ry + 2, 24);

                string modTag = $"[{entry.ModName}]";
                int modW = (int)MeasureTextWidth(modTag, 0.70f) + 14;
                string title = $"{entry.Name}  #{entry.Id}";
                DrawText(sb, FitText(title, Math.Max(80, rowW - 44 - modW), 0.78f), x + 36, ry + 5, ColText, 0.78f);
                DrawTextRight(sb, modTag, x + rowW - 8, ry + 6, entry.IsModded ? ColMuted : Rgba(125, 175, 255), 0.70f);

                if (hover)
                {
                    s_hoverItem = entry;
                    s_hoverX = mx;
                    s_hoverY = my;

                    if (justLeft)
                    {
                        int stack = shiftDown ? entry.MaxStack : GetSelectedStack(entry.MaxStack);
                        SpawnItem(entry.Id, stack);
                    }
                    else if (justRight)
                    {
                        SpawnItem(entry.Id, 1);
                    }
                }
            }

            s_itemScroll = DrawInteractiveScrollbar(
                sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4,
                s_itemScroll, visibleRows, filtered.Count, mx, my, leftDown, justLeft);
        }
    }

    private static int GetSelectedStack(int maxStack)
    {
        return s_stackPreset switch
        {
            StackPreset.Ten => 10,
            StackPreset.Hundred => 100,
            StackPreset.Max => maxStack,
            _ => 1,
        };
    }

    private static void DrawItemTooltip(object sb, ItemEntry item, int mx, int my, int screenW, int screenH)
    {
        string line1 = $"{item.Name}  (#{item.Id})";
        string line2 = $"[{item.ModName}]  |  Max Stack: {item.MaxStack}";
        string line3 = item.StatsSummary;
        string line4 = "L-Click: Spawn | Shift+L: Max | R-Click: x1";

        bool hasStats = !string.IsNullOrEmpty(line3);
        int lines = hasStats ? 4 : 3;
        int pad = 8;
        int lineH = 18;
        int tipH = pad * 2 + lines * lineH;

        float maxW = 240f;
        maxW = Math.Max(maxW, MeasureTextWidth(line1, 0.80f));
        maxW = Math.Max(maxW, MeasureTextWidth(line2, 0.72f));
        if (hasStats) maxW = Math.Max(maxW, MeasureTextWidth(line3, 0.72f));
        maxW = Math.Max(maxW, MeasureTextWidth(line4, 0.66f));
        int tipW = (int)MathF.Ceiling(maxW) + pad * 2 + 6;

        int tx = mx + 18;
        int ty = my + 18;
        if (tx + tipW > screenW - 8) tx = Math.Max(8, mx - tipW - 12);
        if (ty + tipH > screenH - 8) ty = Math.Max(8, my - tipH - 12);

        DrawFilledRect(sb, tx, ty, tipW, tipH, ColTooltipBg);
        DrawBorder(sb, tx, ty, tipW, tipH, ColAccent);

        int cy = ty + pad;
        DrawText(sb, line1, tx + pad, cy, GetRarityColor(item.Rare), 0.80f);
        cy += lineH;
        DrawText(sb, line2, tx + pad, cy, item.IsModded ? Rgba(196, 181, 253) : Rgba(147, 197, 253), 0.72f);
        cy += lineH;
        if (hasStats)
        {
            DrawText(sb, line3, tx + pad, cy, ColText, 0.72f);
            cy += lineH;
        }
        DrawText(sb, line4, tx + pad, cy, ColMuted, 0.66f);
    }

    private static uint GetRarityColor(int rare)
    {
        return rare switch
        {
            -1 => Rgba(140, 140, 140),
            1 => Rgba(150, 150, 255),
            2 => Rgba(150, 255, 150),
            3 => Rgba(255, 200, 150),
            4 => Rgba(255, 150, 150),
            5 => Rgba(255, 150, 255),
            6 => Rgba(210, 160, 255),
            7 => Rgba(150, 255, 10),
            8 => Rgba(255, 255, 10),
            9 => Rgba(5, 200, 255),
            10 => Rgba(255, 40, 100),
            >= 11 => Rgba(180, 40, 255),
            _ => ColText,
        };
    }

    // =========================================================================
    // Tab 4: Player (Fixed Continuous Hooks + Quick Actions)
    // =========================================================================
    private static void DrawPlayerTab(object sb, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        DrawSectionHeader(sb, "Player Toggles (SP & MP)", x, y, w);
        int colW = (w - 10) / 2;
        int btnH = 30;
        int cy = y + 22;

        if (DrawToggleButton(sb, "God Mode", s_godMode, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_godMode = !s_godMode;
            SetToast(s_godMode ? "God Mode ON" : "God Mode OFF");
        }
        if (DrawToggleButton(sb, "Infinite Flight", s_infFlight, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_infFlight = !s_infFlight;
            SetToast(s_infFlight ? "Infinite Flight ON" : "Infinite Flight OFF");
        }

        cy += btnH + 6;
        if (DrawToggleButton(sb, "Infinite Mana", s_infMana, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_infMana = !s_infMana;
            SetToast(s_infMana ? "Infinite Mana ON" : "Infinite Mana OFF");
        }
        if (DrawToggleButton(sb, "No-Clip (WASD / Shift)", s_noClip, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_noClip = !s_noClip;
            SetToast(s_noClip ? "No-Clip ON" : "No-Clip OFF");
        }

        cy += btnH + 6;
        string speedLabel = $"Move Speed Boost: {s_speedMult}x";
        if (DrawToggleButton(sb, speedLabel, s_speedMult > 1, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_speedMult = s_speedMult switch { 1 => 2, 2 => 3, 3 => 5, _ => 1 };
            SetToast($"Move Speed {s_speedMult}x");
        }
        if (DrawToggleButton(sb, "All Senses (Spelunk/Hunt/NV)", s_allSenses, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_allSenses = !s_allSenses;
            SetToast(s_allSenses ? "All Senses ON" : "All Senses OFF");
        }

        cy += btnH + 6;
        if (DrawToggleButton(sb, "Infinite Tile Reach (65t)", s_infReach, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_infReach = !s_infReach;
            if (!s_infReach)
            {
                s_plTileRangeXField?.SetValue(null, 5);
                s_plTileRangeYField?.SetValue(null, 4);
            }
            SetToast(s_infReach ? "Infinite Reach ON (SP & MP)" : "Infinite Reach OFF");
        }
        if (DrawToggleButton(sb, "Fast Build & Instant Mine", s_fastBuildMine, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_fastBuildMine = !s_fastBuildMine;
            SetToast(s_fastBuildMine ? "Fast Build & Mine ON" : "Fast Build & Mine OFF");
        }

        cy += btnH + 6;
        if (DrawToggleButton(sb, "Instant Respawn", s_instantRespawn, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_instantRespawn = !s_instantRespawn;
            SetToast(s_instantRespawn ? "Instant Respawn ON" : "Instant Respawn OFF");
        }
        if (DrawToggleButton(sb, "Auto-Clear Debuffs", s_autoClearDebuffs, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_autoClearDebuffs = !s_autoClearDebuffs;
            SetToast(s_autoClearDebuffs ? "Auto-Clear Debuffs ON" : "Auto-Clear Debuffs OFF");
        }

        cy += btnH + 6;
        if (DrawToggleButton(sb, "No Knockback", s_noKnockback, x, cy, colW, btnH, mx, my, justLeft))
        {
            s_noKnockback = !s_noKnockback;
            SetToast(s_noKnockback ? "No Knockback ON" : "No Knockback OFF");
        }
        if (DrawToggleButton(sb, "Infinite Building Blocks", s_infMaterials, x + colW + 10, cy, colW, btnH, mx, my, justLeft))
        {
            s_infMaterials = !s_infMaterials;
            SetToast(s_infMaterials ? "Infinite Building Blocks ON" : "Infinite Building Blocks OFF");
        }

        cy += btnH + 14;
        DrawSectionHeader(sb, "Quick Actions & Teleports", x, cy, w);
        cy += 22;

        if (DrawButton(sb, "Full Heal & Mana", x, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            HealPlayer();
        if (DrawButton(sb, "Clear Debuffs", x + colW + 10, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ClearPlayerDebuffs();

        cy += btnH + 6;
        if (DrawButton(sb, "Teleport to Spawn", x, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            TeleportToSpawn();
        if (DrawButton(sb, "Click-Teleport (Next Click)", x + colW + 10, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ArmClickTeleport();

        cy += btnH + 6;
        if (DrawButton(sb, "Teleport to Last Death", x, cy, colW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            TeleportToLastDeath();
        if (DrawButton(sb, "Reveal Full Map", x + colW + 10, cy, colW, btnH, mx, my, justLeft, ColAccentDim, ColAccent, 0.78f))
            RevealFullMap();
    }

    // =========================================================================
    // Tab 5: World (Time, Speed, Weather, Events, Cleanup, Live Telemetry)
    // =========================================================================
    private static void DrawWorldTab(object sb, int x, int y, int w, int h, int mx, int my, bool justLeft)
    {
        DrawSectionHeader(sb, "Time Control", x, y, w);
        int cy = y + 22;
        int qW = (w - 30) / 4;
        int btnH = 30;

        if (DrawButton(sb, "Dawn", x, cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(true, 0.0, "Time -> Dawn");
        if (DrawButton(sb, "Noon", x + (qW + 10), cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(true, 27000.0, "Time -> Noon");
        if (DrawButton(sb, "Dusk", x + (qW + 10) * 2, cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(false, 0.0, "Time -> Dusk");
        if (DrawButton(sb, "Midnight", x + (qW + 10) * 3, cy, qW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            SetWorldTime(false, 16200.0, "Time -> Midnight");

        cy += btnH + 6;
        int halfW = (w - 10) / 2;
        if (DrawToggleButton(sb, "Freeze Time", s_freezeTime, x, cy, halfW, btnH, mx, my, justLeft))
        {
            s_freezeTime = !s_freezeTime;
            if (s_freezeTime)
            {
                s_frozenTime = Convert.ToDouble(s_mainTimeField?.GetValue(null) ?? 0.0);
                s_frozenDayTime = (bool)(s_mainDayTimeField?.GetValue(null) ?? true);
            }
            SetToast(s_freezeTime ? "Time Frozen" : "Time Resumed");
        }
        if (DrawToggleButton(sb, $"Time Speed: {s_timeSpeedMult}x", s_timeSpeedMult > 1, x + halfW + 10, cy, halfW, btnH, mx, my, justLeft))
        {
            s_timeSpeedMult = s_timeSpeedMult switch { 1 => 5, 5 => 20, 20 => 60, _ => 1 };
            SetToast($"Time Speed {s_timeSpeedMult}x");
        }

        cy += btnH + 14;
        DrawSectionHeader(sb, "Weather & Events", x, cy, w);
        cy += 22;
        int tW = (w - 20) / 3;
        bool raining = (bool)(s_mainRainingField?.GetValue(null) ?? false);
        bool sandstorm = GetSandstormHappening();
        bool bloodMoon = (bool)(s_mainBloodMoonField?.GetValue(null) ?? false);
        bool eclipse = (bool)(s_mainEclipseField?.GetValue(null) ?? false);
        bool slimeRain = (bool)(s_mainSlimeRainField?.GetValue(null) ?? false);

        if (DrawToggleButton(sb, raining ? "Rain: ON" : "Rain: OFF", raining, x, cy, tW, btnH, mx, my, justLeft))
            ToggleRain();
        if (DrawToggleButton(sb, sandstorm ? "Sandstorm: ON" : "Sandstorm: OFF", sandstorm, x + tW + 10, cy, tW, btnH, mx, my, justLeft))
            ToggleSandstorm();
        if (DrawButton(sb, "Clear Weather", x + (tW + 10) * 2, cy, tW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ClearWeather();

        cy += btnH + 6;
        if (DrawToggleButton(sb, bloodMoon ? "Blood Moon: ON" : "Blood Moon: OFF", bloodMoon, x, cy, tW, btnH, mx, my, justLeft))
        {
            bool next = !bloodMoon;
            if (next) SetWorldTime(false, 0.0, "Blood Moon started");
            s_mainBloodMoonField?.SetValue(null, next);
            SetToast(next ? "Blood Moon ON" : "Blood Moon OFF");
        }
        if (DrawToggleButton(sb, eclipse ? "Eclipse: ON" : "Eclipse: OFF", eclipse, x + tW + 10, cy, tW, btnH, mx, my, justLeft))
        {
            bool next = !eclipse;
            if (next) SetWorldTime(true, 0.0, "Solar Eclipse started");
            s_mainEclipseField?.SetValue(null, next);
            SetToast(next ? "Solar Eclipse ON" : "Solar Eclipse OFF");
        }
        if (DrawToggleButton(sb, slimeRain ? "Slime Rain: ON" : "Slime Rain: OFF", slimeRain, x + (tW + 10) * 2, cy, tW, btnH, mx, my, justLeft))
        {
            ToggleSlimeRain(slimeRain);
        }

        cy += btnH + 14;
        DrawSectionHeader(sb, "Entity Cleanup", x, cy, w);
        cy += 22;

        if (DrawButton(sb, "Butcher Hostiles", x, cy, tW, btnH, mx, my, justLeft, ColDanger, ColDangerHover, 0.78f))
            ButcherHostileNpcs();
        if (DrawButton(sb, "Clear Projectiles", x + tW + 10, cy, tW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ClearAllProjectiles();
        if (DrawButton(sb, "Clear Dropped Items", x + (tW + 10) * 2, cy, tW, btnH, mx, my, justLeft, ColBtn, ColBtnHover, 0.78f))
            ClearDroppedItems();

        // Live Telemetry Box
        cy += btnH + 16;
        int infoH = Math.Max(48, y + h - cy);
        DrawFilledRect(sb, x, cy, w, infoH, ColInputBg);
        DrawBorder(sb, x, cy, w, infoH, ColBorder);
        DrawText(sb, BuildWorldTelemetryLine1(), x + 10, cy + 7, ColText, 0.74f);
        DrawText(sb, BuildWorldTelemetryLine2(), x + 10, cy + 26, ColMuted, 0.72f);
    }

    private static string BuildWorldTelemetryLine1()
    {
        (int tileX, int tileY) = GetPlayerTileCoords();
        bool day = (bool)(s_mainDayTimeField?.GetValue(null) ?? true);
        double time = Convert.ToDouble(s_mainTimeField?.GetValue(null) ?? 0.0);
        double totalHours = (day ? 4.5 + time / 3600.0 : 19.5 + time / 3600.0) % 24.0;
        int hh = (int)totalHours;
        int mm = (int)((totalHours - hh) * 60.0);
        return $"Player Tile: ({tileX}, {tileY})   |   World Time: {hh:00}:{mm:00} ({(day ? "Day" : "Night")})";
    }

    private static string BuildWorldTelemetryLine2()
    {
        int activeNpcs = CountActiveEntities(s_mainNpcArrayField, s_npcActiveField);
        int activeProjs = CountActiveEntities(s_mainProjArrayField, s_projActiveField);
        int netMode = (int)(s_mainNetModeField?.GetValue(null) ?? 0);
        return $"Active NPCs: {activeNpcs}   |   Active Projectiles: {activeProjs}   |   NetMode: {netMode}";
    }

    private static int CountActiveEntities(FieldInfo? arrField, FieldInfo? activeField)
    {
        if (arrField == null || activeField == null) return 0;
        if (arrField.GetValue(null) is not Array arr) return 0;
        int count = 0;
        for (int i = 0; i < arr.Length; i++)
        {
            object? e = arr.GetValue(i);
            if (e != null && (bool)(activeField.GetValue(e) ?? false)) count++;
        }
        return count;
    }

    // =========================================================================
    // Tab 6: NPCs / Bosses
    // =========================================================================
    private static void DrawNpcsTab(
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
        EnsureNpcCatalog();

        int barH = 26;
        int butcherW = 74;
        int qtyW = 54;
        int filterW = 86;
        int clearW = 24;
        int searchW = Math.Max(120, w - butcherW - qtyW - filterW - clearW - 16);

        DrawSearchBox(sb, x, y, searchW, barH, s_npcSearch, "Search NPCs / Bosses (L: Near, R: Cursor)...", mx, my, justLeft, justRight, () =>
        {
            s_npcSearch = string.Empty;
            s_npcScroll = 0;
        });

        int bx = x + searchW + 4;
        if (DrawButton(sb, "C", bx, y, clearW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_npcSearch = string.Empty;
            s_searchSelectAll = false;
            s_npcScroll = 0;
        }
        bx += clearW + 4;

        string filterLabel = s_npcFilter switch
        {
            NpcFilter.Bosses => "Bosses",
            NpcFilter.Town => "Town",
            NpcFilter.Modded => "Modded",
            _ => "All NPCs"
        };
        if (DrawButton(sb, filterLabel, bx, y, filterW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_npcFilter = (NpcFilter)(((int)s_npcFilter + 1) % 4);
            s_npcScroll = 0;
        }
        bx += filterW + 4;

        if (DrawButton(sb, $"x{s_npcSpawnQty}", bx, y, qtyW, barH, mx, my, justLeft, ColAccentDim, ColAccent, 0.74f))
        {
            s_npcSpawnQty = s_npcSpawnQty == 1 ? 5 : (s_npcSpawnQty == 5 ? 10 : 1);
        }
        bx += qtyW + 4;

        if (DrawButton(sb, "Butcher", bx, y, w - (bx - x), barH, mx, my, justLeft, ColDanger, ColDangerHover, 0.74f))
        {
            ButcherHostileNpcs();
        }

        List<NpcEntry> filtered = GetFilteredNpcs();
        int listY = y + barH + 8;
        int listH = h - barH - 8;
        int rowH = 28;
        int visibleRows = Math.Max(1, (listH - 4) / rowH);
        int maxScroll = Math.Max(0, filtered.Count - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
        {
            s_npcScroll += scrollDelta > 0 ? -3 : 3;
        }
        s_npcScroll = Math.Clamp(s_npcScroll, 0, maxScroll);

        DrawFilledRect(sb, x, listY, w, listH, ColInputBg);
        DrawBorder(sb, x, listY, w, listH, ColBorder);

        int scrollW = 10;
        int rowW = w - scrollW - 4;

        for (int i = 0; i < visibleRows; i++)
        {
            int idx = s_npcScroll + i;
            if (idx >= filtered.Count) break;

            NpcEntry entry = filtered[idx];
            int ry = listY + 2 + i * rowH;
            bool hover = mx >= x + 2 && mx <= x + 2 + rowW && my >= ry && my < ry + rowH - 1;
            DrawFilledRect(sb, x + 2, ry, rowW, rowH - 2, hover ? ColBtnHover : (i % 2 == 0 ? ColRowEven : ColRowOdd));

            string prefix = entry.IsBoss ? "[BOSS] " : (entry.IsTown ? "[Town] " : "");
            string hpStr = entry.LifeMax > 0 ? $" ({entry.LifeMax:N0} HP)" : "";
            string title = $"{prefix}{entry.Name} #{entry.Id}{hpStr}";
            string modTag = $"[{entry.ModName}]";
            int modW = (int)MeasureTextWidth(modTag, 0.70f) + 14;
            uint nameCol = entry.IsBoss ? Rgba(251, 191, 36) : (entry.IsTown ? Rgba(134, 239, 172) : ColText);
            DrawText(sb, FitText(title, Math.Max(100, rowW - 18 - modW), 0.76f), x + 10, ry + 5, nameCol, 0.76f);
            DrawTextRight(sb, modTag, x + rowW - 8, ry + 6, entry.IsModded ? ColMuted : Rgba(125, 175, 255), 0.70f);

            if (hover && justLeft)
            {
                SpawnNpc(entry, s_npcSpawnQty, atCursor: false);
            }
            else if (hover && justRight)
            {
                SpawnNpc(entry, 1, atCursor: true);
            }
        }

        if (filtered.Count == 0)
        {
            DrawTextCentered(sb, "No matching NPCs", x, listY, w, listH, ColMuted, 0.85f);
        }
        else
        {
            s_npcScroll = DrawInteractiveScrollbar(
                sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4,
                s_npcScroll, visibleRows, filtered.Count, mx, my, leftDown, justLeft);
        }
    }

    // =========================================================================
    // Tab 7: Buffs (2-Column Icon Tiles + Filter + Duration Presets)
    // =========================================================================
    private static void DrawBuffsTab(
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
        EnsureBuffCatalog();

        int barH = 26;
        int clearBuffsW = 84;
        int durW = 64;
        int filterW = 76;
        int clearW = 24;
        int searchW = Math.Max(120, w - clearBuffsW - durW - filterW - clearW - 16);

        DrawSearchBox(sb, x, y, searchW, barH, s_buffSearch, "Search buffs by name, mod, or #id...", mx, my, justLeft, justRight, () =>
        {
            s_buffSearch = string.Empty;
            s_buffScroll = 0;
        });

        int bx = x + searchW + 4;
        if (DrawButton(sb, "C", bx, y, clearW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_buffSearch = string.Empty;
            s_searchSelectAll = false;
            s_buffScroll = 0;
        }
        bx += clearW + 4;

        string bfLabel = s_buffFilter switch
        {
            BuffFilter.Buffs => "Buffs",
            BuffFilter.Debuffs => "Debuffs",
            BuffFilter.Modded => "Modded",
            _ => "All"
        };
        if (DrawButton(sb, bfLabel, bx, y, filterW, barH, mx, my, justLeft, ColBtn, ColBtnHover, 0.74f))
        {
            s_buffFilter = (BuffFilter)(((int)s_buffFilter + 1) % 4);
            s_buffScroll = 0;
        }
        bx += filterW + 4;

        string durLabel = s_buffDurationMode switch { 0 => "5m", 1 => "30m", _ => "10h" };
        if (DrawButton(sb, durLabel, bx, y, durW, barH, mx, my, justLeft, ColAccentDim, ColAccent, 0.74f))
        {
            s_buffDurationMode = (s_buffDurationMode + 1) % 3;
        }
        bx += durW + 4;

        if (DrawButton(sb, "Clear All", bx, y, w - (bx - x), barH, mx, my, justLeft, ColDanger, ColDangerHover, 0.74f))
        {
            ClearAllPlayerBuffs();
        }

        List<BuffEntry> filtered = GetFilteredBuffs();
        int listY = y + barH + 8;
        int listH = h - barH - 8;
        int scrollW = 10;
        int innerW = w - scrollW - 6;

        const int cols = 2;
        const int rowH = 34;
        int colW = (innerW - 6) / cols;
        int totalRows = (filtered.Count + cols - 1) / cols;
        int visibleRows = Math.Max(1, (listH - 4) / rowH);
        int maxScroll = Math.Max(0, totalRows - visibleRows);

        if (scrollDelta != 0 && mx >= x && mx <= x + w && my >= listY && my <= listY + listH)
        {
            s_buffScroll += scrollDelta > 0 ? -3 : 3;
        }
        s_buffScroll = Math.Clamp(s_buffScroll, 0, maxScroll);

        DrawFilledRect(sb, x, listY, w, listH, ColInputBg);
        DrawBorder(sb, x, listY, w, listH, ColBorder);

        for (int row = 0; row < visibleRows; row++)
        {
            int dataRow = s_buffScroll + row;
            if (dataRow >= totalRows) break;

            int ry = listY + 3 + row * rowH;
            for (int col = 0; col < cols; col++)
            {
                int idx = dataRow * cols + col;
                if (idx >= filtered.Count) break;

                BuffEntry entry = filtered[idx];
                int cx = x + 3 + col * (colW + 4);
                bool hover = mx >= cx && mx <= cx + colW && my >= ry && my < ry + rowH - 2;
                DrawFilledRect(sb, cx, ry, colW, rowH - 3, hover ? ColBtnHover : ColTileBg);
                DrawBorder(sb, cx, ry, colW, rowH - 3, hover ? ColAccent : ColBorder);

                DrawBuffIcon(sb, entry.Id, cx + 4, ry + 3, 24);

                string title = $"{entry.Name} #{entry.Id}";
                uint nameCol = entry.IsDebuff ? Rgba(248, 113, 113) : ColText;
                DrawText(sb, FitText(title, Math.Max(60, colW - 38), 0.72f), cx + 33, ry + 2, nameCol, 0.72f);
                DrawText(sb, FitText($"[{entry.ModName}]", Math.Max(60, colW - 38), 0.62f), cx + 33, ry + 16, ColMuted, 0.62f);

                if (hover && justLeft)
                {
                    ApplyPlayerBuff(entry);
                }
            }
        }

        if (filtered.Count == 0)
        {
            DrawTextCentered(sb, "No matching buffs", x, listY, w, listH, ColMuted, 0.85f);
        }
        else
        {
            s_buffScroll = DrawInteractiveScrollbar(
                sb, x + w - scrollW - 2, listY + 2, scrollW, listH - 4,
                s_buffScroll, visibleRows, totalRows, mx, my, leftDown, justLeft);
        }
    }

    // =========================================================================
    // Catalog Builders & Multi-Token Search
    // =========================================================================
    private static void ClearCatalogs()
    {
        s_visible = false;
        UnfocusAllTextInputs();
        s_dragging = false;
        s_resizing = false;
        s_draggingScroll = false;
        s_pendingCursorTeleport = false;
        ClearBuilderState();
        ClearTilePlacerState();
        ClearTileCatalog();
        ResetPersistenceSession();
        s_hoverItem = null;
        s_lastDrawMx = -1;
        s_lastDrawMy = -1;
        s_modNameCache.Clear();
        s_allItems = null;
        s_filteredItems = null;
        s_lastItemQueryKey = string.Empty;
        s_allNpcs = null;
        s_filteredNpcs = null;
        s_lastNpcQueryKey = string.Empty;
        s_allBuffs = null;
        s_filteredBuffs = null;
        s_lastBuffQueryKey = string.Empty;
        s_cachedMagicPixelTex = null;
        s_cachedFont = null;
        s_mapUpdateFn = null;
    }

    private static bool MatchesMultiToken(string searchBlob, string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (!searchBlob.Contains(tokens[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static string[] TokenizeQuery(string query)
    {
        string trimmed = query.Trim().ToLowerInvariant();
        if (trimmed.Length == 0) return Array.Empty<string>();
        return trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string GetModDisplayName(MethodInfo? getModEntityMethod, ref PropertyInfo? modPropCache, int id)
    {
        if (getModEntityMethod == null) return "Vanilla";
        try
        {
            object? modEntity = getModEntityMethod.Invoke(null, new object[] { id });
            if (modEntity == null) return "Vanilla";

            modPropCache ??= modEntity.GetType().GetProperty("Mod");
            object? mod = modPropCache?.GetValue(modEntity);
            if (mod == null) return "Mod";

            if (s_modNameCache.TryGetValue(mod, out string? cached))
            {
                return cached;
            }

            Type modType = mod.GetType();
            s_modDispCleanProp ??= modType.GetProperty("DisplayNameClean");
            s_modDispProp ??= modType.GetProperty("DisplayName");
            s_modNameProp ??= modType.GetProperty("Name");

            string? disp = s_modDispCleanProp?.GetValue(mod) as string
                ?? s_modDispProp?.GetValue(mod) as string
                ?? s_modNameProp?.GetValue(mod) as string;
            string result = string.IsNullOrWhiteSpace(disp) ? "Mod" : disp;
            s_modNameCache[mod] = result;
            return result;
        }
        catch
        {
            return "Vanilla";
        }
    }

    private static void EnsureItemCatalog()
    {
        if (s_allItems != null) return;

        int count = (int)(s_itemCountProp?.GetValue(null) ?? s_itemCountField?.GetValue(null) ?? 0);
        if (count <= 1) return;

        var list = new List<ItemEntry>(count);
        IDictionary? samples = s_samplesItemsByTypeField?.GetValue(null) as IDictionary;

        for (int id = 1; id < count; id++)
        {
            string name = (s_langGetItemNameMethod?.Invoke(null, new object[] { id }) as string) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;

            string modName = GetModDisplayName(s_getModItemMethod, ref s_modPropOnItem, id);
            bool isModded = modName != "Vanilla";

            var entry = new ItemEntry
            {
                Id = id,
                Name = name,
                ModName = modName,
                IsModded = isModded,
                MaxStack = 9999,
            };

            if (samples != null && samples.Contains(id))
            {
                object? s = samples[id];
                if (s != null)
                {
                    entry.MaxStack = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(s) ?? 1));
                    entry.Damage = (int)(s_itemDamageField?.GetValue(s) ?? 0);
                    entry.Crit = (int)(s_itemCritField?.GetValue(s) ?? 0);
                    entry.Defense = (int)(s_itemDefenseField?.GetValue(s) ?? 0);
                    entry.Rare = (int)(s_itemRareField?.GetValue(s) ?? 0);
                    entry.Pick = (int)(s_itemPickField?.GetValue(s) ?? 0);
                    entry.Axe = (int)(s_itemAxeField?.GetValue(s) ?? 0);
                    entry.Hammer = (int)(s_itemHammerField?.GetValue(s) ?? 0);
                    entry.HealLife = (int)(s_itemHealLifeField?.GetValue(s) ?? 0);
                    entry.HealMana = (int)(s_itemHealManaField?.GetValue(s) ?? 0);

                    bool acc = (bool)(s_itemAccessoryField?.GetValue(s) ?? false);
                    bool cons = (bool)(s_itemConsumableField?.GetValue(s) ?? false);
                    bool mat = (bool)(s_itemMaterialField?.GetValue(s) ?? false);
                    bool vanity = (bool)(s_itemVanityField?.GetValue(s) ?? false);
                    int ammo = (int)(s_itemAmmoField?.GetValue(s) ?? 0);
                    int cTile = (int)(s_itemCreateTileField?.GetValue(s) ?? -1);
                    int cWall = (int)(s_itemCreateWallField?.GetValue(s) ?? -1);
                    int head = (int)(s_itemHeadSlotField?.GetValue(s) ?? -1);
                    int body = (int)(s_itemBodySlotField?.GetValue(s) ?? -1);
                    int leg = (int)(s_itemLegSlotField?.GetValue(s) ?? -1);

                    entry.IsTool = entry.Pick > 0 || entry.Axe > 0 || entry.Hammer > 0;
                    entry.IsWeapon = entry.Damage > 0 && !entry.IsTool && ammo == 0;
                    entry.IsArmor = (head >= 0 || body >= 0 || leg >= 0) && !vanity;
                    entry.IsAccessory = acc;
                    entry.IsPlaceable = cTile >= 0 || cWall >= 0;
                    entry.IsConsumable = cons && !entry.IsPlaceable;
                    entry.IsMaterial = mat;

                    var parts = new List<string>(4);
                    if (entry.Damage > 0) parts.Add($"Dmg {entry.Damage}");
                    if (entry.Crit > 0) parts.Add($"Crit {entry.Crit + 4}%");
                    if (entry.Defense > 0) parts.Add($"Def {entry.Defense}");
                    if (entry.Pick > 0) parts.Add($"Pick {entry.Pick}%");
                    if (entry.Axe > 0) parts.Add($"Axe {entry.Axe * 5}%");
                    if (entry.Hammer > 0) parts.Add($"Hammer {entry.Hammer}%");
                    if (entry.HealLife > 0) parts.Add($"HP +{entry.HealLife}");
                    if (entry.HealMana > 0) parts.Add($"MP +{entry.HealMana}");
                    if (entry.IsAccessory) parts.Add("Accessory");
                    if (entry.IsMaterial) parts.Add("Material");
                    entry.StatsSummary = string.Join(" | ", parts);
                }
            }

            entry.SearchBlob = $"{name} {modName} #{id} {id}".ToLowerInvariant();
            list.Add(entry);
        }

        s_allItems = list;
        s_lastItemQueryKey = string.Empty;
    }

    private static List<ItemEntry> GetFilteredItems()
    {
        if (s_allItems == null) return new List<ItemEntry>();
        string key = $"{s_itemSearch}|{(int)s_itemSourceFilter}|{(int)s_itemCategory}";
        if (s_filteredItems != null && s_lastItemQueryKey == key) return s_filteredItems;

        string[] tokens = TokenizeQuery(s_itemSearch);
        var res = new List<ItemEntry>(tokens.Length == 0 ? s_allItems.Count : 128);
        foreach (ItemEntry item in s_allItems)
        {
            if (s_itemSourceFilter == SourceFilter.Modded && !item.IsModded) continue;
            if (s_itemSourceFilter == SourceFilter.Vanilla && item.IsModded) continue;

            if (s_itemCategory != ItemCategory.All)
            {
                bool catMatch = s_itemCategory switch
                {
                    ItemCategory.Weapons => item.IsWeapon,
                    ItemCategory.Tools => item.IsTool,
                    ItemCategory.Armor => item.IsArmor,
                    ItemCategory.Accessories => item.IsAccessory,
                    ItemCategory.Consumables => item.IsConsumable,
                    ItemCategory.Placeables => item.IsPlaceable,
                    ItemCategory.Materials => item.IsMaterial,
                    _ => true,
                };
                if (!catMatch) continue;
            }

            if (tokens.Length > 0 && !MatchesMultiToken(item.SearchBlob, tokens)) continue;
            res.Add(item);
        }

        s_filteredItems = res;
        s_lastItemQueryKey = key;
        return res;
    }

    private static void EnsureNpcCatalog()
    {
        if (s_allNpcs != null) return;

        int count = (int)(s_npcCountProp?.GetValue(null) ?? s_npcCountField?.GetValue(null) ?? 0);
        if (count <= 1) return;

        var list = new List<NpcEntry>(count);
        IDictionary? samples = s_samplesNpcsByNetIdField?.GetValue(null) as IDictionary;
        bool[]? bestiaryBoss = s_npcSetBossBestiaryField?.GetValue(null) as bool[];

        for (int id = 1; id < count; id++)
        {
            string name = (s_langGetNpcNameMethod?.Invoke(null, new object[] { id }) as string) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;

            string modName = GetModDisplayName(s_getModNpcMethod, ref s_modPropOnNpc, id);
            bool isBoss = bestiaryBoss != null && id < bestiaryBoss.Length && bestiaryBoss[id];
            bool isTown = false;
            int lifeMax = 0;

            if (samples != null && samples.Contains(id))
            {
                object? s = samples[id];
                if (s != null)
                {
                    if (!isBoss && s_npcBossField != null)
                        isBoss = (bool)(s_npcBossField.GetValue(s) ?? false);
                    if (s_npcTownField != null)
                        isTown = (bool)(s_npcTownField.GetValue(s) ?? false);
                    if (s_npcLifeMaxField != null)
                        lifeMax = (int)(s_npcLifeMaxField.GetValue(s) ?? 0);
                }
            }

            list.Add(new NpcEntry
            {
                Id = id,
                Name = name,
                ModName = modName,
                IsModded = modName != "Vanilla",
                IsBoss = isBoss,
                IsTown = isTown,
                LifeMax = lifeMax,
                SearchBlob = $"{name} {modName} #{id} {id}".ToLowerInvariant(),
            });
        }

        s_allNpcs = list;
        s_lastNpcQueryKey = string.Empty;
    }

    private static List<NpcEntry> GetFilteredNpcs()
    {
        if (s_allNpcs == null) return new List<NpcEntry>();
        string key = $"{s_npcSearch}|{(int)s_npcFilter}";
        if (s_filteredNpcs != null && s_lastNpcQueryKey == key) return s_filteredNpcs;

        string[] tokens = TokenizeQuery(s_npcSearch);
        var res = new List<NpcEntry>(tokens.Length == 0 ? s_allNpcs.Count : 64);
        foreach (NpcEntry npc in s_allNpcs)
        {
            if (s_npcFilter == NpcFilter.Bosses && !npc.IsBoss) continue;
            if (s_npcFilter == NpcFilter.Town && !npc.IsTown) continue;
            if (s_npcFilter == NpcFilter.Modded && !npc.IsModded) continue;
            if (tokens.Length > 0 && !MatchesMultiToken(npc.SearchBlob, tokens)) continue;
            res.Add(npc);
        }

        s_filteredNpcs = res;
        s_lastNpcQueryKey = key;
        return res;
    }

    private static void EnsureBuffCatalog()
    {
        if (s_allBuffs != null) return;

        int count = (int)(s_buffCountProp?.GetValue(null) ?? s_buffCountField?.GetValue(null) ?? 0);
        if (count <= 1) return;

        bool[]? debuffs = s_mainDebuffArrayField?.GetValue(null) as bool[];
        var list = new List<BuffEntry>(count);

        for (int id = 1; id < count; id++)
        {
            string name = (s_langGetBuffNameMethod?.Invoke(null, new object[] { id }) as string) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;

            string modName = GetModDisplayName(s_getModBuffMethod, ref s_modPropOnBuff, id);
            bool isDebuff = debuffs != null && id < debuffs.Length && debuffs[id];

            list.Add(new BuffEntry
            {
                Id = id,
                Name = name,
                ModName = modName,
                IsModded = modName != "Vanilla",
                IsDebuff = isDebuff,
                SearchBlob = $"{name} {modName} #{id} {id}".ToLowerInvariant(),
            });
        }

        s_allBuffs = list;
        s_lastBuffQueryKey = string.Empty;
    }

    private static List<BuffEntry> GetFilteredBuffs()
    {
        if (s_allBuffs == null) return new List<BuffEntry>();
        string key = $"{s_buffSearch}|{(int)s_buffFilter}";
        if (s_filteredBuffs != null && s_lastBuffQueryKey == key) return s_filteredBuffs;

        string[] tokens = TokenizeQuery(s_buffSearch);
        var res = new List<BuffEntry>(tokens.Length == 0 ? s_allBuffs.Count : 64);
        foreach (BuffEntry buff in s_allBuffs)
        {
            if (s_buffFilter == BuffFilter.Buffs && buff.IsDebuff) continue;
            if (s_buffFilter == BuffFilter.Debuffs && !buff.IsDebuff) continue;
            if (s_buffFilter == BuffFilter.Modded && !buff.IsModded) continue;
            if (tokens.Length > 0 && !MatchesMultiToken(buff.SearchBlob, tokens)) continue;
            res.Add(buff);
        }

        s_filteredBuffs = res;
        s_lastBuffQueryKey = key;
        return res;
    }

    // =========================================================================
    // Actions (Full Access in Both Singleplayer & Multiplayer)
    // =========================================================================
    private static void SyncInventorySlotIfMp(int slot, object itemObj)
    {
        if (!IsMultiplayer() || s_netSendDataMethod == null) return;
        int myPlayer = (int)(s_mainMyPlayerField?.GetValue(null) ?? 0);
        int prefix = Convert.ToInt32(s_itemPrefixField?.GetValue(itemObj) ?? 0);
        InvokeWithDefaults(s_netSendDataMethod, null, 5, -1, -1, null, myPlayer, (float)slot, (float)prefix);
    }

    private static void SpawnItem(int itemId, int desiredStack)
    {
        try
        {
            object? player = s_mainLocalPlayerProp?.GetValue(null);
            Array? inv = s_plInventoryField?.GetValue(player) as Array;
            if (player == null || inv == null || s_itemType == null) return;

            int targetSlot = -1;
            object? targetItem = null;
            bool stackedIntoExisting = false;

            int limit = Math.Min(50, inv.Length);

            for (int i = 0; i < limit; i++)
            {
                object? slotObj = inv.GetValue(i);
                if (slotObj == null) continue;
                int existingType = (int)(s_itemTypeField?.GetValue(slotObj) ?? 0);
                if (existingType != itemId) continue;
                int curStack = (int)(s_itemStackField?.GetValue(slotObj) ?? 0);
                int maxStk = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(slotObj) ?? 1));
                if (maxStk > 1 && curStack < maxStk)
                {
                    int newStack = Math.Clamp(curStack + desiredStack, 1, maxStk);
                    s_itemStackField?.SetValue(slotObj, newStack);
                    targetSlot = i;
                    targetItem = slotObj;
                    stackedIntoExisting = true;
                    break;
                }
            }

            if (targetItem == null)
            {
                for (int i = 0; i < limit; i++)
                {
                    object? slotObj = inv.GetValue(i);
                    if (slotObj == null)
                    {
                        slotObj = Activator.CreateInstance(s_itemType);
                        if (slotObj == null) continue;
                        inv.SetValue(slotObj, i);
                    }
                    bool isAir = s_itemIsAirProp != null
                        ? (bool)(s_itemIsAirProp.GetValue(slotObj) ?? false)
                        : ((int)(s_itemTypeField?.GetValue(slotObj) ?? 0) <= 0);
                    if (isAir)
                    {
                        targetSlot = i;
                        targetItem = slotObj;
                        break;
                    }
                }
            }

            if (targetItem == null)
            {
                object? mouseItem = s_mainMouseItemField?.GetValue(null);
                if (mouseItem != null)
                {
                    bool isAir = s_itemIsAirProp != null
                        ? (bool)(s_itemIsAirProp.GetValue(mouseItem) ?? false)
                        : ((int)(s_itemTypeField?.GetValue(mouseItem) ?? 0) <= 0);
                    if (isAir)
                    {
                        targetSlot = 58;
                        targetItem = mouseItem;
                    }
                }
            }

            if (targetItem == null)
            {
                SetToast("Inventory full!");
                return;
            }

            int finalStack;
            if (!stackedIntoExisting)
            {
                InvokeWithDefaults(s_itemSetDefaultsMethod, targetItem, itemId);
                int maxStack = Math.Max(1, (int)(s_itemMaxStackField?.GetValue(targetItem) ?? 1));
                finalStack = Math.Clamp(desiredStack, 1, maxStack);
                s_itemStackField?.SetValue(targetItem, finalStack);
            }
            else
            {
                finalStack = (int)(s_itemStackField?.GetValue(targetItem) ?? desiredStack);
            }

            if (targetSlot == 58 && inv.Length > 58)
            {
                inv.SetValue(targetItem, 58);
            }

            SyncInventorySlotIfMp(targetSlot, targetItem);
            PlayGrabSound();
            string itemName = (s_langGetItemNameMethod?.Invoke(null, new object[] { itemId }) as string) ?? $"Item #{itemId}";
            SetToast($"Spawned {itemName} x{finalStack} (slot {targetSlot})");
        }
        catch (Exception ex)
        {
            SetToast($"Spawn failed: {ex.Message}");
        }
    }

    private static void HealPlayer()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;
        if (s_plStatLifeField != null && s_plStatLifeMax2Field != null)
            s_plStatLifeField.SetValue(player, s_plStatLifeMax2Field.GetValue(player));
        if (s_plStatManaField != null && s_plStatManaMax2Field != null)
            s_plStatManaField.SetValue(player, s_plStatManaMax2Field.GetValue(player));
        SetToast("Restored full Health & Mana");
    }

    private static int ClearPlayerDebuffsSilent(object player)
    {
        if (s_plDelBuffMethod == null) return 0;
        int[]? buffTypes = s_plBuffTypeField?.GetValue(player) as int[];
        bool[]? debuffs = s_mainDebuffArrayField?.GetValue(null) as bool[];
        if (buffTypes == null || debuffs == null) return 0;

        int removed = 0;
        for (int i = buffTypes.Length - 1; i >= 0; i--)
        {
            int bt = buffTypes[i];
            if (bt > 0 && bt < debuffs.Length && debuffs[bt])
            {
                s_plDelBuffMethod.Invoke(player, new object[] { i });
                removed++;
            }
        }
        return removed;
    }

    private static void ClearPlayerDebuffs()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;
        int removed = ClearPlayerDebuffsSilent(player);
        SetToast($"Cleared {removed} debuff(s)");
    }

    private static void ClearAllPlayerBuffs()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plDelBuffMethod == null) return;
        int[]? buffTypes = s_plBuffTypeField?.GetValue(player) as int[];
        if (buffTypes == null) return;

        int removed = 0;
        for (int i = buffTypes.Length - 1; i >= 0; i--)
        {
            if (buffTypes[i] > 0)
            {
                s_plDelBuffMethod.Invoke(player, new object[] { i });
                removed++;
            }
        }
        SetToast($"Cleared {removed} buff(s)");
    }

    private static void ApplyPlayerBuff(BuffEntry entry)
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plAddBuffMethod == null) return;
        int ticks = s_buffDurationMode switch
        {
            0 => 5 * 60 * 60,
            1 => 30 * 60 * 60,
            _ => 10 * 60 * 60 * 60,
        };
        string durText = s_buffDurationMode switch { 0 => "5m", 1 => "30m", _ => "10h" };
        InvokeWithDefaults(s_plAddBuffMethod, player, entry.Id, ticks);
        SetToast($"Applied {entry.Name} ({durText})");
    }

    private static void TeleportPlayerTo(object player, float worldX, float worldY, string toast)
    {
        if (s_plTeleportMethod == null || s_vec2Ctor == null) return;
        object dest = s_vec2Ctor.Invoke(new object[] { worldX, worldY });
        InvokeWithDefaults(s_plTeleportMethod, player, dest, 1, 0);

        if (IsMultiplayer() && s_netSendDataMethod != null)
        {
            int myPlayer = (int)(s_mainMyPlayerField?.GetValue(null) ?? 0);
            InvokeWithDefaults(s_netSendDataMethod, null, 65, -1, -1, null, 0, (float)myPlayer, worldX, worldY, 1);
        }
        SetToast(toast);
    }

    private static void TeleportToSpawn()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;

        int sx = (int)(s_plSpawnXField?.GetValue(player) ?? -1);
        int sy = (int)(s_plSpawnYField?.GetValue(player) ?? -1);
        if (sx < 0 || sy < 0)
        {
            sx = (int)(s_mainSpawnTileXField?.GetValue(null) ?? 0);
            sy = (int)(s_mainSpawnTileYField?.GetValue(null) ?? 0);
        }
        TeleportPlayerTo(player, sx * 16f, (sy - 3) * 16f, $"Teleported to Spawn ({sx}, {sy})");
    }

    private static void TeleportToLastDeath()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_plLastDeathPosField == null || s_vec2XField == null || s_vec2YField == null) return;

        bool hasDeath = s_plShowLastDeathField == null || (bool)(s_plShowLastDeathField.GetValue(player) ?? false);
        object? deathPos = s_plLastDeathPosField.GetValue(player);
        if (!hasDeath || deathPos == null)
        {
            SetToast("No last death location recorded");
            return;
        }
        float dx = Convert.ToSingle(s_vec2XField.GetValue(deathPos));
        float dy = Convert.ToSingle(s_vec2YField.GetValue(deathPos));
        if (dx <= 0f && dy <= 0f)
        {
            SetToast("No last death location recorded");
            return;
        }
        TeleportPlayerTo(player, dx, dy, "Teleported to Last Death");
    }

    private static void ArmClickTeleport()
    {
        s_pendingCursorTeleport = true;
        s_visible = false;
        UnfocusAllTextInputs();
        s_dragging = false;
        s_resizing = false;
        SetToast("Click-Teleport armed");
    }

    private static (int tileX, int tileY) GetPlayerTileCoords()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player != null && s_plCenterProp != null && s_vec2XField != null && s_vec2YField != null)
        {
            object? center = s_plCenterProp.GetValue(player);
            if (center != null)
            {
                return ((int)(Convert.ToSingle(s_vec2XField.GetValue(center)) / 16f),
                        (int)(Convert.ToSingle(s_vec2YField.GetValue(center)) / 16f));
            }
        }
        return (0, 0);
    }

    private static (float x, float y) GetCursorWorldCoords()
    {
        object? mouseWorld = s_mainMouseWorldProp?.GetValue(null);
        if (mouseWorld != null && s_vec2XField != null && s_vec2YField != null)
        {
            return (Convert.ToSingle(s_vec2XField.GetValue(mouseWorld)), Convert.ToSingle(s_vec2YField.GetValue(mouseWorld)));
        }

        object? screenPos = s_mainScreenPosField?.GetValue(null);
        if (screenPos != null && s_vec2XField != null && s_vec2YField != null)
        {
            float spX = Convert.ToSingle(s_vec2XField.GetValue(screenPos));
            float spY = Convert.ToSingle(s_vec2YField.GetValue(screenPos));
            return (spX + GetRawMouseX(), spY + GetRawMouseY());
        }
        return (0f, 0f);
    }

    private static (int sx, int sy) WorldToUiScreen(float worldX, float worldY, int screenW, int screenH)
    {
        float spX = 0f, spY = 0f;
        object? sp = s_mainScreenPosField?.GetValue(null);
        if (sp != null && s_vec2XField != null && s_vec2YField != null)
        {
            spX = Convert.ToSingle(s_vec2XField.GetValue(sp));
            spY = Convert.ToSingle(s_vec2YField.GetValue(sp));
        }

        float zoomX = 1f, zoomY = 1f;
        object? vm = s_mainGameViewMatrixField?.GetValue(null);
        object? zoom = vm != null ? s_viewMatrixZoomProp?.GetValue(vm) : null;
        if (zoom != null && s_vec2XField != null && s_vec2YField != null)
        {
            zoomX = Convert.ToSingle(s_vec2XField.GetValue(zoom));
            zoomY = Convert.ToSingle(s_vec2YField.GetValue(zoom));
            if (zoomX <= 0.01f) zoomX = 1f;
            if (zoomY <= 0.01f) zoomY = 1f;
        }

        float uiScale = GetUiScale();
        float rawW = screenW * uiScale;
        float rawH = screenH * uiScale;
        float sx = ((worldX - spX - rawW * 0.5f) * zoomX + rawW * 0.5f) / uiScale;
        float sy = ((worldY - spY - rawH * 0.5f) * zoomY + rawH * 0.5f) / uiScale;
        return ((int)MathF.Round(sx), (int)MathF.Round(sy));
    }

    private static void ExecuteTeleportToCursor()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;
        (float wx, float wy) = GetCursorWorldCoords();
        TeleportPlayerTo(player, wx - 10f, wy - 21f, "Teleported to Cursor");
    }

    private static void RevealFullMap()
    {
        try
        {
            object? map = s_mainMapField?.GetValue(null);
            if (map == null) return;

            if (s_mapUpdateFn == null)
            {
                MethodInfo? updateMethod = map.GetType().GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int), typeof(int), typeof(byte) }, null);
                if (updateMethod == null) return;

                var mP = Expression.Parameter(typeof(object), "map");
                var xP = Expression.Parameter(typeof(int), "x");
                var yP = Expression.Parameter(typeof(int), "y");
                var lP = Expression.Parameter(typeof(byte), "light");
                s_mapUpdateFn = Expression.Lambda<Action<object, int, int, byte>>(
                    Expression.Call(Expression.Convert(mP, map.GetType()), updateMethod, xP, yP, lP),
                    mP, xP, yP, lP
                ).Compile();
            }

            int maxX = (int)(s_mainMaxTilesXField?.GetValue(null) ?? 0);
            int maxY = (int)(s_mainMaxTilesYField?.GetValue(null) ?? 0);
            for (int x = 0; x < maxX; x++)
            {
                for (int y = 0; y < maxY; y++)
                {
                    s_mapUpdateFn(map, x, y, 255);
                }
            }
            s_mainUpdateMapField?.SetValue(null, true);
            s_mainRefreshMapField?.SetValue(null, true);
            SetToast($"Revealed full map ({maxX}x{maxY})");
        }
        catch (Exception ex)
        {
            SetToast($"Reveal map failed: {ex.Message}");
        }
    }

    private static void SetWorldTime(bool dayTime, double time, string label)
    {
        s_mainDayTimeField?.SetValue(null, dayTime);
        s_mainTimeField?.SetValue(null, time);
        if (s_freezeTime)
        {
            s_frozenDayTime = dayTime;
            s_frozenTime = time;
        }
        SetToast(label);
    }

    private static bool GetSandstormHappening()
    {
        if (s_sandHappeningProp != null) return (bool)(s_sandHappeningProp.GetValue(null) ?? false);
        if (s_sandHappeningField != null) return (bool)(s_sandHappeningField.GetValue(null) ?? false);
        return false;
    }

    private static void ToggleRain()
    {
        bool raining = (bool)(s_mainRainingField?.GetValue(null) ?? false);
        if (raining)
        {
            s_mainStopRainMethod?.Invoke(null, null);
            SetToast("Rain stopped");
        }
        else
        {
            s_mainStartRainMethod?.Invoke(null, null);
            SetToast("Rain started");
        }
    }

    private static void ToggleSandstorm()
    {
        if (GetSandstormHappening())
        {
            s_sandStopMethod?.Invoke(null, null);
            SetToast("Sandstorm stopped");
        }
        else
        {
            s_sandStartMethod?.Invoke(null, null);
            SetToast("Sandstorm started");
        }
    }

    private static void ToggleSlimeRain(bool active)
    {
        if (active)
        {
            InvokeWithDefaults(s_mainStopSlimeRainMethod, null, true);
            SetToast("Slime Rain stopped");
        }
        else
        {
            InvokeWithDefaults(s_mainStartSlimeRainMethod, null, true);
            SetToast("Slime Rain started");
        }
    }

    private static void ClearWeather()
    {
        s_mainStopRainMethod?.Invoke(null, null);
        s_sandStopMethod?.Invoke(null, null);
        SetToast("Weather cleared");
    }

    private static void ButcherHostileNpcs()
    {
        Array? npcs = s_mainNpcArrayField?.GetValue(null) as Array;
        if (npcs == null) return;

        int killed = 0;
        for (int i = 0; i < npcs.Length; i++)
        {
            object? npc = npcs.GetValue(i);
            if (npc == null) continue;
            bool active = (bool)(s_npcActiveField?.GetValue(npc) ?? false);
            if (!active) continue;
            bool friendly = (bool)(s_npcFriendlyField?.GetValue(npc) ?? false);
            bool town = (bool)(s_npcTownField?.GetValue(npc) ?? false);
            if (friendly || town) continue;

            if (s_npcStrikeKillMethod != null)
            {
                s_npcStrikeKillMethod.Invoke(npc, null);
            }
            else
            {
                s_npcLifeField?.SetValue(npc, 0);
                s_npcActiveField?.SetValue(npc, false);
            }
            killed++;
        }
        SetToast($"Butchered {killed} hostile NPC(s)");
    }

    private static void ClearAllProjectiles()
    {
        Array? projs = s_mainProjArrayField?.GetValue(null) as Array;
        if (projs == null) return;

        int cleared = 0;
        for (int i = 0; i < projs.Length; i++)
        {
            object? proj = projs.GetValue(i);
            if (proj == null) continue;
            bool active = (bool)(s_projActiveField?.GetValue(proj) ?? false);
            if (!active) continue;
            s_projActiveField?.SetValue(proj, false);
            cleared++;
        }
        SetToast($"Cleared {cleared} projectile(s)");
    }

    private static void ClearDroppedItems()
    {
        Array? items = s_mainItemArrayField?.GetValue(null) as Array;
        if (items == null) return;

        int cleared = 0;
        for (int i = 0; i < items.Length; i++)
        {
            object? item = items.GetValue(i);
            if (item == null) continue;
            int type = (int)(s_itemTypeField?.GetValue(item) ?? 0);
            if (type <= 0) continue;

            if (s_itemTurnToAirMethod != null)
            {
                InvokeWithDefaults(s_itemTurnToAirMethod, item);
            }
            else
            {
                s_itemTypeField?.SetValue(item, 0);
                s_itemStackField?.SetValue(item, 0);
            }
            s_entityActiveField?.SetValue(item, false);
            cleared++;
        }
        SetToast($"Cleared {cleared} dropped item(s)");
    }

    private static void SpawnNpc(NpcEntry entry, int count, bool atCursor)
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null || s_npcNewNpcMethod == null || s_plCenterProp == null ||
            s_vec2XField == null || s_vec2YField == null) return;

        int baseX, baseY;
        if (atCursor)
        {
            (float wx, float wy) = GetCursorWorldCoords();
            baseX = (int)wx;
            baseY = (int)wy;
        }
        else
        {
            object? center = s_plCenterProp.GetValue(player);
            if (center == null) return;
            baseX = (int)Convert.ToSingle(s_vec2XField.GetValue(center)) + 160;
            baseY = (int)Convert.ToSingle(s_vec2YField.GetValue(center)) - 40;
        }

        object? source = s_plGetSourceMiscMethod?.Invoke(player, new object[] { "IosDebugMenu" })
            ?? s_entityNaturalSourceMethod?.Invoke(null, null);

        for (int i = 0; i < count; i++)
        {
            int jitter = count > 1 ? (i - count / 2) * 28 : 0;
            InvokeWithDefaults(s_npcNewNpcMethod, null, source, baseX + jitter, baseY, entry.Id);
        }
        SetToast($"Spawned {entry.Name} x{count}");
    }

    private static void PlayGrabSound()
    {
        try
        {
            if (s_soundPlayMethod == null || s_soundGrabValue == null) return;
            InvokeWithDefaults(s_soundPlayMethod, null, s_soundGrabValue);
        }
        catch
        {
            // Audio feedback is best-effort
        }
    }

    // =========================================================================
    // Unified Text Input (Search Boxes + Item Editor Numeric Fields) & Drawing
    // =========================================================================
    private static string GetActiveSearchText()
    {
        return s_tab switch
        {
            DebugTab.Items => s_itemSearch,
            DebugTab.Tiles => s_tileSearch,
            DebugTab.Npcs => s_npcSearch,
            DebugTab.Buffs => s_buffSearch,
            _ => string.Empty,
        };
    }

    private static void SetActiveSearchText(string value)
    {
        switch (s_tab)
        {
            case DebugTab.Items:
                if (s_itemSearch != value) { s_itemSearch = value; s_itemScroll = 0; }
                break;
            case DebugTab.Tiles:
                if (s_tileSearch != value) { s_tileSearch = value; s_tileScroll = 0; }
                break;
            case DebugTab.Npcs:
                if (s_npcSearch != value) { s_npcSearch = value; s_npcScroll = 0; }
                break;
            case DebugTab.Buffs:
                if (s_buffSearch != value) { s_buffSearch = value; s_buffScroll = 0; }
                break;
        }
    }

    private static string DeleteLastWord(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        int idx = s.Length - 1;
        while (idx >= 0 && char.IsWhiteSpace(s[idx])) idx--;
        while (idx >= 0 && !char.IsWhiteSpace(s[idx])) idx--;
        return idx < 0 ? string.Empty : s[..(idx + 1)];
    }

    private static void UpdateActiveTextInput()
    {
        bool enterDown = IsKeyDown(s_keyEnter);
        bool ctrl = IsCtrlOrCmdDown();
        bool aDown = IsKeyDown(s_keyA);
        bool uDown = IsKeyDown(s_keyU);
        bool backDown = IsKeyDown(s_keyBack);
        bool delDown = IsKeyDown(s_keyDelete);

        bool justEnter = enterDown && !s_prevEnterDown;
        bool justA = aDown && !s_prevADown;
        bool justU = uDown && !s_prevUDown;
        bool justBack = backDown && !s_prevBackDown;
        bool justDel = delDown && !s_prevDeleteDown;

        s_prevEnterDown = enterDown;
        s_prevADown = aDown;
        s_prevUDown = uDown;
        s_prevBackDown = backDown;
        s_prevDeleteDown = delDown;

        bool editorFocused = IsEditorFieldFocused();
        if (!s_searchFocused && !editorFocused) return;

        if (justEnter)
        {
            if (editorFocused)
            {
                CommitFocusedEditorField();
            }
            else
            {
                s_searchFocused = false;
                s_searchSelectAll = false;
            }
            return;
        }

        if (s_mainGetInputTextMethod == null) return;

        if (s_piWritingTextProp != null) s_piWritingTextProp.SetValue(null, true);
        else s_piWritingTextField?.SetValue(null, true);

        object? mainInst = s_mainInstanceField?.GetValue(null);
        if (mainInst != null) s_mainHandleImeMethod?.Invoke(mainInst, null);

        string current = editorFocused ? GetEditorFieldText() : GetActiveSearchText();
        bool selectAll = editorFocused ? GetEditorFieldSelectAll() : s_searchSelectAll;

        void SetVal(string v, bool sel)
        {
            if (editorFocused) SetEditorFieldText(v, sel);
            else { SetActiveSearchText(v); s_searchSelectAll = sel; }
        }

        if (ctrl && justA)
        {
            SetVal(current, current.Length > 0);
            InvokeWithDefaults(s_mainGetInputTextMethod, null, string.Empty);
            return;
        }

        if (ctrl && justU)
        {
            SetVal(string.Empty, false);
            InvokeWithDefaults(s_mainGetInputTextMethod, null, string.Empty);
            return;
        }

        if (ctrl && justBack)
        {
            SetVal(selectAll ? string.Empty : DeleteLastWord(current), false);
            InvokeWithDefaults(s_mainGetInputTextMethod, null, string.Empty);
            return;
        }

        if (selectAll && (justBack || justDel))
        {
            SetVal(string.Empty, false);
            InvokeWithDefaults(s_mainGetInputTextMethod, null, string.Empty);
            return;
        }

        string updated = (InvokeWithDefaults(s_mainGetInputTextMethod, null, current) as string) ?? current;

        if (selectAll)
        {
            if (updated.Length < current.Length)
            {
                SetVal(string.Empty, false);
            }
            else if (updated.Length > current.Length && updated.StartsWith(current, StringComparison.Ordinal))
            {
                SetVal(updated[current.Length..], false);
            }
            else if (updated != current)
            {
                SetVal(updated, false);
            }
        }
        else if (updated != current)
        {
            SetVal(updated, false);
        }
    }

    private static int GetRawMouseX()
    {
        if (s_piMouseXProp != null) return (int)(s_piMouseXProp.GetValue(null) ?? 0);
        if (s_piMouseXField != null) return (int)(s_piMouseXField.GetValue(null) ?? 0);
        return 0;
    }

    private static int GetRawMouseY()
    {
        if (s_piMouseYProp != null) return (int)(s_piMouseYProp.GetValue(null) ?? 0);
        if (s_piMouseYField != null) return (int)(s_piMouseYField.GetValue(null) ?? 0);
        return 0;
    }

    private static float GetUiScale()
    {
        float scale = 1f;
        if (s_mainUiScaleProp != null) scale = Convert.ToSingle(s_mainUiScaleProp.GetValue(null) ?? 1f);
        else if (s_mainUiScaleField != null) scale = Convert.ToSingle(s_mainUiScaleField.GetValue(null) ?? 1f);
        return scale > 0.01f ? scale : 1f;
    }

    private static (int x, int y) GetUiMouseInDraw()
    {
        if (s_mainMouseXField != null && s_mainMouseYField != null)
        {
            s_lastDrawMx = (int)(s_mainMouseXField.GetValue(null) ?? 0);
            s_lastDrawMy = (int)(s_mainMouseYField.GetValue(null) ?? 0);
            return (s_lastDrawMx, s_lastDrawMy);
        }

        float scale = GetUiScale();
        s_lastDrawMx = (int)(GetRawMouseX() / scale);
        s_lastDrawMy = (int)(GetRawMouseY() / scale);
        return (s_lastDrawMx, s_lastDrawMy);
    }

    private static (int x, int y) GetPreUpdateUiMouse()
    {
        object? ms = s_piMouseInfoProp?.GetValue(null) ?? s_piMouseInfoField?.GetValue(null);
        if (ms != null)
        {
            float scale = GetUiScale();
            int rawX = s_msXProp != null ? (int)(s_msXProp.GetValue(ms) ?? 0) : (int)(s_msXField?.GetValue(ms) ?? 0);
            int rawY = s_msYProp != null ? (int)(s_msYProp.GetValue(ms) ?? 0) : (int)(s_msYField?.GetValue(ms) ?? 0);
            return ((int)(rawX / scale), (int)(rawY / scale));
        }

        if (s_lastDrawMx >= 0 && s_lastDrawMy >= 0)
        {
            return (s_lastDrawMx, s_lastDrawMy);
        }

        float s = GetUiScale();
        return ((int)(GetRawMouseX() / s), (int)(GetRawMouseY() / s));
    }

    private static int ReadAndConsumeScrollDelta()
    {
        int delta = 0;
        if (s_piScrollWheelUiProp != null)
        {
            delta = (int)(s_piScrollWheelUiProp.GetValue(null) ?? 0);
            if (delta != 0) s_piScrollWheelUiProp.SetValue(null, 0);
        }
        else if (s_piScrollWheelUiField != null)
        {
            delta = (int)(s_piScrollWheelUiField.GetValue(null) ?? 0);
            if (delta != 0) s_piScrollWheelUiField.SetValue(null, 0);
        }
        return delta;
    }

    private static void DrawSectionHeader(object sb, string title, int x, int y, int w)
    {
        DrawText(sb, title, x + 2, y, ColMuted, 0.75f);
        float tw = MeasureTextWidth(title, 0.75f);
        int lineX = x + (int)tw + 10;
        if (lineX < x + w - 4)
        {
            DrawFilledRect(sb, lineX, y + 9, x + w - lineX, 1, ColBorder);
        }
    }

    private static void DrawSearchBox(
        object sb,
        int x,
        int y,
        int w,
        int h,
        string text,
        string placeholder,
        int mx,
        int my,
        bool justLeft,
        bool justRight,
        Action onClear)
    {
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        if (justLeft)
        {
            s_searchFocused = hover;
            if (hover) CancelEditorFieldFocus();
            else s_searchSelectAll = false;
        }
        else if (justRight && hover)
        {
            onClear();
            CancelEditorFieldFocus();
            s_searchFocused = true;
            s_searchSelectAll = false;
        }

        DrawFilledRect(sb, x, y, w, h, ColInputBg);
        DrawBorder(sb, x, y, w, h, s_searchFocused ? ColAccent : (hover ? ColBtnHover : ColBorder));

        bool empty = string.IsNullOrEmpty(text);
        string shown = empty && !s_searchFocused ? placeholder : text;
        string displayText = FitText(shown, Math.Max(40, w - 16), 0.76f);

        if (s_searchFocused && s_searchSelectAll && !empty)
        {
            float selW = MeasureTextWidth(displayText, 0.76f);
            int boxW = Math.Clamp((int)MathF.Ceiling(selW) + 4, 8, Math.Max(8, w - 12));
            DrawFilledRect(sb, x + 6, y + 3, boxW, h - 6, ColSelectBg);
        }

        if (s_searchFocused && !s_searchSelectAll && (Environment.TickCount64 / 450) % 2 == 0)
        {
            displayText += "|";
        }
        uint col = empty && !s_searchFocused ? ColMuted : ColText;
        DrawText(sb, displayText, x + 8, y + 4, col, 0.76f);
    }

    private static int DrawTabButton(
        object sb,
        string label,
        DebugTab tab,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft)
    {
        bool active = s_tab == tab;
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        uint bg = active ? ColAccent : (hover ? ColBtnHover : ColBtn);
        DrawFilledRect(sb, x, y, w, h, bg);
        DrawBorder(sb, x, y, w, h, active ? ColAccent : ColBorder);
        DrawTextCentered(sb, label, x, y, w, h, ColText, 0.74f);

        if (hover && justLeft)
        {
            SwitchTab(tab);
        }
        return w;
    }

    private static bool DrawButton(
        object sb,
        string label,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft,
        uint normalBg,
        uint hoverBg,
        float textScale = 0.76f)
    {
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        DrawFilledRect(sb, x, y, w, h, hover ? hoverBg : normalBg);
        DrawBorder(sb, x, y, w, h, ColBorder);
        DrawTextCentered(sb, FitText(label, Math.Max(12, w - 8), textScale), x, y, w, h, ColText, textScale);
        return hover && justLeft;
    }

    private static bool DrawToggleButton(
        object sb,
        string label,
        bool active,
        int x,
        int y,
        int w,
        int h,
        int mx,
        int my,
        bool justLeft)
    {
        bool hover = mx >= x && mx <= x + w && my >= y && my <= y + h;
        uint bg = active ? ColActiveGreen : (hover ? ColBtnHover : ColBtn);
        DrawFilledRect(sb, x, y, w, h, bg);
        DrawBorder(sb, x, y, w, h, active ? ColSpBadge : ColBorder);
        DrawTextCentered(sb, FitText(label, Math.Max(12, w - 8), 0.74f), x, y, w, h, ColText, 0.74f);
        return hover && justLeft;
    }

    private static int DrawInteractiveScrollbar(
        object sb,
        int x,
        int y,
        int w,
        int h,
        int scroll,
        int visible,
        int total,
        int mx,
        int my,
        bool leftDown,
        bool justLeft)
    {
        DrawFilledRect(sb, x, y, w, h, Rgba(20, 22, 28, 220));
        if (total <= visible || total <= 0) return 0;

        int maxScroll = Math.Max(1, total - visible);
        int thumbH = Math.Max(22, (int)((double)visible / total * h));
        int trackSpan = Math.Max(1, h - thumbH);

        bool hoverTrack = mx >= x - 2 && mx <= x + w + 2 && my >= y && my <= y + h;
        if (justLeft && hoverTrack)
        {
            s_draggingScroll = true;
        }

        if (s_draggingScroll && leftDown)
        {
            double frac = Math.Clamp((double)(my - y - thumbH * 0.5) / trackSpan, 0.0, 1.0);
            scroll = (int)Math.Round(frac * maxScroll);
        }

        scroll = Math.Clamp(scroll, 0, maxScroll);
        int thumbY = y + (int)((double)scroll / maxScroll * trackSpan);
        DrawFilledRect(sb, x + 1, thumbY, w - 2, thumbH, (hoverTrack || s_draggingScroll) ? ColAccent : ColAccentDim);
        return scroll;
    }

    private static void DrawItemIcon(object sb, int itemId, int x, int y, int boxSize)
    {
        if (s_drawTexSrcDestFn == null || s_itemTexArrayField == null) return;

        Array? itemAssets = s_itemTexArrayField.GetValue(null) as Array;
        if (itemAssets == null || itemId <= 0 || itemId >= itemAssets.Length) return;

        object? asset = itemAssets.GetValue(itemId);
        if (asset == null) return;

        bool loaded = (bool)(s_itemAssetIsLoadedProp?.GetValue(asset) ?? false);
        if (!loaded)
        {
            object? mainInst = s_mainInstanceField?.GetValue(null);
            if (mainInst != null) s_mainLoadItemMethod?.Invoke(mainInst, new object[] { itemId });
            loaded = (bool)(s_itemAssetIsLoadedProp?.GetValue(asset) ?? false);
            if (!loaded) return;
        }

        object? tex = s_itemAssetValueProp?.GetValue(asset);
        if (tex == null) return;

        int srcX = 0, srcY = 0, srcW = 0, srcH = 0;
        Array? anims = s_mainItemAnimationsField?.GetValue(null) as Array;
        object? anim = (anims != null && itemId < anims.Length) ? anims.GetValue(itemId) : null;
        if (anim != null && s_drawAnimGetFrameMethod != null)
        {
            try
            {
                object? rect = s_drawAnimGetFrameMethod.Invoke(anim, new object[] { tex, -1 });
                if (rect != null)
                {
                    srcX = (int)(s_rectXField?.GetValue(rect) ?? 0);
                    srcY = (int)(s_rectYField?.GetValue(rect) ?? 0);
                    srcW = (int)(s_rectWField?.GetValue(rect) ?? 0);
                    srcH = (int)(s_rectHField?.GetValue(rect) ?? 0);
                }
            }
            catch
            {
                srcW = 0;
            }
        }

        if (srcW <= 0 || srcH <= 0)
        {
            srcX = 0;
            srcY = 0;
            srcW = (int)(s_texWProp?.GetValue(tex) ?? 0);
            srcH = (int)(s_texHProp?.GetValue(tex) ?? 0);
        }

        if (srcW <= 0 || srcH <= 0) return;

        float fit = Math.Min((float)boxSize / srcW, (float)boxSize / srcH);
        int dw = Math.Max(1, (int)MathF.Round(srcW * fit));
        int dh = Math.Max(1, (int)MathF.Round(srcH * fit));
        int dx = x + (boxSize - dw) / 2;
        int dy = y + (boxSize - dh) / 2;

        s_drawTexSrcDestFn(sb, tex, dx, dy, dw, dh, srcX, srcY, srcW, srcH, 0xFFFFFFFFu);
    }

    private static void DrawBuffIcon(object sb, int buffId, int x, int y, int boxSize)
    {
        if (s_drawTexSrcDestFn == null || s_buffTexArrayField == null) return;

        Array? buffAssets = s_buffTexArrayField.GetValue(null) as Array;
        if (buffAssets == null || buffId <= 0 || buffId >= buffAssets.Length) return;

        object? asset = buffAssets.GetValue(buffId);
        if (asset == null) return;

        bool loaded = (bool)(s_buffAssetIsLoadedProp?.GetValue(asset) ?? false);
        if (!loaded)
        {
            object? mainInst = s_mainInstanceField?.GetValue(null);
            if (mainInst != null) s_mainLoadBuffMethod?.Invoke(mainInst, new object[] { buffId });
            loaded = (bool)(s_buffAssetIsLoadedProp?.GetValue(asset) ?? false);
            if (!loaded) return;
        }

        object? tex = s_buffAssetValueProp?.GetValue(asset);
        if (tex == null) return;

        int srcW = (int)(s_texWProp?.GetValue(tex) ?? 0);
        int srcH = (int)(s_texHProp?.GetValue(tex) ?? 0);
        if (srcW <= 0 || srcH <= 0) return;

        float fit = Math.Min((float)boxSize / srcW, (float)boxSize / srcH);
        int dw = Math.Max(1, (int)MathF.Round(srcW * fit));
        int dh = Math.Max(1, (int)MathF.Round(srcH * fit));
        int dx = x + (boxSize - dw) / 2;
        int dy = y + (boxSize - dh) / 2;

        s_drawTexSrcDestFn(sb, tex, dx, dy, dw, dh, 0, 0, srcW, srcH, 0xFFFFFFFFu);
    }

    private static void DrawFilledRect(object sb, int x, int y, int w, int h, uint packedColor)
    {
        if (w <= 0 || h <= 0 || s_drawRectFn == null || GetMagicPixelObject() == null) return;
        s_drawRectFn(sb, x, y, w, h, packedColor);
    }

    private static void DrawBorder(object sb, int x, int y, int w, int h, uint packedColor)
    {
        if (w <= 1 || h <= 1 || s_drawRectFn == null || GetMagicPixelObject() == null) return;
        s_drawRectFn(sb, x, y, w, 1, packedColor);
        s_drawRectFn(sb, x, y + h - 1, w, 1, packedColor);
        s_drawRectFn(sb, x, y, 1, h, packedColor);
        s_drawRectFn(sb, x + w - 1, y, 1, h, packedColor);
    }

    private static float MeasureTextWidth(string text, float scale)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        object? font = GetMouseFont();
        if (font != null && s_measureTextWidthFn != null)
        {
            return s_measureTextWidthFn(font, text) * scale;
        }
        return text.Length * 9f * scale;
    }

    private static string FitText(string text, int maxPx, float scale)
    {
        if (string.IsNullOrEmpty(text) || maxPx <= 10) return string.Empty;
        if (MeasureTextWidth(text, scale) <= maxPx) return text;

        int lo = 1;
        int hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            string cand = string.Concat(text.AsSpan(0, mid), "..");
            if (MeasureTextWidth(cand, scale) <= maxPx) lo = mid;
            else hi = mid - 1;
        }
        return lo <= 1 ? text[..1] : string.Concat(text.AsSpan(0, lo), "..");
    }

    private static void DrawText(object sb, string text, float x, float y, uint packedColor, float scale)
    {
        object? font = GetMouseFont();
        if (font == null || string.IsNullOrEmpty(text)) return;
        s_drawTextFn?.Invoke(sb, font, text, x, y, packedColor, scale);
    }

    private static void DrawTextCentered(object sb, string text, int x, int y, int w, int h, uint packedColor, float scale)
    {
        object? font = GetMouseFont();
        if (font == null || string.IsNullOrEmpty(text)) return;
        float textW = MeasureTextWidth(text, scale);
        float textH = 22f * scale;
        float tx = x + Math.Max(2f, (w - textW) * 0.5f);
        float ty = y + Math.Max(1f, (h - textH) * 0.5f);
        s_drawTextFn?.Invoke(sb, font, text, tx, ty, packedColor, scale);
    }

    private static void DrawTextRight(object sb, string text, int rightX, float y, uint packedColor, float scale)
    {
        object? font = GetMouseFont();
        if (font == null || string.IsNullOrEmpty(text)) return;
        float textW = MeasureTextWidth(text, scale);
        s_drawTextFn?.Invoke(sb, font, text, rightX - textW, y, packedColor, scale);
    }

    private static void SetToast(string msg)
    {
        s_statusText = msg;
        s_statusExpireTickMs = Environment.TickCount64 + 3200;
    }

    private static void LogThrottled(string msg)
    {
        if (s_errorCount < 10)
        {
            s_errorCount++;
            s_log?.Invoke($"[DebugMenu] {msg}");
        }
    }
}
