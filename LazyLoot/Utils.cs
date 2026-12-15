using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using ECommons;
using ECommons.ImGuiMethods;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace LazyLoot;

internal static class Utils
{
    private static readonly Dictionary<string, object> States = new();

    /// <summary>以 Dalamud 出廠字級 16 寫的像素值，換算成目前字級（GetFontSize 已含 GlobalScale，不要再乘）。</summary>
    public static float Px(float px) => px * ImGui.GetFontSize() / 16f;

    public static unsafe int GetPlayerIlevel()
    {
        return UIState.Instance()->CurrentItemLevel;
    }

    /// <summary>
    /// 遊戲擲骰視窗（NeedGreed）在螢幕上的位置與大小（已加上主視窗原點）。指標只在這一次呼叫裡讀，只回傳座標。
    /// 讀欄位而不呼叫原生 GetScaledWidth／Height：這裡不會呼叫到 null 函式指標。
    /// </summary>
    public static unsafe bool TryGetLootWindowRect(out Vector2 pos, out Vector2 size)
    {
        pos = size = Vector2.Zero;
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>("NeedGreed", out var addon)) return false;
        if (!GenericHelpers.IsAddonReady(addon) || addon->RootNode == null) return false;

        var width = addon->RootNode->Width * addon->Scale;
        var height = addon->RootNode->Height * addon->Scale;
        if (width <= 0 || height <= 0) return false;

        pos = ImGuiHelpers.MainViewport.Pos + new Vector2(addon->X, addon->Y);
        size = new Vector2(width, height);
        return true;
    }


    public static bool CheckboxTextWrapped(string text, ref bool v)
    {
        ImGui.PushID(text);

        var changed = ImGui.Checkbox("##chk", ref v);
        ImGui.SameLine();

        var wrapEndX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.PushTextWrapPos(wrapEndX);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();

        if (ImGui.IsItemClicked())
        {
            v = !v;
            changed = true;
        }

        ImGui.PopID();
        return changed;
    }

    private static PopupListState<T> GetState<T>(string popupId)
    {
        if (States.TryGetValue(popupId, out var obj) && obj is PopupListState<T> typed)
            return typed;

        var created = new PopupListState<T>();
        States[popupId] = created;
        return created;
    }

    public static void PopupListButton<T>(
        string buttonLabel,
        string popupId,
        string popupTitle,
        Func<string, IEnumerable<T>> getResults,
        Func<T, string> getItemLabel,
        Action<T> onSelect,
        Action<T>? renderItem = null,
        Func<T, string?>? getTooltip = null,
        float minWidth = 300f,
        Vector2? listSize = null,
        int maxResults = 100,
        float debounceSeconds = 0.1f,
        int inputMaxLength = 100)
    {
        var state = GetState<T>(popupId);

        if (ImGui.Button(buttonLabel))
        {
            state.FocusOnOpen = true;
            state.LastQuery = null;
            ImGui.OpenPopup(popupId);
        }

        if (!ImGui.BeginPopup(popupId))
            return;

        try
        {
            DrawPopupList(state, popupTitle, getResults, getItemLabel, onSelect, renderItem, getTooltip, minWidth, listSize,
                maxResults, debounceSeconds, inputMaxLength);
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private static void DrawPopupList<T>(
        PopupListState<T> state,
        string popupTitle,
        Func<string, IEnumerable<T>> getResults,
        Func<T, string> getItemLabel,
        Action<T> onSelect,
        Action<T>? renderItem,
        Func<T, string?>? getTooltip,
        float minWidth,
        Vector2? listSize,
        int maxResults,
        float debounceSeconds,
        int inputMaxLength)
    {
        if (!string.IsNullOrEmpty(popupTitle))
        {
            ImGuiEx.TextCentered(popupTitle);
            ImGui.Dummy(new Vector2(0, Px(4)));
        }

        // 只在搜尋字串變了（或剛打開）才重查：Item 表約五萬列，逐列比對名字不能每 0.1 秒做一次。
        var now = ImGui.GetTime();
        var q = state.Query.Trim();
        if (q != state.LastQuery && now > state.LastSearchTime + debounceSeconds)
        {
            state.LastSearchTime = now;
            state.LastQuery = q;
            state.CachedResults = getResults(q)
                .Take(maxResults)
                .ToList();
            state.CachedWidest = state.CachedResults.Count == 0
                ? 0f
                : state.CachedResults.Max(x => ImGui.CalcTextSize(getItemLabel(x)).X);
        }

        var widest = state.CachedWidest > 0 ? state.CachedWidest : Px(200f);
        var width = MathF.Max(Px(minWidth), widest + Px(30f));
        ImGui.SetNextItemWidth(width);

        if (state.FocusOnOpen)
        {
            ImGui.SetKeyboardFocusHere();
            state.FocusOnOpen = false;
        }
        
        ImGui.InputText("##popupListSearch", ref state.Query, inputMaxLength);
        ImGui.Dummy(new Vector2(0, Px(4)));

        var childSize = listSize ?? new Vector2(width, Px(200));
        var style = ImGui.GetStyle();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, style.ItemSpacing with { Y = Px(6f) });
        try
        {
            // BeginChild 不論回傳值都要配一次 EndChild。
            var childVisible = ImGui.BeginChild("##popupListResults", childSize, true);
            try
            {
                if (childVisible)
                    DrawPopupListItems(state, getItemLabel, onSelect, renderItem, getTooltip);
            }
            finally
            {
                ImGui.EndChild();
            }
        }
        finally
        {
            ImGui.PopStyleVar();
        }
    }

    private static void DrawPopupListItems<T>(PopupListState<T> state, Func<T, string> getItemLabel, Action<T> onSelect,
        Action<T>? renderItem, Func<T, string?>? getTooltip)
    {
        foreach (var item in state.CachedResults)
        {
            renderItem?.Invoke(item);

            if (getTooltip != null && ImGui.IsItemHovered())
            {
                var tip = getTooltip(item);
                if (!string.IsNullOrEmpty(tip))
                    ImGui.SetTooltip(tip);
            }

            var label = getItemLabel(item);
            if (!ImGui.Selectable(label)) continue;
            onSelect(item);
            ImGui.CloseCurrentPopup();
            break;
        }
    }

    private sealed class PopupListState<T>
    {
        public List<T> CachedResults = [];
        public float CachedWidest;
        public string? LastQuery;
        public bool FocusOnOpen;
        public double LastSearchTime;
        public string Query = "";
    }
}