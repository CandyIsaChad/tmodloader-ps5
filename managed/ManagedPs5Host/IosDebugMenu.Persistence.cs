using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace ManagedProbe;

public static partial class IosDebugMenu
{
    private enum EditorContainer
    {
        Inventory = 0,  // player.inventory[0..57] (0..49 main, 50..53 coins, 54..57 ammo)
        Trash = 1,      // player.trashItem (single slot 0)
        Armor = 2,      // player.armor[0..19] (0..2 armor, 3..9 acc, 10..12 vanity armor, 13..19 vanity acc)
        Dye = 3,        // player.dye[0..9]
        MiscEquips = 4, // player.miscEquips[0..4] (Pet, Light, Cart, Mount, Hook)
        MiscDyes = 5,   // player.miscDyes[0..4]
        Bank1 = 6,      // player.bank.item[0..39]  (Piggy Bank)
        Bank2 = 7,      // player.bank2.item[0..39] (Safe)
        Bank3 = 8,      // player.bank3.item[0..39] (Defender's Forge)
        Bank4 = 9,      // player.bank4.item[0..39] (Void Vault)
    }

    public sealed class ItemOverrideRecord
    {
        public string Container { get; set; } = nameof(EditorContainer.Inventory);
        public int Slot { get; set; }
        public string ItemKey { get; set; } = string.Empty;
        public string ItemName { get; set; } = string.Empty;
        public Dictionary<string, int> Ints { get; set; } = new();
        public Dictionary<string, float> Floats { get; set; } = new();
        public Dictionary<string, bool> Bools { get; set; } = new();

        public bool IsEmpty => Ints.Count == 0 && Floats.Count == 0 && Bools.Count == 0;

        public ItemOverrideRecord CloneFor(string container, int slot, string itemKey, string itemName)
        {
            return new ItemOverrideRecord
            {
                Container = container,
                Slot = slot,
                ItemKey = itemKey,
                ItemName = itemName,
                Ints = new Dictionary<string, int>(Ints, StringComparer.Ordinal),
                Floats = new Dictionary<string, float>(Floats, StringComparer.Ordinal),
                Bools = new Dictionary<string, bool>(Bools, StringComparer.Ordinal),
            };
        }

        public string Summary()
        {
            var parts = new List<string>(Ints.Count + Floats.Count + Bools.Count);
            foreach (var kv in Ints) parts.Add($"{kv.Key}={kv.Value}");
            foreach (var kv in Floats) parts.Add($"{kv.Key}={kv.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
            foreach (var kv in Bools) parts.Add($"{kv.Key}={(kv.Value ? "1" : "0")}");
            return parts.Count == 0 ? "(none)" : string.Join(", ", parts);
        }
    }

    public sealed class OverrideFileDto
    {
        public int Version { get; set; } = 1;
        public string PlayerName { get; set; } = string.Empty;
        public List<ItemOverrideRecord> Overrides { get; set; } = new();
    }

    private static readonly JsonSerializerOptions s_overrideJsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly EditorContainer[] s_allPersistContainers =
    {
        EditorContainer.Armor,
        EditorContainer.Inventory,
        EditorContainer.MiscEquips,
        EditorContainer.Dye,
        EditorContainer.MiscDyes,
        EditorContainer.Bank1,
        EditorContainer.Bank2,
        EditorContainer.Bank3,
        EditorContainer.Bank4,
        EditorContainer.Trash,
    };

    // Tracks overrides directly on live Terraria.Item instances so moving/equipping an edited item
    // automatically carries its saved edits to its new slot (via reference identity)!
    private static readonly ConditionalWeakTable<object, ItemOverrideRecord> s_liveOverrides = new();
    private static readonly List<ItemOverrideRecord> s_savedOverrides = new();
    private static readonly Dictionary<string, FieldInfo?> s_overrideFieldMap = new(StringComparer.Ordinal);
    private static readonly object s_persistLock = new();

    private static bool s_persistEnabled = true;
    private static string s_fallbackSaveDir = string.Empty;
    private static string s_persistPlayerName = string.Empty;
    private static string s_persistFilePath = string.Empty;
    private static string s_lastPersistError = string.Empty;
    private static WeakReference<object>? s_persistLastPlayerRef;
    private static bool s_persistLoadedForSession;
    private static bool s_persistLoggedFirstSave;
    private static long s_persistNextCheckMs;
    private static long s_persistNextRelocateMs;
    private static bool s_persistHooksInstalled;
    private static bool s_persistDirty;

    // Reflection handles for player containers, PlayerItemSlotID, and save paths
    private static FieldInfo? s_mainSavePathField;
    private static PropertyInfo? s_mainSavePathProp;
    private static FieldInfo? s_mainPlayerPathField;
    private static PropertyInfo? s_mainPlayerPathProp;
    private static FieldInfo? s_mainActivePlayerFileField;
    private static PropertyInfo? s_mainActivePlayerFileProp;
    private static PropertyInfo? s_pfdPathProp;
    private static FieldInfo? s_pfdPathField;
    private static PropertyInfo? s_pfdIsCloudProp;
    private static FieldInfo? s_pfdIsCloudField;

    private static FieldInfo? s_plNameField;
    private static FieldInfo? s_plArmorField;
    private static FieldInfo? s_plDyeField;
    private static FieldInfo? s_plMiscEquipsField;
    private static FieldInfo? s_plMiscDyesField;
    private static FieldInfo? s_plTrashItemField;
    private static FieldInfo? s_plBank1Field;
    private static FieldInfo? s_plBank2Field;
    private static FieldInfo? s_plBank3Field;
    private static FieldInfo? s_plBank4Field;
    private static FieldInfo? s_chestItemField;

