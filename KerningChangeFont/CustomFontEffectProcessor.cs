using System.Globalization;
using System.Numerics;
using System.Windows.Media;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace KerningChangeFont
{
    internal class CustomFontEffectProcessor : IVideoEffectProcessor
    {
        readonly DisposeCollector disposer = new();
        ID2D1CommandList? commandList;
        readonly AffineTransform2D wrap;
        readonly IGraphicsDevicesAndContext devices;
        readonly CustomFontEffect effectItem;
        ID2D1Image? input;

        // 表示名（WPF名） → DirectWriteのファミリー名 のキャッシュ
        // 例: "モボ-Bold" → "モボ", "不知火 EB" → "不知火"
        static Dictionary<string, string>? cachedDisplayToDwFamily;
        static string[]? cachedFonts;

        public ID2D1Image Output { get; }

        public CustomFontEffectProcessor(IGraphicsDevicesAndContext devices, CustomFontEffect effectItem)
        {
            this.devices = devices;
            this.effectItem = effectItem;
            wrap = new AffineTransform2D(devices.DeviceContext);
            disposer.Collect(wrap);
            Output = wrap.Output;
            disposer.Collect(Output);

            if (cachedDisplayToDwFamily == null) InitializeFonts();
        }

        /// <summary>
        /// 起動時に1回だけ実行。
        /// WPF表示名 と DirectWriteファミリー名 の対応表を作る。
        /// </summary>
        private static void InitializeFonts()
        {
            try
            {
                // Step1: DirectWriteのシステムコレクションを走査し、
                //        フルネーム → DWファミリー名 の逆引きマップを作る
                var fullNameToDwFamily = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                using (var factory = DWrite.DWriteCreateFactory<IDWriteFactory7>())
                using (var collection = factory.GetSystemFontCollection(false))
                {
                    for (int fi = 0; fi < collection.FontFamilyCount; fi++)
                    {
                        using var dwFamily = collection.GetFontFamily(fi);
                        using var familyNames = dwFamily.FamilyNames;

                        // DWファミリー名（ja→en→先頭）
                        string? dwFamilyName = null;
                        if (familyNames.FindLocaleName("ja-jp", out int jaIdx))
                            dwFamilyName = familyNames.GetString(jaIdx);
                        else if (familyNames.FindLocaleName("en-us", out int enIdx))
                            dwFamilyName = familyNames.GetString(enIdx);
                        else if (familyNames.Count > 0)
                            dwFamilyName = familyNames.GetString(0);

                        if (string.IsNullOrEmpty(dwFamilyName)) continue;

                        // ファミリー自体もフルネームとして登録
                        if (!fullNameToDwFamily.ContainsKey(dwFamilyName))
                            fullNameToDwFamily[dwFamilyName] = dwFamilyName;

                        // 各フォントのフルネームを登録
                        for (int fj = 0; fj < dwFamily.FontCount; fj++)
                        {
                            try
                            {
                                using var dwFont = dwFamily.GetFont(fj);
                                dwFont.GetInformationalStrings(
                                    InformationalStringId.FullName,
                                    out IDWriteLocalizedStrings fullNames,
                                    out RawBool exists);

                                if (!exists || fullNames == null) continue;

                                using (fullNames)
                                {
                                    for (int k = 0; k < fullNames.Count; k++)
                                    {
                                        var fn = fullNames.GetString(k).Trim();
                                        if (!string.IsNullOrEmpty(fn) && !fullNameToDwFamily.ContainsKey(fn))
                                            fullNameToDwFamily[fn] = dwFamilyName;
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }

                // Step2: WPFのFontFamilyから表示名を収集し、
                //        フルネーム逆引きマップと照合してDWファミリー名を紐付ける
                var displayToDwFamily = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var fontFamily in Fonts.SystemFontFamilies)
                {
                    var names = fontFamily.FamilyNames;
                    string? familyDisplayName =
                        names.FirstOrDefault(kvp => kvp.Key.IetfLanguageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase)).Value
                        ?? names.FirstOrDefault(kvp => kvp.Key.IetfLanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase)).Value
                        ?? names.Values.FirstOrDefault();

                    if (string.IsNullOrEmpty(familyDisplayName)) continue;
                    familyDisplayName = familyDisplayName.Trim();

                    foreach (var typeface in fontFamily.GetTypefaces())
                    {
                        var faceNames = typeface.FaceNames;
                        string? faceName =
                            faceNames.FirstOrDefault(kvp => kvp.Key.IetfLanguageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase)).Value
                            ?? faceNames.FirstOrDefault(kvp => kvp.Key.IetfLanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase)).Value
                            ?? faceNames.Values.FirstOrDefault();

                        bool isRegular = string.IsNullOrEmpty(faceName)
                            || faceName.Equals("Regular", StringComparison.OrdinalIgnoreCase)
                            || faceName.Equals("標準", StringComparison.OrdinalIgnoreCase)
                            || faceName.Equals("Normal", StringComparison.OrdinalIgnoreCase);

                        // WPF表示名（フェイス込み）を作る
                        string displayName = isRegular
                            ? familyDisplayName
                            : $"{familyDisplayName} {faceName!.Trim()}";

                        if (displayToDwFamily.ContainsKey(displayName)) continue;

                        // フルネーム逆引きマップで対応するDWファミリー名を探す
                        if (fullNameToDwFamily.TryGetValue(displayName, out var dwFamily))
                        {
                            displayToDwFamily[displayName] = dwFamily;
                        }
                        else if (fullNameToDwFamily.TryGetValue(familyDisplayName, out var dwFamily2))
                        {
                            // フェイス込み名が見つからなければファミリー名で照合
                            displayToDwFamily[displayName] = dwFamily2;
                        }
                        else
                        {
                            // どちらも見つからなければ表示名をそのまま使う（従来の挙動）
                            displayToDwFamily[displayName] = displayName;
                        }
                    }
                }

                cachedDisplayToDwFamily = displayToDwFamily;
                cachedFonts = [.. displayToDwFamily.Keys.OrderBy(x => x)];
            }
            catch
            {
                cachedDisplayToDwFamily = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                cachedFonts = ["メイリオ"];
            }
        }

        public DrawDescription Update(EffectDescription effectDescription)
        {
            var drawDesc = effectDescription.DrawDescription;

            var originalItem = Storage.GetItemRaw(effectDescription.SceneId, effectDescription.Layer);
            if (originalItem == null) return PassThrough(drawDesc);

            string text = GetProp<string>(originalItem, "Text") ?? GetProp<string>(originalItem, "Serif") ?? "";
            if (string.IsNullOrEmpty(text)) return PassThrough(drawDesc);

            var inputTextOneLine = text.Replace("\r\n", "").Replace("\n", "").Replace("\r", "");

            int inputIndex = effectDescription.InputIndex;
            if (effectDescription.InputCount <= 1)
                inputIndex = Storage.CurrentInputIndex.Value;

            if (inputIndex < 0 || inputIndex >= Length(inputTextOneLine)) return PassThrough(drawDesc);

            var inputElem = ElementAt(inputTextOneLine, inputIndex);

            var frame = effectDescription.ItemPosition.Frame;
            var length = effectDescription.ItemDuration.Frame;
            var fps = effectDescription.FPS;

            float fontSize = (float)(GetAnimValue(originalItem, "FontSize", frame, length, fps) ?? 50.0);
            bool isBold = GetProp<bool>(originalItem, "IsBold");
            bool isItalic = GetProp<bool>(originalItem, "IsItalic");

            string targetFont = effectItem.Font;
            if (effectItem.IsRandomFont)
            {
                var interval = effectItem.Interval.GetValue(frame, length, fps) * fps;
                int section = ((int)interval == 0) ? frame : frame / (int)interval;
                var rand = new Random(new Random(section).Next());
                if (cachedFonts != null && cachedFonts.Length > 0)
                    targetFont = cachedFonts[rand.Next(cachedFonts.Length)];
            }

            using IDWriteFactory7 factory = DWrite.DWriteCreateFactory<IDWriteFactory7>();
            var fontWeight = isBold ? FontWeight.Bold : FontWeight.Normal;
            var fontStyle = isItalic ? FontStyle.Italic : FontStyle.Normal;

            // キャッシュからDWファミリー名を一発で引く（毎フレームの総当たりなし）
            string dwFamilyName = (cachedDisplayToDwFamily != null
                && cachedDisplayToDwFamily.TryGetValue(targetFont, out var mapped))
                ? mapped
                : targetFont;

            IDWriteTextFormat textFormat = CreateFormatSafe(factory, dwFamilyName, fontWeight, fontStyle, fontSize);
            textFormat.TextAlignment = Vortice.DirectWrite.TextAlignment.Center;

            using var tempLayout = factory.CreateTextLayout(inputElem, textFormat, float.MaxValue, float.MaxValue);
            var metrics = tempLayout.Metrics;
            using var textLayout = factory.CreateTextLayout(inputElem, textFormat, metrics.Width, metrics.Height);
            textFormat.Dispose();

            var cColor = effectItem.Color;
            using var brush = devices.DeviceContext.CreateSolidColorBrush(
                new Vortice.Mathematics.Color(cColor.R / 255f, cColor.G / 255f, cColor.B / 255f, cColor.A / 255f), null);

            if (commandList != null) disposer.RemoveAndDispose(ref commandList);

            var dc = devices.DeviceContext;
            commandList = dc.CreateCommandList();
            disposer.Collect(commandList);

            var prevTarget = dc.Target;
            dc.Target = commandList;
            dc.BeginDraw();
            dc.Clear(new Color4(0, 0, 0, 0));
            var origin = new Vector2(-metrics.Width / 2f, -metrics.Height / 2f);
            dc.DrawTextLayout(origin, textLayout, brush);
            dc.EndDraw();

            if (prevTarget != null) dc.Target = prevTarget;
            commandList.Close();

            var bounds = devices.DeviceContext.GetImageLocalBounds(commandList);
            var xOffset = -(bounds.Left + bounds.Right) / 2f;
            var yOffset = -(bounds.Top + bounds.Bottom) / 2f;

            wrap.TransformMatrix = Matrix3x2.CreateTranslation(xOffset, yOffset);
            wrap.SetInput(0, commandList, true);

            return drawDesc;
        }

        private static IDWriteTextFormat CreateFormatSafe(
            IDWriteFactory7 factory, string fontName,
            FontWeight weight, FontStyle style, float size)
        {
            try { return factory.CreateTextFormat(fontName, null, weight, style, FontStretch.Normal, size); }
            catch
            {
                try { return factory.CreateTextFormat(fontName, null, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, size); }
                catch { return factory.CreateTextFormat("メイリオ", null, weight, style, FontStretch.Normal, size); }
            }
        }

        private DrawDescription PassThrough(DrawDescription drawDesc)
        {
            wrap.TransformMatrix = Matrix3x2.Identity;
            wrap.SetInput(0, this.input, true);
            return drawDesc;
        }

        static int Length(string str) => new StringInfo(str).LengthInTextElements;
        static string ElementAt(string str, int index)
        {
            var si = new StringInfo(str);
            if ((uint)index >= (uint)si.LengthInTextElements) return "";
            return si.SubstringByTextElements(index, 1);
        }

        static T? GetProp<T>(object obj, string propName)
        {
            try { var p = obj.GetType().GetProperty(propName); return p != null && p.CanRead && p.GetValue(obj) is T t ? t : default; } catch { return default; }
        }

        static double? GetAnimValue(object obj, string propName, int frame, int length, int fps)
        {
            try
            {
                var p = obj.GetType().GetProperty(propName);
                if (p == null || !p.CanRead) return null;
                var v = p.GetValue(obj);
                if (v is double d) return d;
                var m = v?.GetType().GetMethod("GetValue", [typeof(int), typeof(int), typeof(int)]);
                if (m != null) return Convert.ToDouble(m.Invoke(v, [frame, length, fps]));
            }
            catch { }
            return null;
        }

        public void ClearInput() { input = null; }
        public void SetInput(ID2D1Image? input) { this.input = input; }
        public void Dispose() { wrap?.SetInput(0, null, true); disposer.Dispose(); }
    }
}