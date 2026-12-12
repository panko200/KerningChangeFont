using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;
using DWriteFontStretch = Vortice.DirectWrite.FontStretch;
using DWriteFontStyle = Vortice.DirectWrite.FontStyle;
using DWriteFontWeight = Vortice.DirectWrite.FontWeight;
using MediaColor = System.Windows.Media.Color;
using YmmFont = YukkuriMovieMaker.Settings.Font;
using YmmFontSettings = YukkuriMovieMaker.Settings.FontSettings;
using YmmFontWeight = YukkuriMovieMaker.Settings.FontWeight;

namespace KerningChangeFont
{
    internal readonly record struct TimeSourceAndEffectPairLike(
        IItem TimeSource,
        object EffectItem);

    internal sealed class CustomFontRule(
        IReadOnlyList<SimpleKerningFilterSnapshot> filterChain,
        string fontName,
        MediaColor color,
        bool lockCharacterPosition) : IEquatable<CustomFontRule>
    {
        public IReadOnlyList<SimpleKerningFilterSnapshot> FilterChain { get; } = filterChain;
        public string FontName { get; } = fontName;
        public MediaColor Color { get; } = color;
        public bool LockCharacterPosition { get; } = lockCharacterPosition;

        public bool Equals(CustomFontRule? other)
        {
            if (ReferenceEquals(this, other))
                return true;
            if (other is null)
                return false;

            if (!string.Equals(FontName, other.FontName, StringComparison.Ordinal) ||
                Color != other.Color ||
                LockCharacterPosition != other.LockCharacterPosition ||
                FilterChain.Count != other.FilterChain.Count)
            {
                return false;
            }

            for (int i = 0; i < FilterChain.Count; i++)
            {
                if (!FilterChain[i].Equals(other.FilterChain[i]))
                    return false;
            }

            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as CustomFontRule);

        public override int GetHashCode() => HashCode.Combine(FilterChain.Count, FontName, Color, LockCharacterPosition);
    }

    internal sealed class CustomFontEvalState : IEquatable<CustomFontEvalState>
    {
        public IReadOnlyList<CustomFontRule> Rules { get; }
        public bool IsBold { get; }
        public bool IsItalic { get; }

        public CustomFontEvalState(IReadOnlyList<CustomFontRule> rules, bool isBold, bool isItalic)
        {
            Rules = rules;
            IsBold = isBold;
            IsItalic = isItalic;
        }

        public bool Equals(CustomFontEvalState? other)
        {
            if (ReferenceEquals(this, other))
                return true;
            if (other is null)
                return false;

            if (IsBold != other.IsBold ||
                IsItalic != other.IsItalic ||
                Rules.Count != other.Rules.Count)
            {
                return false;
            }

            for (int i = 0; i < Rules.Count; i++)
            {
                if (!Rules[i].Equals(other.Rules[i]))
                    return false;
            }

            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as CustomFontEvalState);

        public override int GetHashCode() => HashCode.Combine(Rules.Count, IsBold, IsItalic);
    }

    /// <summary>
    /// EffectedItemSource.Update / TextSource.Update / JimakuSource.Update の 3 箇所のみへ Harmony パッチを適用し、
    /// 簡易カーニングフォント変更（単体および簡易カーニング連携）を YMM4 ネイティブテキスト描画へ反映する。
    /// </summary>
    internal static class KerningFontPatches
    {
        public const int ExpectedPatchCount = 3;

        private sealed class SourceState
        {
            public CustomFontEvalState? LastAppliedState;
        }

        private sealed class EisCallFrame
        {
            public object? Source;
            public bool SourceUpdateHit;
        }

        private readonly record struct ClusterSnapshot(
            int Start,
            int Length,
            float Width,
            float LeadSpacing,
            float TrailSpacing);

        private static readonly ConditionalWeakTable<object, SourceState> SourceStates = new();
        private static readonly object PatchLock = new();

        [ThreadStatic]
        private static Stack<IReadOnlyList<TimeSourceAndEffectPairLike>?>? _parentEffectsStack;

        [ThreadStatic]
        private static Stack<EisCallFrame>? _eisFrameStack;

        [ThreadStatic]
        private static Stack<CustomFontEvalState?>? _activeStateStack;

        [ThreadStatic]
        private static IReadOnlyList<TimeSourceAndEffectPairLike>? _currentParentEffects;

        [ThreadStatic]
        private static CustomFontEvalState? _currentActiveState;

        private static Harmony? _harmony;

        private static bool _loggedPatchFailure;
        private static bool _loggedTextPrefixError;
        private static bool _loggedJimakuPrefixError;
        private static bool _loggedApplyPostLayoutError;

        private static long _eisUpdateHits;
        private static long _processorUpdateHits;
        private static long _lastEisHitsAtProcUpdate;
        private static long _lastWatchdogTickMs;
        private static int _watchdogAttempts;

        private static Type? _effectedItemSourceType;
        private static PropertyInfo? _effectedParentEffectsProp;
        private static PropertyInfo? _effectedSourceProp;

        private static Type? _pairType;
        private static PropertyInfo? _pairTimeSourceProp;
        private static PropertyInfo? _pairEffectItemProp;

        private static Type? _textSourceType;
        private static FieldInfo? _textItemField;
        private static FieldInfo? _textFactoryField;
        private static FieldInfo? _textDevicesField;
        private static FieldInfo? _textDisposerField;
        private static FieldInfo? _textFormatField;
        private static FieldInfo? _textLayoutField;
        private static FieldInfo? _textLayoutPosField;
        private static FieldInfo? _textLayoutDescField;
        private static FieldInfo? _textCustomBrushesField;

