using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Lumina.Text.ReadOnly;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace LazyLoot;

// 本檔是純邏輯（不碰 Svc／原生記憶體），離線探針直接呼叫。
// 契約：所有比對都用「剝掉私用區字元（跨界圖示等）後的文字」，名單端與訊息端剝法一致。

public enum RollChatKind
{
    /// <summary>「某某對某物擲骰。」：按下需求或貪婪的通知；放棄沒有對應訊息。</summary>
    Cast,
    /// <summary>「某某在需求條件下對「某物」擲出了 N 點。」：開獎。</summary>
    Result,
    /// <summary>「某物分配給了某某。」</summary>
    Award,
}

public enum RollChatHole
{
    Who,
    Item,
    Number,
    Text,
}

/// <summary>擲骰相關 LogMessage 列的樣板：字面段取自遊戲資料表，空洞依列號給角色。</summary>
public sealed class RollChatTemplate
{
    private readonly Regex _before;
    private readonly Regex _after;
    private readonly Regex _full;

    public RollChatKind Kind { get; }
    public int LogKind { get; }
    public string Literals { get; }

    private RollChatTemplate(RollChatKind kind, int logKind, Regex before, Regex after, Regex full, string literals)
    {
        Kind = kind;
        LogKind = logKind;
        _before = before;
        _after = after;
        _full = full;
        Literals = literals;
    }

    /// <summary>
    /// <paramref name="segments"/>：字面字串或 null（巨集空洞），依出現順序；<paramref name="holes"/> 依序給每個空洞的角色。
    /// 形狀不符（空洞數不等、不是恰好一個 Who 與一個 Item）回 null ⇒ 該列停用，不猜。
    /// </summary>
    public static RollChatTemplate? Build(RollChatKind kind, int logKind, IReadOnlyList<string?> segments, IReadOnlyList<RollChatHole> holes)
    {
        var holeCount = 0;
        foreach (var s in segments)
            if (s == null) holeCount++;
        if (holeCount != holes.Count) return null;

        var whoCount = 0;
        var itemCount = 0;
        foreach (var h in holes)
        {
            if (h == RollChatHole.Who) whoCount++;
            if (h == RollChatHole.Item) itemCount++;
        }
        if (whoCount != 1 || itemCount != 1) return null;

        var before = new StringBuilder("^");
        var after = new StringBuilder("^");
        var full = new StringBuilder("^");
        var literals = new StringBuilder();
        var seenWho = false;
        var holeIndex = 0;
        foreach (var seg in segments)
        {
            string piece;
            if (seg == null)
            {
                var role = holes[holeIndex++];
                if (role == RollChatHole.Who)
                {
                    seenWho = true;
                    full.Append("(?<who>.+?)");
                    continue;
                }

                piece = role switch
                {
                    RollChatHole.Item => "(?<item>.+?)(?:×(?<count>[0-9,]+))?",
                    RollChatHole.Number => "[0-9,]+",
                    _ => ".+?",
                };
            }
            else
            {
                var lit = RollChatText.Normalize(seg);
                if (lit.Length == 0) continue;
                piece = Regex.Escape(lit);
                if (literals.Length > 0) literals.Append('|');
                literals.Append(lit);
            }

            (seenWho ? after : before).Append(piece);
            full.Append(piece);
        }

        before.Append('$');
        after.Append('$');
        full.Append('$');
        const RegexOptions opts = RegexOptions.CultureInvariant | RegexOptions.Singleline;
        return new RollChatTemplate(kind, logKind, new Regex(before.ToString(), opts), new Regex(after.ToString(), opts),
            new Regex(full.ToString(), opts), literals.ToString());
    }

    /// <summary>從遊戲資料表列文字建樣板：文字 payload＝字面段、巨集＝空洞。</summary>
    public static RollChatTemplate? FromRow(RollChatKind kind, int logKind, ReadOnlySeString text, IReadOnlyList<RollChatHole> holes)
    {
        var segments = new List<string?>();
        foreach (var p in text)
        {
            if (p.Type == ReadOnlySePayloadType.Text)
                segments.Add(Encoding.UTF8.GetString(p.Body.Span));
            else if (p.Type == ReadOnlySePayloadType.Macro)
                segments.Add(null);
        }

        return Build(kind, logKind, segments, holes);
    }

