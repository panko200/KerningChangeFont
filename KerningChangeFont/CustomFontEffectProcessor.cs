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

        readonly IDWriteFactory7 dwriteFactory;

        private static readonly Lazy<(Dictionary<string, string> DisplayToDwFamily, string[] Fonts)> _fontCache
            = new(BuildFontCache, LazyThreadSafetyMode.ExecutionAndPublication);

        static Dictionary<string, string> CachedDisplayToDwFamily => _fontCache.Value.DisplayToDwFamily;
        static string[] CachedFonts => _fontCache.Value.Fonts;

        public ID2D1Image Output { get; }

        public CustomFontEffectProcessor(IGraphicsDevicesAndContext devices, CustomFontEffect effectItem)
        {
            this.devices = devices;
            this.effectItem = effectItem;
            wrap = new AffineTransform2D(devices.DeviceContext);
            disposer.Collect(wrap);
            Output = wrap.Output;
            disposer.Collect(Output);

            dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory7>();
            disposer.Collect(dwriteFactory);
        }

        private static (Dictionary<string, string>, string[]) BuildFontCache()
        {
            try
            {
                var fullNameToDwFamily = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                using (var factory = DWrite.DWriteCreateFactory<IDWriteFactory7>())
                using (var collection = factory.GetSystemFontCollection(false))
                {
                    for (int fi = 0; fi < collection.FontFamilyCount; fi++)
                    {
                        using var dwFamily = collection.GetFontFamily(fi);
                        using var familyNames = dwFamily.FamilyNames;

                        string? dwFamilyName = null;
                        if (familyNames.FindLocaleName("ja-jp", out int jaIdx))
                            dwFamilyName = familyNames.GetString(jaIdx);
                        else if (familyNames.FindLocaleName("en-us", out int enIdx))
                            dwFamilyName = familyNames.GetString(enIdx);
                        else if (familyNames.Count > 0)
                            dwFamilyName = familyNames.GetString(0);

                        if (string.IsNullOrEmpty(dwFamilyName)) continue;

                        if (!fullNameToDwFamily.ContainsKey(dwFamilyName))
                            fullNameToDwFamily[dwFamilyName] = dwFamilyName;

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

                        string displayName = isRegular
                            ? familyDisplayName
                            : $"{familyDisplayName} {faceName!.Trim()}";

                        if (displayToDwFamily.ContainsKey(displayName)) continue;

                        if (fullNameToDwFamily.TryGetValue(displayName, out var dwFam))
                            displayToDwFamily[displayName] = dwFam;
                        else if (fullNameToDwFamily.TryGetValue(familyDisplayName, out var dwFam2))
                            displayToDwFamily[displayName] = dwFam2;
                        else
                            displayToDwFamily[displayName] = displayName;
                    }
                }

                var fonts = displayToDwFamily.Keys.OrderBy(x => x).ToArray();
                return (displayToDwFamily, fonts);
            }
            catch
            {
                return (
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    ["メイリオ"]
                );
            }
        }

        public DrawDescription Update(EffectDescription effectDescription)
        {
            var drawDesc = effectDescription.DrawDescription;

            // ★ スナップショットの検索は effectDescription.Layer ではなく Storage.CurrentLayer で行う。
            // CustomFontEffect は SimpleKerning のエフェクトチェーン内で呼ばれるため、
            // effectDescription.Layer がタイムラインのレイヤー番号と一致しない（常に0になるなど）
            // 可能性がある。SimpleKerning の Update（KerningPrefix）で正しいレイヤー番号を
            // Storage.CurrentLayer に保存しているので、そちらを使う。
            var snapshot = Storage.GetSnapshot(effectDescription.SceneId, Storage.CurrentLayer);
            if (snapshot == null) return PassThrough(drawDesc);

            string text = snapshot.Text;
            if (string.IsNullOrEmpty(text)) return PassThrough(drawDesc);

            var inputTextOneLine = text.Replace("\r\n", "").Replace("\n", "").Replace("\r", "");

            int inputIndex = effectDescription.InputIndex;
            if (effectDescription.InputCount <= 1)
                inputIndex = Storage.CurrentInputIndex;

            if (inputIndex < 0 || inputIndex >= Length(inputTextOneLine)) return PassThrough(drawDesc);

            var inputElem = ElementAt(inputTextOneLine, inputIndex);

            var frame = effectDescription.ItemPosition.Frame;
            var length = effectDescription.ItemDuration.Frame;
            var fps = effectDescription.FPS;

            float fontSize = 50.0f;
            if (snapshot.FontSizeAnim != null)
            {
                var m = snapshot.FontSizeAnim.GetType()
                    .GetMethod("GetValue", [typeof(int), typeof(int), typeof(int)]);
                if (m != null)
                    fontSize = (float)Convert.ToDouble(m.Invoke(snapshot.FontSizeAnim, [frame, length, fps]));
            }

            bool isBold = snapshot.IsBold;
            bool isItalic = snapshot.IsItalic;

            string targetFont = effectItem.Font;
            if (effectItem.IsRandomFont)
            {
                var interval = effectItem.Interval.GetValue(frame, length, fps) * fps;
                int section = ((int)interval == 0) ? frame : frame / (int)interval;
                var rand = new Random(new Random(section).Next());
                var fonts = CachedFonts;
                if (fonts.Length > 0)
                    targetFont = fonts[rand.Next(fonts.Length)];
            }

            var fontWeight = isBold ? FontWeight.Bold : FontWeight.Normal;
            var fontStyle = isItalic ? FontStyle.Italic : FontStyle.Normal;

            string dwFamilyName = CachedDisplayToDwFamily.TryGetValue(targetFont, out var mapped)
                ? mapped
                : targetFont;

            using IDWriteTextFormat textFormat = CreateFormatSafe(dwriteFactory, dwFamilyName, fontWeight, fontStyle, fontSize);
            textFormat.TextAlignment = Vortice.DirectWrite.TextAlignment.Center;

            using var tempLayout = dwriteFactory.CreateTextLayout(inputElem, textFormat, float.MaxValue, float.MaxValue);
            var metrics = tempLayout.Metrics;
            using var textLayout = dwriteFactory.CreateTextLayout(inputElem, textFormat, metrics.Width, metrics.Height);

            var cColor = effectItem.Color;
            using var brush = devices.DeviceContext.CreateSolidColorBrush(
                new Vortice.Mathematics.Color(cColor.R / 255f, cColor.G / 255f, cColor.B / 255f, cColor.A / 255f), null);

            if (commandList != null) disposer.RemoveAndDispose(ref commandList);

            var dc = devices.DeviceContext;
            commandList = dc.CreateCommandList();
            disposer.Collect(commandList);

            var lineMetricsArr = new LineMetrics[1];
            textLayout.GetLineMetrics(lineMetricsArr, out int lineCount);
            float baseline = lineCount > 0 ? lineMetricsArr[0].Baseline : metrics.Height * 0.8f;

            var prevTarget = dc.Target;
            dc.Target = commandList;
            dc.BeginDraw();
            dc.Clear(new Color4(0, 0, 0, 0));
            // ベースライン固定によるY位置のずれを fontSize/3 で補正
            var origin = new Vector2(-metrics.Width / 2f, -baseline + fontSize / 3f);
            dc.DrawTextLayout(origin, textLayout, brush);
            dc.EndDraw();

            if (prevTarget != null) dc.Target = prevTarget;
            commandList.Close();

            var bounds = devices.DeviceContext.GetImageLocalBounds(commandList);
            var xOffset = -(bounds.Left + bounds.Right) / 2f;
            wrap.TransformMatrix = Matrix3x2.CreateTranslation(xOffset, 0f);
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

        public void ClearInput() { input = null; }
        public void SetInput(ID2D1Image? input) { this.input = input; }
        public void Dispose() { wrap?.SetInput(0, null, true); disposer.Dispose(); }
    }
}