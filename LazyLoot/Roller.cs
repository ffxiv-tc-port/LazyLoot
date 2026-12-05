using ECommons.DalamudServices;
using ECommons.GameHelpers;
using ECommons.Logging;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.Exd;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using ECommons.ExcelServices;

namespace LazyLoot;

internal static class Roller
{
    // 遊戲的擲骰函式不設回傳值（正常路徑恆回 1），所以宣告成 void，成敗只看拾取清單那一格之後有沒有變。
    private unsafe delegate void RollItemRaw(Loot* lootIntPtr, RollResult option, uint lootItemIndex);

    private static RollItemRaw? _rollItemRaw;
    private static bool _rollFunctionMissing;

    private static readonly RollSlotTracker Slots = new();
    private static (uint ItemId, uint Index)? _currentSlot;

    internal enum RollOutcome
    {
        /// <summary>這一次處理了一格（擲了、或跳過），下次再來。</summary>
        Continue,
        /// <summary>沒有可擲的格子了，本輪結束。</summary>
        Finished,
        /// <summary>擲骰函式解不到（本次載入不再嘗試），本輪結束。</summary>
        RollFunctionMissing,
    }

    public static void Clear() => Slots.Clear();

    public static RollOutcome RollOneItem(RollResult option, RollTally tally)
    {
        if (!EnsureRollFunction())
            return RollOutcome.RollFunctionMissing;

        _currentSlot = null;
        if (!GetNextLootItem(out var index, out var loot))
            return RollOutcome.Finished;

        _currentSlot = (loot.ItemId, index);

        var step = Slots.Next(loot.ItemId, index, LazyLoot.Config.NoPassEmergency);
        if (step == RollAttemptLogic.Step.Skip)
        {
            NotifySkipped(loot.ItemId, index, $"連續 {RollAttemptLogic.MaxAttemptsPerSlot} 次擲骰後這一格仍未變成已擲");
            return RollOutcome.Continue;
        }

        if (Decide(new LootCandidate(loot.ItemId, loot.RollState, loot.LootMode), option, CurrentDutyId(),
                LazyLoot.Config.DiagnosticsMode) is not { } decided)
        {
            // GetNextLootItem 已濾掉「不處理」；到這裡代表規則在兩次讀取之間被改掉，這一輪就不碰這一格。
            Slots.Skip(loot.ItemId, index);
            return RollOutcome.Continue;
        }

        option = decided;

        var emergencyPass = step == RollAttemptLogic.Step.EmergencyPass;
        if (emergencyPass)
        {
            if (LazyLoot.Config.DiagnosticsMode)
                DuoLog.Debug(
                    $"{ItemName(loot.ItemId)} has failed to roll for some reason. Passing for safety. [Emergency pass]");
            option = RollResult.Passed;
        }

        var called = RollItem(option, index);
        // 要使用者回報的診斷：一件一行（兩件之間至少 1.5 秒），用來對帳 LootItem 的位移與擲骰函式是否被呼叫到。
        Svc.Log.Information(
            $"[LazyLoot] 擲骰：物品 {loot.ItemId}（{ItemName(loot.ItemId)}）"
            + $" 格 {index} 第 {Slots.Attempt} 次 RollState={loot.RollState}({(byte)loot.RollState}) LootMode={loot.LootMode}({(int)loot.LootMode})"
            + $" weekly={loot.WeeklyLootItem} 選擇={option} 緊急放棄={emergencyPass}"
            + $" 擲骰函式={(called ? "已呼叫" : "未呼叫")}");

        if (called)
            tally.Record(loot.ItemId, index, option);

        return RollOutcome.Continue;
    }

    private static string ItemName(uint itemId)
        => Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Name.ToString() ?? "?";

    /// <summary>RollOneItem 處理某一格時擲例外：這一輪跳過那一格，免得每次都回到同一格、後面的全卡住。</summary>
    public static void SkipCurrentAfterError()
    {
        if (_currentSlot is not { } slot) return;
        _currentSlot = null;
        Slots.Skip(slot.ItemId, slot.Index);
        NotifySkipped(slot.ItemId, slot.Index, "判斷擲骰選項時發生例外（上一行 Error）");
    }

