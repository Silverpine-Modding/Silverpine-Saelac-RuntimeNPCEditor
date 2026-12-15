#nullable enable

using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Silverpine.ModdingTools;
using UnityEngine;

namespace RuntimeNPCEditor;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInDependency(
    Silverpine.ModdingTools.Plugin.PluginGuid,
    BepInDependency.DependencyFlags.HardDependency)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid = "renegadex.silverpine.runtimenpceditor";
    public const string PluginName = "Runtime NPC Editor";
    public const string PluginVersion = "2.13.0";

    internal static Plugin Instance = null!;
    internal static ManualLogSource Log = null!;
    internal static EditorDatabase Database = new();
    internal static SaveOverrides CurrentSave = new();
    [ThreadStatic]
    private static bool suppressDescriptionOverride;

    private static readonly FieldInfo RunIdField =
        AccessTools.Field(typeof(SaveUI), "runID");
    private static readonly ConditionalWeakTable<NPCRoutine, RoutineIdentity>
        RoutineIdentities = new();
    private static readonly Dictionary<CustomContentDefinition_NPC,
        KnowledgeOverlay<CustomContentDefinition_NPC.KnowledgeEntry>> KnowledgeOverlays = new();
    private static readonly HashSet<CustomContentDefinition_NPC> SyntheticDefinitions = new();
    private static readonly ConditionalWeakTable<NeuralNPC, PersonalityEdit> PersonalityEdits = new();
    private sealed class PersonalityEdit
    {
        internal string Original = "";
        internal string LastApplied = "";
    }

    private sealed class RoutineIdentity
    {
        internal string Key = "";
    }

    private ConfigEntry<KeyboardShortcut> openShortcut = null!;
    private Harmony harmony = null!;
    private string currentRunId = "";
    private ModToolSession? modToolsSession;
    private NativeNPCEditorWindow? editorWindow;
    private bool generatingKnowledgeWordClouds;
    private SaveOverrides? pendingKnowledgeSave;
    private readonly HashSet<string> unreadableSaveFiles =
        new(StringComparer.OrdinalIgnoreCase);
    private int observedLoadedNpcCount = -1;
    private int deferredOverrideApplyPasses;
    private float nextDeferredOverrideApplyTime;
    private float nextRegistryCheck;
    private int loadGeneration;
    private static readonly ConditionalWeakTable<NPCRoutineExecutor, NPCRoutine>
        RestoredRoutines = new();

    private void Awake()
    {
        Instance = this;
        Log = Logger;
        openShortcut = Config.Bind(
            "Controls",
            "OpenEditor",
            new KeyboardShortcut(KeyCode.F8),
            "Open or close the Runtime NPC Editor while a game is loaded.");
        InventoryModTools.RegisterSession(
            PluginGuid + ".editor",
            "NPC Editor",
            (inventory, session) =>
                OpenFromModTools(session),
            order: 300);

        LoadDatabase();
        harmony = new Harmony(PluginGuid);
        harmony.PatchAll(typeof(Plugin).Assembly);
        SerializationManager.OnFinishedLoadingSave -=
            HandleFinishedLoadingSave;
        SerializationManager.OnFinishedLoadingSave +=
            HandleFinishedLoadingSave;
    }

    public void Update()
    {
        RunManagedUpdate();
    }

    internal void RunManagedUpdate()
    {
        if (SerializationManager.loadingSave || Time.unscaledTime < nextRegistryCheck)
            return;
        nextRegistryCheck = Time.unscaledTime + 0.5f;
        RefreshSaveIdentity();
        ApplyDeferredLoadedNpcOverrides();
    }

    private void ApplyDeferredLoadedNpcOverrides()
    {
        if (string.IsNullOrEmpty(currentRunId) || currentRunId != ActiveRunId()
            || NeuralNPC.neuralNPCs == null)
        {
            return;
        }

        int loadedNpcCount = NeuralNPC.neuralNPCs.Count;
        if (loadedNpcCount != observedLoadedNpcCount)
        {
            observedLoadedNpcCount = loadedNpcCount;
            deferredOverrideApplyPasses = 8;
            nextDeferredOverrideApplyTime = Time.unscaledTime;
        }

        if (loadedNpcCount == 0
            || deferredOverrideApplyPasses <= 0
            || Time.unscaledTime < nextDeferredOverrideApplyTime)
        {
            return;
        }

        ApplyNpcOverridesToLoadedNpcs();
        deferredOverrideApplyPasses--;
        nextDeferredOverrideApplyTime = Time.unscaledTime + 0.5f;
    }

    // The BepInEx bootstrap object can be destroyed while the managed
    // service and Player.Update patch continue to run.
    private void OnDestroy()
    {
        modToolsSession?.Close();
        modToolsSession = null;
    }

    internal void BeforeLoad()
    {
        loadGeneration++;
        pendingKnowledgeSave = null;
        currentRunId = "";
        CurrentSave = new SaveOverrides();
        if (editorWindow != null || modToolsSession != null)
            CloseEditor();
        ClearKnowledgeOverlays();
        nextRegistryCheck = 0;
    }

    private static void HandleFinishedLoadingSave()
    {
        if (ReferenceEquals(Instance, null))
        {
            Log.LogError(
                "Save loading completed "
                + "without a retained managed plugin service.");
            return;
        }
        if (ActionQueue.Instance != null)
        {
            ActionQueue.Instance.DoAfterXFrames(
                3,
                () => Instance.ApplyOverridesAfterSaveLoad(
                    "OnFinishedLoadingSave + 3 frames"));
        }
        else
        {
            Instance.ApplyOverridesAfterSaveLoad(
                "OnFinishedLoadingSave");
        }
    }

    internal void ApplyOverridesAfterSaveLoad(string source)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ActiveRunId()))
                return;
            RefreshSaveIdentity();
            ApplyNpcOverridesToLoadedNpcs();
        }
        catch (Exception exception)
        {
            Log.LogError(
                "Post-save-load override "
                + $"application from {source} failed: {exception}");
        }
    }

    internal void ToggleEditor()
    {
        try
        {
            if (editorWindow != null)
            {
                CloseEditor();
                return;
            }
            if (InventoryUI.Instance == null)
            {
                Logger.LogWarning(
                    "NPC Editor cannot open before InventoryUI exists.");
                return;
            }
            if (!BindEditorToCurrentSave())
                return;
            editorWindow = NativeNPCEditorWindow.Create(
                InventoryUI.Instance,
                CloseEditor);
        }
        catch (Exception exception)
        {
            editorWindow = null;
            Logger.LogError("Failed to open the NPC editor: " + exception);
        }
    }

    internal bool IsConfiguredTogglePressed()
    {
        return openShortcut.Value.IsDown();
    }

    private void OpenFromModTools(ModToolSession session)
    {
        if (!BindEditorToCurrentSave())
        {
            session.Close();
            return;
        }
        modToolsSession?.Close();
        modToolsSession = session;
        session.Closed += () => OnModToolsSessionClosed(session);
        if (editorWindow != null)
        {
            editorWindow.BringToFront();
            return;
        }
        try
        {
            editorWindow = NativeNPCEditorWindow.Create(
                InventoryUI.Instance,
                CloseEditor);
        }
        catch
        {
            modToolsSession = null;
            session.Close();
            throw;
        }
    }

    private void OnModToolsSessionClosed(ModToolSession session)
    {
        if (!ReferenceEquals(modToolsSession, session))
            return;

        CloseEditor();
    }

    private bool BindEditorToCurrentSave()
    {
        string runId = ActiveRunId();
        if (string.IsNullOrWhiteSpace(runId) || Player.Instance == null)
            return false;
        RefreshSaveIdentity(createIfMissing: true);
        UpdateCurrentSaveMetadata();
        SaveDatabase();
        return true;
    }

    internal void CloseEditor()
    {
        NativeNPCEditorWindow? window = editorWindow;
        editorWindow = null;
        if (window != null)
            window.Dispose();
        ModToolSession? session = modToolsSession;
        modToolsSession = null;
        session?.Close();
        if (IsActiveKnowledgeSave(CurrentSave))
            _ = GeneratePendingKnowledgeWordClouds(CurrentSave);
    }

    private async Task GeneratePendingKnowledgeWordClouds(
        SaveOverrides save)
    {
        if (generatingKnowledgeWordClouds)
        {
            pendingKnowledgeSave = save;
            return;
        }
        int generation = loadGeneration;
        generatingKnowledgeWordClouds = true;
        try
        {
            foreach (KeyValuePair<string, NpcOverride> npcPair in save.npcs.ToArray())
            {
                foreach (KnowledgeOverride entry in npcPair.Value.knowledge
                             .Where(item => item.wordCloudDirty
                                 || (!item.playerNameResolvedInWordCloud
                                     && (item.entryName.Contains(
                                             "%PLAYER_NAME%")
                                         || item.lore.Contains(
                                             "%PLAYER_NAME%")))).ToArray())
                {
                    try
                    {
                        if (generation != loadGeneration || !IsActiveKnowledgeSave(save)
                            || InferenceServerSetupHandler.Instance == null)
                            return;
                        if (!save.npcs.TryGetValue(npcPair.Key, out var owner)
                            || !owner.knowledge.Contains(entry))
                            continue;
                        string npcName = npcPair.Key.StartsWith(
                            "custom:", StringComparison.Ordinal)
                            ? npcPair.Key.Substring("custom:".Length)
                            : npcPair.Key;
                        string excerpt =
                            ResolveKnowledgeVariables(
                                entry.entryName, npcName)
                            + ": "
                            + ResolveKnowledgeVariables(
                                entry.lore, npcName);
                        CustomContentDefinition_NPC.WordCloud cloud =
                            await CustomContentDefinition_NPC.WordCloud.Create(
                                excerpt,
                                word => !string.Equals(
                                    word,
                                    npcName,
                                    StringComparison.OrdinalIgnoreCase));
                        // A save switch, deletion, or replacement while awaiting
                        // inference must not update a different save/NPC/entry.
                        if (generation != loadGeneration || !IsActiveKnowledgeSave(save))
                            return;
                        if (cloud == null || cloud.IsEmpty())
                            continue;
                        if (!save.npcs.TryGetValue(npcPair.Key, out NpcOverride active)
                            || !active.knowledge.Contains(entry))
                            continue;
                        entry.nouns = cloud.nouns;
                        entry.verbs = cloud.verbs;
                        entry.adjectives = cloud.adjectives;
                        entry.keywords = cloud.keywords;
                        entry.wordCloudDirty = false;
                        entry.playerNameResolvedInWordCloud = true;
                        active.knowledge = new List<KnowledgeOverride>(active.knowledge);
                        try
                        {
                            WriteSaveFile(save.saveInfo.runId, save);
                        }
                        catch
                        {
                            entry.wordCloudDirty = true;
                            throw;
                        }
                        ApplyKnowledgeForStorageKey(
                            npcPair.Key, active);
                    }
                    catch (Exception exception)
                    {
                        Log.LogWarning(
                            $"Knowledge word-cloud generation for "
                            + $"{npcPair.Key}/{entry.entryName} will retry: "
                            + exception.Message);
                        return;
                    }
                }
            }
        }
        finally
        {
            generatingKnowledgeWordClouds = false;
            SaveOverrides? pending = pendingKnowledgeSave;
            pendingKnowledgeSave = null;
            if (pending != null && IsActiveKnowledgeSave(pending))
                _ = GeneratePendingKnowledgeWordClouds(pending);
        }
    }

    private static string ActiveRunId() =>
        SerializationManager.loadingSave || SaveUI.Instance == null || RunIdField == null
            ? "" : RunIdField.GetValue(SaveUI.Instance) as string ?? "";

    internal static bool IsActiveKnowledgeSave(SaveOverrides save) =>
        Player.Instance != null && ReferenceEquals(CurrentSave, save)
        && !string.IsNullOrWhiteSpace(save.saveInfo.runId)
        && ActiveRunId() == save.saveInfo.runId;

    private static void ApplyKnowledgeForStorageKey(
        string storageKey,
        NpcOverride data)
    {
        if (NeuralNPC.neuralNPCs == null)
            return;
        NeuralNPC? npc = NeuralNPC.neuralNPCs.Values.FirstOrDefault(
            candidate => candidate != null
                && GetNpcStorageKey(candidate) == storageKey);
        if (npc != null)
            ApplyKnowledgeOverrides(npc, data);
    }

    internal void RefreshSaveIdentity(bool createIfMissing = false)
    {
        string runId = ActiveRunId();
        if (string.IsNullOrWhiteSpace(runId))
            return;
        if (runId == currentRunId)
        {
            if (Database.saves.TryGetValue(
                    runId, out SaveOverrides alreadyActive))
            {
                CurrentSave = alreadyActive;
            }
            else if (createIfMissing)
            {
                CurrentSave = new SaveOverrides();
                Database.saves[runId] = CurrentSave;
            }
            return;
        }

        if (editorWindow != null || modToolsSession != null)
            CloseEditor();
        ClearKnowledgeOverlays();
        currentRunId = runId;
        observedLoadedNpcCount = -1;
        deferredOverrideApplyPasses = 8;
        nextDeferredOverrideApplyTime = Time.unscaledTime;
        if (!Database.saves.TryGetValue(runId, out SaveOverrides save))
        {
            save = new SaveOverrides();
            if (createIfMissing)
                Database.saves[runId] = save;
        }
        CurrentSave = save;
    }

    internal static bool TryGetActiveOverride(
        string storageKey,
        out NpcOverride data)
    {
        data = null!;
        string runId = ActiveRunId();
        return storageKey.Length != 0 && runId.Length != 0
            && Database.saves.TryGetValue(runId, out SaveOverrides activeSave)
            && activeSave.npcs.TryGetValue(storageKey, out data);
    }

    internal static void ApplyNpcOverridesToLoadedNpcs()
    {
        if (NeuralNPC.neuralNPCs == null || CurrentSave.npcs.Count == 0)
            return;
        var registered = new Dictionary<string, NeuralNPC>();
        foreach (var owner in NeuralNPC.neuralNPCs)
        {
            NeuralNPC npc = owner.Value;
            if (npc == null || npc.npcName != owner.Key)
                continue;
            string key = GetNpcStorageKey(npc);
            if (key.Length != 0)
                registered[key] = npc;
        }
        foreach (var pair in CurrentSave.npcs)
        {
            if (!registered.TryGetValue(pair.Key, out NeuralNPC npc))
                continue;
            try
            {
                ApplyNpcData(npc, pair.Value, registered);
                if (pair.Value.routines.Count != 0)
                    RestoreLoadedRoutine(npc);
            }
            catch (Exception error)
            {
                Log.LogWarning($"Could not apply overrides for {pair.Key}: {error.Message}");
            }
        }
    }

    internal static void ApplyNpcOverride(NeuralNPC npc)
    {
        string key = GetNpcStorageKey(npc);
        if (!TryGetActiveOverride(key, out NpcOverride data))
            return;
        ApplyNpcData(npc, data, null);
    }

    private static void ApplyNpcData(NeuralNPC npc, NpcOverride data,
        Dictionary<string, NeuralNPC>? registered)
    {
        ApplyPersonality(npc, data);
        // Numeric player relationships are one-time edits to native save
        // state. Never replay them during loading or prompt synchronization.
        if (data.knowledge.Count != 0)
            ApplyKnowledgeOverrides(npc, data);
        if (data.relationships.Count != 0)
            ApplyNpcRelationshipOverrides(npc, data, registered);
    }

    internal static void ApplyPersonality(NeuralNPC npc, NpcOverride data)
    {
        PersonalityEdits.TryGetValue(npc, out PersonalityEdit previous);
        if (!data.personalityEnabled)
        {
            if (previous != null && npc.personalityTraits == previous.LastApplied)
                npc.personalityTraits = previous.Original;
            PersonalityEdits.Remove(npc);
            return;
        }
        if (previous == null)
        {
            previous = new PersonalityEdit { Original = npc.personalityTraits };
            PersonalityEdits.Add(npc, previous);
        }
        else if (npc.personalityTraits != previous.LastApplied)
            previous.Original = npc.personalityTraits;
        npc.personalityTraits = previous.LastApplied = data.personalityTraits;
    }

    private static void RemoveSyntheticDefinition(CustomContentDefinition_NPC definition)
    {
        if (SyntheticDefinitions.Remove(definition) && definition.knowledgeEntries.Count == 0
            && CustomContentDefinition_NPC.loaded.TryGetValue(definition.customContentName, out var live)
            && ReferenceEquals(live, definition))
            CustomContentDefinition_NPC.loaded.Remove(definition.customContentName);
    }

    internal static void ClearKnowledgeOverlays()
    {
        foreach (var pair in KnowledgeOverlays)
        {
            pair.Value.Clear(pair.Key.knowledgeEntries);
            RemoveSyntheticDefinition(pair.Key);
        }
        KnowledgeOverlays.Clear();
    }

    internal static void ApplyKnowledgeOverrides(NeuralNPC npc, NpcOverride data)
    {
        string name = npc.GetFinalName();
        if (!CustomContentDefinition_NPC.loaded.TryGetValue(name, out var definition))
        {
            if (data.knowledge.Count == 0 || npc.IsCustomNPC())
                return;
            definition = new CustomContentDefinition_NPC
            {
                customContentName = name, enabled = true, overrideExisting = true
            };
            CustomContentDefinition_NPC.loaded[name] = definition;
            SyntheticDefinitions.Add(definition);
        }

        string player = Player.Instance != null ? Player.Instance.playerName : "";
        var entries = definition.knowledgeEntries;
        KnowledgeOverlays.TryGetValue(definition, out var overlay);
        if (data.knowledge.Count == 0 || !IsNativeKnowledgeDefinitionActive(npc, definition))
        {
            overlay?.Clear(entries);
            KnowledgeOverlays.Remove(definition);
            RemoveSyntheticDefinition(definition);
            return;
        }
        if (overlay == null)
        {
            overlay = new KnowledgeOverlay<CustomContentDefinition_NPC.KnowledgeEntry>();
            KnowledgeOverlays.Add(definition, overlay);
        }
        else if (overlay.IsCurrent(entries, data.knowledge, player))
            return;
        else
            overlay.Clear(entries);

        foreach (KnowledgeOverride edited in data.knowledge)
        {
            var runtimeEntry =
                new CustomContentDefinition_NPC.KnowledgeEntry(
                    ResolveKnowledgeVariables(edited.entryName, name),
                    ResolveKnowledgeVariables(edited.lore, name),
                    edited.isPublic);
            runtimeEntry.wordCloud.nouns = edited.nouns.ToList();
            runtimeEntry.wordCloud.verbs = edited.verbs.ToList();
            runtimeEntry.wordCloud.adjectives =
                edited.adjectives.ToList();
            runtimeEntry.wordCloud.keywords = edited.keywords.ToList();
            int existingIndex = definition.knowledgeEntries.FindIndex(
                entry => KnowledgeNamesMatch(
                    entry.entryName, edited.entryName, name));
            overlay.Install(entries, existingIndex, runtimeEntry);
        }
        overlay.Finish(entries, data.knowledge, player);
    }

    internal static bool IsNativeKnowledgeDefinitionActive(
        NeuralNPC npc,
        CustomContentDefinition_NPC definition) =>
        definition.enabled
        && (npc.IsCustomNPC() || definition.overrideExisting);

    internal static List<CustomContentDefinition_NPC.KnowledgeEntry>
        GetOriginalKnowledge(CustomContentDefinition_NPC definition) =>
        KnowledgeOverlays.TryGetValue(definition, out var overlay)
            ? overlay.Originals(definition.knowledgeEntries) : definition.knowledgeEntries;

    internal static bool KnowledgeNamesMatch(
        string first, string second, string npcName) =>
        EditorDataRules.KnowledgeNamesMatch(first, second,
            Player.Instance != null ? Player.Instance.playerName : "", npcName);

    private static string ResolveKnowledgeVariables(
        string value,
        string npcName) =>
        EditorDataRules.ResolveKnowledgeVariables(value,
            Player.Instance != null ? Player.Instance.playerName : "", npcName);

    internal static void ApplyNpcRelationshipOverrides(
        NeuralNPC npc,
        NpcOverride data,
        Dictionary<string, NeuralNPC>? registered = null)
    {
        if (NeuralNPC.neuralNPCs == null)
            return;
        foreach (KeyValuePair<string, RelationshipOverride> pair
                 in data.relationships)
        {
            NeuralNPC? target;
            if (registered != null)
                registered.TryGetValue(pair.Key, out target);
            else
                target = NeuralNPC.neuralNPCs.Values.FirstOrDefault(
                    candidate => IsRegistered(candidate)
                        && GetNpcStorageKey(candidate) == pair.Key);
            if (target == null || target == npc)
                continue;
            NPCRelationship relationship = (NPCRelationship)Mathf.Clamp(
                pair.Value.level, 0, 3);
            npc.relationships[target.npcName] = relationship;
            target.relationships[npc.npcName] = relationship;
            SetCustomRelationshipName(
                npc, target.npcName, pair.Value.customName);
            SetCustomRelationshipName(
                target, npc.npcName, pair.Value.customName);
        }
    }

    internal static string GetPlayerRelationshipTitleStatement(
        NeuralNPC npc)
    {
        if (npc == null || Player.Instance == null || !TryGetActiveOverride(
                GetNpcStorageKey(npc), out NpcOverride data)
            || string.IsNullOrWhiteSpace(data.playerRelationshipTitle))
        {
            return "";
        }
        string title = data.playerRelationshipTitle.Trim().TrimEnd('.');
        return Player.Instance.playerName + " is the "
            + title + " of " + npc.GetFinalName() + ".";
    }

    private static void SetCustomRelationshipName(
        NeuralNPC npc,
        NPCName target,
        string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            npc.customRelationshipNames.Remove(target);
        else
            npc.customRelationshipNames[target] = value.Trim();
    }

    internal static string GetNpcStorageKey(NeuralNPC npc)
    {
        if (npc == null || npc.npcName == NPCName.None)
            return "";
        if (!npc.IsCustomNPC())
            return npc.npcName.ToString();
        return npc.TryGetComponent(out CustomNPCHandler handler)
            ? EditorDataRules.CustomNpcKey(handler.customContentName) : "";
    }

    internal static bool IsRegistered(NeuralNPC? npc) =>
        npc != null && NeuralNPC.neuralNPCs != null
        && NeuralNPC.neuralNPCs.TryGetValue(npc.npcName, out NeuralNPC owner)
        && ReferenceEquals(owner, npc) && GetNpcStorageKey(npc).Length != 0;

    internal static string GetRoutineKey(NPCRoutine routine)
    {
        if (RoutineIdentities.TryGetValue(
                routine, out RoutineIdentity identity))
            return identity.Key;

        return CreateRoutineKey(routine);
    }

    private static string CreateRoutineKey(NPCRoutine routine)
    {
        if (!string.IsNullOrWhiteSpace(routine.id)
            && routine.id != "new_routine")
        {
            return "id:" + routine.id.Trim();
        }

        return "sig:"
            + Normalize(routine.pathingActivity) + "|"
            + Normalize(routine.activity) + "|"
            + Normalize(routine.visibleActivity);
    }

    internal static void RememberOriginalRoutineKey(NPCRoutine routine, string? key = null)
    {
        if (!RoutineIdentities.TryGetValue(routine, out _))
            RoutineIdentities.Add(routine,
                new RoutineIdentity { Key = key ?? CreateRoutineKey(routine) });
    }

    internal static void RecoverSavedRoutineIdentity(
        NeuralNPC? npc, NPCRoutine? routine)
    {
        if (npc == null || routine == null
            || RoutineIdentities.TryGetValue(routine, out _)
            || !TryGetActiveOverride(GetNpcStorageKey(npc), out NpcOverride data)
            || data.routines.Count == 0)
            return;
        string key = CreateRoutineKey(routine);
        if (!key.StartsWith("sig:", StringComparison.Ordinal) || data.routines.ContainsKey(key))
            return;
        // ID-less routines serialize the edited activity text. Recover their
        // original key only if the stored edited fields identify one override.
        var matches = data.routines.Where(pair =>
            pair.Key.StartsWith("sig:", StringComparison.Ordinal)
            && pair.Value.targetX == routine.targetPosition.x
            && pair.Value.targetY == routine.targetPosition.y
            && RoutineText(pair.Value.pathingActivity) == routine.pathingActivity
            && RoutineText(pair.Value.activity) == routine.activity
            && RoutineText(pair.Value.visibleActivity) == routine.visibleActivity).ToArray();
        if (matches.Length != 1)
            return;
        RememberOriginalRoutineKey(routine, matches[0].Key);
    }

    // Serialized executors are restored before both SaveUI.runID and custom
    // slot registration. Only inspect live, registered owners after loading.
    internal static void TrackLoadedRoutine(NPCRoutineExecutor executor)
    {
        RestoredRoutines.Remove(executor);
        if (executor.currentRoutine != null && !executor.IsCurrentRoutineOverrideRoutine())
            RestoredRoutines.Add(executor, executor.currentRoutine);
    }

    private static void RestoreLoadedRoutine(NeuralNPC npc)
    {
        if (!npc.TryGetComponent(out NPCRoutineExecutor executor)
            || !RestoredRoutines.TryGetValue(executor, out NPCRoutine routine))
            return;
        RestoredRoutines.Remove(executor);
        if (!ReferenceEquals(executor.currentRoutine, routine)
            || executor.IsCurrentRoutineOverrideRoutine())
            return;
        RecoverSavedRoutineIdentity(npc, routine);
        Vector2Int before = routine.targetPosition;
        ApplyRoutineOverride(npc, routine, restored: true);
        if (before != routine.targetPosition)
        {
            executor.arrivedAtInitialRoutineTargetPosition = false;
            executor.SetPathToCurrentRoutineTargetPosition();
        }
    }

    private static string Normalize(string value) =>
        (value ?? "").Trim().ToLowerInvariant();

    internal static void ApplyRoutineOverride(
        NeuralNPC npc,
        NPCRoutine routine,
        bool restored = false)
    {
        if (!TryGetActiveOverride(
                GetNpcStorageKey(npc), out NpcOverride npcOverride)
            || npcOverride.routines.Count == 0)
            return;

        string key = GetRoutineKey(routine);
        if (!npcOverride.routines.TryGetValue(
                key, out RoutineOverride data))
            return;

        RememberOriginalRoutineKey(routine, key);
        routine.targetPosition = new Vector2Int(data.targetX, data.targetY);
        // StartNPCRoutine expands this placeholder itself. Restoring a
        // serialized routine bypasses Start, so mirror that expansion there.
        routine.pathingActivity = restored ? RoutineText(data.pathingActivity) : data.pathingActivity;
        routine.activity = restored ? RoutineText(data.activity) : data.activity;
        routine.visibleActivity = restored ? RoutineText(data.visibleActivity) : data.visibleActivity;
    }

    private static string RoutineText(string text)
    {
        return Player.Instance == null ? text : text.Replace("%PLAYER_NAME%", Player.Instance.playerName);
    }

    internal static string GetOriginalResolvedDescription(
        NeuralNPC npc,
        bool isPrivate)
    {
        bool previous = suppressDescriptionOverride;
        suppressDescriptionOverride = true;
        try
        {
            string result = npc.GetFinalCharacterDescription(isPrivate);
            int personalityIndex = result.LastIndexOf(
                " Personality:",
                StringComparison.Ordinal);
            return (personalityIndex >= 0
                    ? result.Substring(0, personalityIndex)
                    : result)
                .Trim();
        }
        finally
        {
            suppressDescriptionOverride = previous;
        }
    }

    internal static bool SuppressDescriptionOverride =>
        suppressDescriptionOverride;

    internal static void Commit(SaveOverrides save, string key, NpcOverride draft,
        string? reversePairKey)
    {
        if (!IsActiveKnowledgeSave(save) || Instance.currentRunId != save.saveInfo.runId
            || !EditorDataRules.IsUsableOwner(key))
            throw new InvalidOperationException("The active save changed. Reopen the editor.");

        // Publish only after the atomic write succeeds. A failed edit must
        // never be picked up by the next prompt or an unrelated later save.
        Instance.UpdateCurrentSaveMetadata();
        var updated = new SaveOverrides
        {
            saveInfo = save.saveInfo.CopyForEdit(),
            npcs = new Dictionary<string, NpcOverride>(save.npcs)
        };
        updated.npcs[key] = draft.CopyForEdit();
        if (reversePairKey != null && updated.npcs.TryGetValue(reversePairKey, out var other)
            && other.relationships.ContainsKey(key))
        {
            var reverse = other.CopyForEdit();
            reverse.relationships.Remove(key);
            updated.npcs[reversePairKey] = reverse;
        }
        updated.saveInfo.npcOverrideCount = updated.npcs.Count;
        Instance.WriteSaveFile(Instance.currentRunId, updated);
        save.saveInfo = updated.saveInfo;
        save.npcs = updated.npcs;
    }

    private void UpdateCurrentSaveMetadata()
    {
        if (string.IsNullOrEmpty(currentRunId))
            return;

        SaveInfo info = CurrentSave.saveInfo;
        info.runId = currentRunId;
        info.lastSeenLocal = DateTimeOffset.Now.ToString("O");
        info.npcOverrideCount = CurrentSave.npcs.Count;

        if (Player.Instance != null)
        {
            info.playerName = Player.Instance.playerName ?? "";
            try
            {
                info.location = MapZone.GetPositionZoneName(
                    Player.Instance.transform.GetVector2IntPosition());
            }
            catch
            {
                info.location = "";
            }
        }

        if (WorldInfoManager.Instance != null)
        {
            try
            {
                info.inGameDay =
                    WorldInfoManager.Instance.GetCurrentDay() + 1;
                info.inGameTime =
                    WorldInfoManager.Instance.GetCurrentHourOfDayAMPM();
                info.season =
                    WorldInfoManager.Instance.GetSeasonString();
            }
            catch
            {
                info.inGameTime = "";
                info.season = "";
            }
        }
    }

    private string EditorConfigDirectory =>
        Path.Combine(Paths.ConfigPath, "RuntimeNPCEditor");

    private string SavesDirectory =>
        Path.Combine(EditorConfigDirectory, "saves");

    private string LegacyDatabasePath =>
        Path.Combine(EditorConfigDirectory, "overrides.json");

    private string LegacyBackupDirectory =>
        Path.Combine(EditorConfigDirectory, "legacy");

    private void LoadDatabase()
    {
        Database = new EditorDatabase();
        try
        {
            Directory.CreateDirectory(SavesDirectory);
            try
            {
                MigrateLegacyDatabase();
            }
            catch (Exception exception)
            {
                Log.LogError("Could not migrate legacy overrides; continuing "
                    + "to load per-save files: " + exception);
            }
            foreach (string path in Directory.GetFiles(
                         SavesDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    SaveOverrides save = NormalizeSave(
                        JsonConvert.DeserializeObject<SaveOverrides>(
                            File.ReadAllText(path))
                        ?? throw new InvalidDataException(
                            "The save override file is empty."));
                    string runId = string.IsNullOrWhiteSpace(save.saveInfo.runId)
                        ? Path.GetFileNameWithoutExtension(path)
                        : save.saveInfo.runId;
                    if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(GetSavePath(runId)),
                            StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Save run ID does not match its file name.");
                    save.saveInfo.runId = runId;
                    Database.saves[runId] = save;
                }
                catch (Exception exception)
                {
                    unreadableSaveFiles.Add(Path.GetFullPath(path));
                    Log.LogError(
                        $"Could not load save override file '{path}': "
                        + exception);
                }
            }
        }
        catch (Exception exception)
        {
            Log.LogError(
                "Could not load Runtime NPC Editor overrides: "
                + exception);
        }
    }

    private void SaveDatabase()
    {
        if (string.IsNullOrWhiteSpace(currentRunId)
            || !Database.saves.TryGetValue(
                currentRunId, out SaveOverrides save))
        {
            return;
        }

        try
        {
            WriteSaveFile(currentRunId, save);
        }
        catch (Exception exception)
        {
            Log.LogError(
                $"Could not save Runtime NPC Editor overrides for "
                + $"'{currentRunId}': "
                + exception);
        }
    }

    private void MigrateLegacyDatabase()
    {
        if (!File.Exists(LegacyDatabasePath))
            return;

        EditorDatabase legacy =
            JsonConvert.DeserializeObject<EditorDatabase>(
                File.ReadAllText(LegacyDatabasePath))
            ?? throw new InvalidDataException(
                "The legacy override database is empty.");

        foreach (KeyValuePair<string, SaveOverrides> pair in legacy.saves)
        {
            SaveOverrides save = NormalizeSave(pair.Value);
            if (IsEmptyTransientSave(save))
                continue;

            save.saveInfo.runId = pair.Key;
            string path = GetSavePath(pair.Key);
            if (!File.Exists(path))
                WriteSaveFile(pair.Key, save);
        }

        Directory.CreateDirectory(LegacyBackupDirectory);
        string backupPath = Path.Combine(
            LegacyBackupDirectory,
            "overrides-pre-2.8.0.json");
        if (File.Exists(backupPath))
        {
            backupPath = Path.Combine(
                LegacyBackupDirectory,
                "overrides-pre-2.8.0-"
                + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                + ".json");
        }
        File.Move(LegacyDatabasePath, backupPath);
        Log.LogInfo(
            "Migrated Runtime NPC Editor overrides to one JSON file per "
            + $"run ID. Legacy backup: {backupPath}");
    }

    private void WriteSaveFile(string runId, SaveOverrides save)
    {
        Directory.CreateDirectory(SavesDirectory);
        save = NormalizeSave(save);
        save.saveInfo.runId = runId;
        string path = GetSavePath(runId);
        if (unreadableSaveFiles.Contains(Path.GetFullPath(path)))
            throw new InvalidDataException(
                "Refusing to overwrite an unreadable override file: " + path
                + ". Repair or restore it from backup and restart the game.");
        AtomicFile.WriteAllText(
            path,
            JsonConvert.SerializeObject(save, Formatting.Indented));
    }

    private string GetSavePath(string runId)
    {
        string safeName = runId;
        foreach (char invalid in Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(invalid, '_');
        if (string.IsNullOrWhiteSpace(safeName))
            throw new InvalidDataException("The save run ID is empty.");
        return Path.Combine(SavesDirectory, safeName + ".json");
    }

    private static SaveOverrides NormalizeSave(SaveOverrides save)
    {
        save.saveInfo ??= new SaveInfo();
        if (save.npcs == null)
            throw new InvalidDataException("Missing NPC override map.");
        // Disable legacy numeric locks. Old numbers remain only in JSON;
        // the UI reads live NPC values and background hooks never replay them.
        foreach (NpcOverride npc in save.npcs.Values)
        {
            if (npc == null || npc.knowledge == null || npc.relationships == null
                || npc.routines == null || npc.publicDescription == null
                || npc.privateDescription == null || npc.personalityTraits == null
                || npc.knowledge.Any(entry => entry == null || entry.entryName == null
                    || entry.lore == null || entry.nouns == null || entry.verbs == null
                    || entry.adjectives == null || entry.keywords == null)
                || npc.relationships.Values.Any(relation => relation == null)
                || npc.routines.Values.Any(routine => routine == null
                    || routine.pathingActivity == null || routine.activity == null
                    || routine.visibleActivity == null))
                throw new InvalidDataException("An NPC override contains null data.");
            npc.playerRelationshipEnabled = false;
        }
        return save;
    }

    private static bool IsEmptyTransientSave(SaveOverrides save) =>
        save.npcs.Count == 0
        && string.IsNullOrWhiteSpace(save.saveInfo.playerName)
        && string.IsNullOrWhiteSpace(save.saveInfo.lastSeenLocal)
        && save.saveInfo.inGameDay == 0
        && string.IsNullOrWhiteSpace(save.saveInfo.inGameTime)
        && string.IsNullOrWhiteSpace(save.saveInfo.season)
        && string.IsNullOrWhiteSpace(save.saveInfo.location);
}