    // Network slot base IDs from Terraria.ID.PlayerItemSlotID (standard 1.4.4 fallbacks)
    private static int s_netSlotInv0 = 0;
    private static int s_netSlotArmor0 = 59;
    private static int s_netSlotDye0 = 79;
    private static int s_netSlotMisc0 = 89;
    private static int s_netSlotMiscDye0 = 94;
    private static int s_netSlotBank1_0 = 99;
    private static int s_netSlotBank2_0 = 139;
    private static int s_netSlotTrash = 179;
    private static int s_netSlotBank3_0 = 180;
    private static int s_netSlotBank4_0 = 220;

    private static void SetPersistenceFallbackDir(string? saveDir)
    {
        if (!string.IsNullOrWhiteSpace(saveDir))
        {
            s_fallbackSaveDir = saveDir;
        }
    }

    private static string GetLastPersistErrorShort()
    {
        if (string.IsNullOrEmpty(s_lastPersistError)) return "err";
        return s_lastPersistError.Length > 28 ? s_lastPersistError[..28] : s_lastPersistError;
    }

    private static void InstallPersistenceHooks(Assembly tml, List<Hook> hooks, List<ILHook> ilHooks, Action<string> log)
    {
        if (s_persistHooksInstalled) return;
        const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        try
        {
            Type? playerHooksType = tml.GetType("Terraria.Player+Hooks", throwOnError: false);
            MethodInfo? enterWorld = playerHooksType?.GetMethod("EnterWorld", BF, null, new[] { typeof(int) }, null);
            if (enterWorld != null)
            {
                hooks.Add(new Hook(enterWorld, new Action<Action<int>, int>((orig, playerIndex) =>
                {
                    orig(playerIndex);
                    OnPersistEnteredWorld();
                })));
            }

            // Use ILHook for SavePlayer(PlayerFileData, bool) to avoid closed-type delegate mismatch
            Type? playerType = tml.GetType("Terraria.Player", throwOnError: false);
            MethodInfo? savePlayer = FindMethodByPrefix(playerType, "SavePlayer", BF);
            MethodInfo? beforeSave = typeof(IosDebugMenu).GetMethod(nameof(OnBeforePlayerSave), BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (savePlayer != null && beforeSave != null && savePlayer.GetParameters().Length >= 1 &&
                savePlayer.GetParameters()[0].ParameterType.Name.Contains("PlayerFileData", StringComparison.Ordinal))
            {
                ilHooks.Add(new ILHook(savePlayer, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Call, beforeSave);
                }));
            }

            s_persistHooksInstalled = true;
            log($"[DebugMenu] Item override persistence hooks installed (enterWorld={enterWorld != null}, savePlayer={savePlayer != null}, fields={s_overrideFieldMap.Count}, fallback={s_fallbackSaveDir}).");
        }
        catch (Exception ex)
        {
            log($"[DebugMenu] Warning: Could not install item override persistence hooks: {ex.Message}");
        }
    }

    private static void ResolvePersistenceHandles(Assembly tml)
    {
        const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags BFI = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        if (s_mainType != null)
        {
            s_mainSavePathField = s_mainType.GetField("SavePath", BF);
            s_mainSavePathProp = s_mainType.GetProperty("SavePath", BF);
            s_mainPlayerPathField = s_mainType.GetField("PlayerPath", BF);
            s_mainPlayerPathProp = s_mainType.GetProperty("PlayerPath", BF);
            s_mainActivePlayerFileField = s_mainType.GetField("ActivePlayerFileData", BF);
            s_mainActivePlayerFileProp = s_mainType.GetProperty("ActivePlayerFileData", BF);

            Type? pfdType = s_mainActivePlayerFileProp?.PropertyType ?? s_mainActivePlayerFileField?.FieldType;
            if (pfdType != null)
            {
                s_pfdPathProp = pfdType.GetProperty("Path", BFI | BindingFlags.FlattenHierarchy);
                s_pfdPathField = pfdType.GetField("Path", BFI | BindingFlags.FlattenHierarchy);
                s_pfdIsCloudProp = pfdType.GetProperty("IsCloudSave", BFI | BindingFlags.FlattenHierarchy);
                s_pfdIsCloudField = pfdType.GetField("IsCloudSave", BFI | BindingFlags.FlattenHierarchy);
            }
        }

        if (s_playerType != null)
        {
            s_plNameField = s_playerType.GetField("name", BFI);
            s_plArmorField = s_playerType.GetField("armor", BFI);
            s_plDyeField = s_playerType.GetField("dye", BFI);
            s_plMiscEquipsField = s_playerType.GetField("miscEquips", BFI);
            s_plMiscDyesField = s_playerType.GetField("miscDyes", BFI);
            s_plTrashItemField = s_playerType.GetField("trashItem", BFI);
            s_plBank1Field = s_playerType.GetField("bank", BFI);
            s_plBank2Field = s_playerType.GetField("bank2", BFI);
            s_plBank3Field = s_playerType.GetField("bank3", BFI);
            s_plBank4Field = s_playerType.GetField("bank4", BFI);
        }

        Type? chestType = tml.GetType("Terraria.Chest", throwOnError: false);
        s_chestItemField = chestType?.GetField("item", BFI);

        Type? slotIdType = tml.GetType("Terraria.ID.PlayerItemSlotID", throwOnError: false);
        if (slotIdType != null)
        {
            s_netSlotInv0 = ReadStaticInt(slotIdType, "Inventory0", s_netSlotInv0);
            s_netSlotArmor0 = ReadStaticInt(slotIdType, "Armor0", s_netSlotArmor0);
            s_netSlotDye0 = ReadStaticInt(slotIdType, "Dye0", s_netSlotDye0);
            s_netSlotMisc0 = ReadStaticInt(slotIdType, "Misc0", s_netSlotMisc0);
            s_netSlotMiscDye0 = ReadStaticInt(slotIdType, "MiscDye0", s_netSlotMiscDye0);
            s_netSlotBank1_0 = ReadStaticInt(slotIdType, "Bank1_0", s_netSlotBank1_0);
            s_netSlotBank2_0 = ReadStaticInt(slotIdType, "Bank2_0", s_netSlotBank2_0);
            s_netSlotTrash = ReadStaticInt(slotIdType, "TrashItem", s_netSlotTrash);
            s_netSlotBank3_0 = ReadStaticInt(slotIdType, "Bank3_0", s_netSlotBank3_0);
            s_netSlotBank4_0 = ReadStaticInt(slotIdType, "Bank4_0", s_netSlotBank4_0);
        }

        RebuildOverrideFieldMap();
    }

