using System;
using System.Collections.Generic;
using System.Linq;

namespace LazyLoot;

/// <summary>本機玩家自己在某件戰利品上的狀態（來自拾取清單，是確定值）。</summary>
public enum SelfRollState
{
    Unknown,
    NotRolled,
    Rolled,
    Passed,
}

/// <summary>拾取清單一格的快照；名字由呼叫端查好。</summary>
public readonly record struct LootSlotInfo(uint ChestObjectId, uint ChestItemIndex, uint ItemId, string Name, SelfRollState Self, bool Awarded);

public sealed class RollWatchMember
{
    public RollerId Id;
    public string Display = string.Empty;
    public bool IsSelf;
    /// <summary>看到的擲骰次數（同名多件時可能小於件數）。</summary>
    public int Count;
}

public sealed class RollWatchItem
{
    public string Name = string.Empty;
    public int Copies;
    public long AgeMs;
    public SelfRollState Self;
    public readonly List<RollWatchMember> Rolled = [];
    /// <summary>名單上還沒看到擲骰的人：可能還沒按，也可能已放棄（放棄沒有聊天通知）。</summary>
    public readonly List<RollWatchMember> Waiting = [];
}

/// <summary>名單讀取狀態：不是 Ok 時，列上要看得出「讀不到」，不能把空的等待名單畫成「都擲完了」。</summary>
public enum RosterHealth
{
    Ok,
    /// <summary>名單是空的（連自己都讀不到）。</summary>
    Unavailable,
    /// <summary>只讀到自己，卻看到別人擲骰。</summary>
    OnlySelf,
}

/// <summary>某件戰利品的「還沒看到擲骰」那一列要畫成什麼。</summary>
public enum WaitingShown
{
    AllRolled,
    Listed,
    Unknown,
}

public static class RollWatchLogic
{
    /// <summary><paramref name="lastMs"/>＝long.MinValue 代表從沒做過；直接相減會溢位成負數而永遠不到期。</summary>
    public static bool IsDue(long nowMs, long lastMs, long intervalMs)
        => lastMs == long.MinValue || nowMs - lastMs >= intervalMs;

    public static RosterHealth Health(int rosterCount, bool sawOthersRolling)
        => rosterCount == 0 ? RosterHealth.Unavailable
            : rosterCount == 1 && sawOthersRolling ? RosterHealth.OnlySelf
            : RosterHealth.Ok;

    public static WaitingShown Waiting(RollWatchItem item, RosterHealth health)
        => item.Waiting.Count > 0 ? WaitingShown.Listed
            : health == RosterHealth.Ok ? WaitingShown.AllRolled
            : WaitingShown.Unknown;
}

/// <summary>
/// 一輪拾取（拾取清單從有東西到清空）的擲骰帳本。純邏輯，單執行緒（框架執行緒）使用。
/// 契約：物品以「剝過的名稱文字」當鍵；同名多件合併成一列，件數＝目前清單裡這個名字的格數。
/// </summary>
public sealed class RollLedger
{
    /// <summary>開獎後這麼久都沒看到分配訊息，就當這件已定案（分配訊息對不上時的退路）。</summary>
    public const long SettleAfterResultMs = 5000;
    /// <summary>擲骰通知比該物品第一則開獎／分配早這麼多以上，才算「開獎前就收到」。</summary>
    public const long EarlyMarginMs = 1000;

    private sealed class ItemState
    {
        public string Name = string.Empty;
        public int Copies;
        public long FirstSeenMs;
        public SelfRollState Self;
        public bool AllAwarded;
        public readonly Dictionary<RollerId, int> Marks = [];
        public readonly Dictionary<RollerId, int> Results = [];
        public int Awards;
        public long? FirstRevealMs;
        public long LastResultMs;
    }

    private readonly record struct MarkStamp(string Key, long AtMs);

    private readonly Dictionary<string, ItemState> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> _nameById = [];
    private readonly HashSet<(uint, uint, uint)> _slotsSeen = [];
    private readonly List<MarkStamp> _marks = [];
    private readonly HashSet<RollerId> _outsiders = [];

    private int _results, _awards, _unparsed, _whoUnresolved, _itemUnmatched, _playerLinks, _itemLinks, _events;
    private int _viaLink, _viaNameWorld, _viaName;
    private int _awardKindMessages, _awardLogKind = -1;
    private long _sessionStartMs;

    public bool Active { get; private set; }
    /// <summary>每開一輪 +1；UI 用它判斷「這一輪已經被使用者關掉」。</summary>
    public int SessionId { get; private set; }
    /// <summary>內容有變就 +1，UI 依此決定要不要重建畫面資料。</summary>
    public int Version { get; private set; }
    /// <summary>本輪看到名單外的人擲骰（例如團隊其他小隊）。</summary>
    public bool SawOutsider => _outsiders.Count > 0;

