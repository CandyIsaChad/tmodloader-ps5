using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using SteamKit2.Internal;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ManagedProbe;

public static class IosModBrowserBackend
{
    private static readonly Regex s_descVersionSummaryRegex = new(
        @"\[quote=GithubActions\(Don't Modify\)\]Version Summary: (.*) \[/quote\]",
        RegexOptions.Compiled
    );

    private static readonly object s_steamLock = new();
    private static SteamManager? s_browserSteam;
    private static string s_docsDir = string.Empty;
    private static Action<string>? s_log;
    private static volatile Action<float>? s_activeProgressCb;

    // Cached tModLoader reflection handles
    private static Type? s_modDownloadItemType;
    private static ConstructorInfo? s_modDownloadItemCtor;
    private static Type? s_modSideType;
    private static Type? s_devMetadataType;
    private static MethodInfo? s_devMetadataDeserialize;
    private static Type? s_modPubIdType;
    private static FieldInfo? s_modPubIdField;
    private static MethodInfo? s_findAllModsMethod;
    private static MethodInfo? s_getPublishIdLocalMethod;
    private static FieldInfo? s_tmodFilePathField;
    private static PropertyInfo? s_tmodFileNameProp;
    private static PropertyInfo? s_localModVersionProp;
    private static FieldInfo? s_modDownloadDisplayNameField;
    private static FieldInfo? s_modDownloadPublishIdField;
    private static MethodInfo? s_progressDownloadStarted;
    private static MethodInfo? s_progressUpdateProgress;
    private static MethodInfo? s_createQueryEnumerableMethod;
    private static Version s_tmlVersion = new(2026, 10);

    public static void AttachLauncherSteamSession()
    {
        SteamManager? carried = SteamBridge.TakeSteamManagerForGame(
            Log,
            prog => s_activeProgressCb?.Invoke((float)Math.Clamp(prog.Fraction, 0.0, 1.0))
        );
        if (carried != null)
        {
            lock (s_steamLock)
            {
                s_browserSteam = carried;
            }
        }
    }

