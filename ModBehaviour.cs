using System.Reflection;
using UnityEngine;
using ItemStatsSystem;
using System;
using UnityEngine.InputSystem;
using System.IO;

namespace DashSwitchToKnife
{

    public enum RunningState
    {
        NOT_RUNNING,
        BEGINNING,
        RUNNING,
        ENDING
    }

    public class ModBehaviour : Duckov.Modding.ModBehaviour
    {
        public bool modEnabled = false;
        public bool disableAttack = false;
        public RunningState state = RunningState.NOT_RUNNING;
        public string weaponToSwitch = "MeleeWeapon";
        public Item? savedItem;
        public float cd;

        public void Awake()
        {
            Debug.Log("# DashSwitchToKnife Loaded!");
        }
        public void OnDestroy()
        {
            Debug.Log("# DashSwitchToKnife Unloaded!");
        }
        public void OnEnable()
        {
            Debug.Log("# DashSwitchToKnife Enabled!");

            string customSlotConfigPath = Path.Combine(Application.streamingAssetsPath,
                "DashSwitchToKnife_SwitchConfig.txt");
            if (File.Exists(customSlotConfigPath))
            {
                try
                {
                    string content = File.ReadAllText(customSlotConfigPath);
                    if (content != "PrimaryWeapon" && content != "SecondaryWeapon")
                        weaponToSwitch = "MeleeWeapon";
                    else
                        weaponToSwitch = content;
                }
                catch (Exception)
                {
                    Debug.Log("# DashSwitchToKnife Error when loading CustomSlotConfig");
                }
            }

            string disableAttackConfigPath = Path.Combine(Application.streamingAssetsPath,
                "DashSwitchToKnife_DisableAttack.txt");
            if (File.Exists(disableAttackConfigPath))
                disableAttack = true;

            modEnabled = true;
        }
        public void OnDisable()
        {
            Debug.Log("# DashSwitchToKnife Disabled!");
            disableAttack = false;
            modEnabled = false;
        }
        public void Update()
        {
            if (!modEnabled)
                return;

            CharacterMainControl player = CharacterMainControl.Main;
            if (!player)
            {
                state = RunningState.NOT_RUNNING;
                savedItem = null;
                return;
            }

            if (!player.Running)
            {
                if (state == RunningState.RUNNING)
                {
                    // During Actions, ignored
                    if (!player.CanUseHand())
                        return;
                    
                    state = RunningState.ENDING;
                    Debug.Log("# DashSwitchToKnife Stop Running");

                    if (disableAttack)
                    {
                        CA_Attack action = player.attackAction;
                        FieldInfo field = typeof(CA_Attack).GetField("cd",
                            BindingFlags.NonPublic | BindingFlags.Instance);
                        field.SetValue(action, cd);
                        Debug.Log($"# DashSwitchToKnife attackAction:{action.GetHashCode()} set:{cd}");
                    }

                    Debug.Log(savedItem);
                    if (savedItem != null)
                    {
                        player.ChangeHoldItem(savedItem);
                    }
                }
                else if (state == RunningState.ENDING)
                {
                    state = RunningState.NOT_RUNNING;
                }
            }
            if (player.Running)
            {
                Item weapon = player.GetSlot(weaponToSwitch.GetHashCode()).Content;

                if (state == RunningState.NOT_RUNNING)
                {
                    state = RunningState.BEGINNING;
                    Debug.Log("# DashSwitchToKnife Running");

                    if (weapon != null && !(player.GetGun()?.IsReloading() == true))
                    {
                        savedItem = player.CurrentHoldItemAgent.Item;
                        player.ChangeHoldItem(weapon);
                    }

                    if (disableAttack && savedItem != null && weapon != savedItem &&
                        weapon == player.CurrentHoldItemAgent.Item)
                    {
                        CA_Attack action = player.attackAction;
                        FieldInfo field = typeof(CA_Attack).GetField("cd",
                            BindingFlags.NonPublic | BindingFlags.Instance);
                        cd = (float)field.GetValue(action);
                        Debug.Log($"# DashSwitchToKnife attackAction:{action.GetHashCode()} get:{cd}");
                        field.SetValue(action, 10000000f);
                        Debug.Log($"# DashSwitchToKnife attackAction:{action.GetHashCode()} set:inf");
                    }
                }
                else if (state == RunningState.RUNNING || state == RunningState.BEGINNING)
                {
                    if (state == RunningState.BEGINNING)
                        state = RunningState.RUNNING;
                    if (savedItem != null && player.CurrentHoldItemAgent.Item != weapon)
                    {

                        CA_UseItem action = player.useItemAction;
                        if (action == null || !action.Running)
                        {
                            Debug.Log("# DashSwitchToKnife Item changed");
                            savedItem = null;
                        }
                    }

                }
            }
        }
    }
}