        private static Type? _jimakuSourceType;
        private static FieldInfo? _jimakuItemField;
        private static FieldInfo? _jimakuFpsField;
        private static FieldInfo? _jimakuFactoryField;
        private static FieldInfo? _jimakuDevicesField;
        private static FieldInfo? _jimakuDisposerField;
        private static FieldInfo? _jimakuFormatField;
        private static FieldInfo? _jimakuLayoutField;
        private static FieldInfo? _jimakuLayoutPosField;
        private static FieldInfo? _jimakuLayoutDescField;
        private static FieldInfo? _jimakuCustomBrushesField;

        private static Type? _textLayoutDescType;
        private static PropertyInfo? _tldTextProp;
        private static PropertyInfo? _tldFixedTextProp;
        private static PropertyInfo? _tldLineHeightProp;

        private static bool _applied;

        public static int PatchedCount { get; private set; }

        public static void Apply(Harmony harmony)
        {
            lock (PatchLock)
            {
                _harmony = harmony;
                if (_applied)
                    return;

                ResolveTypesAndMembers();
                PatchedCount = ApplyPatchesLocked(harmony);
                _applied = true;
                Debug.WriteLine($"[KerningChangeFont] Applied {PatchedCount}/{ExpectedPatchCount} Harmony patches.");
            }
        }

