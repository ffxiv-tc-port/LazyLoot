using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;

namespace LazyLoot;

// 本檔只放不碰遊戲狀態的純邏輯（離線探針直接呼叫）；讀遊戲資料、呼叫原生函式的部分留在 Roller。

/// <summary>同一格戰利品連續被選中時怎麼處理。</summary>
public static class RollAttemptLogic
{
    /// <summary>同一格最多嘗試幾次；再被選中就跳過那一格，留給使用者在擲骰視窗手動處理。</summary>
    public const int MaxAttemptsPerSlot = 3;

    public enum Step
    {
        Roll,
        EmergencyPass,
        Skip,
    }

    /// <param name="attempt">這一格連續第幾次被選中（從 1 起）。</param>
    public static Step Decide(int attempt, bool noPassEmergency)
        => attempt > MaxAttemptsPerSlot ? Step.Skip
            : attempt <= 1 || noPassEmergency ? Step.Roll
            : Step.EmergencyPass;
}

/// <summary>
/// 一輪擲骰中「同一格又被選中幾次」與「已跳過的格子」。格子以（去掉 HQ 偏移的物品 id, 格號）識別。
/// 被選中的格子換了就重新計數；跳過的格子這一輪不再回傳給擲骰流程。
/// </summary>
public sealed class RollSlotTracker
{
    private readonly HashSet<(uint ItemId, uint Index)> _skipped = [];
    private (uint ItemId, uint Index) _last;
    private bool _hasLast;

    public int Attempt { get; private set; }

    public bool IsSkipped(uint itemId, uint index) => _skipped.Contains((itemId, index));

    public RollAttemptLogic.Step Next(uint itemId, uint index, bool noPassEmergency)
    {
        var slot = (itemId, index);
        Attempt = _hasLast && _last == slot ? Attempt + 1 : 1;
        _last = slot;
        _hasLast = true;
        var step = RollAttemptLogic.Decide(Attempt, noPassEmergency);
        if (step == RollAttemptLogic.Step.Skip) Skip(itemId, index);
        return step;
    }

    public void Skip(uint itemId, uint index) => _skipped.Add((itemId, index));

    public void Clear()
    {
        _skipped.Clear();
        _hasLast = false;
        _last = default;
        Attempt = 0;
    }
}

/// <summary>
/// 擲骰選項的合併規則。RollResult 數值越大越保守（需求 1、貪婪 2、放棄 5），「取較嚴格」＝取最大；未分配（0）不參與。
/// </summary>
public static class RollDecision
{
    public static RollResult Merge(params RollResult[] results)
    {
        var max = RollResult.UnAwarded;
        foreach (var r in results)
            if (r > max) max = r;
        return max switch
        {
            RollResult.Needed => RollResult.Needed,
            RollResult.Greeded => RollResult.Greeded,
            _ => RollResult.Passed,
        };
    }

    /// <summary>規則設成「不處理」（未分配）：物品規則優先；沒有物品規則時才看任務規則。</summary>
    public static bool IsIgnored(RollResult? itemRule, RollResult? dutyRule)
        => itemRule == RollResult.UnAwarded || (itemRule == null && dutyRule == RollResult.UnAwarded);

    /// <summary>
    /// 一件戰利品最後送出的選項；null＝不處理。有規則（含「獨特且已持有／查不到道具」強制放棄）時忽略傳入的選項與一般限制，
    /// 只和拾取格上限合併；沒有規則時三者取較嚴格。
    /// </summary>
    /// <param name="stateMax">拾取格與隊伍拾取規則允許的上限。</param>
    /// <param name="generalRestrict">一般限制的結果；未分配＝沒有限制。</param>
    public static RollResult? Combine(RollResult option, RollResult stateMax, bool forcedPass, RollResult? itemRule,
        RollResult? dutyRule, RollResult generalRestrict)
    {
        if (IsIgnored(itemRule, dutyRule)) return null;
        RollResult? rule = forcedPass ? RollResult.Passed : itemRule ?? dutyRule;
        return rule is { } r ? Merge(stateMax, r) : Merge(option, stateMax, generalRestrict);
    }

    /// <summary>拾取格 RollState 20＝本週已取得過、只能放棄。</summary>
    public const byte WeeklyAlreadyObtainedState = 20;

    /// <summary>週限道具整件不擲（物品規則也不能覆蓋）；本週已取得過的照常交給決策，結果必為放棄。</summary>
    public static bool SkipForWeeklyLockout(bool restrictWeekly, bool weeklyItem, byte rollState)
        => restrictWeekly && weeklyItem && rollState != WeeklyAlreadyObtainedState;

    /// <summary>查不到道具資料（ExdItem）＝未解鎖：寧可照規則擲，也不因為查不到就觸發「已解鎖就放棄」。</summary>
    public static bool IsUnlocked(bool exdRowFound, long itemActionUnlocked) => exdRowFound && itemActionUnlocked == 1;
}