    private static int ReadStaticInt(Type type, string name, int fallback)
    {
        try
        {
            const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            FieldInfo? f = type.GetField(name, BF);
            if (f != null) return Convert.ToInt32(f.GetValue(null) ?? fallback);
            PropertyInfo? p = type.GetProperty(name, BF);
            if (p != null) return Convert.ToInt32(p.GetValue(null) ?? fallback);
        }
        catch { }
        return fallback;
    }

    private static void RebuildOverrideFieldMap()
    {
        s_overrideFieldMap.Clear();
        RegisterField("damage", s_itemDamageField);
        RegisterField("crit", s_itemCritField);
        RegisterField("useTime", s_itemUseTimeField);
        RegisterField("useAnimation", s_itemUseAnimField);
        RegisterField("knockBack", s_itemKnockBackField);
        RegisterField("scale", s_itemScaleField);
        RegisterField("defense", s_itemDefenseField);
        RegisterField("mana", s_itemManaField);
        RegisterField("pick", s_itemPickField);
        RegisterField("axe", s_itemAxeField);
        RegisterField("hammer", s_itemHammerField);
        RegisterField("shoot", s_itemShootField);
        RegisterField("shootSpeed", s_itemShootSpeedField);
        RegisterField("healLife", s_itemHealLifeField);
        RegisterField("healMana", s_itemHealManaField);
        RegisterField("buffType", s_itemBuffTypeField);
        RegisterField("buffTime", s_itemBuffTimeField);
        RegisterField("rare", s_itemRareField);
        RegisterField("value", s_itemValueField);
        RegisterField("maxStack", s_itemMaxStackField);
        RegisterField("createTile", s_itemCreateTileField);
        RegisterField("createWall", s_itemCreateWallField);
        RegisterField("placeStyle", s_itemPlaceStyleField);
        RegisterField("prefix", s_itemPrefixField);
        RegisterField("autoReuse", s_itemAutoReuseField);
        RegisterField("consumable", s_itemConsumableField);
        RegisterField("accessory", s_itemAccessoryField);
        RegisterField("material", s_itemMaterialField);
        RegisterField("channel", s_itemChannelField);
        RegisterField("noMelee", s_itemNoMeleeField);
        RegisterField("noUseGraphic", s_itemNoUseGraphicField);
    }

    private static void RegisterField(string key, FieldInfo? field)
    {
        if (field != null) s_overrideFieldMap[key] = field;
    }

    // =========================================================================
    // Container Access & Multiplayer Slot Mapping
    // =========================================================================
    private static int GetNetworkSlotId(EditorContainer container, int slot)
    {
        return container switch
        {
            EditorContainer.Inventory => s_netSlotInv0 + slot,
            EditorContainer.Trash => s_netSlotTrash,
            EditorContainer.Armor => s_netSlotArmor0 + slot,
            EditorContainer.Dye => s_netSlotDye0 + slot,
            EditorContainer.MiscEquips => s_netSlotMisc0 + slot,
            EditorContainer.MiscDyes => s_netSlotMiscDye0 + slot,
            EditorContainer.Bank1 => s_netSlotBank1_0 + slot,
            EditorContainer.Bank2 => s_netSlotBank2_0 + slot,
            EditorContainer.Bank3 => s_netSlotBank3_0 + slot,
            EditorContainer.Bank4 => s_netSlotBank4_0 + slot,
            _ => slot,
        };
    }

    private static void SyncContainerSlotIfMp(EditorContainer container, int slot, object itemObj)
    {
        int netSlot = GetNetworkSlotId(container, slot);
        SyncInventorySlotIfMp(netSlot, itemObj);
    }

    private static Array? GetContainerArray(object player, EditorContainer container)
    {
        return container switch
        {
            EditorContainer.Inventory => s_plInventoryField?.GetValue(player) as Array,
            EditorContainer.Armor => s_plArmorField?.GetValue(player) as Array,
            EditorContainer.Dye => s_plDyeField?.GetValue(player) as Array,
            EditorContainer.MiscEquips => s_plMiscEquipsField?.GetValue(player) as Array,
            EditorContainer.MiscDyes => s_plMiscDyesField?.GetValue(player) as Array,
            EditorContainer.Bank1 => GetChestItems(s_plBank1Field?.GetValue(player)),
            EditorContainer.Bank2 => GetChestItems(s_plBank2Field?.GetValue(player)),
            EditorContainer.Bank3 => GetChestItems(s_plBank3Field?.GetValue(player)),
            EditorContainer.Bank4 => GetChestItems(s_plBank4Field?.GetValue(player)),
            _ => null,
        };
    }

