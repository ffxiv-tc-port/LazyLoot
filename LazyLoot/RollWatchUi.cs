using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using ECommons;
using ECommons.DalamudServices;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace LazyLoot;

/// <summary>
/// 擲骰名單視窗。兩個實例：貼在遊戲拾取視窗（NeedGreed）旁邊的、以及拾取視窗沒開時的浮動小窗。
/// 浮動小窗只在有戰利品擱置超過設定秒數（或 /lazy rolls）時出現，避免每次拾取都跳出來。
/// 拾取視窗的指標只在 DrawConditions 那一幀讀，只保留螢幕座標。
/// </summary>
public unsafe class RollWatchUi : Window
{
    private const string LootAddonName = "NeedGreed";

    private readonly bool _docked;
    private Vector2 _position;
    private Vector2 _pivot;

    // 「已等 N 秒」那段字每秒只重組一次；其餘欄位只在重建時算。
    private sealed class ItemLines(string header, int done, int listed, long firstSeenMs, string? rolled, string? waiting, WaitingShown waitingShown, bool selfPassed)
    {
        public readonly string Header = header;
        public readonly int Done = done;
        public readonly int Listed = listed;
        public readonly long FirstSeenMs = firstSeenMs;
        public readonly string? Rolled = rolled;
        public readonly string? Waiting = waiting;
        public readonly WaitingShown WaitingShown = waitingShown;
        public readonly bool SelfPassed = selfPassed;
        private long _countsSecond = -1;
        private string _counts = string.Empty;

        public string Counts(long nowMs)
        {
            var seconds = Math.Max(0, nowMs - FirstSeenMs) / 1000;
            if (seconds == _countsSecond) return _counts;
            _countsSecond = seconds;
            _counts = "rolled ??/??, ??s".Loc(Done, Listed, seconds);
            return _counts;
        }
    }

    private List<ItemLines> _lines = [];
    private RosterHealth _rosterHealth;
    // 重建條件：帳本或名單換了版本、或到了開獎後 5 秒退路的時刻；初值讓第一次一定重建。
    private int _viewVersion = -1;
    private int _rosterVersion = -1;
    private long _nextSettleDueMs = long.MaxValue;
    private int _closedSessionId = -1;
    private bool _seenOpen = true;

    public RollWatchUi(bool docked) : base(docked ? "###LazyLootRollWatchDocked" : "Roll List".Loc() + "###LazyLootRollWatchFloating",
        ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav |
        ImGuiWindowFlags.NoDocking |
        (docked ? ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings : ImGuiWindowFlags.None))
    {
        _docked = docked;
        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        AllowPinning = !docked;
        AllowClickthrough = false;
        ShowCloseButton = !docked;
    }

    /// <summary>每幀由外部呼叫：浮動小窗被使用者關掉後，這一輪不再出現、下一輪拾取再打開。</summary>
    /// <remarks>
    /// 不能靠 OnClose 記「哪一輪被關」：Dalamud 要等下一次 Draw 看到 IsOpen 仍是 false 才呼叫 OnClose，
    /// 而這裡在兩次 Draw 之間就會把它打開，OnClose 永遠不跑。所以自己比對上一幀與這一幀的 IsOpen。
    /// </remarks>
    internal void ReopenForNewSession()
    {
        if (_seenOpen && !IsOpen) MarkClosedThisSession();
        if (!IsOpen && RollWatch.State.SessionId != _closedSessionId) IsOpen = true;
        _seenOpen = IsOpen;
    }

    public override void OnClose()
    {
        MarkClosedThisSession();
        base.OnClose();
    }

    private void MarkClosedThisSession()
    {
        var session = RollWatch.State.SessionId;
        if (_closedSessionId == session) return;
        _closedSessionId = session;
        Svc.Log.Information($"[LazyLoot] 擲骰名單：本輪浮動名單已關閉（第 {session} 輪），下一輪拾取再出現");
    }

    public override bool DrawConditions()
    {
        if (LazyLoot.Config is not { ShowRollWatch: true }) return false;
        if (!RollWatch.State.Active) return false;

        var lootOpen = TryGetLootWindowRect(out var addonPos, out var addonSize);
        if (_docked != lootOpen) return false;
        if (!_docked && !LazyLoot.Config.ShowRollWatchFloating && !RollWatch.ForceFloating) return false;

        RefreshView();
        if (_lines.Count == 0) return false;

        if (_docked)
        {
            var viewport = ImGuiHelpers.MainViewport;
            var gap = 4f * ImGui.GetFontSize() / 16f;
            var right = addonPos.X + addonSize.X + gap;
            var room = viewport.Pos.X + viewport.Size.X - right;
            var wantWidth = 260f * ImGui.GetFontSize() / 16f;
            if (room >= wantWidth)
            {
                _position = new Vector2(right, addonPos.Y);
                _pivot = Vector2.Zero;
            }
            else
            {
                _position = new Vector2(addonPos.X - gap, addonPos.Y);
                _pivot = new Vector2(1f, 0f);
            }

            return true;
        }

        if (RollWatch.ForceFloating) return true;
        var delayMs = Math.Max(0, LazyLoot.Config.RollWatchFloatingDelaySeconds) * 1000L;
        var now = RollWatch.NowMs;
        foreach (var line in _lines)
            if (now - line.FirstSeenMs >= delayMs) return true;
        return false;
    }

    public override void PreDraw()
    {
        if (_docked)
            ImGui.SetNextWindowPos(_position, ImGuiCond.Always, _pivot);
        else
            ImGui.SetNextWindowPos(ImGuiHelpers.MainViewport.Pos + new Vector2(100, 200), ImGuiCond.FirstUseEver);
        base.PreDraw();
    }