    // 跳過＝這一輪不再碰這一格（不擲、不放棄），由使用者自己在擲骰視窗處理。
    private static void NotifySkipped(uint itemId, uint index, string reason)
    {
        var name = ItemName(itemId);
        Svc.Log.Information($"[LazyLoot] 跳過：物品 {itemId}（{name}）格 {index}：{reason}；這一輪不再自動擲這一件");
        LazyLoot.ChatNotice("Skipped ?? after it did not register as rolled; please roll on it in the game's loot window.".Loc(name));
    }

    /// <summary>決策只需要拾取格的這三個欄位；/lazy test 用假設值組一個。</summary>
    internal readonly record struct LootCandidate(uint ItemId, RollState RollState, LootMode LootMode);

    private static unsafe uint CurrentDutyId() => GameMain.Instance()->CurrentContentFinderConditionId;

    /// <summary>
    /// 實擲與 /lazy test 共用的唯一決策；null＝不處理（物品或任務規則設成「不處理」）。
    /// <paramref name="diag"/> 只決定要不要印理由，不影響結果。一般限制只在沒有任何規則時才算（它有成本也會印理由）。
    /// </summary>
    private static RollResult? Decide(LootCandidate loot, RollResult option, uint dutyId, bool diag)
    {
        var itemRule = RestrictionLookup.Find(LazyLoot.Config.Restrictions.Items, loot.ItemId);
        var dutyRule = RestrictionLookup.Find(LazyLoot.Config.Restrictions.Duties, dutyId);
        if (RollDecision.IsIgnored(itemRule?.RollRule, dutyRule?.RollRule))
            return null;

        var lootItem = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(loot.ItemId);
        var forcedPass = lootItem == null || (lootItem.Value.IsUnique && ItemCount(loot.ItemId) > 0);
        if (diag && !forcedPass)
        {
            if (itemRule != null)
                Svc.Log.Debug($"{lootItem!.Value.Name.ToString()} is {RuleVerb(itemRule.RollRule)}. [Item Custom Restriction]");
            else if (dutyRule != null)
                Svc.Log.Debug(
                    $"{lootItem!.Value.Name.ToString()} is {RuleVerb(dutyRule.RollRule)} due to being in {DutyNameForLog(dutyId)}. [Duty Custom Restriction]");
        }

        var hasRule = forcedPass || itemRule != null || dutyRule != null;
        var general = hasRule
            ? RollResult.UnAwarded
            : GetPlayerRestrictByItemId(loot.ItemId, loot.RollState == RollState.UpToNeed, diag);
        return RollDecision.Combine(option, GetRestrictResult(loot, diag), forcedPass, itemRule?.RollRule,
            dutyRule?.RollRule, general);
    }

    private static string RuleVerb(RollResult rule) => rule switch
    {
        RollResult.Greeded => "greeding",
        RollResult.Needed => "needing",
        _ => "passing",
    };

    private static RollResult GetRestrictResult(LootCandidate loot, bool diag)
    {
        var item = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(loot.ItemId);
        if (item == null)
            return RollResult.Passed;

        //Checks what the max possible roll type on the item is
        var stateMax = loot.RollState switch
        {
            RollState.UpToNeed => RollResult.Needed,
            RollState.UpToGreed => RollResult.Greeded,
            _ => RollResult.Passed
        };

        if (item.Value.IsUnique && IsItemUnlocked(loot.ItemId))
            stateMax = RollResult.Passed;

        if (diag && stateMax == RollResult.Passed)
            DuoLog.Debug($"{item.Value.Name.ToString()} can only be passed on. [RollState UpToPass]");

        //Checks what the player set loot rules are
        var ruleMax = loot.LootMode switch
        {
            LootMode.Normal => RollResult.Needed,
            LootMode.GreedOnly => RollResult.Greeded,
            _ => RollResult.Passed
        };

        return RollDecision.Merge(stateMax, ruleMax);
    }

    /// <summary>
    /// Duty name for diagnostic messages only. Never throws: falls back to the raw id when the
    /// current game data has no row for it, so a stale/unknown id degrades the log line instead
    /// of taking down the roll.
    /// </summary>
    private static string DutyNameForLog(uint contentFinderConditionId)
    {
        return Svc.Data.GetExcelSheet<ContentFinderCondition>()
            .TryGetRow(contentFinderConditionId, out var row)
            ? row.Name.ToString()
            : $"#{contentFinderConditionId}";
    }