    private static Array? GetChestItems(object? chest)
    {
        return chest != null ? s_chestItemField?.GetValue(chest) as Array : null;
    }

    private static object? GetContainerItem(object? player, EditorContainer container, int slot)
    {
        if (player == null) return null;
        if (container == EditorContainer.Trash)
        {
            return s_plTrashItemField?.GetValue(player);
        }
        Array? arr = GetContainerArray(player, container);
        if (arr == null || slot < 0 || slot >= arr.Length) return null;
        return arr.GetValue(slot);
    }

    private static void SetContainerItem(object? player, EditorContainer container, int slot, object item)
    {
        if (player == null) return;
        if (container == EditorContainer.Trash)
        {
            s_plTrashItemField?.SetValue(player, item);
            return;
        }
        Array? arr = GetContainerArray(player, container);
        if (arr != null && slot >= 0 && slot < arr.Length)
        {
            arr.SetValue(item, slot);
        }
    }

    private static string GetContainerLabel(EditorContainer container, int slot)
    {
        return container switch
        {
            EditorContainer.Inventory => slot switch
            {
                < 10 => $"Hotbar #{slot + 1}",
                < 50 => $"Inv #{slot + 1}",
                < 54 => $"Coin #{slot - 49}",
                < 58 => $"Ammo #{slot - 53}",
                _ => $"Inv #{slot + 1}",
            },
            EditorContainer.Trash => "Trash Slot",
            EditorContainer.Armor => slot switch
            {
                0 => "Helmet",
                1 => "Chestplate",
                2 => "Leggings",
                >= 3 and <= 9 => $"Accessory #{slot - 2}",
                10 => "Vanity Head",
                11 => "Vanity Body",
                12 => "Vanity Legs",
                >= 13 and <= 19 => $"Vanity Acc #{slot - 12}",
                _ => $"Armor #{slot}",
            },
            EditorContainer.Dye => slot switch
            {
                0 => "Head Dye",
                1 => "Body Dye",
                2 => "Legs Dye",
                _ => $"Acc Dye #{slot - 2}",
            },
            EditorContainer.MiscEquips => slot switch
            {
                0 => "Pet",
                1 => "Light Pet",
                2 => "Minecart",
                3 => "Mount",
                4 => "Hook",
                _ => $"Misc #{slot + 1}",
            },
            EditorContainer.MiscDyes => slot switch
            {
                0 => "Pet Dye",
                1 => "Light Dye",
                2 => "Cart Dye",
                3 => "Mount Dye",
                4 => "Hook Dye",
                _ => $"Misc Dye #{slot + 1}",
            },
            EditorContainer.Bank1 => $"Piggy #{slot + 1}",
            EditorContainer.Bank2 => $"Safe #{slot + 1}",
            EditorContainer.Bank3 => $"Forge #{slot + 1}",
            EditorContainer.Bank4 => $"Void #{slot + 1}",
            _ => $"Slot #{slot + 1}",
        };
    }

    private static string GetItemKey(object item)
    {
        int type = (int)(s_itemTypeField?.GetValue(item) ?? 0);
        if (type <= 0) return string.Empty;

        try
        {
            object? modItem = s_getModItemMethod?.Invoke(null, new object[] { type });
            if (modItem != null)
            {
                PropertyInfo? fullNameProp = modItem.GetType().GetProperty("FullName");
                string? fn = fullNameProp?.GetValue(modItem) as string;
                if (!string.IsNullOrWhiteSpace(fn)) return fn;
            }
        }
        catch { }
        return $"v:{type}";
    }

    private static string GetItemDisplayNameSafe(object item)
    {
        int type = (int)(s_itemTypeField?.GetValue(item) ?? 0);
        if (type <= 0) return "Empty";
        return (s_langGetItemNameMethod?.Invoke(null, new object[] { type }) as string) ?? $"Item #{type}";
    }

    // =========================================================================
    // Session Lifecycle, Continuous Field Enforcement & Slot-Move Tracking
    // =========================================================================
    private static void ResetPersistenceSession()
    {
        lock (s_persistLock)
        {
            s_persistLoadedForSession = false;
            s_persistLastPlayerRef = null;
            s_persistNextCheckMs = 0;
            s_persistNextRelocateMs = 0;
            s_persistPlayerName = string.Empty;
            s_persistFilePath = string.Empty;
            s_savedOverrides.Clear();
            s_persistDirty = false;
        }
    }

    private static void OnPersistEnteredWorld()
    {
        lock (s_persistLock)
        {
            s_persistLoadedForSession = false;
            s_persistLastPlayerRef = null;
            s_persistNextCheckMs = 0;
            s_persistNextRelocateMs = Environment.TickCount64 + 6000;
        }
    }

    public static void OnBeforePlayerSave()
    {
        try
        {
            if (s_persistLoadedForSession && s_savedOverrides.Count > 0)
            {
                RescanTrackedItemLocations();
                if (s_persistDirty)
                {
                    SaveOverridesToDisk();
                }
            }
        }
        catch (Exception ex)
        {
            LogThrottled($"OnBeforePlayerSave error: {ex.Message}");
        }
    }

