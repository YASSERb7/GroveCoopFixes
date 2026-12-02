using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Comfort.Common;
using EFT;
using Fika.Core.Main.GameMode;
using Fika.Core.Modding;
using Fika.Core.Modding.Events;
using Fika.Core.Networking;
using Fika.Core.Networking.LiteNetLib;
using Fika.Core.Networking.Packets.World;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Rejoin help on the RAID HOST (any host: the headless or a player's PC). Runs where Fika's server part of a raid runs;
    // on other PCs these patches are never called.
    //  - Clean copy: a player who rejoins starts with no stuck "busy" markers on the host's copy of him.
    //  - Traps: Fika sends the Labyrinth trap state (GameWorld.SyncModule) only once, 5 s after raid start. A rejoined player
    //    never got it, so traps the group had made safe were still deadly on his screen. The host's current state is sent
    //    to that player every 5 s for 60 s (maps without that module: nothing is sent).
    //  - AI: after a Fika reconnect the host keeps the player's old character, but the AI may no longer treat it as an
    //    enemy (bots ignore him / don't fight back). The player is checked against the game world, the bot spawner, every
    //    bot group and every bot every 20 s for the rest of the raid; only what is missing is added, following each group's
    //    own rule (a group that is not hostile to him stays so). SAIN (if installed) gets its record of him rebuilt only
    //    when it is really missing or stale.
    internal static class RejoinHost
    {
        private static bool _cleanCopy, _traps, _ai;
        private static readonly HashSet<string> Rejoined = new HashSet<string>();
        private static float _nextUnknownShooterCheck;

        public static bool Apply(Harmony harmony, bool cleanCopy, bool traps, bool ai)
        {
            var reconnect = AccessTools.Method(typeof(FikaServer), "OnReconnectPacketReceived", new[] { typeof(ReconnectPacket), typeof(NetPeer) });
            if (reconnect == null)
            {
                Plugin.Log.LogWarning("Rejoin help: FikaServer.OnReconnectPacketReceived not found (Fika changed) - off.");
                return false;
            }
            var getHit = ai ? AccessTools.Method(typeof(BotOwner), "OnGetHit") : null;
            if (ai && getHit == null) Plugin.Log.LogWarning("Rejoin help: BotOwner.OnGetHit not found - bots shot by a rejoined player are only fixed by the 20 s check.");

            _cleanCopy = cleanCopy;
            _traps = traps;
            _ai = ai;
            harmony.Patch(reconnect, prefix: new HarmonyMethod(typeof(RejoinHost), nameof(ReconnectPrefix)));
            if (getHit != null) harmony.Patch(getHit, prefix: new HarmonyMethod(typeof(RejoinHost), nameof(BotGetHitPrefix)));
            FikaEventDispatcher.SubscribeEvent<FikaGameEndedEvent>(_ => Rejoined.Clear());
            return true;
        }

        // Runs on the host before Fika handles a reconnect request.
        private static void ReconnectPrefix(FikaServer __instance, ReconnectPacket __0, NetPeer __1)
        {
            try
            {
                var packet = __0;
                if (packet == null || !packet.IsRequest) return;
                if (!packet.InitialRequest)
                {
                    // 2nd request = the client is loading the world: it also needs the trap state.
                    if (_traps && __1 != null && Plugin.Instance != null) Plugin.Instance.StartCoroutine(ResendTraps(__instance, __1));
                    return;
                }
                var profileId = packet.ProfileId;
                if (string.IsNullOrEmpty(profileId)) return;
                if (_cleanCopy) CleanCopy(__instance, profileId);
                if (_ai && Plugin.Instance != null) Plugin.Instance.StartCoroutine(RefreshForBots(profileId));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Rejoin help failed (Fika's normal rejoin goes on): " + ex.Message);
            }
        }

        private static void CleanCopy(FikaServer server, string profileId)
        {
            var humans = server.CoopHandler?.HumanPlayers;
            if (humans == null) return;
            foreach (var human in humans)
            {
                if (human == null || human.ProfileId != profileId) continue;
                var cleared = BusyActions.ClearFor(human.InventoryController);
                Plugin.Log.LogInfo($"{human.Profile?.Nickname} rejoins: {cleared} busy marker(s) of his cleared on the host, he gets a clean copy.");
                return;
            }
        }

        // ---------------- traps ----------------

        private static IEnumerator ResendTraps(FikaServer server, NetPeer peer)
        {
            for (var i = 0; i < 12 && server != null; i++)
            {
                yield return new WaitForSecondsRealtime(5f);
                try
                {
                    if (!Singleton<GameWorld>.Instantiated) yield break;
                    var module = Traverse.Create(Singleton<GameWorld>.Instance).Field("SyncModule").GetValue();
                    if (module == null) yield break; // not a map with traps
                    var writer = Activator.CreateInstance(AccessTools.TypeByName("BitWriterStream"), new byte[2048]);
                    AccessTools.Method(module.GetType(), "Serialize").Invoke(module, new[] { writer });
                    var written = (int)Member(writer, "BytesWritten");
                    var data = new byte[written];
                    Buffer.BlockCopy((byte[])Member(writer, "Buffer"), 0, data, 0, written);
                    var packet = new SyncTrapsPacket { Data = data };
                    server.SendDataToPeer(ref packet, DeliveryMethod.ReliableOrdered, peer);
                    if (i == 0) Plugin.Log.LogInfo($"Trap state sent to the rejoining player ({written} bytes, repeated for 60 s).");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Could not send the trap state to the rejoining player: " + (ex.InnerException?.Message ?? ex.Message));
                    yield break;
                }
            }
        }

        // Property or field, also when implemented only through an interface.
        private static object Member(object obj, string name)
        {
            var t = Traverse.Create(obj);
            if (t.Property(name).PropertyExists()) return t.Property(name).GetValue();
            if (t.Field(name).FieldExists()) return t.Field(name).GetValue();
            foreach (var i in obj.GetType().GetInterfaces())
            {
                var p = i.GetProperty(name);
                if (p != null) return p.GetValue(obj);
            }
            throw new MissingMemberException(obj.GetType().Name, name);
        }

        // ---------------- AI ----------------

        // The client needs ~20-40 s to load back in. Then check every 20 s for the rest of the raid: bots that spawn or
        // regroup later must know the player too.
        private static IEnumerator RefreshForBots(string profileId)
        {
            if (!Rejoined.Add(profileId))
            {
                Plugin.Log.LogInfo($"Player {profileId} is rejoining again - the running AI check keeps covering him.");
                yield break;
            }
            Plugin.Log.LogInfo($"Player {profileId} is rejoining - the AI is checked for him every 20 s once he is back in the raid.");
            yield return new WaitForSecondsRealtime(25f);
            var check = 0;
            while (Rejoined.Contains(profileId))
            {
                check++;
                if (!CheckAndRepair(profileId, check == 1 || check == 4 ? "check " + check : null)) break;
                yield return new WaitForSecondsRealtime(20f);
            }
            Rejoined.Remove(profileId);
        }

        private static Player FindHuman(string profileId)
        {
            var coop = Singleton<IFikaNetworkManager>.Instantiated ? Singleton<IFikaNetworkManager>.Instance?.CoopHandler : null;
            return coop?.HumanPlayers?.FirstOrDefault(p => p != null && p.ProfileId == profileId);
        }

        // Makes sure the game world, the bot spawner, every bot group and every bot know the player as they should.
        // Logs what was missing (= the actual cause). detail != null: also log a picture (position, nearest bots).
        private static bool CheckAndRepair(string profileId, string detail)
        {
            try
            {
                var game = Singleton<IFikaGame>.Instantiated ? Singleton<IFikaGame>.Instance : null;
                var bots = (game?.GameController as HostGameController)?.BotsController;
                var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                if (bots?.BotSpawner == null || world == null)
                {
                    Plugin.Log.LogInfo("AI check for the rejoined player stopped: no raid or bots running.");
                    return false;
                }
                var player = FindHuman(profileId);
                if (player == null || player.HealthController == null || !player.HealthController.IsAlive)
                {
                    Plugin.Log.LogInfo($"Player {profileId} is no longer alive in the raid - AI check stopped.");
                    return false;
                }
                var name = player.Profile?.Nickname ?? profileId;
                var fixes = new List<string>();

                // 1. Game world: bots and hits look the player up by profile id here.
                if (world.GetAlivePlayerByProfileID(profileId) != player)
                {
                    world.allAlivePlayersByID[profileId] = player;
                    fixes.Add("game world alive list");
                }
                if (!world.AllAlivePlayersList.Contains(player))
                {
                    world.AllAlivePlayersList.Add(player);
                    fixes.Add("alive player list");
                }
                if (world.GetAlivePlayerBridgeByProfileID(profileId) == null)
                {
                    var bridges = AccessTools.Field(typeof(GameWorld), "AllAlivePlayerBridges")?.GetValue(world) as IDictionary;
                    var bridgeType = AccessTools.TypeByName("EFT.PlayerBridge") ?? AccessTools.TypeByName("PlayerBridge");
                    if (bridges != null && bridgeType != null)
                    {
                        bridges[profileId] = Activator.CreateInstance(bridgeType, player);
                        fixes.Add("hit lookup (bridge)");
                    }
                    else fixes.Add("hit lookup MISSING (could not repair)");
                }

                // 2. Bot spawner: new bot groups take their enemies from this list.
                if (!bots.BotSpawner._allPlayers.Contains(player))
                {
                    bots.AddActivePLayer(player);
                    fixes.Add("bot spawner list");
                }

                // 3. Every bot group and bot - only groups whose own rule makes him an enemy.
                int groups = 0, hostile = 0, groupFixed = 0, groupFailed = 0, botFixed = 0;
                var seen = new HashSet<BotsGroup>();
                foreach (var bot in bots.Bots.BotOwners.ToList())
                {
                    var group = bot?.BotsGroup;
                    if (group == null || bot.IsDead || !seen.Add(group)) continue;
                    groups++;
                    bool rule;
                    try { rule = group.IsPlayerEnemy(player); } catch { rule = false; }
                    if (!rule && !group.Enemies.ContainsKey(player)) continue;
                    hostile++;
                    if (!group.Enemies.ContainsKey(player))
                    {
                        group.Neutrals.Remove(player);
                        if (group.AddEnemy(player, EBotEnemyCause.addPlayer)) groupFixed++; else groupFailed++;
                    }
                    if (!group.Enemies.TryGetValue(player, out var info)) continue;
                    for (var i = 0; i < group.MembersCount; i++)
                    {
                        var member = group.Member(i);
                        if (member == null || member.IsDead || member.EnemiesController.EnemyInfos.ContainsKey(player)) continue;
                        member.Memory.AddEnemy(player, info, false);
                        botFixed++;
                    }
                }
                if (groupFixed > 0) fixes.Add($"{groupFixed} bot group(s) did not have him as enemy");
                if (botFixed > 0) fixes.Add($"{botFixed} bot(s) did not know him");
                if (groupFailed > 0) fixes.Add($"{groupFailed} bot group(s) refused to add him");

                // 4. SAIN (if installed): only rebuild its record when it is really missing or stale.
                var sainType = AccessTools.TypeByName("SAIN.Components.GameWorldComponent");
                var sain = sainType == null ? null : AccessTools.Property(sainType, "Instance")?.GetValue(null);
                var tracker = sain == null ? null : AccessTools.Property(sainType, "PlayerTracker")?.GetValue(sain);
                if (tracker != null)
                {
                    var component = AccessTools.Method(tracker.GetType(), "GetPlayerComponent", new[] { typeof(string) })?.Invoke(tracker, new object[] { profileId });
                    var tracked = component == null ? null : Traverse.Create(component).Property("Player").GetValue() as Player;
                    if (tracked != player)
                    {
                        AccessTools.Method(tracker.GetType(), "AddPlayerManual")?.Invoke(tracker, new object[] { player });
                        fixes.Add(component == null ? "SAIN had no record" : "SAIN record was stale");
                    }
                }

                if (fixes.Count > 0)
                    Plugin.Log.LogWarning($"Rejoined player {name}: fixed for the AI - {string.Join(", ", fixes)}. (groups {groups}, hostile to him {hostile})");
                if (detail != null || fixes.Count > 0)
                    Plugin.Log.LogInfo($"AI check ({detail ?? "after fix"}) {name}: groups {groups}, hostile {hostile}, nearest bots: {NearestBots(bots, player)}");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("AI check for the rejoined player failed: " + ex.Message);
                return false;
            }
        }

        private static string NearestBots(BotsController bots, Player player)
        {
            var parts = bots.Bots.BotOwners
                .Where(b => b != null && !b.IsDead && b.GetPlayer != null)
                .OrderBy(b => (b.Position - player.Position).sqrMagnitude)
                .Take(3)
                .Select(b =>
                {
                    var known = b.EnemiesController.EnemyInfos.TryGetValue(player, out var e);
                    return $"{b.Profile?.Info?.Settings?.Role} {(b.Position - player.Position).magnitude:0} m, knows {known}, sees {(known && e.IsVisible)}";
                });
            return string.Join(" | ", parts);
        }

        // Runs on the host before a bot handles a hit: a bot shot by a rejoined human it does not know as an enemy would
        // only take cover and heal (game rule) - add the shooter to its enemies first.
        private static void BotGetHitPrefix(BotOwner __instance, EFT.Ballistics.DamageInfo damageInfo)
        {
            if (Rejoined.Count == 0 || __instance == null) return;
            try
            {
                var shooter = damageInfo.Player?.iPlayer;
                if (shooter == null)
                {
                    // The game could not tell who fired: re-check rejoined players right away (at most every 5 s).
                    if (Time.realtimeSinceStartup < _nextUnknownShooterCheck) return;
                    _nextUnknownShooterCheck = Time.realtimeSinceStartup + 5f;
                    foreach (var id in Rejoined.ToList()) CheckAndRepair(id, "unknown shooter");
                    return;
                }
                if (shooter.IsAI || !Rejoined.Contains(shooter.ProfileId) || __instance.EnemiesController.EnemyInfos.ContainsKey(shooter)) return;

                var group = __instance.BotsGroup;
                var added = false;
                if (group != null)
                {
                    if (!group.Enemies.ContainsKey(shooter))
                    {
                        group.Neutrals.Remove(shooter);
                        group.AddEnemy(shooter, EBotEnemyCause.addPlayer);
                    }
                    if (group.Enemies.TryGetValue(shooter, out var info) && !__instance.EnemiesController.EnemyInfos.ContainsKey(shooter))
                    {
                        __instance.Memory.AddEnemy(shooter, info, false);
                    }
                    added = __instance.EnemiesController.EnemyInfos.ContainsKey(shooter);
                }
                Plugin.Log.LogWarning($"A bot was shot by rejoined player {shooter.Profile?.Nickname} without knowing him as an enemy - {(added ? "fixed, it fights back now" : "could NOT be fixed")}.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Hit check failed: " + ex.Message);
            }
        }
    }
}