public sealed class EditorDatabase
{
    public Dictionary<string, SaveOverrides> saves = new();
}

public sealed class SaveOverrides
{
    public SaveInfo saveInfo = new();
    public Dictionary<string, NpcOverride> npcs = new();
}

public sealed class SaveInfo
{
    internal SaveInfo CopyForEdit() => (SaveInfo)MemberwiseClone();

    public string runId = "";
    public string playerName = "";
    public string lastSeenLocal = "";
    public int inGameDay;
    public string inGameTime = "";
    public string season = "";
    public string location = "";
    public int npcOverrideCount;
}

public sealed class NpcOverride
{
    // Entries are replaced, not mutated, by the editor. Knowledge uses a
    // copy-on-write list so unchanged word-cloud jobs retain their identity.
    internal NpcOverride CopyForEdit()
    {
        var copy = (NpcOverride)MemberwiseClone();
        copy.relationships = new Dictionary<string, RelationshipOverride>(relationships);
        copy.routines = new Dictionary<string, RoutineOverride>(routines);
        return copy;
    }

    public bool descriptionEnabled;
    public string publicDescription = "";
    public string privateDescription = "";
    public bool personalityEnabled;
    public string personalityTraits = "";
    public bool playerRelationshipEnabled;
    public int playerRelationshipLevel;
    public int playerRelationshipDailyCap;
    public int playerRelationshipTotalCap;
    public string playerRelationshipTitle = "";
    public List<KnowledgeOverride> knowledge = new();
    public Dictionary<string, RelationshipOverride> relationships = new();
    public Dictionary<string, RoutineOverride> routines = new();
}