    /// <summary>同步拾取清單。清單由有變空時回傳本輪統計（只有計數），否則回 null。</summary>
    public string? SyncSlots(IReadOnlyList<LootSlotInfo> slots, long nowMs)
    {
        if (slots.Count == 0)
        {
            if (!Active) return null;
            var summary = Summarize(nowMs);
            Reset();
            return summary;
        }

        if (!Active)
        {
            Reset();
            Active = true;
            SessionId++;
            _sessionStartMs = nowMs;
        }

        foreach (var s in _items.Values)
        {
            s.Copies = 0;
            s.AllAwarded = true;
            s.Self = SelfRollState.Unknown;
        }

        foreach (var slot in slots)
        {
            var key = RollChatText.Normalize(slot.Name);
            if (key.Length == 0) key = "#" + slot.ItemId;
            _slotsSeen.Add((slot.ChestObjectId, slot.ChestItemIndex, slot.ItemId));
            _nameById[slot.ItemId] = key;
            var st = GetOrAdd(key, nowMs);
            st.AllAwarded = (st.Copies == 0 || st.AllAwarded) && slot.Awarded;
            st.Copies++;
            if (st.Self == SelfRollState.Unknown || slot.Self == SelfRollState.NotRolled)
                st.Self = slot.Self;
        }

        Version++;
        return null;
    }

    public void CountUnparsed()
    {
        if (Active) _unparsed++;
    }

    /// <summary>
    /// 分配訊息那個 LogKind 的聊天則數（不論解不解得出來）：分配解析失敗不算進「解析失敗」，
    /// 這一欄才看得出「分配樣板從沒命中」是沒收到這類訊息、還是收到了卻對不上。
    /// </summary>
    public void CountAwardKindMessage(int logKind)
    {
        if (!Active) return;
        _awardKindMessages++;
        _awardLogKind = logKind;
    }

    /// <param name="roster">入帳當下的名單：擲骰／開獎者不在名單上就記成「名單外的人」（只在這裡判定，BuildView 不改狀態）。</param>
    public void Record(RollChatEvent ev, long nowMs, IReadOnlyList<RosterEntry> roster)
    {
        if (!Active) return;
        _events++;
        if (ev.HadPlayerPayload) _playerLinks++;
        if (ev.HadItemPayload) _itemLinks++;
        if (!ev.WhoResolved) _whoUnresolved++;
        switch (ev.Via)
        {
            case RollMatchVia.PlayerLink: _viaLink++; break;
            case RollMatchVia.RosterNameWorld: _viaNameWorld++; break;
            case RollMatchVia.RosterName: _viaName++; break;
        }

        var key = ResolveKey(ev);
        if (!_items.TryGetValue(key, out var st) || st.Copies == 0) _itemUnmatched++;
        st ??= GetOrAdd(key, nowMs);

        if (ev.Kind != RollChatKind.Award && !IsOnRoster(ev.Who, roster))
            _outsiders.Add(ev.Who);

        switch (ev.Kind)
        {
            case RollChatKind.Cast:
                Bump(st.Marks, ev.Who);
                _marks.Add(new MarkStamp(key, nowMs));
                break;
            case RollChatKind.Result:
                Bump(st.Results, ev.Who);
                st.FirstRevealMs ??= nowMs;
                st.LastResultMs = nowMs;
                _results++;
                break;
            case RollChatKind.Award:
                st.Awards++;
                st.FirstRevealMs ??= nowMs;
                _awards++;
                break;
        }

        Version++;
    }

    /// <summary>
    /// 目前還沒定案的戰利品，以及每件的已擲／還沒看到。<paramref name="roster"/> 是自己小隊（必要時含團隊）。
    /// 自己的狀態以拾取清單為準：放棄了就不列在等待裡。
    /// </summary>
    public List<RollWatchItem> BuildView(IReadOnlyList<RosterEntry> roster, long nowMs)
    {
        var view = new List<RollWatchItem>();
        if (!Active) return view;

        var duplicateNames = roster.GroupBy(r => r.Name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var st in _items.Values)
        {
            if (IsSettled(st, nowMs)) continue;

            var item = new RollWatchItem
            {
                Name = st.Name,
                Copies = st.Copies,
                AgeMs = nowMs - st.FirstSeenMs,
                Self = st.Self,
            };

            var credited = new HashSet<RollerId>();
            foreach (var member in roster)
            {
                var count = CountFor(st, member.Id, credited);
                if (member.IsSelf)
                {
                    if (st.Self == SelfRollState.Passed) continue;
                    if (st.Self == SelfRollState.Rolled) count = Math.Max(count, st.Copies);
                }

                var row = new RollWatchMember
                {
                    Id = member.Id,
                    IsSelf = member.IsSelf,
                    Count = Math.Min(count, st.Copies),
                    Display = duplicateNames.Contains(member.Name) && member.WorldName.Length > 0
                        ? $"{member.Name}@{member.WorldName}"
                        : member.Name,
                };
                if (row.Count > 0) item.Rolled.Add(row);
                if (row.Count < st.Copies) item.Waiting.Add(row);
            }

            foreach (var id in st.Marks.Keys.Concat(st.Results.Keys).Distinct())
            {
                if (credited.Contains(id)) continue;
                credited.Add(id);
                item.Rolled.Add(new RollWatchMember
                {
                    Id = id,
                    Display = id.Name,
                    Count = Math.Min(Math.Max(Get(st.Marks, id), Get(st.Results, id)), st.Copies),
                });
            }

            view.Add(item);
        }

        return view;
    }