    public override void Draw()
    {
        var maxWidth = 320f * ImGui.GetFontSize() / 16f;
        ImGui.TextColored(ImGuiColors.DalamudGrey, "Roll List".Loc());
        ImGui.SameLine();
        ImGui.TextColored(ImGuiColors.DalamudGrey, "(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 22f);
            ImGui.TextUnformatted("Rolled: players whose \"cast lots\" message appeared in chat (need or greed).\n\nNot seen rolling (or passed): the game never announces a pass, so everyone on this list has either not rolled yet or already passed. Only you know your own pass for sure, so you are left off once you pass.\n\nThe list only covers your own party unless someone outside it is seen rolling.".Loc());
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }

        if (_rosterHealth != RosterHealth.Ok)
        {
            ImGui.TextColored(ImGuiColors.DalamudYellow, _rosterHealth == RosterHealth.OnlySelf
                ? "Only you were read from the party list: others are shown only once seen rolling.".Loc()
                : "Party list unavailable: only players seen rolling are shown.".Loc());
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(RosterReason());
        }

        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + maxWidth);
        var now = RollWatch.NowMs;
        foreach (var line in _lines)
        {
            ImGui.Separator();
            DrawItem(line, now);
        }

        ImGui.PopTextWrapPos();
    }

    private void DrawItem(ItemLines line, long nowMs)
    {
        ImGui.TextUnformatted(line.Header);
        var headerHovered = ImGui.IsItemHovered();
        ImGui.SameLine();
        ImGui.TextColored(ImGuiColors.DalamudGrey, line.Counts(nowMs));
        headerHovered |= ImGui.IsItemHovered();

        if (line.Rolled != null)
        {
            if (_docked) ImGui.TextColored(ImGuiColors.HealerGreen, line.Rolled);
            else if (headerHovered) ImGui.SetTooltip(line.Rolled);
        }

        switch (line.WaitingShown)
        {
            case WaitingShown.AllRolled:
                ImGui.TextColored(ImGuiColors.HealerGreen, "Everyone listed has rolled - waiting for the result.".Loc());
                break;
            case WaitingShown.Unknown:
                ImGui.TextColored(ImGuiColors.DalamudGrey, "Not seen rolling (or passed): ? (party list unavailable)".Loc());
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(RosterReason());
                break;
            default:
                ImGui.TextColored(ImGuiColors.DalamudYellow with { W = 0.75f }, line.Waiting ?? string.Empty);
                break;
        }

        if (line.SelfPassed)
            ImGui.TextColored(ImGuiColors.DalamudGrey, "You passed on this item.".Loc());
    }

    private string RosterReason()
    {
        if (RollWatch.RosterReadFailed) return "Reading the party list failed; details are in dalamud.log.".Loc();
        return _rosterHealth == RosterHealth.OnlySelf
            ? "The game's party list and cross-world party list both contain only you.".Loc()
            : "Your character could not be read yet (for example while changing areas).".Loc();
    }

    private static ItemLines ToLines(RollWatchItem item, RosterHealth health, long nowMs)
    {
        var copies = item.Copies > 1 ? $" ×{item.Copies}" : string.Empty;
        var done = item.Rolled.Count(r => r.Count >= item.Copies);
        var listed = item.Rolled.Select(r => r.Id).Concat(item.Waiting.Select(w => w.Id)).Distinct().Count();
        return new ItemLines(
            item.Name + copies,
            done,
            listed,
            nowMs - item.AgeMs,
            item.Rolled.Count > 0 ? "Rolled: ??".Loc(Join(item.Rolled, item.Copies)) : null,
            item.Waiting.Count > 0 ? "Not seen rolling (or passed): ??".Loc(Join(item.Waiting, item.Copies)) : null,
            RollWatchLogic.Waiting(item, health),
            item.Self == SelfRollState.Passed);
    }

    private static string Join(List<RollWatchMember> members, int copies)
        => string.Join("、", members.Select(m =>
        {
            var name = m.IsSelf ? "You".Loc() : m.Display;
            return copies > 1 ? $"{name}({m.Count}/{copies})" : name;
        }));

    private void RefreshView()
    {
        var now = RollWatch.NowMs;
        var ledger = RollWatch.State;
        var roster = RollWatch.Roster;
        if (ledger.Version == _viewVersion && RollWatch.RosterVersion == _rosterVersion && now < _nextSettleDueMs) return;
        var items = ledger.BuildView(roster, now);
        _rosterHealth = RollWatch.RosterHealth;
        _lines = items.Select(i => ToLines(i, _rosterHealth, now)).ToList();
        _viewVersion = ledger.Version;
        _rosterVersion = RollWatch.RosterVersion;
        _nextSettleDueMs = ledger.NextSettleDueMs(now);
    }

    private static bool TryGetLootWindowRect(out Vector2 pos, out Vector2 size)
    {
        pos = size = Vector2.Zero;
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(LootAddonName, out var addon)) return false;
        if (!GenericHelpers.IsAddonReady(addon) || addon->RootNode == null || !addon->IsVisible) return false;

        var width = addon->RootNode->Width * addon->Scale;
        var height = addon->RootNode->Height * addon->Scale;
        if (width <= 0 || height <= 0) return false;

        pos = ImGuiHelpers.MainViewport.Pos + new Vector2(addon->X, addon->Y);
        size = new Vector2(width, height);
        return true;
    }
}
