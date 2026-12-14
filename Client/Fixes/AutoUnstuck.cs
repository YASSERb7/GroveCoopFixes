using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using Fika.Core.Main.ClientClasses;
using Fika.Core.Main.GameMode;
using Fika.Core.Main.Players;
using Fika.Core.Main.Utils;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Fix: stuck hands / pickup freeze after rejected equip or Aiming-animation NRE (R-0653 part 2).
    // Maximum safety barriers:
    //  1. Prevents Player.FirearmController.ResetAimingAnimationsFlags NRE when FirearmsAnimator is null (0 s).
    //  2. Catches NRE in FirearmController.StateChangedHandler so movement state transitions (Pickup) never abort mid-way.
    //  3. Clears rejected operation locks on Failed server status at 0 s (including rejected Load/UnloadMagazine) without touching unrelated long actions.
    //  4. Instant Proceed-refusal cleanup + Backup Weapon Fallback (2nd primary -> pistol -> knife -> EmptyHands) skipping refused weapons.
    //  5. Clean broken-hands + jammed ProcessStatus rescue (max 3 auto tries per stuck streak, then FORCE REJOIN hint; no simulate-discard).
    //  6. Repeated Host refusals surface a rate-limited DesyncHint warning (Escape -> FORCE REJOIN).
    internal static class AutoUnstuck
    {
        private const float PickupStuckSeconds = 4f;
        private const float BrokenHandsSeconds = 8f;
        private const float AutoCooldownSeconds = 10f;
        private const float ManualCooldownSeconds = 2f;
        private const float ManualReloadProtectSeconds = 6f;
        private const float HealthyResetSeconds = 2f;
        private const float FallbackDelaySeconds = 0.60f;
        private const float FallbackProcessWaitSeconds = 2.5f;
        private const float TransientRefusalSeconds = 5f;
        private const float PermanentRefusalSeconds = 1800f;
        private const float DesyncWindowSeconds = 60f;
        private const float DesyncHintCooldownSeconds = 120f;
        private const int MaxAutoAttempts = 3;
        private const int DesyncMinRefusals = 2;

        private static readonly EquipmentSlot[] BackupSlotOrder =
        {
            EquipmentSlot.FirstPrimaryWeapon,
            EquipmentSlot.SecondPrimaryWeapon,
            EquipmentSlot.Holster,
            EquipmentSlot.Scabbard
        };

        internal static bool Enabled;

        private static bool _raidStarted;
        private static float _pickupSince = -1f;
        private static float _brokenHandsSince = -1f;
        private static float _healthySince = -1f;
        private static float _lastAutoAt = -999f;
        private static float _lastManualAt = -999f;
        private static float _lastLogAt = -999f;
        private static float _nextDesyncHintAt = -999f;
        private static int _autoAttempts;
        private static bool _capWarned;
        private static int _nrePrevented;
        private static int _rejectedCleaned;
        private static int _unstuckCount;

        private static string _lastTryProceedItemId;
        private static float _lastTryProceedAt = -999f;
        private static float _pendingFallbackAt = -1f;
        private static float _pendingFallbackCreatedAt = -1f;
        private static string _pendingFallbackSkipId;

        private static readonly Dictionary<string, float> RefusedUntil = new Dictionary<string, float>();
        private static readonly Queue<float> RecentRefusals = new Queue<float>();

        private sealed class RejectedOpState
        {
            public ClientInventoryController Controller;
            public EFT.InventoryLogic.Operations.AbstractOperation Operation;
            public HashSet<Item> Items;
        }

        public static bool Apply(Harmony harmony)
        {
            var resetAim = AccessTools.Method(typeof(Player.FirearmController), nameof(Player.FirearmController.ResetAimingAnimationsFlags));
            var stateHandler = AccessTools.Method(typeof(Player.FirearmController), nameof(Player.FirearmController.StateChangedHandler));
            var recvStatus = AccessTools.Method(typeof(ClientInventoryOperationHandler), nameof(ClientInventoryOperationHandler.ReceiveStatusFromServer));
            var proceedResp = AccessTools.Method(typeof(FikaPlayer), "HandleCallbackResponse", new[] { typeof(uint), typeof(string) });
            var tryProceed = AccessTools.Method(typeof(Player), nameof(Player.TryProceed), new[] { typeof(Item), typeof(Callback<IHandsController>), typeof(bool) });
            var started = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));

            if (resetAim == null || stateHandler == null)
            {
                Plugin.Log.LogWarning("Auto Unstuck: FirearmController aiming methods not found (game changed) - fix off.");
                return false;
            }

            harmony.Patch(resetAim, prefix: new HarmonyMethod(typeof(AutoUnstuck), nameof(ResetAimPrefix)));
            harmony.Patch(stateHandler, finalizer: new HarmonyMethod(typeof(AutoUnstuck), nameof(StateChangedFinalizer)));
            if (recvStatus != null)
            {
                harmony.Patch(recvStatus,
                    prefix: new HarmonyMethod(typeof(AutoUnstuck), nameof(ReceiveStatusPrefix)),
                    postfix: new HarmonyMethod(typeof(AutoUnstuck), nameof(ReceiveStatusPostfix)));
            }
            if (proceedResp != null)
            {
                harmony.Patch(proceedResp, postfix: new HarmonyMethod(typeof(AutoUnstuck), nameof(ProceedResponsePostfix)));
            }
            if (tryProceed != null)
            {
                harmony.Patch(tryProceed, prefix: new HarmonyMethod(typeof(AutoUnstuck), nameof(TryProceedPrefix)));
            }
            if (started != null)
            {
                harmony.Patch(started, postfix: new HarmonyMethod(typeof(AutoUnstuck), nameof(OnGameStartedPostfix)));
            }
            else
            {
                _raidStarted = true; // fallback if OnGameStarted isn't found
            }

            Enabled = true;
            return true;
        }

        private static void OnGameStartedPostfix()
        {
            ResetRaidState();
            _raidStarted = true;
        }

        private static void ResetRaidState()
        {
            _pickupSince = -1f;
            _brokenHandsSince = -1f;
            _healthySince = -1f;
            _autoAttempts = 0;
            _capWarned = false;
            _lastTryProceedItemId = null;
            _lastTryProceedAt = -999f;
            _pendingFallbackAt = -1f;
            _pendingFallbackCreatedAt = -1f;
            _pendingFallbackSkipId = null;
            _nextDesyncHintAt = -999f;
            RefusedUntil.Clear();
            RecentRefusals.Clear();
        }

        private static void TryProceedPrefix(Player __instance, Item item)
        {
            if (__instance == null || !__instance.IsYourPlayer || __instance.IsAI || item == null) return;
            _lastTryProceedItemId = item.Id;
            _lastTryProceedAt = Time.realtimeSinceStartup;
        }

        // Barrier 1: skip ResetAimingAnimationsFlags when FirearmsAnimator is null (destroyed/rejected weapon controller).
        private static bool ResetAimPrefix(Player.FirearmController __instance)
        {
            if (__instance != null && __instance.FirearmsAnimator != null) return true;
            if (++_nrePrevented <= 5 || Time.realtimeSinceStartup - _lastLogAt >= 15f)
            {
                _lastLogAt = Time.realtimeSinceStartup;
                Plugin.Log.LogWarning($"Auto Unstuck: prevented aiming animation crash on unready weapon controller ({_nrePrevented}x).");
            }
            return false;
        }

        // Barrier 2: swallow NullReferenceException inside FirearmController.StateChangedHandler so PickUpState can exit cleanly.
        private static Exception StateChangedFinalizer(Player.FirearmController __instance, Exception __exception)
        {
            if (!(__exception is NullReferenceException)) return __exception;
            if (++_nrePrevented <= 5 || Time.realtimeSinceStartup - _lastLogAt >= 15f)
            {
                _lastLogAt = Time.realtimeSinceStartup;
                Plugin.Log.LogWarning($"Auto Unstuck: caught FirearmController state-change crash ({__exception.Message}).");
            }
            return null;
        }

        // Barrier 3: capture controller + operation + items before HandleResult disposes them on server rejection.
        private static void ReceiveStatusPrefix(ClientInventoryOperationHandler __instance, ClientInventoryController.ServerOperationStatus __0, out RejectedOpState __state)
        {
            if (__instance == null || __0.Status != EOperationStatus.Failed)
            {
                __state = null;
                return;
            }
            __state = new RejectedOpState
            {
                Controller = __instance.InventoryController,
                Operation = __instance.Operation,
                Items = BusyActions.SnapshotItems(__instance.Operation)
            };
        }

        private static void ReceiveStatusPostfix(ClientInventoryController.ServerOperationStatus serverStatus, RejectedOpState __state)
        {
            if (!Enabled || __state?.Controller == null || __state.Operation == null) return;
            if (serverStatus.Status != EOperationStatus.Failed) return;

            try
            {
                var player = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance?.MainPlayer : null;
                if (player == null || player.IsAI || !player.IsYourPlayer) return;
                if (!ReferenceEquals(player.InventoryController, __state.Controller)) return;
                if (!IsAliveAndNotDowned(player)) return;

                var cleared = BusyActions.ClearForRejected(__state.Controller, __state.Operation, __state.Items);
                if (cleared > 0)
                {
                    _rejectedCleaned += cleared;
                    Plugin.Log.LogWarning($"Auto Unstuck: cleared {cleared} busy lock(s) immediately after host rejected {__state.Operation.GetType().Name}.");
                    Notify($"Grove Coop Fixes: cleared stuck lock after rejected action ({__state.Operation.GetType().Name}).", false);
                }

                RecordHostRefusal(1, "inventory rejection");

                // If host rejection left broken firearm animator or stuck pickup state, heal at once.
                if (HasBrokenHands(player) || IsInPickupState(player))
                {
                    TryRecover(player, "rejected action left broken hands", manual: false);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Auto Unstuck rejection cleanup skipped: " + ex.Message);
            }
        }

        // Barrier 4: instant cleanup + backup weapon fallback when host refuses a hand/weapon Proceed request.
        private static void ProceedResponsePostfix(FikaPlayer __instance, string __1)
        {
            var error = __1;
            if (!Enabled || string.IsNullOrWhiteSpace(error) || __instance == null) return;
            try
            {
                var player = __instance as Player;
                if (player == null || player.IsAI || !player.IsYourPlayer || !IsAliveAndNotDowned(player)) return;
                if (BusyActions.HasLongOrCombatAction(player.InventoryController)) return;

                var cleared = BusyActions.ClearDanglingHands(player.InventoryController);
                if (cleared > 0)
                {
                    _rejectedCleaned += cleared;
                    Plugin.Log.LogWarning($"Auto Unstuck: cleared {cleared} dangling hands lock(s) immediately after host refused equip ({error}).");
                    Notify("Grove Coop Fixes: cleared stuck hands lock after host refused equip.", false);
                }

                var now = Time.realtimeSinceStartup;
                var isMissing = error.IndexOf("Could not find item", StringComparison.OrdinalIgnoreCase) >= 0;
                var refusedId = ExtractMongoId(error);
                if (string.IsNullOrEmpty(refusedId) && now - _lastTryProceedAt <= 5f)
                {
                    refusedId = _lastTryProceedItemId;
                }
                if (string.IsNullOrEmpty(refusedId))
                {
                    refusedId = player.HandsController?.Item?.Id ?? player.LastEquippedWeaponOrKnifeItem?.Id;
                }
                if (!string.IsNullOrEmpty(refusedId))
                {
                    RefusedUntil[refusedId] = now + (isMissing ? PermanentRefusalSeconds : TransientRefusalSeconds);
                    Plugin.Log.LogWarning($"Auto Unstuck: marked item {refusedId} as host-refused ({(isMissing ? "missing on host" : "busy/blocked")}).");
                }

                RecordHostRefusal(isMissing ? 2 : 1, "refused equip");

                if (HasBrokenHands(player) || IsInPickupState(player))
                {
                    TryRecover(player, "refused equip left broken hands", manual: false);
                    return;
                }

                // Defer backup equip until Abort()->SetEmptyHands finishes; do NOT call IsItemCanBeEquipped here
                // because Default Inventory is still locked inside Abort() on this frame.
                if (HasAnyCandidateWeapon(player, refusedId, now))
                {
                    _pendingFallbackSkipId = refusedId;
                    _pendingFallbackCreatedAt = now;
                    _pendingFallbackAt = now + FallbackDelaySeconds;
                }
                else
                {
                    ShowDesyncHint(force: true, reason: "no usable backup weapon after host refusal");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Auto Unstuck equip refusal cleanup skipped: " + ex.Message);
            }
        }

        public static void Tick()
        {
            if (!Enabled || Plugin.IsHeadless || !Singleton<GameWorld>.Instantiated) return;
            var world = Singleton<GameWorld>.Instance;
            if (world == null || world is HideoutGameWorld)
            {
                _raidStarted = false;
                ResetRaidState();
                return;
            }

            var player = world.MainPlayer;
            if (!CanAttemptOnPlayer(player))
            {
                _pickupSince = -1f;
                _brokenHandsSince = -1f;
                _healthySince = -1f;
                return;
            }

            var now = Time.realtimeSinceStartup;

            // Optional manual backup shortcut (never disables automatic checks)
            var shortcut = Settings.UnstuckKey?.Value;
            if (shortcut.HasValue && shortcut.Value.MainKey != KeyCode.None && shortcut.Value.IsDown() && CanTriggerManualKey(now))
            {
                TryRecover(player, "manual shortcut", manual: true);
                return;
            }

            // Never run automatic unstuck while a genuine long action (reload/unload/examine/med/surgery) or fire/repair is active.
            if (BusyActions.HasLongOrCombatAction(player.InventoryController))
            {
                _pickupSince = -1f;
                _brokenHandsSince = -1f;
                return;
            }

            // Pending backup weapon fallback after Host refused a weapon Proceed packet
            if (_pendingFallbackAt > 0f && now >= _pendingFallbackAt)
            {
                if (player.ProcessStatus == Player.EProcessStatus.None || now - _pendingFallbackCreatedAt >= FallbackProcessWaitSeconds)
                {
                    var skipId = _pendingFallbackSkipId;
                    _pendingFallbackAt = -1f;
                    _pendingFallbackCreatedAt = -1f;
                    _pendingFallbackSkipId = null;

                    if (player.ProcessStatus != Player.EProcessStatus.None || player.ScheduledProcess != null)
                    {
                        TryRecover(player, "jammed process after refused equip", manual: false);
                        return;
                    }

                    // Only equip backup if player currently has empty/broken hands or is still holding the refused weapon
                    var currentId = player.HandsController?.Item?.Id;
                    if (HasBrokenHands(player) || player.HandsController is Player.EmptyHandsController || (!string.IsNullOrEmpty(skipId) && currentId == skipId))
                    {
                        EquipBackupOrEmpty(player, skipId, preferLastIfSafe: false);
                    }
                    return;
                }
            }

            if (IsInPickupState(player))
            {
                _healthySince = -1f;
                if (_pickupSince < 0f) _pickupSince = now;
                else if (now - _pickupSince >= PickupStuckSeconds && now - _lastAutoAt >= AutoCooldownSeconds)
                {
                    TryRecover(player, $"stuck in Pickup state for {now - _pickupSince:0.0} s", manual: false);
                    _pickupSince = -1f;
                    return;
                }
            }
            else
            {
                _pickupSince = -1f;
            }

            // Treat hands as deadlocked when broken/animatorless or jammed ProcessStatus exists with no active inventory events.
            var hasAnyEvents = player.InventoryController?.HasActiveEvents ?? false;
            var jammed = HasBrokenHands(player) || IsProcessJammed(player);
            if (!hasAnyEvents && jammed)
            {
                _healthySince = -1f;
                if (_brokenHandsSince < 0f) _brokenHandsSince = now;
                else if (now - _brokenHandsSince >= BrokenHandsSeconds && now - _lastAutoAt >= AutoCooldownSeconds)
                {
                    TryRecover(player, $"hands/process stuck for {now - _brokenHandsSince:0.0} s", manual: false);
                    _brokenHandsSince = -1f;
                }
                return;
            }
            else
            {
                _brokenHandsSince = -1f;
            }

            // Reset auto-retry streak once hands remain cleanly healthy for 2 s
            if (!jammed && !IsInPickupState(player) && _pendingFallbackAt < 0f)
            {
                if (_healthySince < 0f) _healthySince = now;
                else if (_autoAttempts > 0 && now - _healthySince >= HealthyResetSeconds)
                {
                    _autoAttempts = 0;
                    _capWarned = false;
                }
            }
            else
            {
                _healthySince = -1f;
            }
        }

        private static bool CanAttemptOnPlayer(Player player)
        {
            if (!_raidStarted || player == null || player.IsAI || !player.IsYourPlayer) return false;
            if (player.MovementContext != null && player.MovementContext.IsStationaryWeaponInHands && !IsInPickupState(player)) return false;
            return IsAliveAndNotDowned(player);
        }

        private static bool IsAliveAndNotDowned(Player player)
        {
            if (player.HealthController == null || !player.HealthController.IsAlive) return false;
            if (player is FikaPlayer fp && fp.Downed) return false;
            if (player.HealthController is ClientHealthController chc && chc.Downed) return false;
            return true;
        }

        private static bool CanTriggerManualKey(float now)
        {
            if (now - _lastManualAt < ManualCooldownSeconds) return false;
            if (Cursor.visible || GUIUtility.keyboardControl != 0) return false;
            return true;
        }

        private static bool IsInPickupState(Player player) =>
            player.CurrentManagedState is PickUpState || player.MovementContext?.CurrentState is PickUpState;

        private static bool HasBrokenHands(Player player)
        {
            var hc = player.HandsController;
            if (hc == null || hc.Destroyed) return true;
            if (hc is Player.FirearmController fc && fc.FirearmsAnimator == null) return true;
            return false;
        }

        private static bool IsProcessJammed(Player player) =>
            player.ProcessStatus != Player.EProcessStatus.None || player.ScheduledProcess != null;

        private static void TryRecover(Player player, string reason, bool manual)
        {
            var now = Time.realtimeSinceStartup;
            if (manual) _lastManualAt = now;
            else _lastAutoAt = now;

            var broken = HasBrokenHands(player);
            var processJammed = IsProcessJammed(player);
            var inPickup = IsInPickupState(player);

            // Protect active reloads/mag-swaps/ammo moves (< 6 s) on manual shortcut so client/host never desync mid-reload.
            if (manual && !broken && !inPickup && BusyActions.HasFreshOrLongAction(player.InventoryController, ManualReloadProtectSeconds))
            {
                Plugin.Log.LogInfo("Auto Unstuck (manual shortcut): reload or active action in progress (< 6 s) - protected, skipped.");
                Notify("Grove Coop Fixes: reload/action in progress (protected).", false);
                return;
            }

            if (!manual)
            {
                if (_autoAttempts >= MaxAutoAttempts)
                {
                    if (!_capWarned)
                    {
                        _capWarned = true;
                        Plugin.Log.LogWarning($"Auto Unstuck stopped after {MaxAutoAttempts} tries ({reason}). Waiting for manual key or FORCE REJOIN.");
                        Notify("Grove Coop Fixes: Auto Unstuck could not fix hands after 3 tries. Open Escape -> FORCE REJOIN.", true);
                    }
                    return;
                }
                _autoAttempts++;
            }
            else
            {
                _autoAttempts = 0;
                _capWarned = false;
            }

            var actions = new List<string>();
            try
            {
                if (inPickup)
                {
                    player.MovementContext?.ExitOverridenState();
                    player.MovementContext?.SetPickupInHands(false);
                    actions.Add("exited pickup state");
                }

                // Clear stale non-long events only (never abort active reload/unload/examine/meds/surgery).
                var cleared = BusyActions.ClearStuckNonLong(player.InventoryController, minAgeSeconds: manual ? ManualReloadProtectSeconds : 4f);
                if (cleared > 0) actions.Add($"cleared {cleared} lock(s)");

                if (broken || processJammed)
                {
                    SafeDestroyController(player);
                    if (player.ScheduledProcess != null) player.ScheduledProcess = null;
                    if (player.ProcessStatus != Player.EProcessStatus.None)
                    {
                        player.ProcessStatus = Player.EProcessStatus.None;
                        actions.Add("cleared stuck process");
                    }

                    var empty = Player.EmptyHandsController.CreateController<Player.EmptyHandsController>(player);
                    player.SpawnController(empty, () =>
                    {
                        try
                        {
                            if (!IsAliveAndNotDowned(player)) return;
                            // Sync EmptyHands with Host first, then delay slightly so Host clears Default Inventory before weapon equip.
                            player.SetEmptyHands(_ =>
                            {
                                var tNow = Time.realtimeSinceStartup;
                                _pendingFallbackSkipId = null;
                                _pendingFallbackCreatedAt = tNow;
                                _pendingFallbackAt = tNow + FallbackDelaySeconds;
                            });
                        }
                        catch (Exception cbEx)
                        {
                            Plugin.Log.LogWarning("Auto Unstuck post-spawn empty hands sync failed: " + cbEx.Message);
                        }
                    });
                    actions.Add("rebuilt empty hands");
                }
                else if (manual)
                {
                    var equipped = EquipBackupOrEmpty(player, _pendingFallbackSkipId, preferLastIfSafe: true);
                    actions.Add(string.IsNullOrEmpty(equipped) ? "set empty hands" : $"equipped {equipped}");
                }

                _unstuckCount++;
                var summary = actions.Count > 0 ? string.Join(", ", actions) : "checked state";
                Plugin.Log.LogWarning($"Auto Unstuck #{_unstuckCount} ({reason}): {summary}.");
                Notify($"Grove Coop Fixes: Auto Unstuck ({summary}).", false);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Auto Unstuck failed ({reason}): {ex.Message}");
            }
        }

        private static void SafeDestroyController(Player player)
        {
            var hc = player.HandsController;
            if (hc == null) return;

            try { hc.FastForwardCurrentState(); } catch { }
            try { player.FastForwardCurrentOperations(); } catch { }

            try
            {
                player.DestroyController();
            }
            catch
            {
                // Fallback manual teardown when a broken/animatorless HandsController throws in Destroy()
                try
                {
                    var item = hc.Item;
                    var inv = player.InventoryController;
                    if (item != null && inv != null)
                    {
                        foreach (var ev in new List<RemoveFromHandsEventArgs>(inv.SelectEvents<RemoveFromHandsEventArgs>(item)))
                        {
                            if (ev != null) inv.RemoveActiveEvent(ev);
                        }
                    }
                }
                catch { }
                try { if (hc != null) UnityEngine.Object.Destroy(hc); } catch { }
                try { player.HandsController = null; } catch { }
            }
        }

        private static string EquipBackupOrEmpty(Player player, string preferredSkipId, bool preferLastIfSafe)
        {
            if (!IsAliveAndNotDowned(player)) return null;
            var now = Time.realtimeSinceStartup;
            var currentId = player.HandsController?.Item?.Id;

            if (preferLastIfSafe)
            {
                var last = player.LastEquippedWeaponOrKnifeItem;
                if (IsSafeEquippable(player, last, preferredSkipId, now))
                {
                    if (last.Id == currentId && !HasBrokenHands(player)) return last.ShortName;
                    player.SetInHands(last, result =>
                    {
                        if (result.Failed) Plugin.Log.LogInfo($"Auto Unstuck: last weapon equip failed ({result.Error}).");
                    });
                    return last.ShortName;
                }
            }

            var equipment = player.InventoryController?.Inventory?.Equipment;
            var skippedRefused = false;
            if (equipment != null)
            {
                for (var i = 0; i < BackupSlotOrder.Length; i++)
                {
                    var item = equipment.GetSlot(BackupSlotOrder[i])?.ContainedItem;
                    if (item == null) continue;
                    if (item.Id == preferredSkipId || IsRefused(item.Id, now))
                    {
                        skippedRefused = true;
                        continue;
                    }
                    if (!player.IsItemCanBeEquipped(item)) continue;
                    if (item.Id == currentId && !HasBrokenHands(player)) return item.ShortName;

                    Plugin.Log.LogWarning($"Auto Unstuck: switching to backup slot {BackupSlotOrder[i]} ({item.ShortName}).");
                    player.SetInHands(item, result =>
                    {
                        if (result.Failed) Plugin.Log.LogInfo($"Auto Unstuck: backup {item.ShortName} equip failed ({result.Error}).");
                    });
                    return item.ShortName;
                }
            }

            if (!(player.HandsController is Player.EmptyHandsController) || HasBrokenHands(player))
            {
                player.SetEmptyHands(_ => { });
            }
            if (skippedRefused)
            {
                ShowDesyncHint(force: true, reason: "all weapons refused by host");
            }
            return null;
        }

        private static bool HasAnyCandidateWeapon(Player player, string skipId, float now)
        {
            var equipment = player.InventoryController?.Inventory?.Equipment;
            if (equipment == null) return false;
            for (var i = 0; i < BackupSlotOrder.Length; i++)
            {
                var item = equipment.GetSlot(BackupSlotOrder[i])?.ContainedItem;
                if (item != null && item.Id != skipId && !IsRefused(item.Id, now)) return true;
            }
            return false;
        }

        private static bool IsSafeEquippable(Player player, Item item, string skipId, float now) =>
            item != null && item.Id != skipId && !IsRefused(item.Id, now) && player.IsItemCanBeEquipped(item);

        private static bool IsRefused(string itemId, float now) =>
            !string.IsNullOrEmpty(itemId) && RefusedUntil.TryGetValue(itemId, out var until) && now < until;

        private static string ExtractMongoId(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var run = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                var hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (hex)
                {
                    if (++run == 24)
                    {
                        var nextOk = i + 1 >= text.Length || !IsHex(text[i + 1]);
                        if (nextOk) return text.Substring(i - 23, 24);
                    }
                }
                else
                {
                    run = 0;
                }
            }
            return null;
        }

        private static bool IsHex(char c) =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

        private static void RecordHostRefusal(int weight, string reason)
        {
            var now = Time.realtimeSinceStartup;
            for (var i = 0; i < weight; i++) RecentRefusals.Enqueue(now);
            while (RecentRefusals.Count > 0 && now - RecentRefusals.Peek() > DesyncWindowSeconds) RecentRefusals.Dequeue();
            if (RecentRefusals.Count < DesyncMinRefusals) return;
            ShowDesyncHint(force: false, reason: reason);
        }

        private static void ShowDesyncHint(bool force, string reason)
        {
            if (Settings.DesyncHint == null || !Settings.DesyncHint.Value) return;
            if (!FikaBackendUtils.IsClient || FikaBackendUtils.IsHeadless || FikaBackendUtils.IsSpectator) return;
            var now = Time.realtimeSinceStartup;
            if (now < _nextDesyncHintAt) return;
            _nextDesyncHintAt = now + DesyncHintCooldownSeconds;
            Plugin.Log.LogWarning($"Desync hint ({reason}, force={force}): advising FORCE REJOIN.");
            Notify("Grove Coop Fixes: your game looks out of sync with the host. Open Escape and press FORCE REJOIN.", true);
        }

        private static void Notify(string text, bool warning)
        {
            try
            {
                Notices.Show(text, warning);
            }
            catch
            {
                // log line already written
            }
        }
    }
}