public sealed class KnowledgeOverride
{
    public string entryName = "";
    public string lore = "";
    public bool isPublic;
    public bool wordCloudDirty = true;
    public bool playerNameResolvedInWordCloud;
    public List<string> nouns = new();
    public List<string> verbs = new();
    public List<string> adjectives = new();
    public List<string> keywords = new();
}

public sealed class RelationshipOverride
{
    public int level;
    public string customName = "";
}

public sealed class RoutineOverride
{
    internal RoutineOverride CopyForEdit() => (RoutineOverride)MemberwiseClone();

    public int targetX;
    public int targetY;
    public string pathingActivity = "";
    public string activity = "";
    public string visibleActivity = "";
    public bool hasOriginal;
    public int originalTargetX;
    public int originalTargetY;
    public string originalPathingActivity = "";
    public string originalActivity = "";
    public string originalVisibleActivity = "";
}

[HarmonyPatch(typeof(NPCRoutineLibrary), nameof(NPCRoutineLibrary.GetNPCRoutine))]
internal static class CustomRoutineSelectorGuardPatch
{
    private const string GuardMarker =
        "-- Runtime NPC Editor non-string routine guard";

    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    private static void GuardCustomRoutineSelector(NPCName __1)
    {
        try
        {
            if (__1 <= NPCName.Orson || NeuralNPC.neuralNPCs == null ||
                !NeuralNPC.neuralNPCs.TryGetValue(__1, out NeuralNPC npc) ||
                npc == null ||
                !npc.TryGetComponent(out CustomNPCHandler handler) ||
                handler == null || string.IsNullOrWhiteSpace(handler.customContentName) ||
                !CustomContentDefinition_NPC.loaded.TryGetValue(
                    handler.customContentName,
                    out CustomContentDefinition_NPC definition))
                return;

            string script = definition.getTargetRoutineIDLuaScript;
            if (string.IsNullOrWhiteSpace(script) ||
                script.Contains(GuardMarker))
                return;

            definition.getTargetRoutineIDLuaScript = script + "\n\n" +
                GuardMarker + "\n" +
                "local __runtimeNPCEditorOriginalGetTargetRoutineID = " +
                "GetTargetRoutineID\n" +
                "function GetTargetRoutineID(hour)\n" +
                "    local result = " +
                "__runtimeNPCEditorOriginalGetTargetRoutineID(hour)\n" +
                "    if type(result) == \"string\" then\n" +
                "        return result\n" +
                "    end\n" +
                "    return \"silverpine_leisure\"\n" +
                "end";
        }
        catch (Exception exception)
        {
            Plugin.Log.LogWarning(
                "Could not install the custom routine return guard: " +
                exception.Message);
        }
    }
}

