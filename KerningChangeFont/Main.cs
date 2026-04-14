using HarmonyLib;
using System;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Player.Video;

namespace KerningChangeFont
{
    public class Main : IPlugin
    {
        public string Name => "カスタムフォント(連携版)";

        public Main()
        {
            var harmony = new Harmony("Test67.CustomFont");

            var textOriginal = AccessTools.Method("YukkuriMovieMaker.Player.Video.Items.TextSource:UpdateResource");
            var jimakuOriginal = AccessTools.Method("YukkuriMovieMaker.Player.Video.Items.JimakuSource:UpdateResource");
            var itemPatch = AccessTools.Method(typeof(ItemPatch), nameof(ItemPatch.Transpiler));

            if (textOriginal != null) harmony.Patch(textOriginal, transpiler: new HarmonyMethod(itemPatch));
            if (jimakuOriginal != null) harmony.Patch(jimakuOriginal, transpiler: new HarmonyMethod(itemPatch));

            Type? kerningType = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name == "SimpleKerningEffect")
                {
                    kerningType = asm.GetType("SimpleKerningEffect.Effects.SimpleKerningEffectProcessor");
                    break;
                }
            }

            if (kerningType != null)
            {
                var kerningUpdate = AccessTools.Method(kerningType, "Update");
                var kerningPatch = AccessTools.Method(typeof(Main), nameof(KerningPrefix));
                if (kerningUpdate != null)
                    harmony.Patch(kerningUpdate, prefix: new HarmonyMethod(kerningPatch));
            }
        }

        public static void KerningPrefix(EffectDescription effectDescription)
        {
            // SimpleKerning側のeffectDescriptionは必ず正しいタイムラインLayerを持つ。
            // CustomFontEffectはチェーン内で呼ばれるためeffectDescription.Layerが
            // タイムラインLayerと一致しない可能性があるので、ここで正しい値を保存する。
            Storage.CurrentInputIndex = effectDescription.InputIndex;
            Storage.CurrentLayer = effectDescription.Layer;
        }
    }
}
