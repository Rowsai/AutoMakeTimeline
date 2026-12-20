using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.Text;
using FFXIVClientStructs.STD;
using Lumina.Text.ReadOnly;
using NativeFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace AutoMakeTimeline;

// Read the game's tooltip source and format its SeString macros without opening or
// changing ActionDetail. Native calls are restricted to the framework thread.
internal sealed unsafe class GameTooltipText(IFramework framework, IPluginLog log, ISeStringEvaluator evaluator)
{
    private readonly ConcurrentDictionary<(string Sheet, uint Row, uint Column), (string Text, long At)> cache = new();
    private bool reported;
    private readonly ConcurrentDictionary<string, string> resolvedRsv = new(StringComparer.Ordinal);

    public string ResolveRsv(string text)
    {
        if (!StatusText.Unresolved(text)) return text;
        if (resolvedRsv.TryGetValue(text, out var known)) return known;
        if (!framework.IsInFrameworkUpdateThread) return text;
        try
        {
            var world = LayoutWorld.Instance();
            if (world == null) return text;
            var resolved = world->ResolveRsvString(text);
            if (resolved.Value == null) return text;
            var value = new ReadOnlySeStringSpan(resolved.Value).ExtractText();
            if (string.IsNullOrWhiteSpace(value) || StatusText.Unresolved(value)) return text;
            resolvedRsv[text] = value;
            return value;
        }
        catch (Exception ex) { Report(ex); return text; }
    }

    public string ReadActionTips(uint id, uint job, ReadOnlySeString japanese)
    {
        var key = ("ActionTipsLv100", id, job);
        var now = Environment.TickCount64;
        if (cache.TryGetValue(key, out var known) &&
            (known.At == long.MaxValue || now - known.At < 1000)) return known.Text;
        // The managed evaluator supplies the same explicitly bound Lv100 context when
        // the native sheet is not ready. ExtractText alone drops conditional branches.
        var macro = ActionTipContext.AtLevel100(japanese.ToMacroString(), job);
        string fallback;
        try { fallback = evaluator.EvaluateMacroString(macro, language: Dalamud.Game.ClientLanguage.Japanese).ExtractText(); }
        catch (Exception ex)
        {
            Report(ex);
            // A broken managed macro must not skip the independent native path.
            fallback = japanese.ExtractText();
        }
        if (!framework.IsInFrameworkUpdateThread) { cache[key] = (fallback, now); return fallback; }
        var stable = false;
        try
        {
            var game = NativeFramework.Instance();
            var text = RaptureTextModule.Instance();
            if (game != null && game->ExdModule != null && text != null)
            {
                var sheet = game->ExdModule->GetSheetByName("ActionTransient");
                var row = sheet == null ? null : game->ExdModule->GetRowBySheetAndRowId(sheet, id);
                if (row != null)
                {
                    var raw = row->GetColumnString(0);
                    if (raw.Value != null)
                    {
                        var bound = ReadOnlySeString.FromMacroString(ActionTipContext.AtLevel100(new ReadOnlySeStringSpan(raw.Value).ToMacroString(), job));
                        var input = new Utf8String((ReadOnlySpan<byte>)bound);
                        var output = new Utf8String();
                        var parameters = new StdDeque<TextParameter>();
                        try
                        {
                            if (text->FormatString(input.StringPtr, &parameters, &output))
                            {
                                var formatted = new ReadOnlySeStringSpan(output.AsSpan()).ExtractText();
                                // Japanese parsing/display is independent of the current client's locale.
                                if (ActionTipContext.CanUseNative(fallback, formatted))
                                {
                                    fallback = formatted;
                                    // Runtime-only macro parameters (e.g. content-specific
                                    // ranks) and unsettled RSV must still be refreshed.
                                    stable = !macro.Contains("gnum") && !StatusText.Unresolved(macro);
                                }
                            }
                        }
                        finally { input.Dtor(); output.Dtor(); }
                    }
                }
            }
        }
        catch (Exception ex) { Report(ex); }
        cache[key] = (fallback, stable ? long.MaxValue : now);
        return fallback;
    }

    public string Read(string sheetName, uint rowId, uint column, string fallback)
    {
        if (!framework.IsInFrameworkUpdateThread) return fallback;
        var key = (sheetName, rowId, column);
        var now = Environment.TickCount64;
        if (cache.TryGetValue(key, out var saved) && now - saved.At < 1000) return saved.Text;
        try
        {
            var game = NativeFramework.Instance();
            var text = RaptureTextModule.Instance();
            if (game == null || game->ExdModule == null || text == null) return ResolveRsv(fallback);
            var sheet = game->ExdModule->GetSheetByName(sheetName);
            if (sheet == null) return ResolveRsv(fallback);
            // A private output and empty parameter deque avoid changing the visible tooltip.
            var output = new Utf8String();
            var parameters = new StdDeque<TextParameter>();
            try
            {
                text->FormatSheetValue(sheet, (int)rowId, (int)column, &parameters, &output);
                var result = ResolveRsv(new ReadOnlySeStringSpan(output.AsSpan()).ExtractText());
                if (!string.IsNullOrWhiteSpace(result) && !StatusText.Unresolved(result))
                {
                    cache[key] = (result, now);
                    return result;
                }
            }
            finally { output.Dtor(); }
        }
        catch (Exception ex) { Report(ex); }
        // Retry missing RSV after one second; never freeze a missing server value permanently.
        var pending = ResolveRsv(fallback);
        cache[key] = (pending, now);
        return pending;
    }

    private void Report(Exception ex)
    {
        if (reported) return;
        reported = true;
        log.Warning(ex, "ゲーム内Tipsの取得に失敗しました。シート説明にフォールバックします。");
    }
}

