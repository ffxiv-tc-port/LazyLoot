using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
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