    /// <summary>
    /// 不靠新訊息、只因時間過去而會改變 <see cref="BuildView"/> 結果的最早時刻（開獎後 5 秒的退路）；沒有＝long.MaxValue。
    /// </summary>
    public long NextSettleDueMs(long nowMs)
    {
        var next = long.MaxValue;
        if (!Active) return next;
        foreach (var st in _items.Values)
        {
            if (st.Copies == 0 || st.AllAwarded || st.Awards != 0 || st.Results.Count == 0) continue;
            var due = st.LastResultMs + SettleAfterResultMs;
            if (due > nowMs && due < next) next = due;
        }

        return next;
    }

    private static bool IsOnRoster(RollerId who, IReadOnlyList<RosterEntry> roster)
    {
        foreach (var member in roster)
            if (who.SameAs(member.Id)) return true;
        return false;
    }

    private static int CountFor(ItemState st, RollerId member, HashSet<RollerId> credited)
    {
        var marks = 0;
        var results = 0;
        foreach (var (id, n) in st.Marks)
        {
            if (!id.SameAs(member)) continue;
            marks += n;
            credited.Add(id);
        }

        foreach (var (id, n) in st.Results)
        {
            if (!id.SameAs(member)) continue;
            results += n;
            credited.Add(id);
        }

        return Math.Max(marks, results);
    }

    private static bool IsSettled(ItemState st, long nowMs)
    {
        if (st.Copies == 0) return true;
        if (st.AllAwarded) return true;
        if (st.Awards >= st.Copies) return true;
        return st.Awards == 0 && st.Results.Count > 0 && nowMs - st.LastResultMs >= SettleAfterResultMs;
    }

    private string ResolveKey(RollChatEvent ev)
    {
        if (ev.ItemId != 0 && _nameById.TryGetValue(ev.ItemId, out var byId)) return byId;
        return ev.ItemText.Length > 0 ? ev.ItemText : "#" + ev.ItemId;
    }

    private ItemState GetOrAdd(string key, long nowMs)
    {
        if (_items.TryGetValue(key, out var st)) return st;
        st = new ItemState { Name = key, FirstSeenMs = nowMs };
        _items[key] = st;
        return st;
    }

    private static void Bump(Dictionary<RollerId, int> map, RollerId who)
        => map[who] = Get(map, who) + 1;

    private static int Get(Dictionary<RollerId, int> map, RollerId who)
        => map.TryGetValue(who, out var n) ? n : 0;

    /// <summary>
    /// 只有計數、沒有角色名。核心問題：擲骰通知是按下就送（早到）還是開獎才一起出現（擠在開獎前後）。
    /// </summary>
    public string Summarize(long nowMs)
    {
        int early = 0, burst = 0, noReveal = 0;
        foreach (var m in _marks)
        {
            var reveal = _items.TryGetValue(m.Key, out var st) ? st.FirstRevealMs : null;
            if (reveal == null) noReveal++;
            else if (reveal.Value - m.AtMs >= EarlyMarginMs) early++;
            else burst++;
        }

        return $"本輪 {_slotsSeen.Count} 件、{(nowMs - _sessionStartMs) / 1000} 秒；擲骰通知 {_marks.Count} 則"
               + $"（比該物品第一則開獎／分配早 ≥{EarlyMarginMs / 1000} 秒：{early}、開獎前 {EarlyMarginMs / 1000} 秒內或之後：{burst}、該物品沒看到開獎：{noReveal}）"
               + $"、開獎 {_results} 則、分配 {_awards} 則（分配類 LogKind {(_awardLogKind < 0 ? "?" : _awardLogKind.ToString())} 訊息 {_awardKindMessages} 則）；事件 {_events} 則中帶玩家連結 {_playerLinks}、帶物品連結 {_itemLinks}"
               + $"、對不上名單 {_whoUnresolved}、對不上拾取清單 {_itemUnmatched}；擲骰類訊息解析失敗 {_unparsed} 則"
               + $"；認出擲骰者：玩家連結 {_viaLink}、名單名字＋伺服器 {_viaNameWorld}、名單只有名字 {_viaName}";
    }

    private void Reset()
    {
        _items.Clear();
        _nameById.Clear();
        _slotsSeen.Clear();
        _marks.Clear();
        _outsiders.Clear();
        _results = _awards = _unparsed = _whoUnresolved = _itemUnmatched = _playerLinks = _itemLinks = _events = 0;
        _viaLink = _viaNameWorld = _viaName = 0;
        _awardKindMessages = 0;
        _awardLogKind = -1;
        Active = false;
        Version++;
    }
}
