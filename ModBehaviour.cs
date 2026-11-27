using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using Duckov.Modding;
using HarmonyLib;
using ItemStatsSystem;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DashSwitchToKnife
{
    public class ModBehaviour : Duckov.Modding.ModBehaviour
    {
        private const string HarmonyId = "DashSwitchToKnife";
        private const int CurrentConfigVersion = 1;
        private const string DefaultWeaponToSwitch = "MeleeWeapon";

        [Serializable]
        private sealed class ModConfig
        {
            public int version = CurrentConfigVersion;
            public string weaponToSwitch = DefaultWeaponToSwitch;
            public bool disableMeleeAttack;
        }

        private enum State
        {
            Idle,
            RunWeapon,
            RestorePending,
            OriginalWeapon,
            Suppressed
        }

        private static readonly FieldInfo RawRunInputField =
            typeof(CharacterInputControl).GetField("runInput", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo RunInputBufferField =
            typeof(InputManager).GetField("runInputBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo CharacterRunInputField =
            typeof(CharacterMainControl).GetField("runInput", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly FieldInfo? HoldStadyField =
            AccessTools.Field(typeof(ItemAgentHolder), "holdStady");
        private static readonly FieldInfo? GunStateField =
            AccessTools.Field(typeof(ItemAgent_Gun), "gunState");
        private static readonly FieldInfo? GunStateTimerField =
            AccessTools.Field(typeof(ItemAgent_Gun), "stateTimer");

        private sealed class GunCooldownSnapshot
        {
            public Item item = null!;
            public float remainingTime;
            public float capturedAt;
        }

        internal static ModBehaviour? Instance { get; private set; }

        public bool modEnabled;
        public bool disableMeleeAttack;
        public string weaponToSwitch = DefaultWeaponToSwitch;

        private bool setupCompleted;
        private bool modSettingUiInitialized;
        private bool configCanBeSaved = true;

        private Harmony? harmony;
        private State state;
        private Item? originalItem;
        private Item? runItem;
        private GunCooldownSnapshot? gunCooldownSnapshot;
        private bool fireHeld;
        private bool aimHeld;
        private int combatReleaseFrame = -1;

        private bool CombatInputActive => fireHeld || aimHeld;

        public void Awake()
        {
            Instance = this;
            Debug.Log("# DashSwitchToKnife Loaded!");
            Debug.Log("# DashSwitchToKnife: Thanks to 极北之北 / Shaocq for the inspiration on improvement directions.");
        }

        public void OnEnable()
        {
            LoadConfig();
            ModManager.OnModActivated += OnModActivated;
            ModManager.OnModWillBeDeactivated += OnModWillBeDeactivated;
            if (setupCompleted)
                TryInitializeModSetting();
            modEnabled = true;
            InstallPatches();
            Debug.Log("# DashSwitchToKnife Enabled!");
        }

        public void OnDisable()
        {
            ModManager.OnModActivated -= OnModActivated;
            ModManager.OnModWillBeDeactivated -= OnModWillBeDeactivated;
            modSettingUiInitialized = false;
            SaveConfig();

            CharacterMainControl player = CharacterMainControl.Main;
            if (player != null && (state == State.RunWeapon || state == State.RestorePending) &&
                !TryRestoreOriginalWeapon(player))
            {
                Debug.LogWarning("[DashSwitchToKnife] Could not restore the original held item while disabling.");
            }

            ClearSession();
            modEnabled = false;
            disableMeleeAttack = false;
            harmony?.UnpatchAll(HarmonyId);
            harmony = null;
            Debug.Log("# DashSwitchToKnife Disabled!");
        }

        public void OnDestroy()
        {
            harmony?.UnpatchAll(HarmonyId);
            Instance = null;
            Debug.Log("# DashSwitchToKnife Unloaded!");
        }

        protected override void OnAfterSetup()
        {
            setupCompleted = true;
            TryInitializeModSetting();
        }

        private void OnModActivated(ModInfo activatedMod, Duckov.Modding.ModBehaviour behaviour)
        {
            if (setupCompleted && activatedMod.name == ModSettingAPI.MOD_NAME)
                TryInitializeModSetting();
        }

        private void OnModWillBeDeactivated(ModInfo deactivatedMod, Duckov.Modding.ModBehaviour behaviour)
        {
            if (deactivatedMod.name == ModSettingAPI.MOD_NAME)
                modSettingUiInitialized = false;
        }

        private void TryInitializeModSetting()
        {
            // ModSetting's API is not ready before this mod's OnAfterSetup callback.
            // If ModSetting loads later, OnModActivated will retry initialization.
            if (modSettingUiInitialized || !ModSettingAPI.Init(info))
                return;

            var weaponOptions = new List<string>
            {
                "主武器",
                "副武器",
                "近战武器"
            };
            var weaponValues = new List<string>
            {
                "PrimaryWeapon",
                "SecondaryWeapon",
                "MeleeWeapon"
            };
            int selectedWeaponIndex = weaponValues.IndexOf(weaponToSwitch);
            if (selectedWeaponIndex < 0)
                selectedWeaponIndex = weaponValues.IndexOf(DefaultWeaponToSwitch);

            ModSettingAPI.AddDropdownList(
                "weaponToSwitch",
                "奔跑时切换到的武器",
                weaponOptions,
                weaponOptions[selectedWeaponIndex],
                value =>
                {
                    int selectedIndex = weaponOptions.IndexOf(value);
                    if (selectedIndex >= 0)
                        OnWeaponToSwitchChanged(weaponValues[selectedIndex]);
                });

            ModSettingAPI.AddToggle(
                "disableMeleeAttack",
                "奔跑中禁用近战攻击",
                disableMeleeAttack,
                OnDisableMeleeAttackChanged);

            modSettingUiInitialized = true;
        }

        private void OnWeaponToSwitchChanged(string value)
        {
            if (!IsValidWeaponToSwitch(value))
                return;

            weaponToSwitch = value;
            SaveConfig();
        }

        private void OnDisableMeleeAttackChanged(bool value)
        {
            disableMeleeAttack = value;
            SaveConfig();
        }

        private static bool IsValidWeaponToSwitch(string value)
        {
            return value == "MeleeWeapon" || value == "PrimaryWeapon" || value == "SecondaryWeapon";
        }

        private static string GetConfigPath()
        {
            return Path.Combine(Application.dataPath, "Mods", "DashSwitchToKnife", "config.json");
        }

        private void LoadConfig()
        {
            configCanBeSaved = true;
            string configPath = GetConfigPath();

            if (!File.Exists(configPath))
            {
                weaponToSwitch = DefaultWeaponToSwitch;
                disableMeleeAttack = false;
                SaveConfig();
                return;
            }

            try
            {
                ModConfig config = JsonUtility.FromJson<ModConfig>(File.ReadAllText(configPath));
                if (config == null)
                    throw new InvalidDataException("The config file does not contain a valid JSON object.");

                if (config.version > CurrentConfigVersion)
                {
                    // Do not overwrite a config written by a newer mod version.
                    configCanBeSaved = false;
                    weaponToSwitch = DefaultWeaponToSwitch;
                    disableMeleeAttack = false;
                    Debug.LogWarning("[DashSwitchToKnife] Config version " + config.version +
                        " is newer than supported version " + CurrentConfigVersion + ". The file will not be overwritten.");
                    return;
                }

                // Version 0 (or a missing version field) is upgraded to the current schema.
                weaponToSwitch = IsValidWeaponToSwitch(config.weaponToSwitch)
                    ? config.weaponToSwitch
                    : DefaultWeaponToSwitch;
                disableMeleeAttack = config.disableMeleeAttack;

                if (config.version < CurrentConfigVersion)
                    Debug.Log("[DashSwitchToKnife] Migrating config to version " + CurrentConfigVersion + ".");

                SaveConfig();
            }
            catch (Exception ex)
            {
                weaponToSwitch = DefaultWeaponToSwitch;
                disableMeleeAttack = false;
                Debug.LogWarning("[DashSwitchToKnife] Failed to load config. Using defaults. " + ex.Message);
                SaveConfig();
            }
        }

        private void SaveConfig()
        {
            if (!configCanBeSaved)
                return;

            try
            {
                string configPath = GetConfigPath();
                string directory = Path.GetDirectoryName(configPath);
                if (string.IsNullOrEmpty(directory))
                    throw new IOException("Could not determine the config directory.");

                Directory.CreateDirectory(directory);
                var config = new ModConfig
                {
                    version = CurrentConfigVersion,
                    weaponToSwitch = weaponToSwitch,
                    disableMeleeAttack = disableMeleeAttack
                };
                File.WriteAllText(configPath, JsonUtility.ToJson(config, true));
            }
            catch (Exception ex)
            {
                Debug.LogError("[DashSwitchToKnife] Failed to save config: " + ex.Message);
            }
        }

        private void InstallPatches()
        {
            harmony?.UnpatchAll(HarmonyId);
            harmony = new Harmony(HarmonyId);

            harmony.Patch(
                AccessTools.Method(typeof(CharacterInputControl), nameof(CharacterInputControl.OnPlayerTriggerInputUsingMouseKeyboard)),
                prefix: new HarmonyMethod(AccessTools.Method(typeof(ModBehaviour), nameof(BeforeFireInput))));

            harmony.Patch(
                AccessTools.Method(typeof(CharacterInputControl), nameof(CharacterInputControl.OnPlayerAdsInput)),
                prefix: new HarmonyMethod(AccessTools.Method(typeof(ModBehaviour), nameof(BeforeAimInput))));

            harmony.Patch(
                AccessTools.Method(typeof(CharacterActionBase), nameof(CharacterActionBase.StopAction)),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(ModBehaviour), nameof(AfterActionStopped))));

            harmony.Patch(
                AccessTools.Method(typeof(CA_Attack), nameof(CA_Attack.IsReady)),
                prefix: new HarmonyMethod(AccessTools.Method(typeof(ModBehaviour), nameof(BeforeAttackIsReady))));
        }

        private static void BeforeFireInput(InputAction.CallbackContext context)
        {
            if (context.started || context.canceled)
                Instance?.OnCombatInput(isFire: true, pressed: context.started);
        }

        private static void BeforeAimInput(InputAction.CallbackContext context)
        {
            if (context.started || context.canceled)
                Instance?.OnCombatInput(isFire: false, pressed: context.started);
        }

        private static void AfterActionStopped(CharacterActionBase __instance, bool __result)
        {
            ModBehaviour? mod = Instance;
            if (!__result || mod == null || !mod.modEnabled || mod.state != State.RestorePending)
                return;

            CharacterMainControl player = CharacterMainControl.Main;
            if (player != null && __instance.characterController == player)
                mod.TryRestoreOriginalWeapon(player);
        }

        private static bool BeforeAttackIsReady(CA_Attack __instance, ref bool __result)
        {
            ModBehaviour? mod = Instance;
            if (mod == null || !mod.modEnabled || !mod.disableMeleeAttack || mod.originalItem == null ||
                (mod.state != State.RunWeapon && mod.state != State.RestorePending))
                return true;

            CharacterMainControl player = CharacterMainControl.Main;
            if (player == null || __instance.characterController != player || CurrentItem(player) != mod.runItem)
                return true;

            __result = false;
            return false;
        }

        private bool HasRunIntent(CharacterMainControl player)
        {
            CharacterInputControl input = CharacterInputControl.Instance;
            bool rawRunHeld = input != null && (bool)RawRunInputField.GetValue(input);
            bool toggleRunActive = input != null && input.inputManager != null &&
                InputManager.useRunInputBuffer && (bool)RunInputBufferField.GetValue(input.inputManager);
            bool characterRunInput = (bool)CharacterRunInputField.GetValue(player);
            return rawRunHeld || toggleRunActive || characterRunInput;
        }

        private bool IsRunActive(CharacterMainControl player)
        {
            return HasRunIntent(player) || player.Running;
        }

        private bool CombatInputReleasedThisFrame =>
            !CombatInputActive && Time.frameCount > combatReleaseFrame;

        private void OnCombatInput(bool isFire, bool pressed)
        {
            if (!modEnabled)
                return;

            if (isFire)
                fireHeld = pressed;
            else
                aimHeld = pressed;

            if (!pressed)
            {
                combatReleaseFrame = Time.frameCount;
                return;
            }

            CharacterMainControl player = CharacterMainControl.Main;
            if (player == null)
                return;

            if (state == State.Idle)
            {
                if (!IsRunActive(player))
                    return;

                originalItem = CurrentItem(player);
                state = State.OriginalWeapon;
            }
            else if (state == State.RunWeapon)
            {
                state = State.RestorePending;
            }

            if (state == State.RestorePending)
                TryRestoreOriginalWeapon(player);
        }

        public void Update()
        {
            if (!modEnabled)
                return;

            CharacterMainControl player = CharacterMainControl.Main;
            if (player == null)
            {
                ClearSession();
                return;
            }

            bool runActive = IsRunActive(player);

            switch (state)
            {
                case State.Idle:
                    UpdateIdle(player, runActive);
                    break;
                case State.RunWeapon:
                    UpdateRunWeapon(player, runActive);
                    break;
                case State.RestorePending:
                    TryRestoreOriginalWeapon(player);
                    break;
                case State.OriginalWeapon:
                    UpdateOriginalWeapon(player, runActive);
                    break;
                case State.Suppressed:
                    if (!runActive && CombatInputReleasedThisFrame && CanReleaseSession(player))
                        ClearSession();
                    break;
            }
        }

        private void UpdateIdle(CharacterMainControl player, bool runActive)
        {
            if (!runActive)
                return;

            if (CombatInputActive)
            {
                originalItem = CurrentItem(player);
                state = State.OriginalWeapon;
            }
            else if (player.Running)
            {
                originalItem = CurrentItem(player);
                state = State.OriginalWeapon;
                TryEquipRunWeapon(player);
            }
        }

        private void UpdateRunWeapon(CharacterMainControl player, bool runActive)
        {
            Item? currentItem = CurrentItem(player);

            if (!runActive || CombatInputActive || currentItem == null)
            {
                state = State.RestorePending;
                TryRestoreOriginalWeapon(player);
                return;
            }

            if (currentItem == originalItem)
            {
                // The held item changed outside our restore path. Respect that choice
                // instead of automatically switching back on the next frame.
                SuppressUntilRunEnds();
                return;
            }

            if (currentItem != runItem && !IsUsingItem(player))
                SuppressUntilRunEnds();
        }

        private void UpdateOriginalWeapon(CharacterMainControl player, bool runActive)
        {
            if (CurrentItem(player) != originalItem)
            {
                if (!IsUsingItem(player))
                    SuppressUntilRunEnds();
                return;
            }

            if (!CombatInputReleasedThisFrame)
                return;

            if (HasRunIntent(player) && player.Running)
            {
                TryEquipRunWeapon(player);
                return;
            }

            if (!runActive && CanReleaseSession(player))
                ClearSession();
        }

        private void TryEquipRunWeapon(CharacterMainControl player)
        {
            Item? target = player.GetSlot(weaponToSwitch.GetHashCode())?.Content;
            Item? currentItem = CurrentItem(player);

            if (target == null || target == currentItem)
            {
                state = State.Suppressed;
                return;
            }

            if (player.GetGun()?.IsReloading() == true)
                return;

            CaptureGunCooldown(player);
            if (!player.ChangeHoldItem(target))
            {
                gunCooldownSnapshot = null;
                return;
            }

            runItem = target;
            if (CurrentItem(player) == target)
            {
                state = State.RunWeapon;
                return;
            }

            // The holder may fail to create the new Agent even though ChangeHoldItem returns true.
            state = State.RestorePending;
            TryRestoreOriginalWeapon(player);
        }

        private bool TryRestoreOriginalWeapon(CharacterMainControl player)
        {
            if (runItem == null)
            {
                state = State.OriginalWeapon;
                return true;
            }

            Item? currentItem = CurrentItem(player);
            if (currentItem == originalItem)
            {
                runItem = null;
                state = State.OriginalWeapon;
                ActivateRestoredGunIfNeeded(player);
                return true;
            }

            if (currentItem != null && currentItem != runItem)
            {
                if (!IsUsingItem(player))
                    SuppressUntilRunEnds();
                return false;
            }

            if (!player.ChangeHoldItem(originalItem!))
                return false;

            currentItem = CurrentItem(player);
            if (currentItem != originalItem)
                return false;

            runItem = null;
            state = State.OriginalWeapon;
            ActivateRestoredGunIfNeeded(player);
            return true;
        }

        private void ActivateRestoredGunIfNeeded(CharacterMainControl player)
        {
            ItemAgent_Gun? gun = player.GetGun();
            if (gun == null)
                return;

            // The holder normally activates a new Agent after 0.15 seconds. We activate
            // immediately, so mark its stability phase complete first.
            if (HoldStadyField != null)
                HoldStadyField.SetValue(player.agentHolder, true);
            else
                Debug.LogWarning("[DashSwitchToKnife] ItemAgentHolder.holdStady was not found.");

            gun.gameObject.SetActive(true);
            RestoreGunCooldown(gun);

            if (!gun.gameObject.activeInHierarchy)
                Debug.LogWarning("[DashSwitchToKnife] Restored gun is activeSelf but not activeInHierarchy.");
        }

        private void CaptureGunCooldown(CharacterMainControl player)
        {
            gunCooldownSnapshot = null;

            ItemAgent_Gun? gun = player.GetGun();
            if (gun == null || GunStateField == null || GunStateTimerField == null)
                return;

            ItemSetting_Gun.TriggerModes triggerMode = gun.GunItemSetting.currentTriggerMode;
            if (triggerMode != ItemSetting_Gun.TriggerModes.semi &&
                triggerMode != ItemSetting_Gun.TriggerModes.bolt)
                return;

            float remainingTime;
            switch (gun.GunState)
            {
                case ItemAgent_Gun.GunStates.shootCooling:
                    remainingTime = Mathf.Max(0f, gun.burstCoolTime - gun.StateTimer);
                    break;
                case ItemAgent_Gun.GunStates.fire:
                    // UpdateStates transitions from fire to cooling on the next update.
                    remainingTime = gun.burstCoolTime;
                    break;
                default:
                    return;
            }

            if (remainingTime <= 0f)
                return;

            gunCooldownSnapshot = new GunCooldownSnapshot
            {
                item = gun.Item,
                remainingTime = remainingTime,
                capturedAt = Time.time
            };
        }

        private void RestoreGunCooldown(ItemAgent_Gun gun)
        {
            GunCooldownSnapshot? snapshot = gunCooldownSnapshot;
            gunCooldownSnapshot = null;

            if (snapshot == null || snapshot.item != gun.Item ||
                GunStateField == null || GunStateTimerField == null)
                return;

            float remainingTime = snapshot.remainingTime - (Time.time - snapshot.capturedAt);
            if (remainingTime <= 0f || gun.burstCoolTime <= 0f)
                return;

            // The cooldown may have elapsed while the run weapon was held.
            // Clamp to the current weapon interval in case its stats changed meanwhile.
            remainingTime = Mathf.Min(remainingTime, gun.burstCoolTime);
            GunStateField.SetValue(gun, ItemAgent_Gun.GunStates.shootCooling);
            GunStateTimerField.SetValue(gun, gun.burstCoolTime - remainingTime);
        }

        private static bool IsUsingItem(CharacterMainControl player)
        {
            return player.useItemAction != null && player.useItemAction.Running;
        }

        private static bool CanReleaseSession(CharacterMainControl player)
        {
            CharacterActionBase? action = player.CurrentAction;
            return action == null || !action.Running || action.CanUseHand();
        }

        private void SuppressUntilRunEnds()
        {
            state = State.Suppressed;
            originalItem = null;
            runItem = null;
            gunCooldownSnapshot = null;
        }

        private static Item? CurrentItem(CharacterMainControl player)
        {
            return player.CurrentHoldItemAgent != null ? player.CurrentHoldItemAgent.Item : null;
        }

        private void ClearSession()
        {
            state = State.Idle;
            originalItem = null;
            runItem = null;
            gunCooldownSnapshot = null;
            fireHeld = false;
            aimHeld = false;
            combatReleaseFrame = -1;
        }
    }
}
