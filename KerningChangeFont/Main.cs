using System;
using System.Diagnostics;
using HarmonyLib;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;

namespace KerningChangeFont
{
    public class Main : IPlugin
    {
        internal const string HarmonyId = "com.kerningchangefont.native";
        private static bool _initialized;
        private static Harmony? _harmony;

        internal static Harmony? HarmonyInstance => _harmony;

        public string Name => "カスタムフォント(連携版)";

        static Main()
        {
            EnsureInitialized();
        }

        public static void EnsureInitialized()
        {
            if (_initialized)
                return;

            _initialized = true;
            try
            {
                _harmony = new Harmony(HarmonyId);
                KerningFontPatches.Apply(_harmony);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[KerningChangeFont] Initialization error: {ex}");
                try
                {
                    Log.Default.Write("[KerningChangeFont] Initialization error", ex);
                }
                catch
                {
                }
            }
        }
    }
}