[HarmonyPatch(typeof(SerializationManager), nameof(SerializationManager.Load))]
internal static class SaveTransitionPatch
{
    [HarmonyPrefix]
    private static void BeforeLoad() => Plugin.Instance.BeforeLoad();
}

[HarmonyPatch(typeof(NPCRoutineExecutor), nameof(NPCRoutineExecutor.Deserialize))]
internal static class LoadedRoutinePatch
{
    [HarmonyPostfix]
    private static void TrackRoutine(NPCRoutineExecutor __instance) =>
        Plugin.TrackLoadedRoutine(__instance);
}

// Leave library queries untouched: both DebugUI and this editor use them
// for previews. Only apply overrides when the executor starts normal work.
[HarmonyPatch(typeof(NPCRoutineExecutor), nameof(NPCRoutineExecutor.StartNPCRoutine))]
internal static class ActiveRoutineStartPatch
{
    [HarmonyPrefix]
    private static void ApplyNormalRoutine(NPCRoutineExecutor __instance, NPCRoutine newRoutine)
    {
        if (newRoutine == null || SerializationManager.loadingSave
            || __instance.IsCurrentRoutineOverrideRoutine()
            || !Plugin.IsRegistered(__instance.neuralNPC))
            return;
        Plugin.ApplyRoutineOverride(__instance.neuralNPC, newRoutine);
    }
}