        private static IEnumerable<MethodBase?> EnumeratePatchTargets()
        {
            yield return _effectedItemSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            yield return _textSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            yield return _jimakuSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static int ApplyPatchesLocked(Harmony harmony)
        {
            int patched = 0;

            patched += PatchMethod(
                harmony,
                _effectedItemSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
                prefix: nameof(EffectedItemSource_Update_Prefix),
                finalizer: nameof(EffectedItemSource_Update_Finalizer));

            patched += PatchMethod(
                harmony,
                _textSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
                prefix: nameof(TextSource_Update_Prefix),
                transpiler: nameof(Source_Update_Transpiler),
                finalizer: nameof(Source_Update_Finalizer));

            patched += PatchMethod(
                harmony,
                _jimakuSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
                prefix: nameof(JimakuSource_Update_Prefix),
                transpiler: nameof(Source_Update_Transpiler),
                finalizer: nameof(Source_Update_Finalizer));

            return patched;
        }

        private static void ResolveTypesAndMembers()
        {
            _effectedItemSourceType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.EffectedItemSource, YukkuriMovieMaker");
            _effectedParentEffectsProp = _effectedItemSourceType?.GetProperty("ParentEffects", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _effectedSourceProp = _effectedItemSourceType?.GetProperty("Source", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            _pairType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.TimeSourceAndEffectPair, YukkuriMovieMaker");
            _pairTimeSourceProp = _pairType?.GetProperty("TimeSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _pairEffectItemProp = _pairType?.GetProperty("EffectItem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            _textSourceType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.TextSource, YukkuriMovieMaker");
            if (_textSourceType != null)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                _textItemField = _textSourceType.GetField("item", flags);
                _textFactoryField = _textSourceType.GetField("factory", flags);
                _textDevicesField = _textSourceType.GetField("devices", flags);
                _textDisposerField = _textSourceType.GetField("disposer", flags);
                _textFormatField = _textSourceType.GetField("textFormat", flags);
                _textLayoutField = _textSourceType.GetField("textLayout", flags);
                _textLayoutPosField = _textSourceType.GetField("textLayoutPosition", flags);
                _textLayoutDescField = _textSourceType.GetField("textLayoutDescription", flags);
                _textCustomBrushesField = _textSourceType.GetField("customTextBrushes", flags);
            }

            _jimakuSourceType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.JimakuSource, YukkuriMovieMaker");
            if (_jimakuSourceType != null)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                _jimakuItemField = _jimakuSourceType.GetField("item", flags);
                _jimakuFpsField = _jimakuSourceType.GetField("fps", flags);
                _jimakuFactoryField = _jimakuSourceType.GetField("factory", flags);
                _jimakuDevicesField = _jimakuSourceType.GetField("devices", flags);
                _jimakuDisposerField = _jimakuSourceType.GetField("disposer", flags);
                _jimakuFormatField = _jimakuSourceType.GetField("textFormat", flags);
                _jimakuLayoutField = _jimakuSourceType.GetField("textLayout", flags);
                _jimakuLayoutPosField = _jimakuSourceType.GetField("textLayoutPosition", flags);
                _jimakuLayoutDescField = _jimakuSourceType.GetField("textLayoutDescription", flags);
                _jimakuCustomBrushesField = _jimakuSourceType.GetField("customTextBrushes", flags);
            }

            _textLayoutDescType = AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.Text.TextLayoutDescription, YukkuriMovieMaker");
            if (_textLayoutDescType != null)
            {
                _tldTextProp = _textLayoutDescType.GetProperty("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _tldFixedTextProp = _textLayoutDescType.GetProperty("FixedText", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _tldLineHeightProp = _textLayoutDescType.GetProperty("LineHeight", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }
        }

        private static int PatchMethod(
            Harmony harmony,
            MethodBase? target,
            string? prefix = null,
            string? transpiler = null,
            string? finalizer = null)
        {
            if (target == null)
            {
                LogOnce(ref _loggedPatchFailure, $"[KerningChangeFont] Target method not found for {prefix ?? transpiler ?? finalizer}");
                return 0;
            }

            try
            {
                HarmonyMethod? pre = prefix != null
                    ? new HarmonyMethod(typeof(KerningFontPatches).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic))
                    : null;
                HarmonyMethod? trans = transpiler != null
                    ? new HarmonyMethod(typeof(KerningFontPatches).GetMethod(transpiler, BindingFlags.Static | BindingFlags.NonPublic))
                    : null;
                HarmonyMethod? fin = finalizer != null
                    ? new HarmonyMethod(typeof(KerningFontPatches).GetMethod(finalizer, BindingFlags.Static | BindingFlags.NonPublic))
                    : null;

                harmony.Patch(target, prefix: pre, transpiler: trans, finalizer: fin);
                return 1;
            }
            catch (Exception ex)
            {
                LogOnce(ref _loggedPatchFailure, $"[KerningChangeFont] Patch failed on {target.DeclaringType?.Name}.{target.Name}", ex);
                return 0;
            }
        }

        // ── EffectedItemSource.Update ─────────────────────────────────────────────────

        private static object? SafeGetProperty(PropertyInfo? prop, object instance)
        {
            if (prop == null)
                return null;
            try
            {
                return prop.GetValue(instance);
            }
            catch
            {
                return null;
            }
        }

        private static void EffectedItemSource_Update_Prefix(object __instance)
        {
            Interlocked.Increment(ref _eisUpdateHits);
            (_eisFrameStack ??= new Stack<EisCallFrame>()).Push(new EisCallFrame
            {
                Source = SafeGetProperty(_effectedSourceProp, __instance),
                SourceUpdateHit = false
            });
            (_parentEffectsStack ??= new Stack<IReadOnlyList<TimeSourceAndEffectPairLike>?>()).Push(_currentParentEffects);
            try
            {
                if (_effectedParentEffectsProp?.GetValue(__instance) is IEnumerable parentEffects &&
                    _pairTimeSourceProp != null &&
                    _pairEffectItemProp != null)
                {
                    var list = new List<TimeSourceAndEffectPairLike>();
                    foreach (object? pair in parentEffects)
                    {
                        if (pair == null)
                            continue;
                        if (_pairTimeSourceProp.GetValue(pair) is IItem ts &&
                            _pairEffectItemProp.GetValue(pair) is object eff)
                        {
                            list.Add(new TimeSourceAndEffectPairLike(ts, eff));
                        }
                    }
                    _currentParentEffects = list.Count > 0 ? list : null;
                }
                else
                {
                    _currentParentEffects = null;
                }
            }
            catch
            {
                _currentParentEffects = null;
            }
        }

        private static void EffectedItemSource_Update_Finalizer()
        {
            if (_eisFrameStack != null && _eisFrameStack.Count > 0)
                _eisFrameStack.Pop();

            _currentParentEffects = _parentEffectsStack != null && _parentEffectsStack.Count > 0
                ? _parentEffectsStack.Pop()
                : null;
        }

        // ── Watchdog ──────────────────────────────────────────────────────────────────

        internal static void OnPassThroughProcessorUpdate(CustomFontEffect effect, EffectDescription desc)
        {
            long procHits = Interlocked.Increment(ref _processorUpdateHits);
            EisCallFrame? frame = _eisFrameStack != null && _eisFrameStack.Count > 0 ? _eisFrameStack.Peek() : null;

            if (!effect.IsEnabled)
                return;

            long eisHits = Interlocked.Read(ref _eisUpdateHits);
            long prevEisHits = Interlocked.Exchange(ref _lastEisHitsAtProcUpdate, eisHits);

            if (frame != null &&
                frame.Source != null &&
                (frame.Source.GetType() == _textSourceType || frame.Source.GetType() == _jimakuSourceType) &&
                !frame.SourceUpdateHit)
            {
                TrySelfHealPatches($"Source.Update bypassed inside EffectedItemSource.Update (src={frame.Source.GetType().Name})");
            }
            else if (frame == null && procHits >= 2 && eisHits == prevEisHits)
            {
                TrySelfHealPatches($"EffectedItemSource.Update bypassed (frame==null, eisHits={eisHits}, procHits={procHits})");
            }
        }

        private static void TrySelfHealPatches(string reason)
        {
            long now = Environment.TickCount64;
            lock (PatchLock)
            {
                if (_watchdogAttempts >= 5 || now - _lastWatchdogTickMs < 2000)
                    return;

                _lastWatchdogTickMs = now;
                _watchdogAttempts++;

                try
                {
                    Harmony harmony = _harmony ?? Main.HarmonyInstance ?? new Harmony(Main.HarmonyId);
                    _harmony = harmony;
                    ResolveTypesAndMembers();

                    foreach (MethodBase? target in EnumeratePatchTargets())
                    {
                        if (target == null)
                            continue;
                        try
                        {
                            harmony.Unpatch(target, HarmonyPatchType.All, Main.HarmonyId);
                        }
                        catch
                        {
                        }
                    }

                    PatchedCount = ApplyPatchesLocked(harmony);
                    string msg = $"[KerningChangeFont] Watchdog re-applied patches (attempt={_watchdogAttempts}, reason={reason}, patched={PatchedCount}/{ExpectedPatchCount})";
                    Debug.WriteLine(msg);
                    try
                    {
                        Log.Default.Write(msg);
                    }
                    catch
                    {
                    }
                }
                catch (Exception ex)
                {
                    string errMsg = $"[KerningChangeFont] Watchdog re-patch failed: {ex.Message}";
                    Debug.WriteLine(errMsg);
                    try
                    {
                        Log.Default.Write(errMsg, ex);
                    }
                    catch
                    {
                    }
                }
            }
        }

        // ── TextSource / JimakuSource Update ──────────────────────────────────────────

        private static void EnterSourceUpdateContext()
        {
            if (_eisFrameStack != null && _eisFrameStack.Count > 0)
                _eisFrameStack.Peek().SourceUpdateHit = true;

            (_activeStateStack ??= new Stack<CustomFontEvalState?>()).Push(_currentActiveState);
        }

        private static void TextSource_Update_Prefix(
            object __instance,
            TimelineItemSourceDescription __0)
        {
            EnterSourceUpdateContext();

            try
            {
                if (_textItemField?.GetValue(__instance) is not TextItem item)
                {
                    _currentActiveState = null;
                    return;
                }

                int fps = __0.FPS;
                long frame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.ItemPosition.Time, fps);
                long timelineFrame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.TimelinePosition.Time, fps);

                CustomFontEvalState? currentState = EvaluateEffectState(
                    item.VideoEffects,
                    frame,
                    item.Length,
                    timelineFrame,
                    fps,
                    item.Bold,
                    item.Italic);

                InvalidateFormatIfChanged(__instance, currentState, _textDisposerField, _textFormatField);
                _currentActiveState = currentState;
            }
            catch (Exception ex)
            {
                LogOnce(ref _loggedTextPrefixError, "[KerningChangeFont] TextSource Prefix error", ex);
                _currentActiveState = null;
            }
        }

        private static void JimakuSource_Update_Prefix(
            object __instance,
            TimelineItemSourceDescription __0)
        {
            EnterSourceUpdateContext();

            try
            {
                if (_jimakuItemField?.GetValue(__instance) is not VoiceItem item)
                {
                    _currentActiveState = null;
                    return;
                }

                if (item.JimakuVisibility == JimakuVisibility.Hidden ||
                    item.Character == null ||
                    (item.JimakuVisibility == JimakuVisibility.UseCharacterSetting && !item.Character.IsJimakuVisible))
                {
                    _currentActiveState = null;
                    return;
                }

                int fps = _jimakuFpsField?.GetValue(__instance) is int f && f > 0 ? f : __0.FPS;
                long frame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.ItemPosition.Time, fps);
                long timelineFrame = YukkuriMovieMaker.Commons.FrameTime.TimeToFrame(__0.TimelinePosition.Time, fps);
                bool isCustom = item.JimakuVisibility == JimakuVisibility.Custom;

                bool isBold = isCustom ? item.Bold : item.Character.Bold;
                bool isItalic = isCustom ? item.Italic : item.Character.Italic;
                ImmutableList<IVideoEffect> videoEffects = ((IVideoItem)item).VideoEffects;

                CustomFontEvalState? currentState = EvaluateEffectState(
                    videoEffects,
                    frame,
                    item.Length,
                    timelineFrame,
                    fps,
                    isBold,
                    isItalic);

                InvalidateFormatIfChanged(__instance, currentState, _jimakuDisposerField, _jimakuFormatField);
                _currentActiveState = currentState;
            }
            catch (Exception ex)
            {
                LogOnce(ref _loggedJimakuPrefixError, "[KerningChangeFont] JimakuSource Prefix error", ex);
                _currentActiveState = null;
            }
        }

