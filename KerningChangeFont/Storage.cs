using System.Collections.Concurrent;
using System.Threading;
using YukkuriMovieMaker.Player.Video;

namespace KerningChangeFont
{
    public static class Storage
    {
        public static ConcurrentDictionary<(System.Guid, int), object> Items = new();

        // 簡易カーニングが処理中の「本当の文字番号」
        public static AsyncLocal<int> CurrentInputIndex = new();

        public static void SetItem(TimelineItemSourceDescription desc, object item)
        {
            Items[(desc.SceneId, desc.Layer)] = item;
        }

        public static object? GetItemRaw(System.Guid sceneId, int layer)
        {
            return Items.GetValueOrDefault((sceneId, layer), null);
        }
    }
}