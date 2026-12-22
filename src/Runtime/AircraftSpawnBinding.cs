using HarmonyLib;
using System.Collections;

namespace UnityExplorer.Runtime
{
    /// <summary>
    /// Carries the selected custom definition through the game's prefab-based spawn.
    /// The prefab itself is never modified.
    /// </summary>
    internal static class AircraftSpawnBinding
    {
        private sealed class SpawnContext
        {
            internal UnityEngine.Object Definition;
            internal UnityEngine.Object Prefab;
            internal bool Applied;
        }

        [ThreadStatic] private static SpawnContext current;
        private static Type aircraftComponentType;
        private static FieldInfo unitDefinitionField;
        private static FieldInfo unitPrefabField;
        private static FieldInfo savedUnitTypeField;
        private static FieldInfo previewAircraftListField;
        private static FieldInfo previewSelectionIndexField;
        private static bool hangarPatched;
        private static bool missionPatched;
        private static bool awakePatched;
        private static bool previewPatched;

        internal static void Initialize()
        {
            if (hangarPatched && missionPatched && awakePatched && previewPatched) return;

            Type hangar = FindType("Hangar");
            Type spawner = FindType("Spawner");
            Type unit = FindType("Unit");
            Type definition = FindType("UnitDefinition");
            Type aircraftDefinition = FindType("AircraftDefinition");
            Type savedAircraft = FindType("NuclearOption.SavedMission.SavedAircraft");
            Type savedUnit = FindType("NuclearOption.SavedMission.SavedUnit");
            Type selectionMenu = FindType("AircraftSelectionMenu");
            aircraftComponentType = FindType("Aircraft");
            if (hangar == null || spawner == null || unit == null || definition == null ||
                aircraftDefinition == null || savedAircraft == null || savedUnit == null || aircraftComponentType == null || selectionMenu == null)
                throw new InvalidOperationException("Nuclear Option aircraft spawn types are unavailable.");

            unitDefinitionField = unit.GetField("definition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            unitPrefabField = definition.GetField("unitPrefab", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            savedUnitTypeField = savedUnit.GetField("type", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            previewAircraftListField = selectionMenu.GetField("aircraftSelection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            previewSelectionIndexField = selectionMenu.GetField("selectionIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo awake = unit.GetMethod("Awake", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            MethodInfo hangarSpawn = hangar.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .SingleOrDefault(m => m.Name == "SpawnAircraft" && m.GetParameters().Length == 5 &&
                    m.GetParameters()[1].ParameterType == aircraftDefinition);
            MethodInfo missionSpawn = spawner.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .SingleOrDefault(m => m.Name == "TrySpawnAircraft" && m.GetParameters().Length == 3 &&
                    m.GetParameters()[0].ParameterType == savedAircraft);
            MethodInfo previewSpawn = selectionMenu.GetMethod("SpawnPreview", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (unitDefinitionField == null || unitPrefabField == null || savedUnitTypeField == null ||
                previewAircraftListField == null || previewSelectionIndexField == null ||
                awake == null || hangarSpawn == null || missionSpawn == null || previewSpawn == null)
                throw new MissingMemberException("Could not locate Nuclear Option's aircraft spawn methods or definition fields.");

            if (!awakePatched)
            {
                ExplorerCore.Harmony.Patch(awake, prefix: new HarmonyMethod(typeof(AircraftSpawnBinding), nameof(BeforeUnitAwake)));
                awakePatched = true;
            }
            if (!hangarPatched)
            {
                ExplorerCore.Harmony.Patch(hangarSpawn,
                    prefix: new HarmonyMethod(typeof(AircraftSpawnBinding), nameof(BeforeHangarSpawn)),
                    finalizer: new HarmonyMethod(typeof(AircraftSpawnBinding), nameof(AfterSpawn)));
                hangarPatched = true;
            }
            if (!missionPatched)
            {
                ExplorerCore.Harmony.Patch(missionSpawn,
                    prefix: new HarmonyMethod(typeof(AircraftSpawnBinding), nameof(BeforeMissionSpawn)),
                    finalizer: new HarmonyMethod(typeof(AircraftSpawnBinding), nameof(AfterSpawn)));
                missionPatched = true;
            }
            if (!previewPatched)
            {
                ExplorerCore.Harmony.Patch(previewSpawn,
                    prefix: new HarmonyMethod(typeof(AircraftSpawnBinding), nameof(BeforePreviewSpawn)),
                    finalizer: new HarmonyMethod(typeof(AircraftSpawnBinding), nameof(AfterSpawn)));
                previewPatched = true;
            }
        }

        private static void BeforeHangarSpawn(object __1, out SpawnContext __state)
        {
            __state = current;
            current = CreateContext(AircraftCatalog.FindByDefinition(__1));
        }

        private static void BeforeMissionSpawn(object __0, out SpawnContext __state)
        {
            __state = current;
            string key = __0 == null ? null : savedUnitTypeField.GetValue(__0) as string;
            current = CreateContext(AircraftCatalog.FindByKey(key));
        }

        private static void BeforePreviewSpawn(object __instance, out SpawnContext __state)
        {
            __state = current;
            IList aircraft = previewAircraftListField.GetValue(__instance) as IList;
            int index = (int)previewSelectionIndexField.GetValue(__instance);
            object selected = aircraft != null && index >= 0 && index < aircraft.Count ? aircraft[index] : null;
            current = CreateContext(AircraftCatalog.FindByDefinition(selected));
        }

        private static SpawnContext CreateContext(AircraftCatalog.Entry entry)
        {
            if (entry == null || !entry.Definition) return null;
            return new SpawnContext
            {
                Definition = entry.Definition,
                Prefab = unitPrefabField.GetValue(entry.Definition) as UnityEngine.Object
            };
        }

        private static void BeforeUnitAwake(object __instance)
        {
            SpawnContext context = current;
            if (context == null || context.Applied || !context.Definition || !context.Prefab ||
                __instance == null || !aircraftComponentType.IsInstanceOfType(__instance))
                return;

            try
            {
                object existingDefinition = unitDefinitionField.GetValue(__instance);
                UnityEngine.Object existingPrefab = existingDefinition == null
                    ? null : unitPrefabField.GetValue(existingDefinition) as UnityEngine.Object;
                if (!existingPrefab || existingPrefab != context.Prefab) return;

                // Unit.Awake and everything following it will see this definition and its parameters.
                unitDefinitionField.SetValue(__instance, context.Definition);
                context.Applied = true;
            }
            catch (Exception ex)
            {
                ExplorerCore.LogError("Could not bind the custom aircraft definition: " + ex);
            }
        }

        private static Exception AfterSpawn(Exception __exception, SpawnContext __state)
        {
            current = __state;
            return __exception;
        }

        private static Type FindType(string name)
            => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null);
    }
}
