using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;
using ECommons.PartyFunctions;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;

namespace LazyLoot;

/// <summary>
/// 擲骰名單：只讀聊天訊息（擲骰／開獎／分配三種 LogMessage）＋拾取清單＋隊員名單，不碰封包。
/// 與自動擲骰（FulfEnabled）完全獨立；關掉「擲骰名單」時不訂閱聊天、也不讀拾取清單。
/// 只在框架執行緒使用（聊天事件與 Framework.Update 都在框架執行緒）。
/// </summary>
internal static unsafe class RollWatch
{
    private const string Prefix = "[LazyLoot]";
    private const int LogKindMask = 0x7F;
    private const long RosterRefreshMs = 1000;

    // 列號＝台服 LogMessage；空洞角色依各列巨集順序。
    private static readonly (uint Row, RollChatKind Kind, RollChatHole[] Holes)[] TemplateRows =
    [
        (5180, RollChatKind.Cast, [RollChatHole.Who, RollChatHole.Item]),
        (1231, RollChatKind.Result, [RollChatHole.Who, RollChatHole.Text, RollChatHole.Item, RollChatHole.Number]),
        (5187, RollChatKind.Award, [RollChatHole.Item, RollChatHole.Who]),
        (5188, RollChatKind.Award, [RollChatHole.Item, RollChatHole.Number, RollChatHole.Who]),
    ];

    private static readonly RollLedger Ledger = new();
    private static readonly List<LootSlotInfo> Slots = [];
    private static readonly Dictionary<uint, string> ItemNames = [];
    private static readonly Dictionary<uint, string> WorldNames = [];
    private static List<RollChatTemplate>? _templates;
    private static List<RosterEntry> _roster = [];
    private static uint _localWorldId;
    private static long _rosterAtMs = long.MinValue;
    private static ulong _slotSignature;
    private static bool _subscribed;
    private static bool _syncFailureLogged;
    private static bool _parseFailureLogged;

    internal static RollLedger State => Ledger;

    /// <summary>使用者用 /lazy rolls 叫出浮動名單；本輪結束自動取消。</summary>
    internal static bool ForceFloating { get; set; }

    internal static void Refresh() => SetEnabled(LazyLoot.Config is { ShowRollWatch: true });

    private static void SetEnabled(bool enabled)
    {
        if (enabled == _subscribed) return;
        if (enabled)
        {
            Svc.Chat.ChatMessage += OnChatMessage;
            Svc.Framework.Update += OnFrameworkUpdate;
        }
        else
        {
            Svc.Chat.ChatMessage -= OnChatMessage;
            Svc.Framework.Update -= OnFrameworkUpdate;
            Ledger.SyncSlots([], Environment.TickCount64);
            _slotSignature = 0;
            ForceFloating = false;
        }

        _subscribed = enabled;
    }

    internal static void Disable() => SetEnabled(false);

    internal static long NowMs => Environment.TickCount64;

    internal static IReadOnlyList<RosterEntry> Roster
    {
        get
        {
            RefreshRoster(false);
            return _roster;
        }
    }