[HarmonyPatch(
    typeof(NeuralNPC),
    nameof(NeuralNPC.GetFinalCharacterDescription))]
internal static class DescriptionPatch
{
    [HarmonyPostfix]
    private static void ApplyEditedDescription(
        NeuralNPC __instance,
        bool isPrivate,
        ref string __result)
    {
        if (Plugin.SuppressDescriptionOverride || Player.Instance == null
            || !Plugin.TryGetActiveOverride(
                Plugin.GetNpcStorageKey(__instance), out NpcOverride data)
            || !data.descriptionEnabled)
        {
            return;
        }

        string description = isPrivate
            ? data.privateDescription
            : data.publicDescription;
        if (string.IsNullOrWhiteSpace(description))
            description = data.publicDescription;

        __result = description
            .Replace("%PLAYER_NAME%", Player.Instance.playerName)
            .Replace("%NAME%", __instance.GetFinalName())
            + " Personality: "
            + __instance.personalityTraits
            + ".";
    }
}

[HarmonyPatch(typeof(NeuralNPC), "Start")]
internal static class NpcStartPatch
{
    [HarmonyPostfix]
    private static void ApplyWhenNpcStarts(NeuralNPC __instance)
    {
        Plugin.ApplyNpcOverride(__instance);
    }
}

