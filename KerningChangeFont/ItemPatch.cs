extern alias HarmonyAliased;

using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyRef = HarmonyAliased::HarmonyLib;

namespace KerningChangeFont
{
    public static class ItemPatch
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, System.Reflection.MethodBase original)
        {
            var fieldItem = AccessTools.Field(original.DeclaringType, "item");
            var setItem = AccessTools.Method(typeof(Storage), nameof(Storage.SetItem));

            foreach (var code in instructions)
            {
                if (code.opcode == OpCodes.Ret)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldfld, fieldItem);
                    yield return new CodeInstruction(OpCodes.Call, setItem);
                }
                yield return code;
            }
        }
    }
}