    private static void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            SyncSlots();
        }
        catch (Exception ex)
        {
            if (_syncFailureLogged) return;
            _syncFailureLogged = true;
            Svc.Log.Warning(ex, $"{Prefix} 擲骰名單：讀取拾取清單失敗（之後同樣的失敗不再記錄）");
        }
    }

    private static void OnChatMessage(XivChatType type, int timestamp, ref SeString sender, ref SeString message, ref bool isHandled)
    {
        try
        {
            var logKind = (int)type & LogKindMask;
            var templates = _templates ??= LoadTemplates();
            var relevant = false;
            foreach (var t in templates)
                relevant |= t.LogKind == logKind;
            if (!relevant) return;

            SyncSlots();
            if (!Ledger.Active) return;

            var pieces = RollChatPieces.FromSeString(message, p => p.World.RowId);
            RefreshRoster(false);
            var isRollKind = false;
            foreach (var t in templates)
            {
                if (t.LogKind != logKind) continue;
                isRollKind |= t.Kind != RollChatKind.Award;
                var ev = RollChatParser.Parse(t, pieces, _roster, _localWorldId);
                if (ev == null) continue;
                Ledger.Record(ev, NowMs);
                return;
            }

            if (isRollKind) Ledger.CountUnparsed();
        }
        catch (Exception ex)
        {
            if (_parseFailureLogged) return;
            _parseFailureLogged = true;
            Svc.Log.Warning(ex, $"{Prefix} 擲骰名單：解析聊天訊息失敗（type={(int)type}；之後同樣的失敗不再記錄）");
        }
    }

    private static List<RollChatTemplate> LoadTemplates()
    {
        var list = new List<RollChatTemplate>();
        var sheet = Svc.Data.GetExcelSheet<LogMessage>();
        foreach (var (rowId, kind, holes) in TemplateRows)
        {
            RollChatTemplate? template;
            try
            {
                var row = sheet.GetRowOrDefault(rowId);
                template = row is { } r ? RollChatTemplate.FromRow(kind, (int)r.LogKind.RowId, r.Text, holes) : null;
            }
            catch (Exception ex)
            {
                Svc.Log.Warning(ex, $"{Prefix} 擲骰名單：讀 LogMessage {rowId} 失敗");
                template = null;
            }

            if (template != null) list.Add(template);
            else Svc.Log.Information($"{Prefix} 擲骰名單：LogMessage {rowId} 不存在或形狀不符，這種訊息不解析");
        }

        return list;
    }

    private static void SyncSlots()
    {
        var loot = Loot.Instance();
        if (loot == null) return;

        // 指標只在這一幀用：逐格複製出來，雜湊沒變就不動帳本。
        var items = loot->Items;
        var signature = 14695981039346656037UL;
        for (var i = 0; i < items.Length; i++)
        {
            var it = items[i];
            if (it.ChestObjectId is 0 or 0xE0000000 || it.ItemId == 0) continue;
            signature = Mix(signature, it.ChestObjectId, it.ChestItemIndex, it.ItemId,
                (uint)it.RollResult, (uint)it.RollState, (uint)i);
        }

        if (signature == _slotSignature) return;
        _slotSignature = signature;

        Slots.Clear();
        for (var i = 0; i < items.Length; i++)
        {
            var it = items[i];
            if (it.ChestObjectId is 0 or 0xE0000000 || it.ItemId == 0) continue;
            var baseId = it.ItemId >= 1_000_000 ? it.ItemId - 1_000_000 : it.ItemId;
            Slots.Add(new LootSlotInfo(it.ChestObjectId, it.ChestItemIndex, baseId, ItemName(baseId),
                SelfState(it), it.RollResult == RollResult.Awarded));
        }

        var summary = Ledger.SyncSlots(Slots, NowMs);
        if (summary == null) return;
        ForceFloating = false;
        Svc.Log.Information($"{Prefix} 擲骰名單統計：{summary}");
    }

    private static SelfRollState SelfState(in LootItem it) => it.RollResult switch
    {
        RollResult.Needed or RollResult.Greeded => SelfRollState.Rolled,
        RollResult.Passed => SelfRollState.Passed,
        RollResult.UnAwarded when it.RollState == RollState.Rolled => SelfRollState.Rolled,
        RollResult.UnAwarded when it.RollState is RollState.UpToNeed or RollState.UpToGreed or RollState.UpToPass
            => SelfRollState.NotRolled,
        _ => SelfRollState.Unknown,
    };

    private static ulong Mix(ulong h, params ReadOnlySpan<uint> values)
    {
        foreach (var v in values)
            h = (h ^ v) * 1099511628211UL;
        return h;
    }

    private static string ItemName(uint itemId)
    {
        if (ItemNames.TryGetValue(itemId, out var name)) return name;
        name = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Name.ExtractText() ?? string.Empty;
        ItemNames[itemId] = name;
        return name;
    }

    private static string WorldName(uint worldId)
    {
        if (worldId == 0) return string.Empty;
        if (WorldNames.TryGetValue(worldId, out var name)) return name;
        name = Svc.Data.GetExcelSheet<World>().GetRowOrDefault(worldId)?.Name.ExtractText() ?? string.Empty;
        WorldNames[worldId] = name;
        return name;
    }

    /// <summary>
    /// 自己小隊（跨伺服器小隊亦可）；看到名單外的人擲骰時才把團隊其他小隊加進來
    /// ——各小隊寶箱分開時，加進來只會讓「還沒看到」多出一堆不相干的人。
    /// </summary>
    private static void RefreshRoster(bool force)
    {
        var now = NowMs;
        if (!force && now - _rosterAtMs < RosterRefreshMs) return;
        _rosterAtMs = now;

        var roster = new List<RosterEntry>();
        var local = Svc.Objects.LocalPlayer;
        if (local == null)
        {
            _roster = roster;
            return;
        }

        _localWorldId = local.CurrentWorld.RowId;
        foreach (var m in UniversalParty.Members)
        {
            var worldId = m.HomeWorld.RowId;
            roster.Add(new RosterEntry(RollChatText.Normalize(m.Name), worldId, RollChatText.Normalize(WorldName(worldId)), roster.Count == 0));
        }

        if (Ledger.SawOutsider)
            AddAllianceMembers(roster);
        _roster = roster;
    }

    private static void AddAllianceMembers(List<RosterEntry> roster)
    {
        GroupManager* gm;
        try
        {
            gm = GroupManager.Instance();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (gm == null || !gm->MainGroup.IsAlliance) return;
        foreach (ref readonly var m in gm->MainGroup.AllianceMembers)
        {
            if ((m.Flags & 1) == 0) continue;
            var name = RollChatText.Normalize(m.NameString);
            if (name.Length == 0) continue;
            var entry = new RosterEntry(name, m.HomeWorld, RollChatText.Normalize(WorldName(m.HomeWorld)), false);
            if (!roster.Exists(r => r.Id == entry.Id)) roster.Add(entry);
        }
    }
}