    /// <summary>不知道 Who 在哪時：整句比對，Who 取最短。</summary>
    internal Match MatchFull(string text) => _full.Match(text);

    /// <summary>Who 已從別處確定時：分別比對它前面與後面的文字。</summary>
    internal bool MatchAround(string beforeWho, string afterWho, out Match? itemMatch)
    {
        itemMatch = null;
        var b = _before.Match(beforeWho);
        if (!b.Success) return false;
        var a = _after.Match(afterWho);
        if (!a.Success) return false;
        itemMatch = b.Groups["item"].Success ? b : a;
        return true;
    }
}

public readonly record struct RollerId(string Name, uint WorldId)
{
    /// <summary>世界 0＝不知道，視為萬用。</summary>
    public bool SameAs(RollerId other)
        => string.Equals(Name, other.Name, StringComparison.Ordinal)
           && (WorldId == 0 || other.WorldId == 0 || WorldId == other.WorldId);
}

/// <summary>名單上一個人；<see cref="WorldName"/> 用來比對「名字＋世界名」的顯示形式。</summary>
public sealed record RosterEntry(string Name, uint WorldId, string WorldName, bool IsSelf)
{
    public RollerId Id => new(Name, WorldId);
}

/// <summary>聊天訊息拆成與 Dalamud 型別無關的幾段，方便離線餵資料。</summary>
public sealed class RollChatPieces
{
    public string FullText = string.Empty;
    public string? PlayerName;
    public uint PlayerWorldId;
    /// <summary>玩家連結之前／連結結束之後的文字；沒有玩家連結或找不到連結結尾時為 null。</summary>
    public string? TextBeforePlayer;
    public string? TextAfterPlayer;
    public uint ItemId;
    public bool HasPlayerPayload;
    public bool HasItemPayload;

    /// <param name="worldNameOf">
    /// 跨伺服器玩家的連結結尾之後才是「跨界圖示＋伺服器名」；給了就把這段從連結後文字剝掉
    /// （伺服器以連結 payload 的世界 id 為準），沒給就照原樣保留。
    /// </param>
    public static RollChatPieces FromSeString(SeString message, Func<PlayerPayload, uint> worldOf, Func<uint, string>? worldNameOf = null)
    {
        var pieces = new RollChatPieces();
        var all = new StringBuilder();
        var before = new StringBuilder();
        var after = new StringBuilder();
        var state = 0; // 0＝玩家連結前、1＝連結內、2＝連結結束後
        var stripWorld = false;
        foreach (var payload in message.Payloads)
        {
            switch (payload)
            {
                case PlayerPayload player when !pieces.HasPlayerPayload:
                    pieces.HasPlayerPayload = true;
                    pieces.PlayerName = player.PlayerName;
                    pieces.PlayerWorldId = worldOf(player);
                    state = 1;
                    continue;
                case ItemPayload item when !pieces.HasItemPayload:
                    pieces.HasItemPayload = true;
                    pieces.ItemId = item.ItemId;
                    continue;
                case RawPayload raw when state == 1 && IsLinkTerminator(raw):
                    state = 2;
                    continue;
                case IconPayload { Icon: BitmapFontIcon.CrossWorld } when state == 2 && after.Length == 0:
                    stripWorld = worldNameOf != null && pieces.PlayerWorldId != 0;
                    continue;
                case ITextProvider tp:
                    var t = tp.Text;
                    all.Append(t);
                    if (state == 0) before.Append(t);
                    else if (state == 2)
                    {
                        if (stripWorld)
                        {
                            stripWorld = false;
                            var world = worldNameOf!(pieces.PlayerWorldId);
                            if (world.Length > 0 && t.StartsWith(world, StringComparison.Ordinal)) t = t[world.Length..];
                        }

                        after.Append(t);
                    }

                    continue;
            }
        }

        pieces.FullText = RollChatText.Normalize(all.ToString());
        if (state == 2)
        {
            pieces.TextBeforePlayer = RollChatText.Normalize(before.ToString());
            pieces.TextAfterPlayer = RollChatText.Normalize(after.ToString());
        }

        return pieces;
    }

