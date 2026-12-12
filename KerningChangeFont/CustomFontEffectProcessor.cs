using Vortice.Direct2D1;
using YukkuriMovieMaker.Player.Video;

namespace KerningChangeFont
{
    /// <summary>
    /// 入力画像をそのまま素通りさせるパススルー映像エフェクトプロセッサ。
    /// フォント・文字色・位置固定は DirectWrite レイアウト構築時に Harmony パッチでネイティブ反映する。
    /// </summary>
    internal sealed class CustomFontEffectProcessor : IVideoEffectProcessor
    {
        private readonly CustomFontEffect _ownerEffect;
        private ID2D1Image? _input;

        internal CustomFontEffectProcessor(CustomFontEffect ownerEffect)
        {
            _ownerEffect = ownerEffect;
        }

        public ID2D1Image Output => _input!;

        public void SetInput(ID2D1Image? input)
        {
            _input = input;
        }

        public void ClearInput()
        {
            _input = null;
        }

        public DrawDescription Update(EffectDescription effectDescription)
        {
            KerningFontPatches.OnPassThroughProcessorUpdate(_ownerEffect, effectDescription);
            return effectDescription.DrawDescription;
        }

        public void Dispose()
        {
            _input = null;
        }
    }
}
