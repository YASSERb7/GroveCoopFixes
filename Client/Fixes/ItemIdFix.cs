using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using EFT;
using EFT.NextObservedPlayer;
using Fika.Core.Main.ObservedClasses;
using Fika.Core.Main.Utils;
using HarmonyLib;

namespace GroveCoopFixes
{
    // Fix: split stack desync ("cloned item id").
    // When ANOTHER player splits a stack, every other PC rebuilds that split with the id the splitter chose -
    // SplitOperationDescriptor.ToInventoryOperation uses `new SplitIdGenerator(CloneId)` when the controller "is
    // ObservedPlayerInventoryController". Fika's remote players use its own ObservedInventoryController, so the check never
    // matches, the PC takes the next id of its own copy of that player's counter (one off) and refuses the split -> that
    // player's stack looks wrong on this screen. Fix: the check also accepts Fika's observed controller, on joined players'
    // PCs only. The raid host keeps the strict check (it is the authority). No network message changes.
    internal static class ItemIdFix
    {
        private static int _used;

        public static bool Apply(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(SplitOperationDescriptor), nameof(SplitOperationDescriptor.ToInventoryOperation));
            if (target == null)
            {
                Plugin.Log.LogWarning("Split id fix: SplitOperationDescriptor.ToInventoryOperation not found (game changed) - fix off.");
                return false;
            }
            // The transpiler throws when the game code is not exactly as expected: Harmony then leaves the method unchanged.
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(ItemIdFix), nameof(Transpiler)));
            return true;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var list = new List<CodeInstruction>(code);
            var found = 0;
            foreach (var ins in list)
            {
                if (ins.opcode == OpCodes.Isinst && ins.operand as Type == typeof(ObservedPlayerInventoryController)) found++;
            }
            if (found != 1) throw new InvalidOperationException($"expected 1 observed-controller check, found {found}");
            foreach (var ins in list)
            {
                if (ins.opcode == OpCodes.Isinst && ins.operand as Type == typeof(ObservedPlayerInventoryController))
                {
                    ins.opcode = OpCodes.Call;   // same stack shape: object in, object-or-null out (labels kept)
                    ins.operand = AccessTools.Method(typeof(ItemIdFix), nameof(Observed));
                }
            }
            return list;
        }

        // replaces `isinst ObservedPlayerInventoryController`: non-null = use the splitter's id
        public static object Observed(object generator)
        {
            if (generator is ObservedPlayerInventoryController) return generator;
            if (generator is ObservedInventoryController && !FikaBackendUtils.IsServer)
            {
                if (_used++ == 0) Plugin.Log.LogInfo("Split id fix used: another player's stack split rebuilt with his item id.");
                return generator;
            }
            return null;
        }
    }
}
