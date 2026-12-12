using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows.Media;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

namespace KerningChangeFont
{
    [VideoEffect("簡易カーニングフォント変更", ["描画"], ["Simple", "フォント変更", "font"], isAviUtlSupported: false)]
    internal class CustomFontEffect : VideoEffectBase
    {
        public CustomFontEffect()
        {
            Main.EnsureInitialized();
        }

        public override string Label => "簡易カーニングフォント変更";

        [Display(GroupName = "フォント設定", Name = "ランダムON", Description = "フォントをランダムに切り替える")]
        [ToggleSlider]
        public bool IsRandomFont { get => isRandomFont; set => Set(ref isRandomFont, value); }
        bool isRandomFont = false;

        [Display(GroupName = "フォント設定", Name = "フォント", Description = "固定で使用するフォント")]
        [FontComboBox]
        [ShowPropertyEditorWhen(nameof(IsRandomFont), false)]
        public string Font { get => font; set => Set(ref font, value); }
        string font = "メイリオ";

        [Display(GroupName = "フォント設定", Name = "間隔", Description = "ランダム時にフォントが切り替わる間隔（秒）")]
        [AnimationSlider("F2", "秒", 0, 1.0)]
        [ShowPropertyEditorWhen(nameof(IsRandomFont), true)]
        public Animation Interval { get; } = new Animation(0.1, 0, 1000.00);

        [Display(GroupName = "フォント設定", Name = "シード値", Description = "ランダムフォント選択のシード値（値を変えると選ばれるフォントのパターンが変わります）")]
        [TextBoxSlider("F0", "", 0, 100)]
        [Range(int.MinValue, int.MaxValue)]
        [DefaultValue(0)]
        [ShowPropertyEditorWhen(nameof(IsRandomFont), true)]
        public int RandomSeed { get => randomSeed; set => Set(ref randomSeed, value); }
        int randomSeed = 0;

        [Display(GroupName = "装飾", Name = "文字色", Description = "文字の色")]
        [ColorPicker]
        public Color Color { get => color; set => Set(ref color, value); }
        Color color = Colors.White;

        [Display(GroupName = "位置", Name = "文字位置を固定", Description = "ONにするとフォント変更後も各文字の元の位置（文字幅・ベースライン）を維持します。OFFにすると変更後フォントの自然な文字幅で詰めます。")]
        [ToggleSlider]
        public bool LockCharacterPosition { get => lockCharacterPosition; set => Set(ref lockCharacterPosition, value); }
        bool lockCharacterPosition = true;

        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];

        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
        {
            Main.EnsureInitialized();
            return new CustomFontEffectProcessor(this);
        }

        protected override IEnumerable<IAnimatable> GetAnimatables() => [Interval];
    }
}