/// <summary>物品／任務規則的查詢。實擲與試算、各處查找都用這一套，同一個 Id 有多筆時答案才一致。</summary>
public static class RestrictionLookup
{
    /// <summary>同一 Id 只看第一筆；那一筆停用＝沒有規則。</summary>
    public static CustomRestriction? Find(IReadOnlyList<CustomRestriction> list, uint id)
    {
        foreach (var r in list)
            if (r.Id == id)
                return r.Enabled ? r : null;
        return null;
    }

    /// <summary>同一 Id 只留第一筆（匯入用）；回傳移除的筆數。</summary>
    public static int RemoveDuplicateIds(List<CustomRestriction> list)
    {
        var seen = new HashSet<uint>();
        return list.RemoveAll(r => !seen.Add(r.Id));
    }
}

/// <summary>拾取清單一格與聊天型別的共用判定（擲骰、擲骰名單、診斷三處共用，改一處就全改）。</summary>
public static class LootSlot
{
    /// <summary>聊天型別的低 7 位元是 LogKind，其餘位元是來源／目標（Dalamud 傳進來的是未遮罩的原始值）。</summary>
    public const int LogKindMask = 0x7F;

    /// <summary>拾取清單裡 HQ 道具的 id 加了這個偏移；查表要先去掉。</summary>
    public const uint HqOffset = 1_000_000;

    /// <summary>沒有寶箱（0 或 0xE0000000）或沒有道具＝空格。</summary>
    public static bool IsEmpty(uint chestObjectId, uint rawItemId) => chestObjectId is 0 or 0xE0000000 || rawItemId == 0;

    public static bool IsHq(uint rawItemId) => rawItemId >= HqOffset;

    public static uint BaseItemId(uint rawItemId) => IsHq(rawItemId) ? rawItemId - HqOffset : rawItemId;
}

/// <summary>/lazy 與 /fulf 的參數：只看第一個字、整個字比對、不分大小寫（none、passall 之類不會被當成 on／pass）。</summary>
public static class CommandArgs
{
    public enum FulfAction
    {
        Toggle,
        On,
        Off,
        SetRoll,
        Unknown,
    }

    /// <summary>need／greed／pass → 0／1／2（同 FulfRoll 的編號）；其餘 null。</summary>
    public static int? ParseRoll(string? arguments) => FirstWord(arguments) switch
    {
        "need" => 0,
        "greed" => 1,
        "pass" => 2,
        _ => null,
    };

    /// <summary>沒有參數＝切換開關；on／off；need／greed／pass＝改模式（<paramref name="roll"/>）；其餘 Unknown。</summary>
    public static FulfAction ParseFulf(string? arguments, out int roll)
    {
        roll = -1;
        var first = FirstWord(arguments);
        switch (first)
        {
            case "": return FulfAction.Toggle;
            case "on": return FulfAction.On;
            case "off": return FulfAction.Off;
        }

        if (ParseRoll(first) is not { } r) return FulfAction.Unknown;
        roll = r;
        return FulfAction.SetRoll;
    }

    public static string FirstWord(string? arguments)
    {
        var words = (arguments ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length == 0 ? string.Empty : words[0].ToLowerInvariant();
    }
}

/// <summary>遊戲資料表查詢；查不到一律回 false，不擲例外。</summary>
public static class LootData
{
    /// <summary>以裝備品級查軍票「專家籌備」可得數；品級超出表尾（改版新品級）回 false。</summary>
    public static bool TryGetExpertDeliverySeals(ExcelSheet<GCSupplyDutyReward> sheet, uint itemLevel, out uint seals)
    {
        seals = 0;
        if (!sheet.TryGetRow(itemLevel, out var row)) return false;
        seals = row.SealsExpertDelivery;
        return true;
    }
}

/// <summary>
/// 本輪結果的件數。契約：每一格只算一次，記的是最後一次對那一格送出的選項；
/// 緊急放棄只把那一格從原類別移到放棄，所以件數永遠不會是負數。
/// </summary>
public sealed class RollTally
{
    private readonly Dictionary<(uint ItemId, uint Index), RollResult> _counted = [];

    public int Need { get; private set; }
    public int Greed { get; private set; }
    public int Pass { get; private set; }
    public int Total => Need + Greed + Pass;

    /// <summary>本輪 0 件：使用者親手下的（/lazy、按鈕）要回一行「沒有可擲的」，FULF 自動開始的保持安靜。</summary>
    public static bool ShouldReportNothingToRoll(int total, bool manual) => manual && total == 0;

    public void Record(uint itemId, uint index, RollResult option)
    {
        var category = Category(option);
        if (_counted.TryGetValue((itemId, index), out var previous))
        {
            if (previous == category) return;
            Add(previous, -1);
        }

        _counted[(itemId, index)] = category;
        Add(category, 1);
    }

    public void Clear()
    {
        _counted.Clear();
        Need = Greed = Pass = 0;
    }

    private static RollResult Category(RollResult option) => option switch
    {
        RollResult.Needed => RollResult.Needed,
        RollResult.Greeded => RollResult.Greeded,
        _ => RollResult.Passed,
    };

    private void Add(RollResult category, int delta)
    {
        switch (category)
        {
            case RollResult.Needed: Need += delta; break;
            case RollResult.Greeded: Greed += delta; break;
            default: Pass += delta; break;
        }
    }
}