[HarmonyPatch(typeof(CustomNPCManager), "SpawnInNPCs")]
internal static class CustomNpcRegistrationPatch
{
    [HarmonyPrefix]
    private static void BeforeRegistration() => Plugin.ClearKnowledgeOverlays();

    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void ReapplyAfterCustomNpcRegistration()
    {
        Plugin.Instance.ApplyOverridesAfterSaveLoad(
            "CustomNPCManager.SpawnInNPCs");
    }
}

[HarmonyPatch(
    typeof(Lorebook),
    nameof(Lorebook.GetConditionalLore))]
internal static class KnowledgeSynchronizationPatch
{
    [HarmonyPrefix]
    private static void SynchronizeLiveKnowledge(NPCName npcName)
    {
        if (SerializationManager.loadingSave)
            return;
        Plugin.Instance.RefreshSaveIdentity();
        if (NeuralNPC.neuralNPCs != null
            && NeuralNPC.neuralNPCs.TryGetValue(
                npcName, out NeuralNPC npc)
            && npc != null
            && Plugin.TryGetActiveOverride(Plugin.GetNpcStorageKey(npc), out var data)
            && data.knowledge.Count != 0)
        {
            Plugin.ApplyKnowledgeOverrides(npc, data);
        }
    }
}

[HarmonyPatch(typeof(NeuralNPC), "GetRelationshipString")]
internal static class PlayerRelationshipTitlePromptPatch
{
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void ApplyCustomPlayerTitle(
        NeuralNPC __instance,
        ref string __result)
    {
        string title =
            Plugin.GetPlayerRelationshipTitleStatement(__instance);
        if (!string.IsNullOrWhiteSpace(title))
            __result = title;
    }
}