    private static bool ShouldPassUnlockable(bool restriction, bool onlyUntradeable, Item? item)
    {
        return restriction && (!onlyUntradeable || onlyUntradeable && item!.Value.IsUntradable);
    }

    private static unsafe RollResult GetPlayerRestrictByItemId(uint itemId, bool canNeed, bool diag)
    {
        var lootItem = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId);

        // 褪色樂譜對應的正本只有這兩個限制會用到；兩個都關就不查 Recipe 表。
        var orchId = LazyLoot.Config.RestrictionIgnoreItemUnlocked || LazyLoot.Config.RestrictionIgnoreFadedCopy
            ? FadedCopyTarget(itemId, diag)
            : 0;

        if (lootItem == null)
        {
            DuoLog.Debug("Passing due to unknown item? Please give this ID to the developers: ?? [Unknown ID]".Loc(itemId));
            return RollResult.Passed;
        }

        if (lootItem.Value.IsUnique && ItemCount(itemId) > 0)
        {
            if (diag)
                DuoLog.Debug(
                    $"{lootItem.Value.Name} has been passed due to being unique and you already possess one. [Unique Item]");
            return RollResult.Passed;
        }

        // Make sure the item is level 1, with ilv of 1 and is equipment
        if (LazyLoot.Config.NeverPassGlam && lootItem.Value is { LevelEquip: 1, LevelItem.Value.RowId: 1 } &&
            lootItem.Value.EquipSlotCategory.Value.RowId != 0)
        {
            if (diag)
                DuoLog.Debug(
                    $"{lootItem.Value.Name} has been set to not pass if possible due to being set to never skip glamour items. [Never Pass Glam]");
            return RollResult.Needed;
        }