    private static void TickPersistence()
    {
        if (IsGameMenu())
        {
            if (s_persistLoadedForSession)
            {
                OnBeforePlayerSave();
                ResetPersistenceSession();
            }
            return;
        }

        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;

        string playerName = (s_plNameField?.GetValue(player) as string) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(playerName)) return;

        bool playerInstanceChanged = s_persistLastPlayerRef == null ||
                                     !s_persistLastPlayerRef.TryGetTarget(out object? lastPlayer) ||
                                     !ReferenceEquals(lastPlayer, player);

        long now = Environment.TickCount64;

        // Pass 0: Load & apply right when entering world, switching characters, or Player instance changes
        if (!s_persistLoadedForSession || playerInstanceChanged ||
            !string.Equals(s_persistPlayerName, playerName, StringComparison.Ordinal))
        {
            LoadAndApplyOverrides(player, playerName);
            s_persistLoadedForSession = true;
            s_persistLastPlayerRef = new WeakReference<object>(player);
            s_persistNextCheckMs = now + 750;
            s_persistNextRelocateMs = now + 6000;
            return;
        }

        // Ongoing enforcement & slot-move tracking (runs every 1.2s in BOTH SP & MP!).
        // Catches delayed server SyncEquipment / SSC packets AND in-place SetDefaults resets!
        if (s_persistEnabled && s_savedOverrides.Count > 0 && now >= s_persistNextCheckMs)
        {
            s_persistNextCheckMs = now + 1200;
            RescanTrackedItemLocations();
            bool allowRelocate = now <= s_persistNextRelocateMs;
            int restored = EnforceSavedOverrides(player, allowRelocate, syncMp: IsMultiplayer());
            if (restored > 0)
            {
                s_log?.Invoke($"[DebugMenu] Re-enforced {restored} persisted item override(s) for '{playerName}'.");
                SetToast($"Restored {restored} persisted item edit(s)");
            }
            if (s_persistDirty)
            {
                SaveOverridesToDisk();
            }
        }
    }

    private static string SanitizeFileName(string playerName)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new string(playerName.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "Player" : safe;
    }

    private static List<string> GetCandidateOverrideFilePaths(string playerName)
    {
        string fileName = $"{SanitizeFileName(playerName)}.iosoverrides.json";
        var paths = new List<string>(5);

        void AddDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                string full = Path.Combine(dir, fileName);
                if (!paths.Contains(full, StringComparer.Ordinal))
                {
                    paths.Add(full);
                }
            }
            catch { }
        }

        // 1. Exact directory of the active non-cloud .plr file
        try
        {
            object? pfd = s_mainActivePlayerFileProp?.GetValue(null) ?? s_mainActivePlayerFileField?.GetValue(null);
            if (pfd != null)
            {
                bool isCloud = (bool)(s_pfdIsCloudProp?.GetValue(pfd) ?? s_pfdIsCloudField?.GetValue(pfd) ?? false);
                string? plrPath = (s_pfdPathProp?.GetValue(pfd) as string) ?? (s_pfdPathField?.GetValue(pfd) as string);
                if (!isCloud && !string.IsNullOrWhiteSpace(plrPath))
                {
                    AddDir(Path.GetDirectoryName(plrPath));
                }
            }
        }
        catch { }

        // 2. Main.PlayerPath
        try
        {
            AddDir((s_mainPlayerPathProp?.GetValue(null) as string) ?? (s_mainPlayerPathField?.GetValue(null) as string));
        }
        catch { }

        // 3. Main.SavePath/Players
        try
        {
            string? sp = (s_mainSavePathProp?.GetValue(null) as string) ?? (s_mainSavePathField?.GetValue(null) as string);
            if (!string.IsNullOrWhiteSpace(sp)) AddDir(Path.Combine(sp, "Players"));
        }
        catch { }

        // 4. Host-provided tModLoader save directory
        if (!string.IsNullOrWhiteSpace(s_fallbackSaveDir))
        {
            AddDir(Path.Combine(s_fallbackSaveDir, "Players"));
        }

        // 5. Current working directory fallback
        try
        {
            AddDir(Path.Combine(Environment.CurrentDirectory, "Players"));
        }
        catch { }

        return paths;
    }

    private static string ResolveOverrideFilePath(string playerName, bool preferExisting)
    {
        List<string> candidates = GetCandidateOverrideFilePaths(playerName);
        if (candidates.Count == 0) return string.Empty;

        if (preferExisting)
        {
            foreach (string p in candidates)
            {
                try
                {
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        }
        return candidates[0];
    }

    private static void LoadAndApplyOverrides(object player, string playerName)
    {
        string loadedPath;
        int loadedCount = 0;

        lock (s_persistLock)
        {
            s_persistPlayerName = playerName;
            s_persistFilePath = ResolveOverrideFilePath(playerName, preferExisting: true);
            loadedPath = s_persistFilePath;
            s_savedOverrides.Clear();
            s_persistDirty = false;
            s_lastPersistError = string.Empty;

            if (string.IsNullOrEmpty(s_persistFilePath) || !File.Exists(s_persistFilePath))
            {
                s_log?.Invoke($"[DebugMenu] LoadOverrides: none found for '{playerName}' (target='{s_persistFilePath}').");
                return;
            }

            try
            {
                string json = File.ReadAllText(s_persistFilePath);
                OverrideFileDto? dto = JsonSerializer.Deserialize<OverrideFileDto>(json, s_overrideJsonOpts);
                if (dto?.Overrides != null)
                {
                    foreach (ItemOverrideRecord rec in dto.Overrides)
                    {
                        if (!rec.IsEmpty && !string.IsNullOrEmpty(rec.ItemKey))
                        {
                            s_savedOverrides.Add(rec);
                        }
                    }
                }
                loadedCount = s_savedOverrides.Count;
            }
            catch (Exception ex)
            {
                s_lastPersistError = ex.Message;
                s_log?.Invoke($"[DebugMenu] Failed to load item overrides from '{s_persistFilePath}': {ex.Message}");
                return;
            }
        }

        int applied = s_persistEnabled
            ? EnforceSavedOverrides(player, allowRelocate: true, syncMp: IsMultiplayer())
            : 0;
        if (s_persistDirty)
        {
            SaveOverridesToDisk();
        }
        s_log?.Invoke($"[DebugMenu] LoadOverrides: path='{loadedPath}', loaded={loadedCount}, applied={applied}, mp={IsMultiplayer()}.");
        if (applied > 0)
        {
            SetToast($"Restored {applied} persisted item edit(s)");
        }
    }

    private static bool RecordMatchesItem(object item, ItemOverrideRecord rec)
    {
        foreach (var kv in rec.Ints)
        {
            if (!s_overrideFieldMap.TryGetValue(kv.Key, out FieldInfo? f) || f == null) continue;
            try
            {
                int cur = Convert.ToInt32(f.GetValue(item) ?? 0);
                int expected = f.FieldType == typeof(byte) ? Math.Clamp(kv.Value, 0, 255)
                    : f.FieldType == typeof(short) ? Math.Clamp(kv.Value, short.MinValue, short.MaxValue)
                    : f.FieldType == typeof(ushort) ? Math.Clamp(kv.Value, 0, ushort.MaxValue)
                    : kv.Value;
                if (cur != expected) return false;
            }
            catch { }
        }
        foreach (var kv in rec.Floats)
        {
            if (!s_overrideFieldMap.TryGetValue(kv.Key, out FieldInfo? f) || f == null) continue;
            try
            {
                float cur = Convert.ToSingle(f.GetValue(item) ?? 0f);
                if (MathF.Abs(cur - kv.Value) > 0.001f) return false;
            }
            catch { }
        }
        foreach (var kv in rec.Bools)
        {
            if (!s_overrideFieldMap.TryGetValue(kv.Key, out FieldInfo? f) || f == null) continue;
            try
            {
                bool cur = (bool)(f.GetValue(item) ?? false);
                if (cur != kv.Value) return false;
            }
            catch { }
        }
        return true;
    }

    private static int EnforceSavedOverrides(object player, bool allowRelocate, bool syncMp)
    {
        List<ItemOverrideRecord> snapshot;
        lock (s_persistLock)
        {
            if (s_savedOverrides.Count == 0) return 0;
            snapshot = new List<ItemOverrideRecord>(s_savedOverrides);
        }

        var claimed = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var unmatched = new List<ItemOverrideRecord>();
        int applied = 0;

        // Pass 1: exact (Container, Slot) match + actual field-value verification
        foreach (ItemOverrideRecord rec in snapshot)
        {
            if (!Enum.TryParse(rec.Container, ignoreCase: true, out EditorContainer container)) continue;
            object? item = GetContainerItem(player, container, rec.Slot);
            if (item == null || !string.Equals(GetItemKey(item), rec.ItemKey, StringComparison.Ordinal))
            {
                unmatched.Add(rec);
                continue;
            }

            claimed.Add(item);
            bool attached = s_liveOverrides.TryGetValue(item, out ItemOverrideRecord? ex) && ReferenceEquals(ex, rec);
            bool matches = RecordMatchesItem(item, rec);
            if (!matches || !attached)
            {
                ApplyRecordToItem(item, rec);
                s_liveOverrides.AddOrUpdate(item, rec);
                if (!matches)
                {
                    if (syncMp) SyncContainerSlotIfMp(container, rec.Slot, item);
                    applied++;
                }
            }
        }

        // Pass 2: if a saved item shifted slots (e.g. equipped/moved right before crash or quit), find an unclaimed match!
        if (allowRelocate && unmatched.Count > 0)
        {
            foreach (ItemOverrideRecord rec in unmatched)
            {
                if (TryRelocateAndApply(player, rec, claimed, syncMp))
                {
                    applied++;
                }
            }
        }

        return applied;
    }

    private static bool TryRelocateAndApply(
        object player,
        ItemOverrideRecord rec,
        HashSet<object> claimed,
        bool syncMp)
    {
        bool hasPref = Enum.TryParse(rec.Container, ignoreCase: true, out EditorContainer prefContainer);

        bool TryContainer(EditorContainer c)
        {
            if (c == EditorContainer.Trash)
            {
                object? t = s_plTrashItemField?.GetValue(player);
                if (t == null || claimed.Contains(t)) return false;
                if (!string.Equals(GetItemKey(t), rec.ItemKey, StringComparison.Ordinal)) return false;

                BindRelocated(t, c, 0, rec, claimed, syncMp);
                return true;
            }

            Array? arr = GetContainerArray(player, c);
            if (arr == null) return false;
            int max = c == EditorContainer.Inventory ? Math.Min(58, arr.Length) : arr.Length;
            for (int i = 0; i < max; i++)
            {
                object? t = arr.GetValue(i);
                if (t == null || claimed.Contains(t)) continue;
                if (!string.Equals(GetItemKey(t), rec.ItemKey, StringComparison.Ordinal)) continue;

                BindRelocated(t, c, i, rec, claimed, syncMp);
                return true;
            }
            return false;
        }

        if (hasPref && TryContainer(prefContainer)) return true;
        foreach (EditorContainer c in s_allPersistContainers)
        {
            if (hasPref && c == prefContainer) continue;
            if (TryContainer(c)) return true;
        }
        return false;
    }

    private static void BindRelocated(
        object item,
        EditorContainer newContainer,
        int newSlot,
        ItemOverrideRecord rec,
        HashSet<object> claimed,
        bool syncMp)
    {
        string oldLoc = $"{rec.Container}:{rec.Slot}";
        lock (s_persistLock)
        {
            rec.Container = newContainer.ToString();
            rec.Slot = newSlot;
            rec.ItemName = GetItemDisplayNameSafe(item);
            s_persistDirty = true;
        }
        ApplyRecordToItem(item, rec);
        s_liveOverrides.AddOrUpdate(item, rec);
        claimed.Add(item);
        if (syncMp) SyncContainerSlotIfMp(newContainer, newSlot, item);
        s_log?.Invoke($"[DebugMenu] Relocated override '{rec.ItemName}' ({rec.ItemKey}) {oldLoc} -> {newContainer}:{newSlot}.");
    }

    private static void ApplyRecordToItem(object item, ItemOverrideRecord rec)
    {
        foreach (var kv in rec.Ints)
        {
            if (!s_overrideFieldMap.TryGetValue(kv.Key, out FieldInfo? f) || f == null) continue;
            try
            {
                object val = f.FieldType == typeof(byte) ? (byte)Math.Clamp(kv.Value, 0, 255)
                    : f.FieldType == typeof(short) ? (short)Math.Clamp(kv.Value, short.MinValue, short.MaxValue)
                    : f.FieldType == typeof(ushort) ? (ushort)Math.Clamp(kv.Value, 0, ushort.MaxValue)
                    : kv.Value;
                f.SetValue(item, val);
            }
            catch { }
        }
        foreach (var kv in rec.Floats)
        {
            if (!s_overrideFieldMap.TryGetValue(kv.Key, out FieldInfo? f) || f == null) continue;
            try { f.SetValue(item, kv.Value); } catch { }
        }
        foreach (var kv in rec.Bools)
        {
            if (!s_overrideFieldMap.TryGetValue(kv.Key, out FieldInfo? f) || f == null) continue;
            try { f.SetValue(item, kv.Value); } catch { }
        }
    }

    private static void RescanTrackedItemLocations()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        if (player == null) return;

        bool moved = false;
        lock (s_persistLock)
        {
            foreach (EditorContainer c in s_allPersistContainers)
            {
                if (c == EditorContainer.Trash)
                {
                    CheckSlot(s_plTrashItemField?.GetValue(player), c, 0, ref moved);
                    continue;
                }
                Array? arr = GetContainerArray(player, c);
                if (arr == null) continue;
                int max = c == EditorContainer.Inventory ? Math.Min(58, arr.Length) : arr.Length;
                for (int i = 0; i < max; i++)
                {
                    CheckSlot(arr.GetValue(i), c, i, ref moved);
                }
            }
            if (moved) s_persistDirty = true;
        }
    }

    private static void CheckSlot(object? item, EditorContainer container, int slot, ref bool moved)
    {
        if (item == null) return;
        if (!s_liveOverrides.TryGetValue(item, out ItemOverrideRecord? rec)) return;

        string key = GetItemKey(item);
        if (string.IsNullOrEmpty(key)) return;

        string cName = container.ToString();
        if (!string.Equals(rec.Container, cName, StringComparison.Ordinal) || rec.Slot != slot ||
            !string.Equals(rec.ItemKey, key, StringComparison.Ordinal))
        {
            rec.Container = cName;
            rec.Slot = slot;
            rec.ItemKey = key;
            rec.ItemName = GetItemDisplayNameSafe(item);
            moved = true;
        }
    }

    private static void EnsurePlayerIdentityForSave()
    {
        if (!string.IsNullOrWhiteSpace(s_persistPlayerName)) return;
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        string name = (player != null ? s_plNameField?.GetValue(player) as string : null) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(name))
        {
            s_persistPlayerName = name;
            s_persistFilePath = ResolveOverrideFilePath(name, preferExisting: false);
        }
    }

    private static bool SaveOverridesToDisk()
    {
        lock (s_persistLock)
        {
            s_persistDirty = false;
            EnsurePlayerIdentityForSave();

            if (string.IsNullOrEmpty(s_persistFilePath))
            {
                if (string.IsNullOrWhiteSpace(s_persistPlayerName))
                {
                    s_lastPersistError = "no player name";
                    return false;
                }
                s_persistFilePath = ResolveOverrideFilePath(s_persistPlayerName, preferExisting: false);
            }
            if (string.IsNullOrEmpty(s_persistFilePath))
            {
                s_lastPersistError = "no save path";
                return false;
            }

            try
            {
                string? dir = Path.GetDirectoryName(s_persistFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (s_savedOverrides.Count == 0)
                {
                    if (File.Exists(s_persistFilePath)) File.Delete(s_persistFilePath);
                    s_lastPersistError = string.Empty;
                    return true;
                }

                var dto = new OverrideFileDto
                {
                    Version = 1,
                    PlayerName = s_persistPlayerName,
                    Overrides = new List<ItemOverrideRecord>(s_savedOverrides),
                };
                string json = JsonSerializer.Serialize(dto, s_overrideJsonOpts);
                string tmp = s_persistFilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, s_persistFilePath, overwrite: true);
                s_lastPersistError = string.Empty;

                if (!s_persistLoggedFirstSave)
                {
                    s_persistLoggedFirstSave = true;
                    s_log?.Invoke($"[DebugMenu] Saved {s_savedOverrides.Count} item override(s) -> '{s_persistFilePath}'.");
                }
                return true;
            }
            catch (Exception ex)
            {
                s_lastPersistError = ex.Message;
                s_log?.Invoke($"[DebugMenu] Failed to save item overrides to '{s_persistFilePath}': {ex.Message}");
                return false;
            }
        }
    }

    // =========================================================================
    // Public Helpers Called by ItemEditor UI
    // =========================================================================
    private static ItemOverrideRecord? GetOverrideForItem(object? item)
    {
        if (item == null) return null;
        return s_liveOverrides.TryGetValue(item, out ItemOverrideRecord? rec) ? rec : null;
    }

    private static bool HasOverrideField(ItemOverrideRecord? rec, string fieldKey)
    {
        if (rec == null) return false;
        return rec.Ints.ContainsKey(fieldKey) || rec.Floats.ContainsKey(fieldKey) || rec.Bools.ContainsKey(fieldKey);
    }

    private static int GetSavedOverrideCount()
    {
        lock (s_persistLock) return s_savedOverrides.Count;
    }

    private static ItemOverrideRecord GetOrCreateOverride(object item, EditorContainer container, int slot)
    {
        if (!s_liveOverrides.TryGetValue(item, out ItemOverrideRecord? rec))
        {
            rec = new ItemOverrideRecord
            {
                Container = container.ToString(),
                Slot = slot,
                ItemKey = GetItemKey(item),
                ItemName = GetItemDisplayNameSafe(item),
            };
            s_liveOverrides.Add(item, rec);
        }

        lock (s_persistLock)
        {
            EnsurePlayerIdentityForSave();
            rec.Container = container.ToString();
            rec.Slot = slot;
            rec.ItemKey = GetItemKey(item);
            rec.ItemName = GetItemDisplayNameSafe(item);

            if (!s_savedOverrides.Contains(rec))
            {
                s_savedOverrides.RemoveAll(r => r.Container == rec.Container && r.Slot == rec.Slot);
                s_savedOverrides.Add(rec);
            }
        }
        return rec;
    }

    private static bool RecordIntOverride(object item, EditorContainer container, int slot, string fieldKey, int value)
    {
        if (!s_persistEnabled || !s_overrideFieldMap.ContainsKey(fieldKey)) return false;
        ItemOverrideRecord rec = GetOrCreateOverride(item, container, slot);
        rec.Ints[fieldKey] = value;
        return SaveOverridesToDisk();
    }

    private static bool RecordFloatOverride(object item, EditorContainer container, int slot, string fieldKey, float value)
    {
        if (!s_persistEnabled || !s_overrideFieldMap.ContainsKey(fieldKey)) return false;
        ItemOverrideRecord rec = GetOrCreateOverride(item, container, slot);
        rec.Floats[fieldKey] = value;
        return SaveOverridesToDisk();
    }

    private static bool RecordBoolOverride(object item, EditorContainer container, int slot, string fieldKey, bool value)
    {
        if (!s_persistEnabled || !s_overrideFieldMap.ContainsKey(fieldKey)) return false;
        ItemOverrideRecord rec = GetOrCreateOverride(item, container, slot);
        rec.Bools[fieldKey] = value;
        return SaveOverridesToDisk();
    }

    private static void CloneOverrideIfPresent(object sourceItem, object clonedItem, EditorContainer destContainer, int destSlot)
    {
        if (!s_liveOverrides.TryGetValue(sourceItem, out ItemOverrideRecord? src) || src.IsEmpty) return;
        ItemOverrideRecord copy = src.CloneFor(destContainer.ToString(), destSlot, GetItemKey(clonedItem), GetItemDisplayNameSafe(clonedItem));
        s_liveOverrides.AddOrUpdate(clonedItem, copy);
        lock (s_persistLock)
        {
            EnsurePlayerIdentityForSave();
            s_savedOverrides.RemoveAll(r => r.Container == copy.Container && r.Slot == copy.Slot);
            s_savedOverrides.Add(copy);
        }
        SaveOverridesToDisk();
    }

    private static void RemoveOverrideForItem(object? item, EditorContainer container, int slot)
    {
        lock (s_persistLock)
        {
            if (item != null && s_liveOverrides.TryGetValue(item, out ItemOverrideRecord? live))
            {
                s_liveOverrides.Remove(item);
                s_savedOverrides.Remove(live);
            }
            string cName = container.ToString();
            s_savedOverrides.RemoveAll(r => r.Container == cName && r.Slot == slot);
        }
        SaveOverridesToDisk();
    }

    private static void ClearAllSavedOverrides()
    {
        object? player = s_mainLocalPlayerProp?.GetValue(null);
        lock (s_persistLock)
        {
            if (player != null)
            {
                foreach (EditorContainer c in s_allPersistContainers)
                {
                    if (c == EditorContainer.Trash)
                    {
                        object? t = s_plTrashItemField?.GetValue(player);
                        if (t != null) s_liveOverrides.Remove(t);
                        continue;
                    }
                    Array? arr = GetContainerArray(player, c);
                    if (arr == null) continue;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        object? t = arr.GetValue(i);
                        if (t != null) s_liveOverrides.Remove(t);
                    }
                }
            }
            s_savedOverrides.Clear();
        }
        SaveOverridesToDisk();
    }
}