[HarmonyPatch(
    typeof(NeuralNPC),
    nameof(NeuralNPC.GetCombinedPrompt))]
internal static class PlayerRelationshipTitleCombinedPromptPatch
{
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void ReplaceRelationshipInCompletedPrompt(
        NeuralNPC __instance,
        bool __1, ref Task<string> __result)
    {
        if (!__1 && Plugin.IsRegistered(__instance)
            && Plugin.GetPlayerRelationshipTitleStatement(__instance).Length != 0)
            __result = ReplaceRelationshipAsync(__instance, __result, Plugin.CurrentSave);
    }

    private static async Task<string> ReplaceRelationshipAsync(
        NeuralNPC npc,
        Task<string> originalPromptTask, SaveOverrides save)
    {
        string prompt = await originalPromptTask;
        if (!Plugin.IsActiveKnowledgeSave(save) || !Plugin.IsRegistered(npc))
            return prompt;
        string title = Plugin.GetPlayerRelationshipTitleStatement(npc);
        if (string.IsNullOrWhiteSpace(title)
            || Player.Instance == null)
        {
            return prompt;
        }

        string playerSection =
            "This is the character description of "
            + Player.Instance.playerName
            + ", the player's character:\n"
            + Player.Instance.characterDescription;
        int relationshipStart = prompt.IndexOf(
            playerSection, StringComparison.Ordinal);
        if (relationshipStart >= 0)
        {
            relationshipStart += playerSection.Length;
            string npcSection =
                "\n\nThis is the character description of "
                + npc.GetFinalName()
                + ":\n";
            int relationshipEnd = prompt.IndexOf(
                npcSection,
                relationshipStart,
                StringComparison.Ordinal);
            if (relationshipEnd >= relationshipStart)
            {
                if (prompt.IndexOf(title, relationshipStart, relationshipEnd - relationshipStart,
                        StringComparison.Ordinal) >= 0)
                    return prompt;
                prompt =
                    prompt.Substring(0, relationshipStart)
                    + "\n"
                    + title
                    + prompt.Substring(relationshipEnd);
            }
        }
        return prompt;
    }
}

[HarmonyPatch(typeof(Player), "Update")]
internal static class PlayerInputPatch
{
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void PollNpcEditorShortcut()
    {
        if (ReferenceEquals(Plugin.Instance, null))
        {
            return;
        }

        Plugin.Instance.RunManagedUpdate();
        if (Plugin.Instance.IsConfiguredTogglePressed())
            Plugin.Instance.ToggleEditor();
    }
}