        // This checks for faded orchestrion rolls and if their actual orchestrion roll is unlocked, by either all or specific selection
        if (orchId != 0 && IsItemUnlocked(orchId))
        {
            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreItemUnlocked,
                    LazyLoot.Config.RestrictionAllUnlockablesOnlyUntradeables, lootItem))
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on all items already unlocked"" enabled. [Pass All Unlocked]");
                return RollResult.Passed;
            }

            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreFadedCopy,
                    LazyLoot.Config.RestrictionFadedCopyOnlyUntradeables, lootItem) &&
                lootItem.Value is { FilterGroup: 12, ItemUICategory.RowId: 94 })
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on unlocked Faded Copies"" enabled. [Pass Faded Copies]");
                return RollResult.Passed;
            }
        }

        if (IsItemUnlocked(itemId))
        {
            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreItemUnlocked,
                    LazyLoot.Config.RestrictionAllUnlockablesOnlyUntradeables, lootItem))
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on all items already unlocked"" enabled. [Pass All Unlocked]");
                return RollResult.Passed;
            }

            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreMounts,
                    LazyLoot.Config.RestrictionMountsOnlyUntradeables, lootItem) &&
                lootItem.Value.ItemAction.Value.Type == 1322)
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on unlocked mounts"" enabled. [Pass Unlocked Mounts]");
                return RollResult.Passed;
            }

            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreMinions,
                    LazyLoot.Config.RestrictionMinionsOnlyUntradeables, lootItem) &&
                lootItem.Value.ItemAction.Value.Type == 853)
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on unlocked minions"" enabled. [Pass Unlocked Minions]");
                return RollResult.Passed;
            }

            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreBardings,
                    LazyLoot.Config.RestrictionBardingsOnlyUntradeables, lootItem) &&
                lootItem.Value.ItemAction.Value.Type == 1013)
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on unlocked bardings"" enabled. [Pass Unlocked Bardings]");
                return RollResult.Passed;
            }

            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreEmoteHairstyle,
                    LazyLoot.Config.RestrictionEmoteHairstyleOnlyUntradeables, lootItem) &&
                lootItem.Value.ItemAction.Value.Type == 2633)
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on unlocked emotes and hairstyles"" enabled. [Pass Unlocked Emote/Hairstyle]");
                return RollResult.Passed;
            }

            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreTripleTriadCards,
                    LazyLoot.Config.RestrictionTripleTriadCardsOnlyUntradeables, lootItem) &&
                lootItem.Value.ItemAction.Value.Type == 3357)
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on unlocked triple triad cards"" enabled. [Pass Unlocked Cards]");
                return RollResult.Passed;
            }

            if (ShouldPassUnlockable(LazyLoot.Config.RestrictionIgnoreOrchestrionRolls,
                    LazyLoot.Config.RestrictionOrchestrionRollsOnlyUntradeables, lootItem) &&
                lootItem.Value.ItemAction.Value.Type == 25183)
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to being unlocked and you have ""Pass on unlocked orchestrion rolls"" enabled. [Pass Unlocked Orchestrions]");
                return RollResult.Passed;
            }
        }

        if (LazyLoot.Config.RestrictionSeals)
        {
            if (lootItem.Value is { Rarity: > 1, PriceLow: > 0, ClassJobCategory.RowId: > 0 })
            {
                // 品級超出軍票表＝這條限制不判，不擲例外卡住整輪。
                if (LootData.TryGetExpertDeliverySeals(Svc.Data.GetExcelSheet<GCSupplyDutyReward>(),
                        lootItem.Value.LevelItem.RowId, out var gcSealValue)
                    && gcSealValue < LazyLoot.Config.RestrictionSealsAmnt)
                {
                    if (diag)
                        DuoLog.Debug(
                            $@"{lootItem.Value.Name} has been passed due to not reaching your set seals amount (Set: {LazyLoot.Config.RestrictionSealsAmnt} | Item: {gcSealValue} ) [Pass Seals]");
                    return RollResult.Passed;
                }
            }
        }

        if (lootItem.Value.EquipSlotCategory.RowId != 0)
        {
            if (LazyLoot.Config.RestrictionLootLowerThanJobIlvl && canNeed)
            {
                if (lootItem.Value.LevelItem.RowId <
                    Utils.GetPlayerIlevel() - LazyLoot.Config.RestrictionLootLowerThanJobIlvlTreshold)
                {
                    var toReturn = LazyLoot.Config.RestrictionLootLowerThanJobIlvlRollState == 0
                        ? RollResult.Greeded
                        : RollResult.Passed;
                    if (toReturn == RollResult.Passed && diag)
                        DuoLog.Debug(
                            $@"{lootItem.Value.Name} has been passed due to its iLvl being lower than your your current Job (Your: {Utils.GetPlayerIlevel()} | Item: {lootItem.Value.LevelItem.RowId} ) [Pass Item Level Job]");
                    return toReturn;
                }
            }

            if (LazyLoot.Config.RestrictionIgnoreItemLevelBelow
                && lootItem.Value.LevelItem.RowId < LazyLoot.Config.RestrictionIgnoreItemLevelBelowValue)
            {
                if (diag)
                    DuoLog.Debug(
                        $@"{lootItem.Value.Name} has been passed due to not reaching the item level required (Set: {LazyLoot.Config.RestrictionIgnoreItemLevelBelowValue} | Item: {lootItem.Value.LevelItem.RowId} ) [Pass Item Level]");
                return RollResult.Passed;
            }

            if (LazyLoot.Config.RestrictionLootIsJobUpgrade && canNeed)
            {
                // seu bloco de verificar equipped continua igual
                var lootItemSlot = lootItem.Value.EquipSlotCategory.RowId;
                var itemsToVerify = new List<uint>();
                var equippedItems =
                    InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);

                for (var i = 0; i < equippedItems->Size; i++)
                {
                    var equippedItem = equippedItems->GetInventorySlot(i);
                    var equippedItemData = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(equippedItem->ItemId);
                    if (equippedItemData == null) continue;
                    if (equippedItemData.Value.EquipSlotCategory.RowId != lootItemSlot) continue;
                    itemsToVerify.Add(equippedItemData.Value.LevelItem.RowId);
                }

                if (itemsToVerify.Count > 0 && itemsToVerify.Min() > lootItem.Value.LevelItem.RowId)
                {
                    var toReturn = LazyLoot.Config.RestrictionLootIsJobUpgradeRollState == 0
                        ? RollResult.Greeded
                        : RollResult.Passed;
                    if (toReturn == RollResult.Passed && diag)
                        DuoLog.Debug(
                            $@"{lootItem.Value.Name} has been passed due to its iLvl being lower than your your current equipped item (Item: {lootItem.Value.LevelItem.RowId} | Your: {itemsToVerify.Min()} ) [Pass Item Level Job]");
                    return toReturn;
                }
            }

            if (LazyLoot.Config.RestrictionOtherJobItems && !canNeed)
            {
                DuoLog.Debug("?? has been passed due to not being an item to your current job (??) [Pass Not For Job]".Loc(
                    lootItem.Value.Name.ToString(), Player.Object?.ClassJob.Value.Name.ToString() ?? "?"));
                return RollResult.Passed;
            }
        }

        // ItemAction 29153 也用在一般裝備箱（ClassJobCategory 0）與其他職業的武具；只有 38（劍術士／騎士）才是這裡要擋的武器套組。
        if (LazyLoot.Config.RestrictionOtherJobItems && lootItem.Value.ItemAction.Value.Type == 29153 &&
            lootItem.Value.ClassJobCategory.RowId == 38 &&
            Player.Object?.ClassJob.RowId is not (1 or 19))
        {
            DuoLog.Debug(
                "?? has been passed due to not being an item to your current job and is a ??/?? weapon set (??) [Pass Not For Job]".Loc(
                    lootItem.Value.Name.ToString(), ClassJobName(1), ClassJobName(19),
                    Player.Object?.ClassJob.Value.Name.ToString() ?? "?"));
            return RollResult.Passed;
        }

        return RollResult.UnAwarded;
    }

    private static string ClassJobName(uint classJobId)
        => Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(classJobId)?.Name.ToString() is { Length: > 0 } name
            ? name
            : classJobId.ToString();

    // 道具 id → 它是褪色樂譜時對應的正本 id（0＝不是褪色樂譜或找不到配方）。遊戲資料一次載入內不變，所以快取。
    private static readonly Dictionary<uint, uint> FadedCopyTargets = [];

    public static uint FadedCopyTarget(uint itemId, bool diag)
    {
        if (FadedCopyTargets.TryGetValue(itemId, out var cached)) return cached;

        uint target = 0;
        var lumina = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        if (lumina is { FilterGroup: 12, ItemUICategory.RowId: 94 })
        {
            var recipe = Svc.Data.GetExcelSheet<Recipe>()
                .Where(x => x.Ingredient.Any(y => y.RowId == lumina.Value.RowId)).Select(x => x.ItemResult.Value)
                .FirstOrDefault();
            if (recipe.RowId != 0)
            {
                if (diag)
                    DuoLog.Debug(
                        $"Updating Faded Copy {lumina.Value.Name} ({itemId}) to Non-Faded {recipe.Name} ({recipe.RowId})");
                target = recipe.RowId;
            }
        }

        FadedCopyTargets[itemId] = target;
        return target;
    }

    private static unsafe bool GetNextLootItem(out uint i, out LootItem loot)
    {
        var span = Loot.Instance()->Items;
        for (i = 0; i < span.Length; i++)
        {
            loot = span[(int)i];

            if (loot.ItemId >= 1000000)
                loot.ItemId -= 1000000;
            if (loot.ChestObjectId is 0 or 0xE0000000)
                continue;
            if (Slots.IsSkipped(loot.ItemId, i))
                continue;
            if (loot.RollResult != RollResult.UnAwarded)
                continue;
            if (loot.RollState is RollState.Rolled or RollState.Unavailable or RollState.Unknown)
                continue;
            if (loot.ItemId == 0)
                continue;
            if (loot.LootMode is LootMode.LootMasterGreedOnly or LootMode.Unavailable)
                continue;

            var itemRule = RestrictionLookup.Find(LazyLoot.Config.Restrictions.Items, loot.ItemId);
            var dutyRule = RestrictionLookup.Find(LazyLoot.Config.Restrictions.Duties, CurrentDutyId());
            if (RollDecision.IsIgnored(itemRule?.RollRule, dutyRule?.RollRule))
            {
                if (LazyLoot.Config.DiagnosticsMode)
                    DuoLog.Debug(itemRule != null
                        ? $"{ItemName(loot.ItemId)} is being ignored. [Item Custom Restriction]"
                        : $"{ItemName(loot.ItemId)} is being ignored due to being in {DutyNameForLog(CurrentDutyId())}. [Duty Custom Restriction]");
                continue;
            }

            // 物品規則（不是「不處理」）連週限道具也照規則擲；任務規則不會。
            // RollState 20＝本週已取得過、只能放棄：照常交給決策（結果必為放棄），使用者本來也只能放棄。
            var checkWeekly = LazyLoot.Config.RestrictionWeeklyLockoutItems && itemRule == null;
            if (loot.WeeklyLootItem && (byte)loot.RollState != 20 && checkWeekly)
                continue;

            return true;
        }

        loot = default;
        return false;
    }

    // 特徵碼只解一次：解不到就記旗標、本次載入不再掃（每次重掃整段 .text 又沒有用）。
    // 🔴 這條特徵碼在台服 7.30 仍命中兩處：是同一支函式未被 COMDAT 折疊的兩份複本（除相對位移外逐位元組相同），
    //    呼叫任一者行為相同。這裡是裸函式指標呼叫，所以特徵碼延長到它專有的大型堆疊框（sub rsp, 0xf80），
    //    降低改版後誤中不相干函式的機率。
    private static bool EnsureRollFunction()
    {
        if (_rollItemRaw != null) return true;
        if (_rollFunctionMissing) return false;

        try
        {
            _rollItemRaw = Marshal.GetDelegateForFunctionPointer<RollItemRaw>(
                Svc.SigScanner.ScanText("41 83 F8 ?? 0F 83 ?? ?? ?? ?? 48 89 5C 24 08 48 89 74 24 10 57 48 81 EC 80 0F 00 00"));
            return true;
        }
        catch (Exception ex)
        {
            _rollFunctionMissing = true;
            Svc.Log.Warning(ex, "[LazyLoot] 找不到遊戲的擲骰函式（特徵碼對不上）；本次載入停用擲骰，不再重試");
            return false;
        }
    }

    // true＝擲骰函式有被呼叫到（不代表伺服器接受；那要看下一次那一格還在不在）。
    private static unsafe bool RollItem(RollResult option, uint index)
    {
        if (_rollItemRaw == null) return false;
        try
        {
            _rollItemRaw(Loot.Instance(), option, index);
            return true;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Warning at roll");
            return false;
        }
    }

    public static unsafe int ItemCount(uint itemId)
    {
        return InventoryManager.Instance()->GetInventoryItemCount(itemId);
    }

    private static readonly HashSet<uint> MissingExdItemsLogged = [];

    public static unsafe bool IsItemUnlocked(uint itemId)
    {
        var exdItem = ExdModule.GetItemRowById(itemId);
        if (exdItem is null)
        {
            // 查不到時當作已解鎖是現行語意（會讓「已解鎖就放棄」放棄它）；先記下來看實機多常發生。
            if (MissingExdItemsLogged.Add(itemId))
                Svc.Log.Information($"[LazyLoot] 道具 {itemId} 在遊戲的道具資料裡查不到（ExdModule.GetItemRowById 回 null），依現行規則當作已解鎖");
            return true;
        }

        return UIState.Instance()->IsItemActionUnlocked(exdItem) is 1;
    }

    public static uint ConvertSealsToIlvl(int sealAmnt)
    {
        var sealsSheet = Svc.Data.GetExcelSheet<GCSupplyDutyReward>();
        uint ilvl = 0;
        foreach (var row in sealsSheet)
            if (row.SealsExpertDelivery < sealAmnt)
                ilvl = row.RowId;

        return ilvl;
    }

    internal enum LlDecision : int
    {
        DoNothing = 0,
        Pass = 1,
        Greed = 2,
        Need = 3
    }

    /// <summary>
    /// <c>/lazy test</c> 試算：與實擲走同一個 <see cref="Decide"/>，假設這件可擲需求、一般拾取規則、不是週限道具、
    /// 在目前所在的任務；選項取自動擲骰（FULF）目前的模式。理由一律印出，不動任何設定。
    /// </summary>
    internal static LlDecision WhatWouldLlDo(uint itemId)
    {
        var option = LazyLoot.Config.FulfRoll switch
        {
            0 => RollResult.Needed,
            1 => RollResult.Greeded,
            _ => RollResult.Passed,
        };

        return Decide(new LootCandidate(itemId, RollState.UpToNeed, LootMode.Normal), option, CurrentDutyId(), diag: true) switch
        {
            null => LlDecision.DoNothing,
            RollResult.Greeded => LlDecision.Greed,
            RollResult.Needed => LlDecision.Need,
            _ => LlDecision.Pass,
        };
    }
}