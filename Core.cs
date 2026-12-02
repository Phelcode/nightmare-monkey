using MelonLoader;
using System;
using System.IO;

[assembly: MelonInfo(typeof(Narcopelago.Core), "Narcopelago", "1.6.0", "Papacestor, MacH8s, IViscosity", null)]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace Narcopelago
{
    public class Core : MelonMod
    {
        /// <summary>
        /// Path to the mod's data folder
        /// </summary>
        public static string DataPath { get; private set; }

        /// <summary>
        /// Indicates whether all data files were loaded successfully
        /// </summary>
        public static bool DataLoaded { get; private set; }

        /// <summary>
        /// The name of the main game scene (not menu)
        /// </summary>
        private const string GAME_SCENE_NAME = "Main";

        /// <summary>
        /// Tracks whether we are currently in a game scene.
        /// </summary>
        private static bool _inGameScene = false;

        public override void OnInitializeMelon()
        {
            LoggerInstance.Msg("Narcopelago v" + Info.Version + " loaded!");

            // Load JSON data files
            LoadDataFiles();

            // Subscribe to connect button - connection happens when user clicks Connect
            NarcopelagoUI.OnConnectClicked += ConnectionHandler.HandleConnect;
            NarcopelagoConfig.Initalize();
        }

        public override void OnUpdate()
        {
            // Process any queued customer unlocks on the main thread
            // This is necessary because Archipelago callbacks run on background threads,
            // but Unity/IL2CPP operations must run on the main thread
            NarcopelagoCustomers.ProcessMainThreadQueue();

            // Process any queued dealer recruitments on the main thread
            NarcopelagoDealers.ProcessMainThreadQueue();

            // Process any queued supplier unlocks on the main thread
            NarcopelagoSuppliers.ProcessMainThreadQueue();

            // Process any queued cartel influence changes on the main thread
            NarcopelagoCartelInfluence.ProcessMainThreadQueue();

            // Process any queued level up checks on the main thread
            NarcopelagoLevels.ProcessMainThreadQueue();

            // Process any queued DeathLink deaths on the main thread
            NarcopelagoDeathLink.ProcessMainThreadQueue();

            // Watchdog: re-activate player input if a hospital respawn left the player stuck
            NarcopelagoDeathLink.ProcessHospitalRespawnWatchdog();

            // Process goal checking on the main thread
            NarcopelagoGoal.ProcessMainThreadQueue();

            // Process any queued Archipelago phone messages on the main thread
            NarcopelagoAPContacts.ProcessMainThreadQueue();

            // Process the location-check arming countdown
            NarcopelagoLocations.ProcessMainThreadQueue();

            // Once connected and in a game scene, schedule check arming so the initial
            // SyncFromSession passes can seed local tracking from the server first.
            // This prevents save load / reconnect replay from sending checks as new.
            if (_inGameScene && NarcopelagoItems.IsInitialized &&
                !NarcopelagoLocations.ChecksArmed && !NarcopelagoLocations.ArmingScheduled)
            {
                NarcopelagoLocations.ScheduleArming();
            }

            // Process any queued cash-for-trash location checks on the main thread
            NarcopelagoCashForTrash.ProcessMainThreadQueue();

            // Process any queued recipe check locations on the main thread
            NarcopelagoRecipeChecks.ProcessMainThreadQueue();

            // Process any queued property/business unlocks on the main thread
            NarcopelagoRealtor.ProcessMainThreadQueue();

            // Process any queued filler item dead drops on the main thread
            NarcopelagoFillers.ProcessMainThreadQueue();

            // Process any queued trap effects on the main thread
            NarcopelagoTraps.ProcessMainThreadQueue();

            // Process sewer-related operations on the main thread
            NarcopelagoSewer.ProcessMainThreadQueue();

            // Process save system (delayed sync of claimable items)
            NarcopelagoSave.ProcessMainThreadQueue();

            // Watchdog for quests the game left in an unprogressable state
            NarcopelagoQuestRepair.ProcessMainThreadQueue();

            // Check for Archipelago disconnection and handle save + exit
            NarcopelagoDisconnect.ProcessMainThreadQueue();

            // Update networth display UI
            NarcopelagoNetworthDisplay.ProcessMainThreadQueue();

            // Process in-game Archipelago chat window input and messages
            NarcopelagoChat.ProcessMainThreadQueue();

            // Debug: message stress test keybind ('-' to toggle)
            // NarcopelagoMessageStressTest.Update();

            // Handle Tab key navigation for main menu input fields
            NarcopelagoUI.HandleTabNavigation();
        }

        public override void OnGUI()
        {
            // Draw the networth display using Unity's immediate mode GUI
            NarcopelagoNetworthDisplay.OnGUI();
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            LoggerInstance.Msg($"Scene loaded: {sceneName} (index: {buildIndex})");

            // Track if we're in a game scene
            bool isGameScene = sceneName != "Menu" && sceneName != "Bootstrap" && sceneName != "Loading";
            _inGameScene = isGameScene;
            NarcopelagoCustomers.SetInGameScene(isGameScene);
            NarcopelagoDealers.SetInGameScene(isGameScene);
            NarcopelagoSuppliers.SetInGameScene(isGameScene);
            NarcopelagoCartelInfluence.SetInGameScene(isGameScene);
            NarcopelagoLevels.SetInGameScene(isGameScene);
            NarcopelagoGoal.SetInGameScene(isGameScene);
            NarcopelagoAPContacts.SetInGameScene(isGameScene);
            NarcopelagoCashForTrash.SetInGameScene(isGameScene);
            NarcopelagoRecipeChecks.SetInGameScene(isGameScene);
            NarcopelagoRealtor.SetInGameScene(isGameScene);
            NarcopelagoFillers.SetInGameScene(isGameScene);
            NarcopelagoTraps.SetInGameScene(isGameScene);
            NarcopelagoSewer.SetInGameScene(isGameScene);
            NarcopelagoDisconnect.SetInGameScene(isGameScene);
            NarcopelagoSave.SetInGameScene(isGameScene);
            NarcopelagoQuestRepair.SetInGameScene(isGameScene);
            NarcopelagoNetworthDisplay.SetInGameScene(isGameScene);
            NarcopelagoChat.SetInGameScene(isGameScene);

            // When entering a game scene, sync customer/dealer/supplier unlocks from Archipelago
            if (isGameScene && NarcopelagoItems.IsInitialized)
            {
                LoggerInstance.Msg("Game scene detected - syncing customer/dealer/supplier/cartel/levels from Archipelago");
                NarcopelagoCustomers.SyncFromSession();
                NarcopelagoDealers.SyncFromSession();
                NarcopelagoSuppliers.SyncFromSession();
                NarcopelagoCartelInfluence.SyncFromSession();
                NarcopelagoLevels.SyncFromSession();
                NarcopelagoGoal.SyncFromSession();
                NarcopelagoCashForTrash.SyncFromSession();
                NarcopelagoRecipeChecks.SyncFromSession();
                NarcopelagoRealtor.SyncFromSession();
                NarcopelagoSewer.SyncFromSession();
            }
        }

        private void LoadDataFiles()
        {
            try
            {
                // Get the path to the mod's Data folder (next to the DLL)
                string modDirectory = Path.GetDirectoryName(typeof(Core).Assembly.Location);
                DataPath = Path.Combine(modDirectory, "Data");

                // If Data folder doesn't exist next to DLL, try the Mods folder
                if (!Directory.Exists(DataPath))
                {
                    DataPath = Path.Combine(MelonLoader.Utils.MelonEnvironment.ModsDirectory, "Narcopelago", "Data");
                }

                // If still not found, try directly in Mods folder
                if (!Directory.Exists(DataPath))
                {
                    DataPath = Path.Combine(MelonLoader.Utils.MelonEnvironment.ModsDirectory, "Data");
                }

                LoggerInstance.Msg($"Loading data from: {DataPath}");

                // Load locations.json
                string locationsPath = Path.Combine(DataPath, "locations.json");
                if (File.Exists(locationsPath))
                {
                    string locationsJson = File.ReadAllText(locationsPath);
                    Data_Locations.LoadFromJson(locationsJson);
                    LoggerInstance.Msg($"Loaded {Data_Locations.Locations?.Count ?? 0} locations");
                }
                else
                {
                    LoggerInstance.Warning($"locations.json not found at: {locationsPath}");
                }

                // Load items.json
                string itemsPath = Path.Combine(DataPath, "items.json");
                if (File.Exists(itemsPath))
                {
                    string itemsJson = File.ReadAllText(itemsPath);
                    Data_Items.LoadFromJson(itemsJson);
                    LoggerInstance.Msg($"Loaded {Data_Items.Items?.Count ?? 0} items");
                }
                else
                {
                    LoggerInstance.Warning($"items.json not found at: {itemsPath}");
                }

                // Load regions.json
                string regionsPath = Path.Combine(DataPath, "regions.json");
                if (File.Exists(regionsPath))
                {
                    string regionsJson = File.ReadAllText(regionsPath);
                    Data_Regions.LoadFromJson(regionsJson);
                    LoggerInstance.Msg($"Loaded {Data_Regions.Regions?.Count ?? 0} regions");
                }
                else
                {
                    LoggerInstance.Warning($"regions.json not found at: {regionsPath}");
                }

                DataLoaded = Data_Locations.Locations != null &&
                             Data_Items.Items != null &&
                             Data_Regions.Regions != null;

                if (DataLoaded)
                {
                    LoggerInstance.Msg("All data files loaded successfully!");
                }
                else
                {
                    LoggerInstance.Warning("Some data files failed to load");
                }
            }
            catch (Exception ex)
            {
                LoggerInstance.Error($"Failed to load data files: {ex.Message}");
                DataLoaded = false;
            }
        }
    }
}