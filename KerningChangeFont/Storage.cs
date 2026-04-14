using System.Collections.Concurrent;
using YukkuriMovieMaker.Player.Video;

namespace KerningChangeFont
{
    public record ItemSnapshot(
        string Text,
        object? FontSizeAnim,
        bool IsBold,
        bool IsItalic);

    public static class Storage
    {
        public static ConcurrentDictionary<(System.Guid, int), ItemSnapshot> Snapshots = new();

        // [ThreadStatic] でスレッドごとに独立した値を保持
        [ThreadStatic] private static int _currentInputIndex;
        [ThreadStatic] private static int _currentLayer;

        /// <summary>
        /// SimpleKerningEffectProcessor.Update から取得したタイムラインの文字番号。
        /// </summary>
        public static int CurrentInputIndex
        {
            get => _currentInputIndex;
            set => _currentInputIndex = value;
        }

        /// <summary>
        /// SimpleKerningEffectProcessor.Update から取得した「正しい」タイムラインレイヤー番号。
        /// CustomFontEffect はSimpleKerningのエフェクトチェーン内で呼ばれるため、
        /// EffectDescription.Layer がチェーン内インデックス（常に0など）になる可能性がある。
        /// SimpleKerning側のdescriptionは必ず正しいタイムラインLayerを持つので、
        /// そちらで取得した値をここに保存してスナップショット検索に使う。
        /// </summary>
        public static int CurrentLayer
        {
            get => _currentLayer;
            set => _currentLayer = value;
        }

        public static void SetItem(TimelineItemSourceDescription desc, object item)
        {
            try
            {
                string text = GetProp<string>(item, "Text")
                              ?? GetProp<string>(item, "Serif")
                              ?? "";
                object? fontSizeAnim = GetPropObj(item, "FontSize");
                bool isBold = GetProp<bool>(item, "IsBold");
                bool isItalic = GetProp<bool>(item, "IsItalic");

                Snapshots[(desc.SceneId, desc.Layer)] = new ItemSnapshot(text, fontSizeAnim, isBold, isItalic);
            }
            catch { }
        }

        public static ItemSnapshot? GetSnapshot(System.Guid sceneId, int layer)
            => Snapshots.GetValueOrDefault((sceneId, layer));

        static T? GetProp<T>(object obj, string name)
        {
            try
            {
                var p = obj.GetType().GetProperty(name);
                return p != null && p.CanRead && p.GetValue(obj) is T t ? t : default;
            }
            catch { return default; }
        }

        static object? GetPropObj(object obj, string name)
        {
            try
            {
                var p = obj.GetType().GetProperty(name);
                return p?.CanRead == true ? p.GetValue(obj) : null;
            }
            catch { return null; }
        }
    }
}