    public static void Install(
        Assembly tml,
        string docsDir,
        List<Hook> hooks,
        List<ILHook> ilHooks,
        Action<string> log)
    {
        s_docsDir = docsDir;
        s_log = log;

        try
        {
            Type? browserModuleType = tml.GetType("Terraria.Social.Steam.WorkshopBrowserModule", throwOnError: false);
            s_modDownloadItemType = tml.GetType("Terraria.ModLoader.UI.ModBrowser.ModDownloadItem", throwOnError: false);
            Type? queryParamsType = tml.GetType("Terraria.Social.Base.QueryParameters", throwOnError: false);
            s_modPubIdType = tml.GetType("Terraria.Social.Base.ModPubId_t", throwOnError: false);
            s_modSideType = tml.GetType("Terraria.ModLoader.ModSide", throwOnError: false);
            s_devMetadataType = tml.GetType("Terraria.Social.Base.DeveloperMetadata", throwOnError: false);
            Type? modOrganizerType = tml.GetType("Terraria.ModLoader.Core.ModOrganizer", throwOnError: false);
            Type? workshopHelperType = tml.GetType("Terraria.Social.Steam.WorkshopHelper", throwOnError: false);
            Type? tmodFileType = tml.GetType("Terraria.ModLoader.Core.TmodFile", throwOnError: false);
            Type? localModType = tml.GetType("Terraria.ModLoader.Core.LocalMod", throwOnError: false);
            Type? downloadProgressType = tml.GetType("Terraria.ModLoader.UI.DownloadManager.IDownloadProgress", throwOnError: false);
            Type? buildInfoType = tml.GetType("Terraria.ModLoader.BuildInfo", throwOnError: false);

            if (browserModuleType == null || s_modDownloadItemType == null || queryParamsType == null || s_modPubIdType == null || s_modSideType == null)
            {
                Log("[ModBrowser] Warning: Required tML ModBrowser types not found; skipping iOS browser backend.");
                return;
            }

            if (buildInfoType != null)
            {
                object? vObj = buildInfoType.GetField("tMLVersion", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                    ?? buildInfoType.GetProperty("tMLVersion", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                if (vObj is Version v)
                {
                    s_tmlVersion = v;
                }
            }

            s_modPubIdField = s_modPubIdType.GetField("m_ModPubId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            s_devMetadataDeserialize = s_devMetadataType?.GetMethod("Deserialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
            s_findAllModsMethod = modOrganizerType?.GetMethod("FindAllMods", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (workshopHelperType != null && tmodFileType != null)
            {
                s_getPublishIdLocalMethod = workshopHelperType.GetMethod(
                    "GetPublishIdLocal",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    new[] { tmodFileType, typeof(ulong).MakeByRefType() },
                    null
                );
            }
            s_tmodFilePathField = tmodFileType?.GetField("path", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            s_tmodFileNameProp = tmodFileType?.GetProperty("Name", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            s_localModVersionProp = localModType?.GetProperty("Version", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            s_modDownloadDisplayNameField = s_modDownloadItemType.GetField("DisplayName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            s_modDownloadPublishIdField = s_modDownloadItemType.GetField("PublishId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            s_progressDownloadStarted = downloadProgressType?.GetMethod("DownloadStarted", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);
            s_progressUpdateProgress = downloadProgressType?.GetMethod("UpdateProgress", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(float) }, null);
            s_createQueryEnumerableMethod = typeof(IosModBrowserBackend)
                .GetMethod(nameof(RunQueryBrowserAsync), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(s_modDownloadItemType);

            s_modDownloadItemCtor = s_modDownloadItemType
                .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(c => c.GetParameters().Length == 17);

            if (s_modDownloadItemCtor == null || s_modPubIdField == null)
            {
                Log("[ModBrowser] Warning: Could not locate 17-parameter ModDownloadItem ctor or ModPubId_t.m_ModPubId.");
                return;
            }

            const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            int installedCount = 0;

            // 1. WorkshopBrowserModule.Initialize()
            MethodInfo? initMethod = browserModuleType.GetMethod("Initialize", instFlags, null, Type.EmptyTypes, null);
            MethodInfo initBridge = typeof(IosModBrowserBackend).GetMethod(nameof(InitializeBridge), BindingFlags.Public | BindingFlags.Static)!;
            if (AddILHook(ilHooks, initMethod, il =>
            {
                var c = new ILCursor(il);
                c.Emit(OpCodes.Ldarg_0);
                c.Emit(OpCodes.Call, initBridge);
                c.Emit(OpCodes.Ret);
            }, "WorkshopBrowserModule.Initialize"))
            {
                installedCount++;
            }

            // 2. WorkshopBrowserModule.GetInstalledMods()
            MethodInfo? getInstalledMethod = browserModuleType.GetMethod("GetInstalledMods", instFlags, null, Type.EmptyTypes, null);
            MethodInfo getInstalledBridge = typeof(IosModBrowserBackend).GetMethod(nameof(GetInstalledModsBridge), BindingFlags.Public | BindingFlags.Static)!;
            if (getInstalledMethod != null && s_findAllModsMethod != null && AddILHook(ilHooks, getInstalledMethod, il =>
            {
                var c = new ILCursor(il);
                c.Emit(OpCodes.Call, getInstalledBridge);
                c.Emit(OpCodes.Castclass, il.Import(getInstalledMethod.ReturnType));
                c.Emit(OpCodes.Ret);
            }, "WorkshopBrowserModule.GetInstalledMods"))
            {
                installedCount++;
            }

            // 3. WorkshopBrowserModule.GetModIdFromLocalFiles(TmodFile, out ModPubId_t)
            if (tmodFileType != null)
            {
                MethodInfo? getModIdMethod = browserModuleType.GetMethod(
                    "GetModIdFromLocalFiles",
                    instFlags,
                    null,
                    new[] { tmodFileType, s_modPubIdType.MakeByRefType() },
                    null
                );
                MethodInfo tryGetModIdBridge = typeof(IosModBrowserBackend).GetMethod(nameof(TryGetModIdStringBridge), BindingFlags.Public | BindingFlags.Static)!;
                if (AddILHook(ilHooks, getModIdMethod, il =>
                {
                    var c = new ILCursor(il);
                    var tmpStr = new VariableDefinition(il.Import(typeof(string)));
                    il.Body.Variables.Add(tmpStr);
                    ILLabel notFoundLabel = c.DefineLabel();

                    c.Emit(OpCodes.Ldarg_2);
                    c.Emit(OpCodes.Initobj, il.Import(s_modPubIdType));
                    c.Emit(OpCodes.Ldarg_1);
                    c.Emit(OpCodes.Call, tryGetModIdBridge);
                    c.Emit(OpCodes.Dup);
                    c.Emit(OpCodes.Brfalse, notFoundLabel);
                    c.Emit(OpCodes.Stloc, tmpStr);
                    c.Emit(OpCodes.Ldarg_2);
                    c.Emit(OpCodes.Ldloc, tmpStr);
                    c.Emit(OpCodes.Stfld, il.Import(s_modPubIdField));
                    c.Emit(OpCodes.Ldc_I4_1);
                    c.Emit(OpCodes.Ret);
                    c.MarkLabel(notFoundLabel);
                    c.Emit(OpCodes.Pop);
                    c.Emit(OpCodes.Ldc_I4_0);
                    c.Emit(OpCodes.Ret);
                }, "WorkshopBrowserModule.GetModIdFromLocalFiles"))
                {
                    installedCount++;
                }
            }

            // 4. WorkshopBrowserModule.DoesItemNeedUpdate(ModPubId_t, LocalMod, Version)
            if (localModType != null)
            {
                MethodInfo? needUpdateMethod = browserModuleType.GetMethod(
                    "DoesItemNeedUpdate",
                    instFlags,
                    null,
                    new[] { s_modPubIdType, localModType, typeof(Version) },
                    null
                );
                MethodInfo needUpdateBridge = typeof(IosModBrowserBackend).GetMethod(nameof(DoesItemNeedUpdateBridge), BindingFlags.Public | BindingFlags.Static)!;
                if (AddILHook(ilHooks, needUpdateMethod, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Ldarg_2);
                    c.Emit(OpCodes.Ldarg_3);
                    c.Emit(OpCodes.Call, needUpdateBridge);
                    c.Emit(OpCodes.Ret);
                }, "WorkshopBrowserModule.DoesItemNeedUpdate"))
                {
                    installedCount++;
                }
            }

            // 5. WorkshopBrowserModule.DoesAppNeedRestartToReinstallItem(ModPubId_t)
            MethodInfo? needRestartMethod = browserModuleType.GetMethod(
                "DoesAppNeedRestartToReinstallItem",
                instFlags,
                null,
                new[] { s_modPubIdType },
                null
            );
            if (AddILHook(ilHooks, needRestartMethod, il =>
            {
                var c = new ILCursor(il);
                c.Emit(OpCodes.Ldc_I4_0);
                c.Emit(OpCodes.Ret);
            }, "WorkshopBrowserModule.DoesAppNeedRestartToReinstallItem"))
            {
                installedCount++;
            }

            // 6. WorkshopBrowserModule.QueryBrowser(QueryParameters, CancellationToken)
            MethodInfo? queryBrowserMethod = browserModuleType.GetMethod(
                "QueryBrowser",
                instFlags,
                null,
                new[] { queryParamsType, typeof(CancellationToken) },
                null
            );
            MethodInfo queryBrowserBridge = typeof(IosModBrowserBackend).GetMethod(nameof(QueryBrowserBridge), BindingFlags.Public | BindingFlags.Static)!;
            if (queryBrowserMethod != null && AddILHook(ilHooks, queryBrowserMethod, il =>
            {
                var c = new ILCursor(il);
                c.Emit(OpCodes.Ldarg_0);
                c.Emit(OpCodes.Ldarg_1);
                c.Emit(OpCodes.Box, il.Import(queryParamsType));
                c.Emit(OpCodes.Ldarg_2);
                c.Emit(OpCodes.Call, queryBrowserBridge);
                c.Emit(OpCodes.Castclass, il.Import(queryBrowserMethod.ReturnType));
                c.Emit(OpCodes.Ret);
            }, "WorkshopBrowserModule.QueryBrowser"))
            {
                installedCount++;
            }

            // 7. WorkshopBrowserModule.DirectQueryItems(QueryParameters, out List<string>)
            MethodInfo? directQueryMethod = browserModuleType.GetMethod(
                "DirectQueryItems",
                instFlags,
                null,
                new[] { queryParamsType, typeof(List<string>).MakeByRefType() },
                null
            );
            MethodInfo directQueryBridge = typeof(IosModBrowserBackend).GetMethod(nameof(DirectQueryItemsBridge), BindingFlags.Public | BindingFlags.Static)!;
            if (directQueryMethod != null && AddILHook(ilHooks, directQueryMethod, il =>
            {
                var c = new ILCursor(il);
                c.Emit(OpCodes.Ldarg_0);
                c.Emit(OpCodes.Ldarg_1);
                c.Emit(OpCodes.Box, il.Import(queryParamsType));
                c.Emit(OpCodes.Ldarg_2);
                c.Emit(OpCodes.Call, directQueryBridge);
                c.Emit(OpCodes.Castclass, il.Import(directQueryMethod.ReturnType));
                c.Emit(OpCodes.Ret);
            }, "WorkshopBrowserModule.DirectQueryItems"))
            {
                installedCount++;
            }

            // 8. WorkshopBrowserModule.DownloadItem(ModDownloadItem, IDownloadProgress)
            if (downloadProgressType != null)
            {
                MethodInfo? downloadItemMethod = browserModuleType.GetMethod(
                    "DownloadItem",
                    instFlags,
                    null,
                    new[] { s_modDownloadItemType, downloadProgressType },
                    null
                );
                MethodInfo downloadItemBridge = typeof(IosModBrowserBackend).GetMethod(nameof(DownloadItemBridge), BindingFlags.Public | BindingFlags.Static)!;
                if (AddILHook(ilHooks, downloadItemMethod, il =>
                {
                    var c = new ILCursor(il);
                    c.Emit(OpCodes.Ldarg_1);
                    c.Emit(OpCodes.Ldarg_2);
                    c.Emit(OpCodes.Call, downloadItemBridge);
                    c.Emit(OpCodes.Ret);
                }, "WorkshopBrowserModule.DownloadItem"))
                {
                    installedCount++;
                }
            }

            // 9. Disconnect SteamKit2 session when entering a world so zero background socket stays open in-game.
            Type? worldGenType = tml.GetType("Terraria.WorldGen", throwOnError: false);
            MethodInfo? playWorldMethod = worldGenType?.GetMethod("playWorld", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (playWorldMethod != null)
            {
                try
                {
                    hooks.Add(new Hook(playWorldMethod, new Action<Action>(orig =>
                    {
                        DisconnectBrowserSteam();
                        orig();
                    })));
                }
                catch (Exception ex)
                {
                    Log($"[ModBrowser] Warning: WorldGen.playWorld disconnect hook failed: {ex.Message}");
                }
            }

            Log($"[ModBrowser] Installed {installedCount}/8 iOS ILHooks for in-game Download Mods.");
        }
        catch (Exception ex)
        {
            Log($"[ModBrowser] Warning: Failed to install iOS ModBrowser backend: {ex}");
        }
    }

    public static bool InitializeBridge(object self)
    {
        EnsureInstalledCacheInitialized(self);
        SteamAuthStatus? st = null;
        lock (s_steamLock)
        {
            if (s_browserSteam != null)
            {
                st = s_browserSteam.GetAuthStatus();
            }
        }
        Log($"[ModBrowser] iOS SteamKit2 ModBrowser initialized (carriedSession={st?.LoggedOn ?? false}, account={st?.AccountName ?? "lazy"}).");
        return true;
    }

    public static object GetInstalledModsBridge()
    {
        return s_findAllModsMethod!.Invoke(null, null)!;
    }

    public static string? TryGetModIdStringBridge(object? modFile)
    {
        if (modFile == null)
        {
            return null;
        }

        try
        {
            if (s_getPublishIdLocalMethod != null)
            {
                object?[] args = { modFile, 0UL };
                if (s_getPublishIdLocalMethod.Invoke(null, args) is bool ok && ok && args[1] is ulong pubId && pubId > 0)
                {
                    return pubId.ToString(CultureInfo.InvariantCulture);
                }
            }

            string? path = s_tmodFilePathField?.GetValue(modFile) as string;
            string? fileName = !string.IsNullOrEmpty(path)
                ? Path.GetFileName(path)
                : (s_tmodFileNameProp?.GetValue(modFile) is string n ? n + ".tmod" : null);

            if (!string.IsNullOrEmpty(fileName))
            {
                SteamManager steam = GetOrCreateSteamManager();
                InstalledModDto? match = steam.GetInstalledMods()
                    .FirstOrDefault(m => string.Equals(m.FileName, fileName, StringComparison.OrdinalIgnoreCase));
                if (match != null && !string.IsNullOrWhiteSpace(match.WorkshopId))
                {
                    return match.WorkshopId;
                }
            }
        }
        catch
        {
            // Fall through to null.
        }

        return null;
    }

    public static bool DoesItemNeedUpdateBridge(object? installed, Version? webVersion)
    {
        if (installed == null || webVersion == null || s_localModVersionProp == null)
        {
            return false;
        }

        if (s_localModVersionProp.GetValue(installed) is Version localVer)
        {
            return localVer < webVersion;
        }

        return false;
    }

    public static object QueryBrowserBridge(object self, object boxedQueryParams, CancellationToken token)
    {
        return s_createQueryEnumerableMethod!.Invoke(null, new[] { self, boxedQueryParams, token })!;
    }

    public static object DirectQueryItemsBridge(object self, object boxedQueryParams, out List<string> missingMods)
    {
        missingMods = new List<string>();
        IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(s_modDownloadItemType!))!;

        try
        {
            Type qpType = boxedQueryParams.GetType();
            Array? searchModIds = qpType.GetField("searchModIds")?.GetValue(boxedQueryParams) as Array;
            if (searchModIds == null || searchModIds.Length == 0)
            {
                return list;
            }

            List<ulong> ids = ExtractPubIds(searchModIds);
            if (ids.Count == 0)
            {
                return list;
            }

            SteamManager steam = GetOrCreateSteamManager();
            var foundIds = new HashSet<ulong>();

            for (int offset = 0; offset < ids.Count; offset += 50)
            {
                List<ulong> batch = ids.Skip(offset).Take(50).ToList();
                List<PublishedFileDetails> details = steam.GetWorkshopDetailsBatchAsync(batch, CancellationToken.None).GetAwaiter().GetResult();
                foreach (PublishedFileDetails d in details)
                {
                    if (TryBuildModDownloadItem(d, out object? itemObj, out _) && itemObj != null)
                    {
                        list.Add(itemObj);
                        foundIds.Add(d.publishedfileid);
                    }
                }
            }

            foreach (ulong id in ids)
            {
                if (!foundIds.Contains(id))
                {
                    missingMods.Add(id.ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[ModBrowser] DirectQueryItems failed: {ex.Message}");
        }

        return list;
    }

    public static void DownloadItemBridge(object item, object? uiProgress)
    {
        string displayName = s_modDownloadDisplayNameField?.GetValue(item) as string ?? "Mod";
        object? pubIdObj = s_modDownloadPublishIdField?.GetValue(item);
        string? pubIdStr = pubIdObj != null ? s_modPubIdField?.GetValue(pubIdObj) as string : null;

        if (string.IsNullOrWhiteSpace(pubIdStr))
        {
            throw new InvalidOperationException($"Mod '{displayName}' has no Workshop PublishId.");
        }

        Log($"[ModBrowser] Downloading '{displayName}' (Workshop {pubIdStr})...");
        s_progressDownloadStarted?.Invoke(uiProgress, new object[] { displayName });

        SteamManager steam = GetOrCreateSteamManager();
        s_activeProgressCb = frac =>
        {
            try
            {
                s_progressUpdateProgress?.Invoke(uiProgress, new object[] { frac });
            }
            catch
            {
                // Ignore UI callback race if user backed out.
            }
        };

        try
        {
            steam.EnsureConnectedForBrowserAsync(CancellationToken.None).GetAwaiter().GetResult();
            steam.InstallWorkshopItemAsync(pubIdStr, CancellationToken.None).GetAwaiter().GetResult();
            s_progressUpdateProgress?.Invoke(uiProgress, new object[] { 1.0f });
            Log($"[ModBrowser] Finished downloading '{displayName}' ({pubIdStr}).");
        }
        finally
        {
            s_activeProgressCb = null;
        }
    }

    private static async IAsyncEnumerable<TModDownloadItem> RunQueryBrowserAsync<TModDownloadItem>(
        object self,
        object boxedParams,
        [EnumeratorCancellation] CancellationToken token)
    {
        EnsureInstalledCacheInitialized(self);
        SteamManager steam = GetOrCreateSteamManager();
        Type qpType = boxedParams.GetType();

        string? searchGeneric = qpType.GetField("searchGeneric")?.GetValue(boxedParams) as string;
        string? searchAuthor = qpType.GetField("searchAuthor")?.GetValue(boxedParams) as string;
        string[]? searchTags = qpType.GetField("searchTags")?.GetValue(boxedParams) as string[];
        uint days = Convert.ToUInt32(qpType.GetField("days")?.GetValue(boxedParams) ?? 0u);
        string sortMode = qpType.GetField("sortingParamater")?.GetValue(boxedParams)?.ToString() ?? "Hot";
        string updateFilter = qpType.GetField("updateStatusFilter")?.GetValue(boxedParams)?.ToString() ?? "All";
        string modSideFilter = qpType.GetField("modSideFilter")?.GetValue(boxedParams)?.ToString() ?? "All";

        Log($"[ModBrowser] QueryBrowser started (sort={sortMode}, filter={updateFilter}, side={modSideFilter}, search='{searchGeneric ?? ""}', tags=[{string.Join(",", searchTags ?? Array.Empty<string>())}]).");

        Array? searchModIds = qpType.GetField("searchModIds")?.GetValue(boxedParams) as Array;
        if (searchModIds != null && searchModIds.Length > 0)
        {
            List<ulong> ids = ExtractPubIds(searchModIds);
            List<PublishedFileDetails> details = await steam.GetWorkshopDetailsBatchAsync(ids, token).ConfigureAwait(false);
            foreach (PublishedFileDetails d in details)
            {
                token.ThrowIfCancellationRequested();
                if (TryBuildModDownloadItem(d, out object? itemObj, out _) && itemObj is TModDownloadItem typed)
                {
                    yield return typed;
                }
            }
            yield break;
        }

        if (string.Equals(updateFilter, "InstalledOnly", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(updateFilter, "UpdateOnly", StringComparison.OrdinalIgnoreCase))
        {
            List<ulong> installedIds = GetInstalledWorkshopIds(steam);
            if (installedIds.Count == 0)
            {
                yield break;
            }

            List<PublishedFileDetails> details = await steam.GetWorkshopDetailsBatchAsync(installedIds, token).ConfigureAwait(false);
            PropertyInfo? needUpdateProp = typeof(TModDownloadItem).GetProperty("NeedUpdate", BindingFlags.Public | BindingFlags.Instance);
            foreach (PublishedFileDetails d in details)
            {
                token.ThrowIfCancellationRequested();
                if (!TryBuildModDownloadItem(d, out object? itemObj, out _) || itemObj is not TModDownloadItem typed)
                {
                    continue;
                }
                if (string.Equals(updateFilter, "UpdateOnly", StringComparison.OrdinalIgnoreCase))
                {
                    bool needsUpdate = needUpdateProp != null && Convert.ToBoolean(needUpdateProp.GetValue(itemObj));
                    if (!needsUpdate)
                    {
                        continue;
                    }
                }
                yield return typed;
            }
            yield break;
        }

        var requiredTags = new List<string>();
        if (searchTags != null)
        {
            requiredTags.AddRange(searchTags.Where(t => !string.IsNullOrWhiteSpace(t)));
        }

        var requiredKvTags = new List<(string Key, string Value)>();
        if (!string.IsNullOrWhiteSpace(searchAuthor))
        {
            requiredKvTags.Add(("author", searchAuthor.Trim()));
        }
        if (!string.Equals(modSideFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            requiredKvTags.Add(("modside", modSideFilter));
        }

        uint queryType = MapSortModeToQueryType(sortMode, !string.IsNullOrWhiteSpace(searchGeneric));
        PropertyInfo? isInstalledProp = typeof(TModDownloadItem).GetProperty("IsInstalled", BindingFlags.Public | BindingFlags.Instance);

        const uint pageSize = 50;
        uint page = 1;
        uint maxPages = 1;

        do
        {
            token.ThrowIfCancellationRequested();
            List<PublishedFileDetails> items;
            uint total;
            try
            {
                (items, total) = await steam.QueryWorkshopBrowserPageAsync(
                    page,
                    pageSize,
                    queryType,
                    days,
                    searchGeneric,
                    requiredTags,
                    requiredKvTags,
                    token
                ).ConfigureAwait(false);

                if (page == 1 && items.Count == 0 && requiredTags.Count > 0)
                {
                    Log($"[ModBrowser] Page 1 returned 0 items with tags [{string.Join(",", requiredTags)}]; retrying without tags...");
                    (items, total) = await steam.QueryWorkshopBrowserPageAsync(
                        page,
                        pageSize,
                        queryType,
                        days,
                        searchGeneric,
                        null,
                        requiredKvTags,
                        token
                    ).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log($"[ModBrowser] QueryBrowser page {page} failed: {ex.GetType().Name}: {ex.Message}");
                throw;
            }

            if (page == 1 && total > 0)
            {
                maxPages = Math.Min(20u, (total + pageSize - 1u) / pageSize);
            }

            if (items.Count == 0)
            {
                Log($"[ModBrowser] Page {page} returned 0 items (total={total}, queryType={queryType}, search='{searchGeneric}').");
                break;
            }

            int builtCount = 0;
            string? firstSkip = null;
            foreach (PublishedFileDetails d in items)
            {
                token.ThrowIfCancellationRequested();
                if (!TryBuildModDownloadItem(d, out object? itemObj, out string? skipReason) || itemObj is not TModDownloadItem typed)
                {
                    firstSkip ??= skipReason;
                    continue;
                }

                if (string.Equals(updateFilter, "Available", StringComparison.OrdinalIgnoreCase))
                {
                    bool isInstalled = isInstalledProp != null && Convert.ToBoolean(isInstalledProp.GetValue(itemObj));
                    if (isInstalled)
                    {
                        continue;
                    }
                }

                builtCount++;
                yield return typed;
            }

            if (page == 1)
            {
                Log($"[ModBrowser] Page 1: raw={items.Count}, total={total}, built={builtCount}, firstSkip={firstSkip ?? "none"}");
            }

            page++;
        }
        while (page <= maxPages);
    }

    private static SteamManager GetOrCreateSteamManager()
    {
        lock (s_steamLock)
        {
            s_browserSteam ??= new SteamManager(
                s_docsDir,
                Log,
                _ => { },
                prog => s_activeProgressCb?.Invoke((float)Math.Clamp(prog.Fraction, 0.0, 1.0))
            );
            return s_browserSteam;
        }
    }

    private static void DisconnectBrowserSteam()
    {
        SteamManager? toClose;
        lock (s_steamLock)
        {
            toClose = s_browserSteam;
            s_browserSteam = null;
        }

        if (toClose != null)
        {
            try
            {
                Log("[ModBrowser] Disconnecting SteamKit2 browser session for gameplay...");
                toClose.DisconnectForGameplay();
            }
            catch (Exception ex)
            {
                Log($"[ModBrowser] Disconnect note: {ex.Message}");
            }
        }
    }

    private static void EnsureInstalledCacheInitialized(object browserModule)
    {
        PropertyInfo? prop = browserModule.GetType().GetProperty("CachedInstalledModDownloadItems", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (prop != null && prop.GetValue(browserModule) == null && s_modDownloadItemType != null)
        {
            object? emptyList = Activator.CreateInstance(typeof(List<>).MakeGenericType(s_modDownloadItemType));
            prop.SetValue(browserModule, emptyList);
        }
    }

    private static bool TryBuildModDownloadItem(PublishedFileDetails d, out object? itemObj, out string? skipReason)
    {
        itemObj = null;
        skipReason = null;
        if (s_modDownloadItemCtor == null || s_modSideType == null || d.publishedfileid == 0 || d.banned)
        {
            skipReason = d.banned ? "banned" : "missing-ctor-or-id";
            return false;
        }

        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (PublishedFileDetails.KVTag tag in d.kvtags)
        {
            if (!string.IsNullOrEmpty(tag.key))
            {
                kv[tag.key] = tag.value ?? string.Empty;
            }
        }

        if (!kv.TryGetValue("name", out string? modName) || string.IsNullOrWhiteSpace(modName))
        {
            skipReason = $"no-kv-name (kvCount={kv.Count}, title='{d.title}')";
            return false;
        }

        string displayName = string.IsNullOrWhiteSpace(d.title) ? modName : d.title;
        string author = kv.TryGetValue("author", out string? a) ? a : string.Empty;
        string modRefs = kv.TryGetValue("modreferences", out string? r) ? r : string.Empty;
        string homepage = kv.TryGetValue("homepage", out string? h) ? h : string.Empty;
        string rawModSide = kv.TryGetValue("modside", out string? ms) ? ms : "Both";

        (Version modVer, Version tmlVer) = ParseRelevantVersion(d.short_description ?? string.Empty, kv);

        object modSideVal;
        try
        {
            modSideVal = Enum.Parse(s_modSideType, rawModSide, ignoreCase: true);
        }
        catch
        {
            modSideVal = Enum.Parse(s_modSideType, "Both");
        }

        object? devMeta = null;
        if (s_devMetadataDeserialize != null)
        {
            try
            {
                devMeta = s_devMetadataDeserialize.Invoke(null, new object[] { d.metadata ?? string.Empty });
            }
            catch
            {
                devMeta = s_devMetadataType != null ? Activator.CreateInstance(s_devMetadataType) : null;
            }
        }
        else if (s_devMetadataType != null)
        {
            devMeta = Activator.CreateInstance(s_devMetadataType);
        }

        string[] refsById = d.children
            .Where(c => c.publishedfileid != 0)
            .Select(c => c.publishedfileid.ToString(CultureInfo.InvariantCulture))
            .ToArray();

        DateTime lastUpdate = d.time_updated > 0
            ? DateTimeOffset.FromUnixTimeSeconds(d.time_updated).UtcDateTime
            : DateTime.UtcNow;

        int downloads = (int)Math.Min(int.MaxValue, d.lifetime_subscriptions > 0 ? d.lifetime_subscriptions : d.subscriptions);
        int hot = (int)Math.Min(int.MaxValue, d.subscriptions);
        string iconUrl = d.preview_url ?? string.Empty;
        string pubId = d.publishedfileid.ToString(CultureInfo.InvariantCulture);
        string ownerId = d.creator.ToString(CultureInfo.InvariantCulture);

        try
        {
            itemObj = s_modDownloadItemCtor.Invoke(new object?[]
            {
                displayName,
                modName,
                modVer,
                author,
                modRefs,
                modSideVal,
                iconUrl,
                pubId,
                downloads,
                hot,
                lastUpdate,
                tmlVer,
                homepage,
                ownerId,
                refsById,
                d.banned,
                devMeta,
            });
            return itemObj != null;
        }
        catch (Exception ex)
        {
            Exception actual = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
            skipReason = $"ctor-ex: {actual.GetType().Name}: {actual.Message}";
            return false;
        }
    }

    private static (Version ModVer, Version TmlVer) ParseRelevantVersion(string description, Dictionary<string, string> kv)
    {
        Version modVer = TryParseVersion(kv.TryGetValue("version", out string? v) ? v.Replace("v", "", StringComparison.OrdinalIgnoreCase) : null, new Version(0, 1));
        Version tmlVer = TryParseVersion(kv.TryGetValue("modloaderversion", out string? tv) ? tv.Replace("tModLoader v", "", StringComparison.OrdinalIgnoreCase) : null, s_tmlVersion);

        if (kv.TryGetValue("versionsummary", out string? summary) && !string.IsNullOrWhiteSpace(summary) && summary.Contains(':'))
        {
            ApplyVersionSummary(summary, ref modVer, ref tmlVer);
        }

        Match m = s_descVersionSummaryRegex.Match(description);
        if (m.Success)
        {
            ApplyVersionSummary(m.Groups[1].Value, ref modVer, ref tmlVer);
        }

        return (modVer, tmlVer);
    }

    private static void ApplyVersionSummary(string summary, ref Version modVer, ref Version tmlVer)
    {
        foreach (string part in summary.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split(':');
            if (pair.Length != 2)
            {
                continue;
            }

            if (!Version.TryParse(pair[0].Trim(), out Version? itemTml) || !Version.TryParse(pair[1].Trim(), out Version? itemMod))
            {
                continue;
            }

            if (itemTml.Major > s_tmlVersion.Major || (itemTml.Major == s_tmlVersion.Major && itemTml.Minor > s_tmlVersion.Minor))
            {
                continue;
            }

            if (modVer < itemMod || tmlVer.Major < itemTml.Major || (tmlVer.Major == itemTml.Major && tmlVer.Minor < itemTml.Minor))
            {
                modVer = itemMod;
                tmlVer = itemTml;
            }
        }
    }

    private static Version TryParseVersion(string? raw, Version fallback)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Version.TryParse(raw.Trim(), out Version? parsed))
        {
            return parsed;
        }
        return fallback;
    }

    private static List<ulong> ExtractPubIds(Array modPubIds)
    {
        var result = new List<ulong>(modPubIds.Length);
        if (s_modPubIdField == null)
        {
            return result;
        }

        foreach (object? entry in modPubIds)
        {
            if (entry == null)
            {
                continue;
            }
            if (s_modPubIdField.GetValue(entry) is string str && ulong.TryParse(str, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id > 0)
            {
                result.Add(id);
            }
        }
        return result;
    }

    private static List<ulong> GetInstalledWorkshopIds(SteamManager steam)
    {
        var ids = new List<ulong>();
        foreach (InstalledModDto mod in steam.GetInstalledMods())
        {
            if (!string.IsNullOrWhiteSpace(mod.WorkshopId) &&
                ulong.TryParse(mod.WorkshopId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) &&
                id > 0)
            {
                ids.Add(id);
            }
        }
        return ids;
    }

    private static uint MapSortModeToQueryType(string sortMode, bool hasSearchText)
    {
        if (hasSearchText)
        {
            return (uint)EPublishedFileQueryType.k_PublishedFileQueryType_RankedByTextSearch;
        }

        return sortMode switch
        {
            "Hot" => (uint)EPublishedFileQueryType.k_PublishedFileQueryType_RankedByTrend,
            "RecentlyUpdated" => (uint)EPublishedFileQueryType.k_PublishedFileQueryType_RankedByLastUpdatedDate,
            "RecentlyPublished" => (uint)EPublishedFileQueryType.k_PublishedFileQueryType_RankedByPublicationDate,
            _ => (uint)EPublishedFileQueryType.k_PublishedFileQueryType_RankedByTotalUniqueSubscriptions,
        };
    }

    private static bool AddILHook(List<ILHook> ilHooks, MethodBase? target, ILContext.Manipulator manipulator, string label)
    {
        if (target == null)
        {
            Log($"[ModBrowser] Warning: Could not locate {label} for ILHook.");
            return false;
        }
        try
        {
            ilHooks.Add(new ILHook(target, manipulator));
            return true;
        }
        catch (Exception ex)
        {
            Log($"[ModBrowser] Warning: ILHook failed for {label}: {ex.Message}");
            return false;
        }
    }

    private static void Log(string msg)
    {
        s_log?.Invoke(msg);
    }
}