        private static void Source_Update_Finalizer()
        {
            _currentActiveState = _activeStateStack != null && _activeStateStack.Count > 0
                ? _activeStateStack.Pop()
                : null;
        }

        private static IEnumerable<CodeInstruction> Source_Update_Transpiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            MethodInfo onAfterUpdateResource = typeof(KerningFontPatches).GetMethod(
                nameof(OnAfterUpdateResource),
                BindingFlags.Static | BindingFlags.NonPublic)!;

            int injected = 0;

            foreach (CodeInstruction code in instructions)
            {
                yield return code;

                if ((code.opcode == OpCodes.Call || code.opcode == OpCodes.Callvirt) &&
                    code.operand is MethodInfo mi &&
                    mi.Name == "UpdateResource" &&
                    mi.ReturnType == typeof(bool) &&
                    (mi.DeclaringType == _textSourceType || mi.DeclaringType == _jimakuSourceType))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, onAfterUpdateResource);
                    injected++;
                }
            }

            if (injected != 1)
            {
                LogOnce(
                    ref _loggedPatchFailure,
                    $"[KerningChangeFont] Transpiler injected {injected} UpdateResource hooks (expected 1) on {original.DeclaringType?.Name}.{original.Name}");
            }
        }

        private static bool OnAfterUpdateResource(bool updated, object sourceInstance)
        {
            if (!updated)
                return false;

            CustomFontEvalState? state = _currentActiveState;
            if (state == null || state.Rules.Count == 0)
                return true;

            Type sourceType = sourceInstance.GetType();
            FieldInfo? factoryField;
            FieldInfo? devicesField;
            FieldInfo? disposerField;
            FieldInfo? formatField;
            FieldInfo? layoutField;
            FieldInfo? layoutPosField;
            FieldInfo? layoutDescField;
            FieldInfo? customBrushesField;

            if (sourceType == _textSourceType)
            {
                factoryField = _textFactoryField;
                devicesField = _textDevicesField;
                disposerField = _textDisposerField;
                formatField = _textFormatField;
                layoutField = _textLayoutField;
                layoutPosField = _textLayoutPosField;
                layoutDescField = _textLayoutDescField;
                customBrushesField = _textCustomBrushesField;
            }
            else if (sourceType == _jimakuSourceType)
            {
                factoryField = _jimakuFactoryField;
                devicesField = _jimakuDevicesField;
                disposerField = _jimakuDisposerField;
                formatField = _jimakuFormatField;
                layoutField = _jimakuLayoutField;
                layoutPosField = _jimakuLayoutPosField;
                layoutDescField = _jimakuLayoutDescField;
                customBrushesField = _jimakuCustomBrushesField;
            }
            else
            {
                return true;
            }

            ApplyToSourceLayout(
                sourceInstance,
                state,
                factoryField,
                devicesField,
                disposerField,
                formatField,
                layoutField,
                layoutPosField,
                layoutDescField,
                customBrushesField);

            return true;
        }

        // ── 評価・レイアウト反映 ─────────────────────────────────────────────────────

        private static CustomFontEvalState? EvaluateEffectState(
            IReadOnlyList<IVideoEffect> itemEffects,
            long itemFrame,
            int itemLength,
            long timelineFrame,
            int fps,
            bool isBold,
            bool isItalic)
        {
            var rules = new List<CustomFontRule>();

            ProcessEffectList(itemEffects, itemFrame, itemLength, fps, rules);

            IReadOnlyList<TimeSourceAndEffectPairLike>? parentEffects = _currentParentEffects;
            if (parentEffects != null)
            {
                foreach (TimeSourceAndEffectPairLike pair in parentEffects)
                {
                    if (pair.EffectItem is not IVideoEffect eff || !eff.IsEnabled)
                        continue;

                    long pFrame = timelineFrame - pair.TimeSource.Frame;
                    long pLength = pair.TimeSource.Length;
                    ProcessSingleTopLevelEffect(eff, pFrame, pLength, fps, rules);
                }
            }

            return rules.Count > 0 ? new CustomFontEvalState(rules, isBold, isItalic) : null;
        }

        private static void ProcessEffectList(
            IReadOnlyList<IVideoEffect> effects,
            long evalFrame,
            long evalLength,
            int fps,
            List<CustomFontRule> rules)
        {
            foreach (IVideoEffect eff in effects)
            {
                if (!eff.IsEnabled)
                    continue;

                ProcessSingleTopLevelEffect(eff, evalFrame, evalLength, fps, rules);
            }
        }

        private static void ProcessSingleTopLevelEffect(
            IVideoEffect eff,
            long evalFrame,
            long evalLength,
            int fps,
            List<CustomFontRule> rules)
        {
            if (eff is CustomFontEffect cfe)
            {
                rules.Add(BuildRule(cfe, Array.Empty<SimpleKerningFilterSnapshot>(), evalFrame, evalLength, fps));
                return;
            }

            if (SimpleKerningMatcher.TryExtractFilterAndEffects(eff, out SimpleKerningFilterSnapshot? filter, out IReadOnlyList<IVideoEffect> childEffects) &&
                filter != null)
            {
                var chain = new List<SimpleKerningFilterSnapshot> { filter };
                CollectNestedRules(childEffects, evalFrame, evalLength, fps, chain, rules);
            }
        }

        private static void CollectNestedRules(
            IReadOnlyList<IVideoEffect> effects,
            long evalFrame,
            long evalLength,
            int fps,
            List<SimpleKerningFilterSnapshot> filterChain,
            List<CustomFontRule> rules)
        {
            foreach (IVideoEffect child in effects)
            {
                if (!child.IsEnabled)
                    continue;

                if (child is CustomFontEffect cfe)
                {
                    rules.Add(BuildRule(cfe, filterChain.ToArray(), evalFrame, evalLength, fps));
                }
                else if (SimpleKerningMatcher.TryExtractFilterAndEffects(child, out SimpleKerningFilterSnapshot? nestedFilter, out IReadOnlyList<IVideoEffect> nestedChildren) &&
                         nestedFilter != null)
                {
                    filterChain.Add(nestedFilter);
                    CollectNestedRules(nestedChildren, evalFrame, evalLength, fps, filterChain, rules);
                    filterChain.RemoveAt(filterChain.Count - 1);
                }
            }
        }

        private static CustomFontRule BuildRule(
            CustomFontEffect cfe,
            IReadOnlyList<SimpleKerningFilterSnapshot> filterChain,
            long evalFrame,
            long evalLength,
            int fps)
        {
            string targetFont = ResolveTargetFontName(cfe, evalFrame, evalLength, fps);
            return new CustomFontRule(filterChain, targetFont, cfe.Color, cfe.LockCharacterPosition);
        }

        private static string ResolveTargetFontName(
            CustomFontEffect cfe,
            long evalFrame,
            long evalLength,
            int fps)
        {
            if (!cfe.IsRandomFont)
                return string.IsNullOrEmpty(cfe.Font) ? "メイリオ" : cfe.Font;

            try
            {
                double intervalSec = cfe.Interval.GetValue(evalFrame, evalLength, fps);
                int intervalFrames = (int)Math.Round(intervalSec * fps);
                int section = intervalFrames <= 0 ? (int)evalFrame : (int)(evalFrame / intervalFrames);
                int seed = cfe.RandomSeed == 0
                    ? new Random(section).Next()
                    : MixSeed(section, cfe.RandomSeed);
                var rand = new Random(seed);

                YmmFont[] available = GetAllYmmFonts();
                if (available.Length > 0)
                    return available[rand.Next(available.Length)].FontName;
            }
            catch
            {
            }

            return string.IsNullOrEmpty(cfe.Font) ? "メイリオ" : cfe.Font;
        }

        private static int MixSeed(int section, int randomSeed)
        {
            unchecked
            {
                uint h = (uint)section;
                h ^= (uint)randomSeed * 0x9E3779B9u;
                h ^= h >> 16;
                h *= 0x85EBCA6Bu;
                h ^= h >> 13;
                h *= 0xC2B2AE35u;
                h ^= h >> 16;
                return (int)(h & 0x7FFFFFFFu);
            }
        }

        private static YmmFont[] GetAllYmmFonts()
        {
            try
            {
                YmmFontSettings? settings = SettingsBase<YmmFontSettings>.Default;
                if (settings == null)
                    return Array.Empty<YmmFont>();

                return settings.SystemFonts
                    .Concat(settings.CustomFonts)
                    .Where(f => !string.IsNullOrEmpty(f.FontName))
                    .ToArray();
            }
            catch
            {
                return Array.Empty<YmmFont>();
            }
        }

        private static YmmFont? FindYmmFont(string fontName)
        {
            if (string.IsNullOrEmpty(fontName))
                return null;

            try
            {
                YmmFontSettings? settings = SettingsBase<YmmFontSettings>.Default;
                if (settings == null)
                    return null;

                return settings.SystemFonts
                    .Concat(settings.CustomFonts)
                    .FirstOrDefault(f => string.Equals(f.FontName, fontName, StringComparison.Ordinal));
            }
            catch
            {
                return null;
            }
        }

        private static void InvalidateFormatIfChanged(
            object sourceInstance,
            CustomFontEvalState? currentState,
            FieldInfo? disposerField,
            FieldInfo? formatField)
        {
            SourceState sourceState = SourceStates.GetOrCreateValue(sourceInstance);
            if (Equals(sourceState.LastAppliedState, currentState))
                return;

            sourceState.LastAppliedState = currentState;

            if (formatField == null)
                return;

            if (formatField.GetValue(sourceInstance) is IDWriteTextFormat oldFormat)
            {
                IDWriteTextFormat? disposeTarget = oldFormat;
                if (disposerField?.GetValue(sourceInstance) is DisposeCollector disposer)
                {
                    disposer.RemoveAndDispose(ref disposeTarget);
                }
                else
                {
                    disposeTarget.Dispose();
                }
                formatField.SetValue(sourceInstance, null);
            }
        }

        private static void ApplyToSourceLayout(
            object sourceInstance,
            CustomFontEvalState state,
            FieldInfo? factoryField,
            FieldInfo? devicesField,
            FieldInfo? disposerField,
            FieldInfo? formatField,
            FieldInfo? layoutField,
            FieldInfo? layoutPosField,
            FieldInfo? layoutDescField,
            FieldInfo? customBrushesField)
        {
            try
            {
                if (formatField?.GetValue(sourceInstance) is not IDWriteTextFormat textFormat ||
                    layoutField?.GetValue(sourceInstance) is not IDWriteTextLayout textLayout)
                {
                    return;
                }

                object? layoutDesc = layoutDescField?.GetValue(sourceInstance);
                if (layoutDesc == null)
                    return;

                string cleanText = _tldTextProp?.GetValue(layoutDesc) as string ?? string.Empty;
                string fixedText = _tldFixedTextProp?.GetValue(layoutDesc) as string ?? string.Empty;
                double lineHeight = _tldLineHeightProp?.GetValue(layoutDesc) is double lh ? lh : 100.0;
                if (string.IsNullOrEmpty(fixedText))
                    return;

                var devices = devicesField?.GetValue(sourceInstance) as IGraphicsDevicesAndContext;
                var disposer = disposerField?.GetValue(sourceInstance) as DisposeCollector;
                var customBrushes = customBrushesField?.GetValue(sourceInstance) as Dictionary<MediaColor, ID2D1SolidColorBrush>;

                // 1. フォント変更前の基準メトリクスをスナップショット
                PointF origPos = layoutPosField?.GetValue(sourceInstance) is PointF p ? p : default;
                LineMetrics[] origLines = textLayout.LineMetrics;
                List<ClusterSnapshot>? origClusters = null;
                bool[] lockedPositions = new bool[fixedText.Length];
                bool anyMatched = false;

                using IDWriteTextLayout1 layout1 = textLayout.QueryInterface<IDWriteTextLayout1>();

                if (state.Rules.Any(r => r.LockCharacterPosition))
                {
                    origClusters = SnapshotClusters(textLayout, layout1, fixedText);
                }

                IDWriteFactory6? factory6 = null;
                IDWriteFontCollection2? wssCollection = null;
                try
                {
                    factory6 = factoryField?.GetValue(sourceInstance) is IDWriteFactory sourceFactory
                        ? sourceFactory.QueryInterface<IDWriteFactory6>()
                        : DWrite.DWriteCreateFactory<IDWriteFactory6>();
                    wssCollection = factory6.GetSystemFontCollection(false, FontFamilyModel.WeightStretchStyle);
                }
                catch
                {
                    wssCollection?.Dispose();
                    wssCollection = null;
                    factory6?.Dispose();
                    factory6 = null;
                }
                using var factory6Scope = factory6;
                using var wssCollectionScope = wssCollection;

                // 2. 各ルールのフォント・文字色をネイティブ TextLayout へ適用
                foreach (CustomFontRule rule in state.Rules)
                {
                    List<TextRange> ranges = rule.FilterChain.Count == 0
                        ? [new TextRange(0, fixedText.Length)]
                        : SimpleKerningMatcher.ComputeMatchedRanges(cleanText, fixedText, rule.FilterChain);

                    if (ranges.Count == 0)
                        continue;

                    anyMatched = true;

                    YmmFont? fontInfo = FindYmmFont(rule.FontName);
                    string canonicalName = fontInfo?.CanonicalFontName ?? rule.FontName;
                    DWriteFontWeight weight = fontInfo != null
                        ? (!state.IsBold || fontInfo.CanonicalFontWeight >= YmmFontWeight.Bold
                            ? (DWriteFontWeight)fontInfo.CanonicalFontWeight
                            : DWriteFontWeight.Bold)
                        : (state.IsBold ? DWriteFontWeight.Bold : DWriteFontWeight.Normal);
                    DWriteFontStyle fontStyle = state.IsItalic
                        ? DWriteFontStyle.Italic
                        : (DWriteFontStyle)(fontInfo?.CanonicalFontStyle ?? YukkuriMovieMaker.Settings.FontStyle.Normal);
                    DWriteFontStretch stretch = (DWriteFontStretch)(fontInfo?.CanonicalFontStretch ?? YukkuriMovieMaker.Settings.FontStretch.Normal);

                    ID2D1SolidColorBrush? brush = GetOrCreateBrush(rule.Color, devices, disposer, customBrushes);

                    foreach (TextRange range in ranges)
                    {
                        if (range.Length <= 0 || range.StartPosition < 0 || range.StartPosition + range.Length > fixedText.Length)
                            continue;

                        if (wssCollectionScope != null)
                            textLayout.SetFontCollection(wssCollectionScope, range);

                        textLayout.SetFontWeight(weight, range);
                        textLayout.SetFontStyle(fontStyle, range);
                        textLayout.SetFontStretch(stretch, range);
                        textLayout.SetFontFamilyName(canonicalName, range);

                        if (brush != null)
                            textLayout.SetDrawingEffect(brush, range);

                        int end = Math.Min(fixedText.Length, range.StartPosition + range.Length);
                        for (int pos = range.StartPosition; pos < end; pos++)
                        {
                            lockedPositions[pos] = rule.LockCharacterPosition;
                        }
                    }
                }

                if (!anyMatched)
                    return;

                bool anyLocked = lockedPositions.Any(static b => b);

                if (anyLocked && origClusters != null)
                {
                    // 3a. 文字位置固定 ON: ベースラインと各文字スロット幅を元のレイアウトに一致させる
                    bool adjustedPos = false;
                    if (origLines.Length > 0)
                    {
                        if (AreLinesUniform(origLines))
                        {
                            textLayout.SetLineSpacing(LineSpacingMethod.Uniform, origLines[0].Height, origLines[0].Baseline);
                        }
                        else
                        {
                            LineMetrics[] newLines = textLayout.LineMetrics;
                            if (newLines.Length > 0)
                            {
                                float baselineDiff = origLines[0].Baseline - newLines[0].Baseline;
                                origPos = textFormat.ReadingDirection == ReadingDirection.TopToBottom
                                    ? new PointF(origPos.X - baselineDiff, origPos.Y)
                                    : new PointF(origPos.X, origPos.Y + baselineDiff);
                                adjustedPos = true;
                            }
                        }
                    }

                    ClusterMetrics[] newClusters = ReadClusterMetrics(textLayout);
                    var newClusterRanges = BuildClusterRanges(newClusters);

                    foreach (ClusterSnapshot orig in origClusters)
                    {
                        if (orig.Length <= 0 || orig.Start >= fixedText.Length)
                            continue;

                        // \u200B や改行クラスタは幅補正しない
                        char ch = fixedText[orig.Start];
                        if (ch == '\u200B' || ch == '\r' || ch == '\n')
                            continue;

                        if (!lockedPositions[orig.Start])
                            continue;

                        float newWidth = SumNewWidthInRange(newClusterRanges, orig.Start, orig.Start + orig.Length);
                        float delta = orig.Width - newWidth;
                        if (Math.Abs(delta) > 0.01f)
                        {
                            float half = delta * 0.5f;
                            layout1.SetCharacterSpacing(
                                orig.LeadSpacing + half,
                                orig.TrailSpacing + half,
                                0f,
                                new TextRange(orig.Start, orig.Length));
                        }
                    }

                    if (adjustedPos && layoutPosField != null)
                    {
                        layoutPosField.SetValue(sourceInstance, origPos);
                    }
                }
                else
                {
                    // 3b. 文字位置固定 OFF: 変更後フォントの自然な文字幅で位置を再計算
                    PointF? updatedPos = RecalculateLayoutPosition(textLayout, textFormat, lineHeight);
                    if (updatedPos.HasValue && layoutPosField != null)
                    {
                        layoutPosField.SetValue(sourceInstance, updatedPos.Value);
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce(ref _loggedApplyPostLayoutError, "[KerningChangeFont] ApplyToSourceLayout error", ex);
            }
        }

        private static List<ClusterSnapshot> SnapshotClusters(
            IDWriteTextLayout textLayout,
            IDWriteTextLayout1 layout1,
            string fixedText)
        {
            ClusterMetrics[] raw = ReadClusterMetrics(textLayout);
            var list = new List<ClusterSnapshot>(raw.Length);
            int pos = 0;

            foreach (ClusterMetrics c in raw)
            {
                int len = c.Length;
                float lead = 0f;
                float trail = 0f;

                if (len > 0 && pos < fixedText.Length && !c.IsNewline && fixedText[pos] != '\u200B')
                {
                    layout1.GetCharacterSpacing(pos, out lead, out trail, out _, out _);
                }

                list.Add(new ClusterSnapshot(pos, len, c.Width, lead, trail));
                pos += len;
            }

            return list;
        }

        private static ClusterMetrics[] ReadClusterMetrics(IDWriteTextLayout textLayout)
        {
            textLayout.GetClusterMetrics(null!, out int count);
            if (count <= 0)
                return Array.Empty<ClusterMetrics>();

            var arr = new ClusterMetrics[count];
            textLayout.GetClusterMetrics(arr, out _);
            return arr;
        }

        private static List<(int Start, int End, float Width)> BuildClusterRanges(ClusterMetrics[] clusters)
        {
            var list = new List<(int, int, float)>(clusters.Length);
            int pos = 0;
            foreach (ClusterMetrics c in clusters)
            {
                int next = pos + c.Length;
                list.Add((pos, next, c.Width));
                pos = next;
            }
            return list;
        }

        private static float SumNewWidthInRange(List<(int Start, int End, float Width)> newRanges, int start, int end)
        {
            float sum = 0f;
            for (int i = 0; i < newRanges.Count; i++)
            {
                (int cs, _, float cw) = newRanges[i];
                if (cs >= end)
                    break;
                if (cs >= start)
                    sum += cw;
            }
            return sum;
        }

        private static bool AreLinesUniform(LineMetrics[] lines)
        {
            if (lines.Length <= 1)
                return true;

            float h0 = lines[0].Height;
            float b0 = lines[0].Baseline;
            for (int i = 1; i < lines.Length; i++)
            {
                if (Math.Abs(lines[i].Height - h0) > 0.5f || Math.Abs(lines[i].Baseline - b0) > 0.5f)
                    return false;
            }
            return true;
        }

        private static ID2D1SolidColorBrush? GetOrCreateBrush(
            MediaColor color,
            IGraphicsDevicesAndContext? devices,
            DisposeCollector? disposer,
            Dictionary<MediaColor, ID2D1SolidColorBrush>? customBrushes)
        {
            if (devices == null || disposer == null)
                return null;

            if (customBrushes != null && customBrushes.TryGetValue(color, out ID2D1SolidColorBrush? cached))
                return cached;

            var brush = devices.DeviceContext.CreateSolidColorBrush(
                new Color4(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f));
            disposer.Collect((IDisposable)brush);
            customBrushes?.Add(color, brush);
            return brush;
        }

        private static PointF? RecalculateLayoutPosition(
            IDWriteTextLayout textLayout,
            IDWriteTextFormat textFormat,
            double lineHeight)
        {
            using IDWriteTextLayout3 layout3 = textLayout.QueryInterface<IDWriteTextLayout3>();

            layout3.SetLineSpacing(LineSpacingMethod.Default, 0f, 0f);
            LineMetrics[] metrics1 = layout3.LineMetrics;
            if (metrics1.Length == 0)
                return null;

            LineMetrics lineMetric1 = metrics1[0];
            float baselineRatio = lineMetric1.Height == 0f ? 0f : lineMetric1.Baseline / lineMetric1.Height;
            layout3.SetLineSpacing(
                LineSpacingMethod.Proportional,
                (float)lineHeight / 100f,
                (float)lineHeight / 100f * baselineRatio);

            LineMetrics[] metrics2 = layout3.LineMetrics;
            if (metrics2.Length == 0)
                return null;

            LineMetrics lineMetric2 = metrics2[0];
            float yOffset = textFormat.ParagraphAlignment switch
            {
                ParagraphAlignment.Near => lineMetric1.Baseline - lineMetric2.Baseline,
                ParagraphAlignment.Center =>
                    -(lineMetric1.Height - lineMetric1.Baseline) + lineMetric1.Height / 2f
                    - (-(lineMetric2.Height - lineMetric2.Baseline) + lineMetric2.Height / 2f),
                _ => (lineMetric2.Height - lineMetric2.Baseline) - (lineMetric1.Height - lineMetric1.Baseline),
            };

            if (textFormat.ReadingDirection == ReadingDirection.LeftToRight)
            {
                float layoutWidth = layout3.Metrics.LayoutWidth;
                float x = textFormat.TextAlignment switch
                {
                    TextAlignment.Leading => 0f,
                    TextAlignment.Trailing => -layoutWidth,
                    TextAlignment.Center => -layoutWidth / 2f,
                    _ => 0f,
                };
                return new PointF(x, yOffset);
            }
            else
            {
                float layoutHeight = layout3.Metrics.LayoutHeight;
                float y = textFormat.TextAlignment switch
                {
                    TextAlignment.Leading => 0f,
                    TextAlignment.Trailing => -layoutHeight,
                    TextAlignment.Center => -layoutHeight / 2f,
                    _ => 0f,
                };
                return new PointF(-yOffset, y);
            }
        }

        private static void LogOnce(ref bool flag, string message, Exception? ex = null)
        {
            if (flag)
                return;
            flag = true;

            Debug.WriteLine(ex != null ? $"{message}: {ex}" : message);
            try
            {
                if (ex != null)
                    Log.Default.Write(message, ex);
                else
                    Log.Default.Write(message);
            }
            catch
            {
            }
        }
    }
}
