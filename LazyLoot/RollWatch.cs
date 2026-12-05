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
using System.Linq;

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
    private static readonly Func<uint, string> WorldNameOf = WorldName;
    private static List<RollChatTemplate>? _templates;
    private static List<RosterEntry> _roster = [];
    private static uint _localWorldId;
    private static long _rosterAtMs = long.MinValue;
    private static ulong _slotSignature;
    private static bool _subscribed;
    private static bool _syncFailureLogged;
    private static bool _parseFailureLogged;
    private static bool _rosterFailureLogged;
    private static bool _rosterReadFailed;
    private static int _rosterFromParty, _rosterFromCrossRealm, _rosterFromAlliance;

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

    /// <summary>名單內容（含讀取失敗旗標）有變才 +1；UI 依此與帳本版本決定要不要重建畫面資料。</summary>
    internal static int RosterVersion { get; private set; }

    internal static RosterHealth RosterHealth
        => _rosterReadFailed ? RosterHealth.Unavailable : RollWatchLogic.Health(_roster.Count, Ledger.SawOutsider);

    internal static bool RosterReadFailed => _rosterReadFailed;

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

            foreach (var t in templates)
            {
                if (t.Kind != RollChatKind.Award || t.LogKind != logKind) continue;
                Ledger.CountAwardKindMessage(logKind);
                break;
            }

            var pieces = RollChatPieces.FromSeString(message, p => p.World.RowId, WorldNameOf);
            RefreshRoster(false);
            var isRollKind = false;
            foreach (var t in templates)
            {
                if (t.LogKind != logKind) continue;
                isRollKind |= t.Kind != RollChatKind.Award;
                var ev = RollChatParser.Parse(t, pieces, _roster, _localWorldId);
                if (ev == null) continue;
                Ledger.Record(ev, NowMs, _roster);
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

        var wasActive = Ledger.Active;
        var summary = Ledger.SyncSlots(Slots, NowMs);
        if (!wasActive && Ledger.Active)
        {
            RefreshRoster(true);
            Svc.Log.Information($"{Prefix} 擲骰名單：本輪開始，名單 {_roster.Count} 人{RosterBreakdown()}");
        }

        if (summary == null) return;
        ForceFloating = false;
        Svc.Log.Information($"{Prefix} 擲骰名單統計：{summary}；名單 {_roster.Count} 人{RosterBreakdown()}");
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
    /// 自己＋小隊（遊戲小隊與跨伺服器小隊都讀、依名字＋伺服器去重）；看到名單外的人擲骰時才把團隊其他小隊加進來
    /// ——各小隊寶箱分開時，加進來只會讓「還沒看到」多出一堆不相干的人。
    /// 副本內（含任務搜尋器湊的跨伺服器隊伍）成員在遊戲小隊；跨伺服器招募小隊在副本外只在 InfoProxyCrossRealm。
    /// </summary>
    private static void RefreshRoster(bool force)
    {
        var now = NowMs;
        if (!force && !RollWatchLogic.IsDue(now, _rosterAtMs, RosterRefreshMs)) return;
        _rosterAtMs = now;

        var roster = new List<RosterEntry>();
        var wasReadFailed = _rosterReadFailed;
        _rosterFromParty = _rosterFromCrossRealm = _rosterFromAlliance = 0;
        _rosterReadFailed = false;
        try
        {
            var local = Svc.Objects.LocalPlayer;
            if (local == null)
            {
                PublishRoster(roster, wasReadFailed);
                return;
            }

            _localWorldId = local.CurrentWorld.RowId;
            AddMember(roster, local.Name.TextValue, local.HomeWorld.RowId, true);
            foreach (var m in Svc.Party)
                if (AddMember(roster, m.Name.TextValue, m.World.RowId, false)) _rosterFromParty++;
            if (UniversalParty.IsCrossWorldParty)
                foreach (var m in UniversalParty.Members)
                    if (AddMember(roster, m.Name, m.HomeWorld.RowId, false)) _rosterFromCrossRealm++;
            if (Ledger.SawOutsider)
                _rosterFromAlliance = AddAllianceMembers(roster);
        }
        catch (Exception ex)
        {
            _rosterReadFailed = true;
            if (!_rosterFailureLogged)
            {
                _rosterFailureLogged = true;
                Svc.Log.Warning(ex, $"{Prefix} 擲骰名單：讀取小隊名單失敗（之後同樣的失敗不再記錄）");
            }
        }

        PublishRoster(roster, wasReadFailed);
    }

    // 內容沒變就沿用舊清單、不換版本：UI 只在版本變時重建，每秒重讀名單不該讓它每秒重建。
    private static void PublishRoster(List<RosterEntry> roster, bool wasReadFailed)
    {
        if (wasReadFailed == _rosterReadFailed && roster.SequenceEqual(_roster)) return;
        _roster = roster;
        RosterVersion++;
    }

    /// <summary>只有計數與來源，不含角色名。</summary>
    private static string RosterBreakdown()
    {
        bool crossWorld;
        try
        {
            crossWorld = UniversalParty.IsCrossWorldParty;
        }
        catch (Exception)
        {
            crossWorld = false;
        }

        return $"（自己 {(_roster.Count > 0 ? 1 : 0)}、小隊 {_rosterFromParty}、跨伺服器小隊 {_rosterFromCrossRealm}（旗標 {crossWorld}）"
               + $"、團隊 {_rosterFromAlliance}；遊戲小隊人數 {Svc.Party.Length}；讀取失敗 {_rosterReadFailed}；狀態 {RosterHealth}）";
    }

    private static bool AddMember(List<RosterEntry> roster, string? name, uint worldId, bool isSelf)
    {
        var clean = RollChatText.Normalize(name);
        if (clean.Length == 0) return false;
        foreach (var r in roster)
            if (r.WorldId == worldId && string.Equals(r.Name, clean, StringComparison.Ordinal)) return false;
        roster.Add(new RosterEntry(clean, worldId, RollChatText.Normalize(WorldName(worldId)), isSelf));
        return true;
    }

    private static int AddAllianceMembers(List<RosterEntry> roster)
    {
        GroupManager* gm;
        try
        {
            gm = GroupManager.Instance();
        }
        catch (InvalidOperationException)
        {
            return 0;
        }

        if (gm == null || !gm->MainGroup.IsAlliance) return 0;
        var added = 0;
        foreach (ref readonly var m in gm->MainGroup.AllianceMembers)
        {
            if ((m.Flags & 1) == 0) continue;
            if (AddMember(roster, m.NameString, m.HomeWorld, false)) added++;
        }

        return added;
    }
}