    private static bool IsLinkTerminator(RawPayload raw)
    {
        var d = raw.Data;
        return d.Length >= 4 && d[0] == 0x02 && d[1] == 0x27 && d[3] == 0xCF;
    }
}

public sealed class RollChatEvent
{
    public RollChatKind Kind;
    public RollerId Who;
    /// <summary>Who 對上名單（或來自玩家連結）＝true；只能從文字猜的＝false。</summary>
    public bool WhoResolved;
    public string ItemText = string.Empty;
    public uint ItemId;
    public bool HadPlayerPayload;
    public bool HadItemPayload;
    public RollMatchVia Via;
}

/// <summary>Who 是怎麼認出來的；只用於統計行。</summary>
public enum RollMatchVia
{
    Guess,
    PlayerLink,
    RosterNameWorld,
    RosterName,
}

public static class RollChatText
{
    /// <summary>剝掉控制字元與私用區字元（跨界圖示、自動翻譯括號），再去頭尾空白。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7F || (c >= 0xE000 && c <= 0xF8FF)) continue;
            sb.Append(c);
        }

        return sb.ToString().Trim();
    }
}

public static class RollChatParser
{
    /// <summary>
    /// 依序試三條路：玩家連結＞名單比對（名字＋世界名優先於純名字）＞整句猜。
    /// <paramref name="localWorldId"/>：同名多人只對上純名字時，偏好這個世界的人（遊戲對同世界玩家不顯示世界名）。
    /// </summary>
    public static RollChatEvent? Parse(RollChatTemplate template, RollChatPieces pieces, IReadOnlyList<RosterEntry> roster, uint localWorldId)
    {
        if (pieces.HasPlayerPayload && pieces.TextBeforePlayer != null && pieces.TextAfterPlayer != null
            && template.MatchAround(pieces.TextBeforePlayer, pieces.TextAfterPlayer, out var linked))
        {
            return Make(template, pieces, linked!, new RollerId(RollChatText.Normalize(pieces.PlayerName), pieces.PlayerWorldId), RollMatchVia.PlayerLink);
        }

        var text = pieces.FullText;
        RosterEntry? best = null;
        Match? bestMatch = null;
        var bestLength = -1;
        var bestVia = RollMatchVia.Guess;
        foreach (var entry in roster)
        {
            TryForm(entry, entry.Name + entry.WorldName, entry.WorldName.Length > 0 ? RollMatchVia.RosterNameWorld : RollMatchVia.RosterName);
            TryForm(entry, entry.Name, RollMatchVia.RosterName);
        }

        if (best != null)
            return Make(template, pieces, bestMatch!, best.Id, bestVia);

        var full = template.MatchFull(text);
        if (!full.Success) return null;
        return Make(template, pieces, full, new RollerId(full.Groups["who"].Value, 0), RollMatchVia.Guess);

        void TryForm(RosterEntry entry, string form, RollMatchVia via)
        {
            if (form.Length == 0 || form.Length < bestLength) return;
            for (var at = text.IndexOf(form, StringComparison.Ordinal); at >= 0;
                 at = text.IndexOf(form, at + 1, StringComparison.Ordinal))
            {
                if (!template.MatchAround(text[..at], text[(at + form.Length)..], out var m)) continue;
                var better = form.Length > bestLength
                             || (best != null && best.WorldId != localWorldId && entry.WorldId == localWorldId);
                if (!better) return;
                best = entry;
                bestMatch = m;
                bestLength = form.Length;
                bestVia = via;
                return;
            }
        }
    }

    private static RollChatEvent Make(RollChatTemplate template, RollChatPieces pieces, Match itemMatch, RollerId who, RollMatchVia via)
        => new()
        {
            Kind = template.Kind,
            Who = who,
            WhoResolved = via != RollMatchVia.Guess,
            Via = via,
            ItemText = RollChatText.Normalize(itemMatch.Groups["item"].Value),
            ItemId = pieces.ItemId,
            HadPlayerPayload = pieces.HasPlayerPayload,
            HadItemPayload = pieces.HasItemPayload,
        };
}
