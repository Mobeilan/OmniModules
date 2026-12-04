using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using OmenTools.Dalamud.Services.Game.Object.Abstractions;
using OmenTools.Dalamud.Services.Game.Object.Abstractions.ObjectKinds;
using OmniToolbox.Commands;
using OmniToolbox.Common.Module.Abstractions;
using OmniToolbox.Common.Module.Enums;
using OmniToolbox.Common.Module.Models;
using OmniToolbox.Host;
using OmniToolbox.UI;
using TreeTools.Lifecycle;

namespace SubmarineQueue;

[ModuleApiVersion(1)]
public sealed class SubmarineQueueModule : OmniModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Category = ModuleCategory.Automation,
        Author = "Mobeilan",
        Commands =
        [
            new("Start", OmniCommandCatalog.FormatModule(nameof(SubmarineQueueModule), "start")),
            new("Stop", OmniCommandCatalog.FormatModule(nameof(SubmarineQueueModule), "stop")),
        ],
    };

    public override ModuleLocalization Localization { get; } = ModuleLocalization.Create(
        new Dictionary<string, string>
        {
            ["Title"] = "收艇队列",
            ["Description"] = "按勾选顺序登录角色，收取已返航的潜水艇并按原航线再次出发。全部结束后可停在当前角色、返回角色选择或关闭游戏。",
            ["Start"] = "开始收取已勾选角色的潜水艇",
            ["Stop"] = "停止收艇队列",
        });

    private Configuration config = new();

    private GameActions? _game;
    private CollectStatistics? _stats;
    private QueueRunner? _runner;
    private PluginWindow? _window;
    private IFramework? _framework;
    private IChatGui? _chat;
    private bool _dirty;

    public override bool HasSettings => true;

    protected override void OnStart(FeatureLifetime activation)
    {
        _game = new GameActions(
            DalamudServices.ClientState,
            DalamudServices.PlayerState,
            DalamudServices.Condition,
            DalamudServices.GameGUI,
            DalamudServices.DataManager);
        NormalizeSavedWorlds();
        var collector = new SubmarineCollector(
            _game,
            new OmenActorTable(DalamudServices.ObjectTable),
            DalamudServices.GameGUI,
            DalamudServices.Condition,
            DalamudServices.DataManager);
        _stats = new CollectStatistics(config, DalamudServices.DataManager, DalamudServices.PluginLog, MarkDirty);
        _runner = new QueueRunner(_game, collector, DalamudServices.PluginLog, _stats);
        _window = new PluginWindow(config, _runner, _stats, MarkDirty);

        _framework = DalamudServices.Framework;
        _chat = DalamudServices.ChatGUI;
        activation.OnStopping(Detach);
        _framework.Update += OnFrameworkUpdate;
        _chat.ChatMessage += OnChat;
        _chat.LogMessage += OnLog;
    }

    protected override void OnStop()
    {
        _runner?.Stop();
    }

    public override bool TryHandleCommand(string arguments)
    {
        if (_runner == null)
            return false;

        switch (arguments.Trim().ToLowerInvariant())
        {
            case "start":
                _runner.Start(
                    config.Characters.Where(character => config.IsEnabled(character.ContentId)).ToList(),
                    config);
                return true;
            case "stop":
                _runner.Stop();
                return true;
            default:
                return false;
        }
    }

    public override bool DrawSettings()
    {
        _window?.Draw();
        if (!_dirty)
            return false;

        _dirty = false;
        return true;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (_runner == null)
            return;

        if (!_runner.IsRunning)
            RememberCharacters();
        _runner.Tick();
        _stats?.TickSupplies();
    }

    private void OnChat(IHandleableChatMessage message)
    {
        if (_runner is not { IsRunning: true })
            return;

        var text = message.Message.TextValue;
        _stats?.ObserveChat(message.Message);
        if (!string.IsNullOrEmpty(text))
            _runner.ObserveChat(text);
    }

    private void OnLog(ILogMessage message)
    {
        if (_runner is not { IsRunning: true })
            return;

        _stats?.ObserveLog(message);
        if (message.GameData is { IsValid: true, Value: var row })
            _runner.ObserveChat(row.Text.ToString());
    }

    private void Detach()
    {
        if (_framework != null)
            _framework.Update -= OnFrameworkUpdate;
        if (_chat != null)
        {
            _chat.ChatMessage -= OnChat;
            _chat.LogMessage -= OnLog;
        }

        _framework = null;
        _chat = null;
    }

    private void MarkDirty() => _dirty = true;

    private void RememberCharacters()
    {
        if (_game == null)
            return;

        var changed = false;
        var lobby = _game.ReadLobbyCharacters();
        if (lobby is { Count: > 0 })
            changed |= AlignToLobby(lobby);

        var current = _game.ReadCurrentCharacter();
        if (current != null)
            changed |= Upsert(current);

        if (changed)
            MarkDirty();
    }

    private void NormalizeSavedWorlds()
    {
        if (_game == null)
            return;

        var changed = false;
        foreach (var character in config.Characters)
        {
            var home = _game.ResolveWorldName(character.HomeWorldId, character.HomeWorld);
            var current = _game.ResolveWorldName(
                string.Equals(character.CurrentWorld, character.HomeWorld, StringComparison.OrdinalIgnoreCase) ? character.HomeWorldId : 0,
                character.CurrentWorld);
            if (home != character.HomeWorld)
            {
                character.HomeWorld = home;
                changed = true;
            }

            if (current != character.CurrentWorld)
            {
                character.CurrentWorld = current;
                changed = true;
            }
        }

        config.Runs ??= [];
        foreach (var run in config.Runs)
        {
            var world = _game.ResolveWorldName((int)run.WorldId, run.World);
            if (world != run.World)
            {
                run.World = world;
                changed = true;
            }
        }

        if (changed)
            MarkDirty();
    }

    private bool AlignToLobby(List<CharacterRecord> lobby)
    {
        foreach (var entry in lobby)
        {
            var previous = config.Characters.Find(existing => existing.ContentId == entry.ContentId);
            if (previous != null)
                entry.CopySupplyFrom(previous);
        }

        var seen = lobby.Select(character => character.ContentId).ToHashSet();
        var merged = new List<CharacterRecord>(lobby);
        foreach (var old in config.Characters)
        {
            if (!seen.Contains(old.ContentId))
                merged.Add(old);
        }

        if (Same(merged, config.Characters))
            return false;

        config.Characters = merged;
        return true;
    }

    private bool Upsert(CharacterRecord character)
    {
        var index = config.Characters.FindIndex(existing => existing.ContentId == character.ContentId);
        if (index < 0)
        {
            config.Characters.Add(character);
            return true;
        }

        var existing = config.Characters[index];
        character.CopySupplyFrom(existing);
        if (existing.Name == character.Name
            && existing.HomeWorld == character.HomeWorld
            && existing.CurrentWorld == character.CurrentWorld
            && existing.HomeWorldId == character.HomeWorldId)
            return false;

        config.Characters[index] = character;
        return true;
    }

    private static bool Same(List<CharacterRecord> left, List<CharacterRecord> right)
    {
        if (left.Count != right.Count)
            return false;

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].ContentId != right[i].ContentId
                || left[i].Name != right[i].Name
                || left[i].HomeWorld != right[i].HomeWorld
                || left[i].CurrentWorld != right[i].CurrentWorld
                || left[i].HomeWorldId != right[i].HomeWorldId)
                return false;
        }

        return true;
    }
}

internal sealed class OmenActorTable : IActorTable
{
    private readonly OmenTools.Dalamud.Services.Game.Object.Abstractions.IObjectTable _table;

    public OmenActorTable(OmenTools.Dalamud.Services.Game.Object.Abstractions.IObjectTable table) => _table = table;

    public IActorView? LocalPlayer => _table.LocalPlayer is IGameObject player ? new OmenActor(player) : null;

    public IEnumerable<IActorView> Actors
    {
        get
        {
            foreach (var actor in _table)
            {
                if (actor != null)
                    yield return new OmenActor(actor);
            }
        }
    }

    private sealed class OmenActor(IGameObject actor) : IActorView
    {
        public uint EntityId => actor.EntityID;

        public uint BaseId => actor.DataID;

        public Dalamud.Game.ClientState.Objects.Enums.ObjectKind ObjectKind => actor.ObjectKind;

        public string Name => actor.Name;

        public Vector3 Position => actor.Position;

        public float HitboxRadius => actor.HitboxRadius;

        public bool IsTargetable => actor.IsTargetable;

        public nint Address => actor.Address;
    }
}

internal interface IActorView
{
    uint EntityId { get; }

    uint BaseId { get; }

    Dalamud.Game.ClientState.Objects.Enums.ObjectKind ObjectKind { get; }

    string Name { get; }

    Vector3 Position { get; }

    float HitboxRadius { get; }

    bool IsTargetable { get; }

    nint Address { get; }
}

internal interface IActorTable
{
    IActorView? LocalPlayer { get; }

    IEnumerable<IActorView> Actors { get; }
}

internal sealed partial class SubmarineCollector
{
    private const ulong InvalidHouseId = 0xFFFFFFFFFFFFFFFF;
    private const uint CeruleumItemId = 10155;
    private const uint RepairItemId = 10373;

    // 房屋入口（庭院 -> 室内）
    private static readonly uint[] HouseEntryIds = [2002737, 2002739];

    // 移动到其他房间（室内 -> 部队工房）
    private static readonly uint[] RoomEntranceIds = [2004353, 2004624, 2004625, 2004626, 2008126, 2011571];

    // 航行管制面板（部队工房内）
    private static readonly uint[] VoyagePanelIds = [2005274, 2005275, 2005276, 2007820, 2011587];

    // 仅统计主角主背包（出港/修理潜水艇不会消耗陆行鸟鞍囊里的道具）
    private static readonly InventoryType[] MainBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    private enum Step
    {
        Travel,
        HouseEntry,
        RoomSelect,
        Panel,
        Voyage,
        Done,
    }

    private enum RepairStage
    {
        None,
        OpenSubMenu,
        RepairParts,
        ReopenLastReport,
        RedeployAfterRepair,
    }

    private readonly GameActions _game;
    private readonly IActorTable _objects;
    private readonly IGameGui _gui;
    private readonly ICondition _condition;
    private readonly IDataManager _data;
    private readonly List<string> _lines = [];
    private readonly HashSet<string> _skippedSubs = new(StringComparer.Ordinal);
    private readonly HashSet<int> _skippedIndices = [];

    private Step _step;
    private RepairStage _repairStage;
    private bool _started;
    private bool _teleportSent;
    private int _teleportAttempts;
    private bool _sawTeleportCast;
    private bool _teleportedToFc;
    private bool _loggedObjects;
    private bool _stopRedeploy;
    private string? _stopRedeployReason;
    private bool _resultOpen;
    private bool _countedResult;
    private bool _brokenCurrent;
    private int _collected;
    private int _currentSubIndex = -1;
    private string? _currentSubEntry;
    private int _brokenSubIndex = -1;
    private int _repairSubIndex = -1;
    private int _justRepairedSubIndex = -1;
    private bool _redeployAfterRepair;
    private bool _repairedAnyPart;
    private int _repairPartRetryIndex = -1;
    private int _repairPartRetryCount;
    private bool _loggedPartsDump;
    private int _interactAttempts;
    private long _stepSince;
    private long _nextActionAt;
    private long _promptSince;
    private string? _promptText;
    private long _emptyListSince;
    private long _detailSince;
    private long _partsMenuSince;
    private long _partsCleanSince;

    public SubmarineCollector(
        GameActions game,
        IActorTable objects,
        IGameGui gui,
        ICondition condition,
        IDataManager data)
    {
        _game = game;
        _objects = objects;
        _gui = gui;
        _condition = condition;
        _data = data;
    }

    public bool IsBusy => _started && _step != Step.Done;

    public bool IsDone => _started && _step == Step.Done;

    public string? Failure { get; private set; }

    public string Note { get; private set; } = "";

    public string Status { get; private set; } = "准备前往部队工房";

    public void Start()
    {
        _started = true;
        _step = Step.Travel;
        _repairStage = RepairStage.None;
        _teleportSent = false;
        _teleportAttempts = 0;
        _sawTeleportCast = false;
        _teleportedToFc = false;
        _loggedObjects = false;
        _stopRedeploy = false;
        _stopRedeployReason = null;
        _resultOpen = false;
        _countedResult = false;
        _brokenCurrent = false;
        _collected = 0;
        _currentSubIndex = -1;
        _currentSubEntry = null;
        _brokenSubIndex = -1;
        _repairSubIndex = -1;
        _justRepairedSubIndex = -1;
        _redeployAfterRepair = false;
        _repairedAnyPart = false;
        _repairPartRetryIndex = -1;
        _repairPartRetryCount = 0;
        _loggedPartsDump = false;
        _interactAttempts = 0;
        _stepSince = Now;
        _nextActionAt = 0;
        _promptSince = 0;
        _promptText = null;
        _emptyListSince = 0;
        _detailSince = 0;
        _partsMenuSince = 0;
        _partsCleanSince = 0;
        _skippedSubs.Clear();
        _skippedIndices.Clear();
        Failure = null;
        Note = "";
        Status = "准备前往部队工房";
        Say("开始前往部队工房收取潜水艇");
    }

    public void Stop()
    {
        _started = false;
    }

    public void Observe(string text)
    {
        if (!IsBusy || string.IsNullOrWhiteSpace(text))
            return;

        if (text.Contains("配件损坏", StringComparison.Ordinal)
            || text.Contains("需要修理配件", StringComparison.Ordinal)
            || text.Contains("配件已损坏", StringComparison.Ordinal))
        {
            var newlyBroken = !_brokenCurrent;
            _brokenCurrent = true;
            if (_currentSubIndex >= 0)
                _brokenSubIndex = _currentSubIndex;
            if (newlyBroken)
                Say("当前潜水艇有配件损坏，准备确认报告后自动修理");
            return;
        }

        if (text.Contains("其他玩家正在使用", StringComparison.Ordinal))
        {
            MarkClick(2000);
            Say("其他玩家正在使用航行管制面板，稍后重试");
            return;
        }

        if (text.Contains("其他玩家正在操作该潜水艇", StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(_currentSubEntry))
                _skippedSubs.Add(_currentSubEntry);
            if (_currentSubIndex >= 0)
                _skippedIndices.Add(_currentSubIndex);
            Say("其他玩家正在操作该潜水艇，跳过这一艘");
            return;
        }

        if (text.Contains("总数已达上限", StringComparison.Ordinal))
        {
            _stopRedeploy = true;
            _stopRedeployReason = "正在探索中的航行器数量已达上限，已停止再次出发";
            Say(_stopRedeployReason);
            return;
        }

        if (text.Contains("没有“", StringComparison.Ordinal) && text.Contains("权限", StringComparison.Ordinal))
        {
            Finish("没有部队工房或潜水艇操作权限");
            return;
        }

        if (text.Contains("无法进行该操作，不足", StringComparison.Ordinal))
        {
            var msg = _repairStage == RepairStage.RepairParts
                ? "所持“魔导机械修理材料”数量不足，已停止收取"
                : "所持“桶装青磷水”数量不足，已停止收取";
            Finish(msg);
            return;
        }

        if (text.Contains("修理所必需的", StringComparison.Ordinal))
        {
            Finish("所持“魔导机械修理材料”数量不足，已停止收取");
            return;
        }

        if (IsShortage(text))
            Finish(ShortageNote(text));
    }

    public void Drain(Action<string> write)
    {
        foreach (var line in _lines)
            write(line);
        _lines.Clear();
    }

    public void Tick()
    {
        if (!IsBusy)
            return;

        try
        {
            if (_game.IsZoning())
            {
                if (_step == Step.Travel && _teleportSent)
                    _teleportedToFc = true;
                Status = "传送中";
                return;
            }

            if (_condition[ConditionFlag.Casting])
            {
                if (_step == Step.Travel && _teleportSent)
                    _sawTeleportCast = true;
                Status = "正在咏唱传送";
                return;
            }

            if (HandleCommonDialogs())
                return;

            switch (_step)
            {
                case Step.Travel:
                    TickTravel();
                    break;
                case Step.HouseEntry:
                    TickHouseEntry();
                    break;
                case Step.RoomSelect:
                    TickRoomSelect();
                    break;
                case Step.Panel:
                    TickPanel();
                    break;
                case Step.Voyage:
                    TickVoyage();
                    break;
            }
        }
        catch (Exception exception)
        {
            Finish("收艇出错：" + exception.Message);
        }
    }

    private unsafe void TickTravel()
    {
        var fcInfo = HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate);
        if (fcInfo.Id == InvalidHouseId)
        {
            Finish("这个角色没有部队房屋");
            return;
        }

        if (IsInFcWorkshop(fcInfo))
        {
            Go(Step.Panel, "已经在部队工房，前往航行管制面板");
            return;
        }

        if (IsInsideFcHouse(fcInfo))
        {
            Go(Step.RoomSelect, "已经在部队房屋内，前往房间入口");
            return;
        }

        if (IsAtFcYard(fcInfo))
        {
            Go(Step.HouseEntry, "已在部队房屋庭院，前往房屋门口");
            return;
        }

        Status = "传送到部队房屋";
        if (!_teleportSent && CanAct() && CanClick())
        {
            var aetheryteId = GetFreeCompanyAetheryteId(fcInfo.TerritoryTypeId);
            if (aetheryteId == 0)
            {
                Finish($"未知的部队房屋住宅区（Territory={fcInfo.TerritoryTypeId}）");
                return;
            }

            if (TryTeleportToFcEstate(aetheryteId, out var missingAetheryte))
            {
                _teleportSent = true;
                _stepSince = Now;
                MarkClick(1500);
                Say("正在传送到部队房屋");
                return;
            }

            _teleportAttempts++;
            MarkClick(2000);
            if (_teleportAttempts >= 5 || Elapsed > 12000)
            {
                Finish(missingAetheryte
                    ? "没有找到部队房屋的以太之晶传送点，请确认部队庭院已放置以太之晶"
                    : "传送到部队房屋失败。请确认部队庭院已放置以太之晶，且当前可以传送");
            }
            return;
        }

        // 传送落地但站位在庭院边缘未触发 GetCurrentPlot
        if (_teleportedToFc && IsOutside() && _game.TerritoryType == fcInfo.TerritoryTypeId)
        {
            Go(Step.HouseEntry, "已传送到部队房屋，前往房屋门口");
            return;
        }

        if (_teleportSent && Elapsed > (_sawTeleportCast ? 35000 : 15000))
            Finish("没有传到部队房屋。确认部队庭院有以太之晶，且当前角色可以传送");
    }

    private unsafe void TickHouseEntry()
    {
        var fcInfo = HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate);
        if (IsInFcWorkshop(fcInfo))
        {
            Go(Step.Panel, "已进入部队工房");
            return;
        }

        if (IsInsideFcHouse(fcInfo))
        {
            Go(Step.RoomSelect, "已进入部队房屋，前往房间入口");
            return;
        }

        // 意外进入了别的房屋或个人房间：重新传送回部队房屋
        if (IsInside())
        {
            _teleportSent = false;
            _teleportedToFc = false;
            _sawTeleportCast = false;
            _teleportAttempts = 0;
            Go(Step.Travel, "当前不在部队房屋大厅，重新传送到部队房屋");
            return;
        }

        Status = "传送到房屋门口并进入房屋";
        var anchor = TryGetFcPlotPosition(fcInfo);
        var door = FindTargetObject(HouseEntryIds, "进入房屋", 80f, anchor);
        if (door == null)
        {
            if (Elapsed >= 3000)
                LogNearbyOnce();
            if (Elapsed > 20000)
                Finish("庭院里没有找到房屋入口（进入房屋）");
            return;
        }

        if (TeleportAndInteract(door, "房屋门口"))
            Status = "交互房屋门口，准备进入房屋";

        if (Elapsed > 30000)
            Finish("没有进入部队房屋");
    }

    private unsafe void TickRoomSelect()
    {
        var fcInfo = HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate);
        if (IsInFcWorkshop(fcInfo))
        {
            Go(Step.Panel, "已进入部队工房，前往航行管制面板");
            return;
        }

        if (IsOutside())
        {
            Go(Step.HouseEntry, "当前在屋外，重新进入房屋");
            return;
        }

        if (IsInside() && fcInfo.Id != InvalidHouseId && !IsInsideFcHouse(fcInfo))
        {
            _teleportSent = false;
            _teleportedToFc = false;
            _sawTeleportCast = false;
            _teleportAttempts = 0;
            Go(Step.Travel, "当前不在部队房屋大厅，重新传送到部队房屋");
            return;
        }

        var menu = Addon("SelectString");
        if (menu != null)
        {
            Status = "选择移动到部队工房";
            if (TryChooseSelectString(menu, ["移动到部队工房", "移動到部隊工房", "Move to the company workshop"], exclude: "增建"))
                return;

            var entries = ReadSelectStringEntries(menu);
            if (entries.Any(e => e.Contains("增建部队工房", StringComparison.Ordinal)
                                 || e.Contains("移动到自己的房间", StringComparison.Ordinal)))
            {
                CancelAddon(menu);
                Finish("这个部队房屋还没有建造部队工房");
                return;
            }

            if (Elapsed > 20000)
                Finish("房间列表里没有找到“移动到部队工房”");
            return;
        }

        Status = "传送到房间入口（移动到其他房间）";
        var roomDoor = FindTargetObject(RoomEntranceIds, "移动到其他房间", 120f, anchor: null);
        if (roomDoor == null)
        {
            if (Elapsed >= 3000)
                LogNearbyOnce();
            if (Elapsed > 20000)
                Finish("房屋内没有找到房间入口（移动到其他房间）");
            return;
        }

        if (TeleportAndInteract(roomDoor, "房间入口"))
            Status = "打开房间列表";

        if (Elapsed > 35000)
            Finish("没有进入部队工房。确认部队房屋里已建好工房");
    }

    private unsafe void TickPanel()
    {
        if (Addon("AirShipExplorationResult") != null
            || Addon("AirShipExplorationDetail") != null
            || Addon("CompanyCraftSupply") != null
            || Addon("AirShipPartsMenu") != null
            || Addon("SubmarinePartsMenu") != null)
        {
            Go(Step.Voyage, "已打开潜水艇界面");
            return;
        }

        // CustomTalk 菜单（管理飞空艇 / 管理潜水艇）可能是 SelectIconString 或 SelectString
        var iconMenu = Addon("SelectIconString");
        if (iconMenu != null)
        {
            if (TryChooseSelectIconString(iconMenu, ["管理潜水艇", "管理潛水艇", "Submersible Management"]))
            {
                Go(Step.Voyage, "已选择管理潜水艇");
                return;
            }
        }

        var menu = Addon("SelectString");
        if (menu != null)
        {
            if (IsSubmarineListMenu(menu))
            {
                Go(Step.Voyage, "已打开潜水艇列表");
                return;
            }

            if (TryChooseSelectString(menu, ["管理潜水艇", "管理潛水艇", "Submersible Management"]))
            {
                Go(Step.Voyage, "已选择管理潜水艇");
                return;
            }
        }

        Status = "传送到航行管制面板";
        var panel = FindTargetObject(VoyagePanelIds, "航行管制面板", 120f, anchor: null);
        if (panel == null)
        {
            if (Elapsed >= 3000)
                LogNearbyOnce();
            if (Elapsed > 20000)
                Finish("工房里没有找到航行管制面板");
            return;
        }

        if (TeleportAndInteract(panel, "航行管制面板"))
            Status = "打开航行管制面板";

        if (Elapsed > 30000)
            Finish("没有打开航行管制面板");
    }

    private unsafe void TickVoyage()
    {
        Status = _repairStage != RepairStage.None
            ? "自动修理损坏配件并重新出发"
            : (_collected == 0 ? "查看返航的潜水艇" : $"已收取 {_collected} 艘，继续下一艘");

        // 潜水艇出港动画播放期间面板会暂时隐藏，不计入面板关闭超时
        if (_condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78])
        {
            _stepSince = Now;
            return;
        }

        // 1. 配件修理界面（实际游戏窗口名为 CompanyCraftSupply，飞空艇为 AirShipPartsMenu）
        var repairMenu = Addon("CompanyCraftSupply");
        if (repairMenu == null)
            repairMenu = Addon("AirShipPartsMenu");
        if (repairMenu != null)
        {
            _emptyListSince = 0;
            _detailSince = 0;
            if (_partsMenuSince == 0)
                _partsMenuSince = Now;
            HandlePartsMenu(repairMenu);
            return;
        }

        _partsMenuSince = 0;
        _partsCleanSince = 0;

        // 2. 旅程详情界面（AirShipExplorationDetail：点击“出发”）
        // 必须优先于 AirShipExplorationResult 检测：从“上次的远航报告”点“再次出发”时，
        // AirShipExplorationResult 会留在底层保持可见，AirShipExplorationDetail 弹在它的上层。
        var detail = Addon("AirShipExplorationDetail");
        if (detail != null)
        {
            _emptyListSince = 0;
            if (_detailSince == 0)
                _detailSince = Now;
            if (_repairStage == RepairStage.RedeployAfterRepair)
            {
                _repairStage = RepairStage.None;
                _repairSubIndex = -1;
                _countedResult = true;
            }
            HandleExplorationDetail(detail);
            return;
        }

        _detailSince = 0;

        // 3. 探索报告界面（AirShipExplorationResult）
        var result = Addon("AirShipExplorationResult");
        if (result != null)
        {
            _resultOpen = true;
            _emptyListSince = 0;
            HandleExplorationResult(result);
            return;
        }

        if (_resultOpen)
        {
            _resultOpen = false;
            if (!_redeployAfterRepair)
                _countedResult = false;
            _redeployAfterRepair = false;
            _stepSince = Now;
        }

        // 4. SelectString（优先于 SelectIconString，避免面板主菜单淡出期间重复触发）
        var menu = Addon("SelectString");
        if (menu == null)
        {
            // 5. SelectIconString（仅当 SelectString 未打开时检查面板主菜单）
            var iconMenu = Addon("SelectIconString");
            if (iconMenu != null)
            {
                if (TryChooseSelectIconString(iconMenu, ["管理潜水艇", "管理潛水艇", "Submersible Management"]))
                {
                    _emptyListSince = 0;
                    _stepSince = Now;
                    return;
                }
            }

            if (Elapsed > 12000)
                Finish(_collected > 0 ? CollectedNote() : "航行管制面板已关闭");
            else
                Status = "等待潜水艇列表";
            return;
        }

        // 若还在“管理潜水艇”主菜单
        if (TryChooseSelectString(menu, ["管理潜水艇", "管理潛水艇", "Submersible Management"]))
        {
            _emptyListSince = 0;
            _stepSince = Now;
            return;
        }

        // 若在潜水艇列表（请选择潜水艇）
        if (IsSubmarineListMenu(menu))
        {
            if (!CanClick())
                return;

            var entries = ReadSelectStringEntries(menu);

            // 若刚确认完一艘损坏配件的潜水艇，先点开它去修理并重派
            if (_repairStage is RepairStage.OpenSubMenu or RepairStage.ReopenLastReport
                && _repairSubIndex >= 0
                && _repairSubIndex < entries.Count)
            {
                FireInt(menu, _repairSubIndex);
                _emptyListSince = 0;
                _stepSince = Now;
                MarkClick(900);
                Say($"打开第 {_repairSubIndex + 1} 艘潜水艇进行修理");
                return;
            }

            // 如果上次是从修理重派阶段退回了列表，重置修理状态继续下一艘
            if (_repairStage == RepairStage.RedeployAfterRepair)
            {
                _repairStage = RepairStage.None;
                _repairSubIndex = -1;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!IsCompletedSubmarineEntry(entry))
                    continue;
                if (_skippedSubs.Contains(entry) || _skippedIndices.Contains(i))
                    continue;

                FireInt(menu, i);
                _currentSubIndex = i;
                _currentSubEntry = entry;
                _brokenCurrent = i == _brokenSubIndex;
                _countedResult = false;
                _emptyListSince = 0;
                _stepSince = Now;
                MarkClick(900);
                Say($"点开 {entry}");
                return;
            }

            if (_emptyListSince == 0)
                _emptyListSince = Now;

            if (Now - _emptyListSince >= 1500)
                Finish(_collected > 0 ? CollectedNote() : "没有返航的潜水艇");

            return;
        }

        // 单艘潜水艇的操作子菜单（出发 / 上次的远航报告 / 更换配件 / 修理配件 / 设置）
        if (IsSubmarineActionMenu(menu))
        {
            if (!CanClick())
                return;

            if (_repairStage is RepairStage.OpenSubMenu or RepairStage.RepairParts)
            {
                if (TryChooseSelectString(menu, ["修理配件", "修理零件", "Repair"]))
                {
                    _repairStage = RepairStage.RepairParts;
                    _repairPartRetryIndex = -1;
                    _repairPartRetryCount = 0;
                    _loggedPartsDump = false;
                    _stepSince = Now;
                    return;
                }
            }

            if (_repairStage == RepairStage.ReopenLastReport)
            {
                if (TryChooseSelectString(menu, ["上次的远航报告", "上次的遠航報告", "View previous voyage log"]))
                {
                    _repairStage = RepairStage.RedeployAfterRepair;
                    _justRepairedSubIndex = _repairSubIndex;
                    _redeployAfterRepair = true;
                    _countedResult = true; // 本次报告已在修理前计过数，不重复计数
                    _brokenCurrent = false;
                    _stepSince = Now;
                    return;
                }
            }

            // 误入或修理流程结束后退回潜水艇列表
            CancelAddon(menu);
            MarkClick(800);
            return;
        }

        if (Elapsed > 15000)
            Finish(_collected > 0 ? CollectedNote() : "没有找到返航的潜水艇列表");
    }

    private unsafe void HandleExplorationResult(AtkUnitBase* addon)
    {
        var text = AllText(addon);
        if (IsShortage(text))
        {
            if (CanClick())
            {
                FireInt(addon, 0);
                MarkClick(900);
            }

            Finish(ShortageNote(text));
            return;
        }

        if (!CanClick())
            return;

        var result = (AddonAirShipExplorationResult*)addon;

        // 报告窗口动画尚未播完时“确认完毕”和“再次出发”都会暂时灰显，等按钮就绪后再操作，避免误判为损坏
        if (result->FinalizeReportButton != null && !result->FinalizeReportButton->IsEnabled
            && (result->RedeployButton == null || !result->RedeployButton->IsEnabled))
            return;

        var tanks = CountMainInventoryItem(CeruleumItemId);

        // 若已经进入修理流程但退回了报告界面，直接确认完毕返回列表去修理
        if (_repairStage == RepairStage.OpenSubMenu)
        {
            CountResult();
            FireInt(addon, 0); // 确认完毕
            MarkClick(900);
            _stepSince = Now;
            return;
        }

        if (_stopRedeploy || tanks == 0)
        {
            var reason = _stopRedeployReason ?? "所持“桶装青磷水”数量不足，已停止收取";
            _stopRedeploy = true;
            CountResult();
            FireInt(addon, 0); // 确认完毕
            MarkClick(900);
            Finish(reason);
            return;
        }

        var redeployEnabled = result->RedeployButton != null && result->RedeployButton->IsEnabled;

        // 配件损坏或再次出发不可用
        if (_brokenCurrent || !redeployEnabled)
        {
            // 若刚修完打开上次报告仍然无法再次出发，避免死循环，直接退出并跳过该艇
            if (_repairStage == RepairStage.RedeployAfterRepair)
            {
                if (_repairSubIndex >= 0)
                    _skippedIndices.Add(_repairSubIndex);
                if (!string.IsNullOrEmpty(_currentSubEntry))
                    _skippedSubs.Add(_currentSubEntry);

                _repairStage = RepairStage.None;
                _repairSubIndex = -1;
                FireInt(addon, 0); // 确认完毕/关闭
                MarkClick(900);
                _stepSince = Now;
                Say("修理后仍无法再次出发，已跳过该潜水艇");
                return;
            }

            // 检查魔导机械修理材料是否足够
            var kits = CountMainInventoryItem(RepairItemId);
            if (kits == 0)
            {
                CountResult();
                FireInt(addon, 0); // 先收取本次报告物品
                MarkClick(900);
                Finish("所持“魔导机械修理材料”数量不足，已停止收取");
                return;
            }

            // 先确认完毕收取报告，然后切到修理流程：打开该艇 -> 修理配件 -> 上次的远航报告 -> 再次出发
            CountResult();
            _brokenSubIndex = -1;
            if (_currentSubIndex >= 0)
            {
                _repairSubIndex = _currentSubIndex;
                _repairStage = RepairStage.OpenSubMenu;
                _repairedAnyPart = false;
                Say("先确认报告，随后自动修理损坏配件并重新出发");
            }
            else if (!string.IsNullOrEmpty(_currentSubEntry))
            {
                _skippedSubs.Add(_currentSubEntry);
                Say("配件需要修理，已确认完毕");
            }

            FireInt(addon, 0); // 确认完毕
            MarkClick(900);
            _stepSince = Now;
            return;
        }

        FireInt(addon, 1); // 再次出发（暂不计数，待旅程详情确认出发成功或确认完毕时再计数）
        MarkClick(900);
        _stepSince = Now;
        Say("点击再次出发");
    }

    private unsafe void HandleExplorationDetail(AtkUnitBase* detail)
    {
        var text = AllText(detail);
        if (IsShortage(text))
        {
            if (CanClick())
            {
                FireInt(detail, -1);
                MarkClick(900);
            }

            Finish(ShortageNote(text));
            return;
        }

        // 游戏在点“再次出发”进入旅程详情时就已经结算报告并发放战利品，
        // 随后在旅程详情点“出发”时才提示“无法进行出港，配件损坏/需要修理配件”。
        // 同时直接检查内存中的潜水艇 4 部件耐久（Condition == 0），即使系统提示被屏蔽或延迟也能第一时间识别。
        // 取消旅程详情后会直接回到“请选择潜水艇”列表（且该艇已不再带 [探索完成]），
        // 因此必须在这里直接切入 RepairStage.OpenSubMenu 锁定该艇，回去后立刻打开它去修理并重派！
        var hasBrokenPartInMemory = _currentSubIndex >= 0
            && TryFindBrokenPartFromInventory(_currentSubIndex, _currentSubEntry, out var detailBrokenSlot, out _)
            && detailBrokenSlot >= 0;
        if (_brokenCurrent || hasBrokenPartInMemory)
        {
            if (!CanClick())
                return;

            // 防止刚修完仍然报损导致死循环
            if (_currentSubIndex >= 0 && _currentSubIndex == _justRepairedSubIndex)
            {
                _skippedIndices.Add(_currentSubIndex);
                if (!string.IsNullOrEmpty(_currentSubEntry))
                    _skippedSubs.Add(_currentSubEntry);
                _justRepairedSubIndex = -1;
                _brokenCurrent = false;
                _brokenSubIndex = -1;
                _detailSince = 0;
                FireInt(detail, -1);
                MarkClick(900);
                _stepSince = Now;
                Say("修理后仍无法出发，已取消并跳过该潜水艇");
                return;
            }

            // 检查魔导机械修理材料是否足够
            var kits = CountMainInventoryItem(RepairItemId);
            if (kits == 0)
            {
                CountResult();
                FireInt(detail, -1);
                MarkClick(900);
                Finish("所持“魔导机械修理材料”数量不足，已停止收取");
                return;
            }

            CountResult();
            _brokenCurrent = false;
            _brokenSubIndex = -1;
            _detailSince = 0;
            if (_currentSubIndex >= 0)
            {
                _repairSubIndex = _currentSubIndex;
                _repairStage = RepairStage.OpenSubMenu;
                _repairedAnyPart = false;
                Say($"配件损坏无法直接出发，取消出发去修理第 {_repairSubIndex + 1} 艘潜水艇");
            }
            else
            {
                Say("配件损坏无法直接出发，已取消出发");
            }

            FireInt(detail, -1);
            MarkClick(900);
            _stepSince = Now;
            return;
        }

        // 优先从旅程详情窗口自身 AtkValues[1]（格式如 "9/867"）精确读取本次所需青磷水与所持数量，
        // 避免从“上次的远航报告”进入时 AgentSubmersibleExploration 未刷新导致的误判
        if (TryReadDetailFuel(detail, out var reqFuel, out var haveFuel))
        {
            if (reqFuel > 0 && haveFuel < reqFuel)
            {
                if (CanClick())
                {
                    FireInt(detail, -1);
                    MarkClick(900);
                }

                Finish($"所持“桶装青磷水”数量不足（需要 {reqFuel}，当前 {haveFuel}），已停止收取");
                return;
            }
        }
        else
        {
            var agent = AgentSubmersibleExploration.Instance();
            var mainTanks = CountMainInventoryItem(CeruleumItemId);
            if (agent != null && agent->CeruleumTanks > 0)
            {
                var actualHave = mainTanks >= 0 ? mainTanks : (int)agent->CeruleumTanksInInventory;
                if (actualHave < agent->CeruleumTanks)
                {
                    if (CanClick())
                    {
                        FireInt(detail, -1);
                        MarkClick(900);
                    }

                    Finish($"所持“桶装青磷水”数量不足（需要 {agent->CeruleumTanks}，当前 {actualHave}），已停止收取");
                    return;
                }
            }
        }

        // 同时检查“出发”按钮是否可用
        if (TryGetButtonEnabled(detail, ["出发", "出發", "Deploy", "Set Sail"], out var enabled) && !enabled)
        {
            if (CanClick())
            {
                FireInt(detail, -1);
                MarkClick(900);
            }

            Finish("所持“桶装青磷水”数量不足，已停止收取");
            return;
        }

        if (!CanClick())
            return;

        if (Now - _detailSince > 6000)
        {
            FireInt(detail, -1);
            MarkClick(900);
            Finish("没能按原航线再次出发，已停止收取");
            return;
        }

        CountResult();
        FireInt(detail, 0); // 出发
        MarkClick(900);
        _stepSince = Now;
        Say("确认出发");
    }

    private unsafe void HandlePartsMenu(AtkUnitBase* partsMenu)
    {
        if (!CanClick())
            return;

        // 若单部件长时间无进展，安全关闭修理窗口并跳过该艇，避免卡死（4 个部件全坏时每次推进都会重置计时）
        if (Now - _partsMenuSince > 15000)
        {
            if (_repairSubIndex >= 0)
                _skippedIndices.Add(_repairSubIndex);
            if (!string.IsNullOrEmpty(_currentSubEntry))
                _skippedSubs.Add(_currentSubEntry);

            _repairStage = RepairStage.None;
            _repairSubIndex = -1;
            CloseRepairAddon(partsMenu);
            MarkClick(900);
            Say("修理界面超时，已关闭并跳过该潜水艇");
            return;
        }

        // 1. 优先从游戏内存（InventoryType.HousingInteriorPlacedItems2）精确读取当前潜水艇 4 部件的 Condition
        var subIndex = _repairSubIndex >= 0 ? _repairSubIndex : _currentSubIndex;
        var hasBroken = false;
        var brokenIndex = -1;
        if (TryFindBrokenPartFromInventory(subIndex, _currentSubEntry, out var memBrokenIndex, out var invSummary))
        {
            if (!_loggedPartsDump && !string.IsNullOrEmpty(invSummary))
            {
                _loggedPartsDump = true;
                Say("修理配件耐久：" + invSummary);
            }

            hasBroken = memBrokenIndex >= 0;
            brokenIndex = memBrokenIndex;
        }
        else if (TryReadBrokenPartIndex(partsMenu, out var uiBrokenIndex))
        {
            // 2. 兜底：若内存容器尚未就绪，从界面文本尝试识别
            hasBroken = uiBrokenIndex >= 0;
            brokenIndex = uiBrokenIndex;
        }

        if (hasBroken)
        {
            _partsCleanSince = 0;

            var kits = CountMainInventoryItem(RepairItemId);
            if (kits == 0)
            {
                CloseRepairAddon(partsMenu);
                MarkClick(900);
                Finish("所持“魔导机械修理材料”数量不足，已停止收取");
                return;
            }

            // 切换到下一个损坏部件时重置超时计时器（支持连续修理全部 4 个损坏部件不超时）
            if (_repairPartRetryIndex != brokenIndex)
            {
                _repairPartRetryIndex = brokenIndex;
                _repairPartRetryCount = 0;
                _partsMenuSince = Now;
            }
            else
            {
                _repairPartRetryCount++;
            }

            // CompanyCraftSupply / AirShipPartsMenu 修理第 brokenIndex (0..3) 个部件：
            // Callback.Fire(addon, true, 3, ZeroAtkValue, slot, ZeroAtkValue, ZeroAtkValue, ZeroAtkValue)
            FireRepairSlot(partsMenu, brokenIndex);
            _repairedAnyPart = true;
            _stepSince = Now;
            MarkClick(1100);
            Say($"修理第 {brokenIndex + 1} 号损坏配件");
            return;
        }

        // 所有部件均已非 0% 耐久（等待 500ms 稳定后关闭修理窗口并返回重派）
        if (_partsCleanSince == 0)
            _partsCleanSince = Now;

        if (Now - _partsCleanSince < 500)
            return;

        CloseRepairAddon(partsMenu);
        MarkClick(900);
        _stepSince = Now;
        if (_repairedAnyPart)
        {
            _repairStage = RepairStage.ReopenLastReport;
            Say("配件修理完成，准备重新出发");
        }
        else
        {
            // 没有检测到 0% 配件（可能不是耐久问题）
            if (_repairSubIndex >= 0)
                _skippedIndices.Add(_repairSubIndex);
            if (!string.IsNullOrEmpty(_currentSubEntry))
                _skippedSubs.Add(_currentSubEntry);
            _repairStage = RepairStage.None;
            _repairSubIndex = -1;
            Say("没有检测到 0% 耐久的配件，已关闭修理界面");
        }
    }

    private unsafe bool HandleCommonDialogs()
    {
        var talk = Addon("Talk");
        if (talk != null)
        {
            var text = AllText(talk);
            if (IsShortage(text))
            {
                Finish(ShortageNote(text));
                return true;
            }

            if (CanClick())
            {
                AdvanceTalk(talk);
                MarkClick(500);
            }

            Status = "对话中";
            return true;
        }

        var prompt = _game.ReadYesNoText();
        if (prompt == null)
        {
            _promptText = null;
            _promptSince = 0;
            return false;
        }

        if (IsShortage(prompt) || GameActions.IsExitGamePrompt(prompt) || IsDangerousPrompt(prompt))
        {
            if (CanClick())
            {
                ClickCollectorYesNo(false);
                MarkClick(800);
            }

            Finish(IsShortage(prompt) ? ShortageNote(prompt) : "出现了不能自动确认的对话框：" + Trim(prompt));
            return true;
        }

        if (AcceptPrompt(prompt))
        {
            // 修理部件确认框中，如果“是”按钮不可用，说明魔导机械修理材料不足
            var isRepairConfirm = IsRepairConfirmPrompt(prompt);
            if (isRepairConfirm && !IsYesNoYesEnabled())
            {
                if (CanClick())
                {
                    ClickCollectorYesNo(false);
                    MarkClick(800);
                }

                Finish("所持“魔导机械修理材料”数量不足，已停止收取");
                return true;
            }

            if (!string.Equals(prompt, _promptText, StringComparison.Ordinal))
            {
                _promptText = prompt;
                _promptSince = Now;
            }

            if (Now - _promptSince >= 350 && CanClick() && ClickCollectorYesNo(true))
            {
                if (isRepairConfirm)
                {
                    _partsMenuSince = Now;
                    _stepSince = Now;
                }

                MarkClick(1200);
                Say("确认：" + Trim(prompt));
            }

            Status = "确认对话框";
            return true;
        }

        Status = "出现对话框，未自动点击：" + Trim(prompt);
        return true;
    }

    private unsafe bool TeleportAndInteract(IActorView target, string label)
    {
        var player = _objects.LocalPlayer;
        if (player == null || !CanAct() || !CanClick())
            return false;

        var distance = Vector3.Distance(player.Position, target.Position);
        if (distance > 2.6f || _interactAttempts >= 2)
        {
            var dest = GetPointNearObject(player.Position, target);
            var dx = target.Position.X - dest.X;
            var dz = target.Position.Z - dest.Z;
            var native = (GameObject*)player.Address;

            // 抬高 0.12m 落到射线检测出的地面上，触发客户端落地与服务端坐标同步
            native->SetPosition(dest.X, dest.Y + 0.12f, dest.Z);
            if (dx * dx + dz * dz > 0.0001f)
                native->SetRotation(MathF.Atan2(dx, dz));

            _interactAttempts = 0;
            MarkClick(500);
            Say($"已传送到{label}");
            return false;
        }

        var targets = TargetSystem.Instance();
        if (targets == null)
            return false;

        var objPtr = (GameObject*)target.Address;
        targets->Target = objPtr;
        targets->InteractWithObject(objPtr, false);
        _interactAttempts++;
        MarkClick(1100);
        return true;
    }

    private static unsafe Vector3 GetPointNearObject(Vector3 playerPos, IActorView target)
    {
        var dx = playerPos.X - target.Position.X;
        var dz = playerPos.Z - target.Position.Z;
        var len = MathF.Sqrt(dx * dx + dz * dz);
        float nx, nz;
        if (len > 0.01f)
        {
            nx = dx / len;
            nz = dz / len;
        }
        else
        {
            nx = 0f;
            nz = 1f;
        }

        var offset = Math.Clamp(target.HitboxRadius * 0.5f, 0.45f, 1.0f);
        var candidate = new Vector3(
            target.Position.X + nx * offset,
            target.Position.Y,
            target.Position.Z + nz * offset);

        if (TryGetNearestVerticalHit(candidate, out var groundY))
            candidate.Y = groundY;

        return candidate;
    }

    private static unsafe bool TryGetNearestVerticalHit(Vector3 position, out float hitY)
    {
        hitY = position.Y;
        var framework = Framework.Instance();
        if (framework == null)
            return false;

        var module = framework->BGCollisionModule;
        if (module == null || module->SceneManager == null || module->SceneManager->NumScenes == 0)
            return false;

        var hasDown = TryVerticalRaycast(module->SceneManager, position + new Vector3(0f, 0.5f, 0f), -Vector3.UnitY, 50f, out var downHit);
        var hasUp = TryVerticalRaycast(module->SceneManager, position, Vector3.UnitY, 50f, out var upHit);

        if (hasDown && hasUp)
        {
            hitY = downHit.Distance <= upHit.Distance ? downHit.Point.Y : upHit.Point.Y;
            return true;
        }

        if (hasDown)
        {
            hitY = downHit.Point.Y;
            return true;
        }

        if (hasUp)
        {
            hitY = upHit.Point.Y;
            return true;
        }

        return false;
    }

    private static unsafe bool TryVerticalRaycast(
        SceneManager* sceneManager,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out RaycastHit bestHit)
    {
        bestHit = default;
        var origin4 = new Vector4(origin, 0f);
        var dir = direction;
        var maxDist = maxDistance;

        var args = new RaycastParams
        {
            Algorithm = 0,
            Origin = &origin4,
            Direction = &dir,
            MaxDistance = &maxDist,
            MaxPlaneNormalY = 0f,
            MaterialFilter = null,
            ObjectMaterialMask = 0,
            ObjectMaterialValue = 0,
        };

        var bestDistance = float.PositiveInfinity;
        var found = false;
        foreach (var scene in sceneManager->Scenes)
        {
            var hit = new RaycastHit();
            if (!scene->Raycast(&hit, 1UL, &args))
                continue;

            if (hit.Distance >= bestDistance)
                continue;

            bestDistance = hit.Distance;
            bestHit = hit;
            found = true;
        }

        return found;
    }

    private IActorView? FindTargetObject(uint[] dataIds, string exactName, float maxDistance, Vector3? anchor)
    {
        var player = _objects.LocalPlayer;
        if (player == null)
            return null;

        var refPos = anchor ?? player.Position;
        IActorView? bestTargetable = null;
        var bestTargetableScore = float.PositiveInfinity;
        IActorView? bestAny = null;
        var bestAnyScore = float.PositiveInfinity;

        // 遍历完整 ObjectTable（0..728）；不能只用 _objects.EventObjects，后者只覆盖 449..488 会漏掉室内门和面板
        foreach (var obj in _objects.Actors)
        {
            if (obj.EntityId == player.EntityId)
                continue;

            var byId = Array.IndexOf(dataIds, obj.BaseId) >= 0;
            var matched = byId;
            if (!matched)
            {
                var name = obj.Name.Trim();
                matched = string.Equals(name, exactName, StringComparison.Ordinal);
            }

            if (!matched)
                continue;

            if (Vector3.Distance(player.Position, obj.Position) >= maxDistance)
                continue;

            var score = Vector3.Distance(refPos, obj.Position);
            if (obj.IsTargetable)
            {
                if (score < bestTargetableScore)
                {
                    bestTargetable = obj;
                    bestTargetableScore = score;
                }
            }
            else if (byId && score < bestAnyScore)
            {
                bestAny = obj;
                bestAnyScore = score;
            }
        }

        return bestTargetable ?? bestAny;
    }

    private Vector3? TryGetFcPlotPosition(HouseId fcInfo)
    {
        if (fcInfo.Id == InvalidHouseId)
            return null;

        try
        {
            var sheet = _data.GetSubrowExcelSheet<HousingMapMarkerInfo>();
            if (sheet == null)
                return null;

            foreach (var group in sheet)
            {
                foreach (var marker in group)
                {
                    if (marker.SubrowId != fcInfo.PlotIndex)
                        continue;

                    var map = marker.Map.ValueNullable;
                    if (!map.HasValue || map.Value.TerritoryType.RowId != fcInfo.TerritoryTypeId)
                        continue;

                    return new Vector3(marker.X, marker.Y, marker.Z);
                }
            }
        }
        catch
        {
            // 查不到地皮坐标时退回按玩家最近距离查找
        }

        return null;
    }

    private static unsafe bool TryTeleportToFcEstate(uint aetheryteId, out bool missingAetheryte)
    {
        missingAetheryte = false;
        var telepo = Telepo.Instance();
        if (telepo == null)
            return false;

        telepo->UpdateAetheryteList();
        var list = telepo->TeleportList;
        if (list.Count > 0)
        {
            var found = false;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].AetheryteId == aetheryteId)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                missingAetheryte = true;
                return false;
            }
        }

        return telepo->Teleport(aetheryteId, 0);
    }

    private static uint GetFreeCompanyAetheryteId(ushort territoryTypeId) =>
        territoryTypeId switch
        {
            339 => 56U,  // 海雾村
            340 => 57U,  // 薰衣草苗圃
            341 => 58U,  // 高脚孤丘
            641 => 96U,  // 白银乡
            979 => 164U, // 穹顶皓天
            _ => 0U,
        };

    private unsafe bool IsAtFcYard(HouseId fcInfo)
    {
        var housing = HousingManager.Instance();
        if (housing == null || !housing->IsOutside() || housing->OutdoorTerritory == null)
            return false;

        if (_game.TerritoryType != fcInfo.TerritoryTypeId)
            return false;

        if (housing->GetCurrentWard() != fcInfo.WardIndex)
            return false;

        if (housing->GetCurrentPlot() == fcInfo.PlotIndex)
            return true;

        // 站在自家庭院栅栏外侧刚传落地时，也按地皮坐标距离兜底判定
        var player = _objects.LocalPlayer;
        var marker = TryGetFcPlotPosition(fcInfo);
        return player != null && marker.HasValue && Vector3.Distance(player.Position, marker.Value) <= 35f;
    }

    private static unsafe bool IsInsideFcHouse(HouseId fcInfo)
    {
        var housing = HousingManager.Instance();
        if (housing == null || !housing->IsInside() || housing->IndoorTerritory == null)
            return false;

        var houseId = housing->IndoorTerritory->HouseId;
        if (houseId.IsApartment || houseId.RoomNumber != 0)
            return false;

        return MatchesFcHouse(houseId, fcInfo);
    }

    private static unsafe bool IsInFcWorkshop(HouseId fcInfo)
    {
        var housing = HousingManager.Instance();
        if (housing == null || !housing->IsInWorkshop() || housing->WorkshopTerritory == null)
            return false;

        if (fcInfo.Id == InvalidHouseId)
            return true;

        return MatchesFcHouse(housing->WorkshopTerritory->HouseId, fcInfo);
    }

    private static bool MatchesFcHouse(HouseId current, HouseId fcInfo) =>
        current.WardIndex == fcInfo.WardIndex
        && current.PlotIndex == fcInfo.PlotIndex
        && (current.TerritoryTypeId == fcInfo.TerritoryTypeId || current.TerritoryTypeId == 0);

    private static unsafe bool IsInside()
    {
        var housing = HousingManager.Instance();
        return housing != null && housing->IsInside();
    }

    private static unsafe bool IsOutside()
    {
        var housing = HousingManager.Instance();
        return housing != null && housing->IsOutside();
    }

    private static unsafe bool IsSubmarineListMenu(AtkUnitBase* addon)
    {
        var title = ReadSelectStringTitle(addon);
        if (title.Contains("请选择潜水艇", StringComparison.Ordinal)
            || title.Contains("請選擇潛水艇", StringComparison.Ordinal)
            || title.Contains("Select a submersible", StringComparison.OrdinalIgnoreCase))
            return true;

        var entries = ReadSelectStringEntries(addon);
        return entries.Any(e => IsCompletedSubmarineEntry(e)
                                || e.Contains("登记新的潜水艇", StringComparison.Ordinal)
                                || e.Contains("登記新的潛水艇", StringComparison.Ordinal));
    }

    private static unsafe bool IsSubmarineActionMenu(AtkUnitBase* addon)
    {
        var entries = ReadSelectStringEntries(addon);
        return entries.Any(e => e.Contains("上次的远航报告", StringComparison.Ordinal)
                                || e.Contains("上次的遠航報告", StringComparison.Ordinal)
                                || e.Contains("修理配件", StringComparison.Ordinal)
                                || e.Contains("更换配件", StringComparison.Ordinal)
                                || e.Contains("View previous voyage log", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsCompletedSubmarineEntry(string entry) =>
        entry.Contains("探索完成", StringComparison.Ordinal)
        || entry.Contains("Voyage Complete", StringComparison.OrdinalIgnoreCase);

    private unsafe bool TryChooseSelectString(AtkUnitBase* addon, string[] needles, string? exclude = null) =>
        TryChooseEntries(addon, ReadSelectStringEntries(addon), needles, exclude);

    private unsafe bool TryChooseSelectIconString(AtkUnitBase* addon, string[] needles, string? exclude = null) =>
        TryChooseEntries(addon, ReadSelectIconStringEntries(addon), needles, exclude);

    private unsafe bool TryChooseEntries(AtkUnitBase* addon, List<string> entries, string[] needles, string? exclude)
    {
        if (!CanClick())
            return false;

        for (var i = 0; i < entries.Count; i++)
        {
            var text = entries[i];
            if (!string.IsNullOrEmpty(exclude) && text.Contains(exclude, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var needle in needles)
            {
                if (!text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    continue;

                FireInt(addon, i);
                MarkClick(900);
                Say("选择「" + text + "」");
                return true;
            }
        }

        return false;
    }

    private static unsafe string ReadSelectStringTitle(AtkUnitBase* addon)
    {
        var menu = (AddonSelectString*)addon;
        if (menu->AtkValuesCount > 2)
        {
            var fromAtk = ReadAtkString(menu->AtkValues[2]);
            if (fromAtk.Length > 0)
                return fromAtk;
        }

        var node = addon->GetTextNodeById(2);
        return node != null ? node->NodeText.ToString().Trim() : "";
    }

    private static unsafe List<string> ReadSelectStringEntries(AtkUnitBase* addon)
    {
        var result = new List<string>();
        var menu = (AddonSelectString*)addon;
        var count = menu->PopupMenu.PopupMenu.EntryCount;
        if (count <= 0 || count > 32)
            return result;

        var values = menu->AtkValues;
        for (var i = 0; i < count; i++)
            result.Add(ReadAtkString(values[i + 7]));

        return result;
    }

    private static unsafe List<string> ReadSelectIconStringEntries(AtkUnitBase* addon)
    {
        var result = new List<string>();
        var menu = (AddonSelectIconString*)addon;
        var count = menu->PopupMenu.PopupMenu.EntryCount;
        if (count <= 0 || count > 32)
            return result;

        var values = menu->AtkValues;
        for (var i = 0; i < count; i++)
            result.Add(ReadAtkString(values[(i * 3) + 7]));

        return result;
    }

    private static unsafe bool TryFindBrokenPartFromInventory(
        int displaySubIndex,
        string? currentSubEntry,
        out int brokenIndex,
        out string? summary)
    {
        brokenIndex = -1;
        summary = null;

        var housing = HousingManager.Instance();
        if (housing == null || housing->WorkshopTerritory == null)
            return false;

        var subData = &housing->WorkshopTerritory->Submersible;
        var invSubIndex = -1;

        if (displaySubIndex >= 0 && displaySubIndex < subData->DataPointers.Length)
        {
            var targetPtr = subData->DataPointers[displaySubIndex].Value;
            if (targetPtr != null)
            {
                for (var i = 0; i < subData->Data.Length; i++)
                {
                    var ptr = (HousingWorkshopSubmersibleSubData*)Unsafe.AsPointer(ref subData->Data[i]);
                    if (ptr == targetPtr)
                    {
                        invSubIndex = i;
                        break;
                    }
                }

                if (invSubIndex < 0)
                {
                    var targetName = targetPtr->NameString;
                    if (!string.IsNullOrEmpty(targetName))
                    {
                        for (var i = 0; i < subData->Data.Length; i++)
                        {
                            if (string.Equals(subData->Data[i].NameString, targetName, StringComparison.Ordinal))
                            {
                                invSubIndex = i;
                                break;
                            }
                        }
                    }
                }
            }
        }

        if (invSubIndex < 0 && !string.IsNullOrEmpty(currentSubEntry))
        {
            for (var i = 0; i < subData->Data.Length; i++)
            {
                var name = subData->Data[i].NameString;
                if (!string.IsNullOrEmpty(name) && currentSubEntry.Contains(name, StringComparison.Ordinal))
                {
                    invSubIndex = i;
                    break;
                }
            }
        }

        if (invSubIndex < 0)
            return false;

        var inv = InventoryManager.Instance();
        if (inv == null)
            return false;

        var container = inv->GetInventoryContainer(InventoryType.HousingInteriorPlacedItems2);
        if (container == null || !container->IsLoaded)
            return false;

        var begin = invSubIndex * 5;
        var parts = new string[4];
        var validCount = 0;
        for (var slotIndex = 0; slotIndex < 4; slotIndex++)
        {
            var item = container->GetInventorySlot(begin + slotIndex);
            if (item == null || item->ItemId == 0)
            {
                parts[slotIndex] = $"{slotIndex + 1}:空";
                continue;
            }

            validCount++;
            parts[slotIndex] = $"{slotIndex + 1}:{item->Condition / 300}%";
            if (brokenIndex < 0 && item->Condition == 0)
                brokenIndex = slotIndex;
        }

        summary = $"艇#{displaySubIndex + 1}(槽{invSubIndex}) [{string.Join(", ", parts)}]";
        return validCount > 0;
    }

    private unsafe bool TryReadBrokenPartIndex(AtkUnitBase* partsMenu, out int brokenIndex)
    {
        brokenIndex = -1;

        // 1. 优先从 AtkValues 中按顺序提取 4 个部件的耐久（百分比与比值分开收集，避免搭载量如 95/115 干扰）
        var atkPercents = new List<int>(4);
        var atkRatios = new List<int>(4);
        var values = partsMenu->AtkValues;
        var count = (int)partsMenu->AtkValuesCount;
        for (var i = 0; i < count; i++)
        {
            var s = ReadAtkString(values[i]);
            if (TryParsePercent(s, out var pct))
                atkPercents.Add(pct);
            else if (TryParseDurabilityRatio(s, out var cur))
                atkRatios.Add(cur);
        }

        if (TryPickZero(atkPercents, out brokenIndex, out var matchedAtkPct) && matchedAtkPct)
            return brokenIndex >= 0;
        if (TryPickZero(atkRatios, out brokenIndex, out var matchedAtkRatio) && matchedAtkRatio)
            return brokenIndex >= 0;

        // 2. 递归遍历可见组件节点（含 AtkComponentNode->Component->UldManager 内部的 TextNode），按屏幕 Y 从上到下提取 4 个部件耐久
        var percentNodes = new List<(float Y, int Val)>();
        var ratioNodes = new List<(float Y, int Val)>();
        var seen = new HashSet<nint>();
        var debugTexts = new List<string>();

        void Walk(AtkResNode* node, float offsetY, int depth)
        {
            if (node == null || depth > 8 || !seen.Add((nint)node))
                return;

            var curY = offsetY + node->Y;
            if (node->IsVisible())
            {
                if (node->GetNodeType() == NodeType.Text)
                {
                    var s = ((AtkTextNode*)node)->NodeText.ToString()?.Trim() ?? "";
                    if (s.Length > 0 && debugTexts.Count < 24)
                        debugTexts.Add(s);
                    if (TryParsePercent(s, out var pct))
                        percentNodes.Add((curY, pct));
                    else if (TryParseDurabilityRatio(s, out var cur))
                        ratioNodes.Add((curY, cur));
                }
                else if (node->GetNodeType() == NodeType.Component)
                {
                    var comp = ((AtkComponentNode*)node)->Component;
                    if (comp != null)
                    {
                        var compNodes = comp->UldManager.NodeList;
                        var compCount = Math.Min((int)comp->UldManager.NodeListCount, 128);
                        for (var i = 0; i < compCount; i++)
                            Walk(compNodes[i], curY, depth + 1);
                    }
                }
            }

            var child = node->ChildNode;
            var guard = 0;
            while (child != null && guard++ < 64)
            {
                Walk(child, curY, depth + 1);
                child = child->PrevSiblingNode;
            }
        }

        Walk(partsMenu->UldManager.RootNode, 0f, 0);
        var rootNodes = partsMenu->UldManager.NodeList;
        var rootCount = Math.Min((int)partsMenu->UldManager.NodeListCount, 200);
        for (var i = 0; i < rootCount; i++)
            Walk(rootNodes[i], 0f, 0);

        if (percentNodes.Count == 4)
        {
            percentNodes.Sort((a, b) => a.Y.CompareTo(b.Y));
            for (var i = 0; i < 4; i++)
            {
                if (percentNodes[i].Val <= 0)
                {
                    brokenIndex = i;
                    return true;
                }
            }

            return false;
        }

        if (ratioNodes.Count == 4)
        {
            ratioNodes.Sort((a, b) => a.Y.CompareTo(b.Y));
            for (var i = 0; i < 4; i++)
            {
                if (ratioNodes[i].Val <= 0)
                {
                    brokenIndex = i;
                    return true;
                }
            }

            return false;
        }

        // 若未识别到 4 个耐久值，记录一次简短诊断方便排查
        if (!_loggedPartsDump)
        {
            _loggedPartsDump = true;
            Say("修理界面未匹配4个耐久：" + Trim(string.Join(" | ", debugTexts)));
        }

        return false;
    }

    private static bool TryPickZero(List<int> values, out int zeroIndex, out bool hasFour)
    {
        zeroIndex = -1;
        hasFour = values.Count == 4;
        if (!hasFour)
            return false;

        for (var i = 0; i < 4; i++)
        {
            if (values[i] <= 0)
            {
                zeroIndex = i;
                return true;
            }
        }

        return true;
    }

    private static bool TryParsePercent(string text, out int percent)
    {
        percent = -1;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var pm = PercentRegex().Match(text.Trim());
        return pm.Success && int.TryParse(pm.Groups[1].Value, out percent) && percent is >= 0 and <= 100;
    }

    private static bool TryParseDurabilityRatio(string text, out int current)
    {
        current = -1;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var rm = RatioRegex().Match(text.Trim());
        return rm.Success
            && int.TryParse(rm.Groups[1].Value, out current)
            && int.TryParse(rm.Groups[2].Value, out var max)
            && max >= 1000
            && current >= 0
            && current <= max;
    }

    private static unsafe float GetAbsoluteY(AtkResNode* node)
    {
        var y = 0f;
        var cur = node;
        var guard = 0;
        while (cur != null && guard++ < 16)
        {
            y += cur->Y;
            cur = cur->ParentNode;
        }

        return y;
    }

    private unsafe bool IsYesNoYesEnabled()
    {
        var addon = Addon("SelectYesno");
        if (addon == null)
            return true;

        var yesno = (AddonSelectYesno*)addon;
        return yesno->YesButton == null || yesno->YesButton->IsEnabled;
    }

    private unsafe bool ClickCollectorYesNo(bool yes)
    {
        var addon = Addon("SelectYesno");
        if (addon == null)
            return false;

        FireInt(addon, yes ? 0 : 1);
        return true;
    }

    private static unsafe void CancelAddon(AtkUnitBase* addon) => FireInt(addon, -1);

    private static unsafe void CloseRepairAddon(AtkUnitBase* repairMenu) => FireInt(repairMenu, 5);

    private static unsafe void FireRepairSlot(AtkUnitBase* repairMenu, int slot)
    {
        var values = stackalloc AtkValue[6];
        values[0] = default;
        values[0].SetInt(3);
        values[1] = default; // ZeroAtkValue { Type = 0, Int = 0 }
        values[2] = default;
        values[2].SetInt(slot);
        values[3] = default;
        values[4] = default;
        values[5] = default;
        repairMenu->FireCallback(6, values, true);
    }

    private static unsafe void FireInt(AtkUnitBase* addon, int arg)
    {
        var value = stackalloc AtkValue[1];
        value[0] = default;
        value[0].SetInt(arg);
        // 与 OmenTools / DR 的 Addon.Callback 一致：updateState/close = true，触发后正常关闭当前菜单/确认窗口
        addon->FireCallback(1, value, true);
    }

    private static unsafe void AdvanceTalk(AtkUnitBase* talk)
    {
        var evt = stackalloc AtkEvent[1];
        evt[0] = new AtkEvent
        {
            Listener = (AtkEventListener*)talk,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
            Target = &AtkStage.Instance()->AtkEventTarget,
        };
        var data = stackalloc AtkEventData[1];
        data[0] = default;
        talk->ReceiveEvent(AtkEventType.MouseClick, 0, evt, data);
    }

    private static unsafe bool TryReadDetailFuel(AtkUnitBase* detail, out uint required, out uint have)
    {
        required = 0;
        have = 0;
        if (detail->AtkValuesCount <= 1)
            return false;

        var raw = ReadAtkString(detail->AtkValues[1]);
        if (raw.Length == 0)
            return false;

        var slash = raw.IndexOf('/');
        if (slash <= 0 || slash >= raw.Length - 1)
            return false;

        return uint.TryParse(raw.AsSpan(0, slash).Trim(), out required)
            && uint.TryParse(raw.AsSpan(slash + 1).Trim(), out have);
    }

    private static unsafe string ReadAtkString(AtkValue value)
    {
        if (value.Type == 0 || !value.String.HasValue)
            return "";

        var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(value.String);
        return bytes.IsEmpty ? "" : Encoding.UTF8.GetString(bytes).Trim();
    }

    private static unsafe bool TryGetButtonEnabled(AtkUnitBase* addon, string[] labels, out bool enabled)
    {
        enabled = true;
        foreach (var ptr in Nodes(addon))
        {
            var node = (AtkResNode*)ptr;
            if (node->GetNodeType() != NodeType.Component)
                continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.Button)
                continue;

            var button = (AtkComponentButton*)component;
            var text = button->ButtonTextNode != null ? button->ButtonTextNode->NodeText.ToString()?.Trim() ?? "" : "";
            if (text.Length == 0)
                continue;

            foreach (var label in labels)
            {
                if (!text.Contains(label, StringComparison.OrdinalIgnoreCase))
                    continue;

                enabled = button->IsEnabled;
                return true;
            }
        }

        return false;
    }

    private static unsafe string AllText(AtkUnitBase* addon)
    {
        var parts = new List<string>();
        foreach (var ptr in Nodes(addon))
        {
            var text = ReadNodeText((AtkResNode*)ptr);
            if (text.Length > 0)
                parts.Add(text);
        }

        return string.Join(" ", parts);
    }

    private static unsafe List<nint> Nodes(AtkUnitBase* addon)
    {
        var seen = new HashSet<nint>();
        var list = new List<nint>();
        void Add(AtkResNode* node)
        {
            if (node == null || !seen.Add((nint)node) || list.Count > 400)
                return;
            list.Add((nint)node);
            var child = node->ChildNode;
            var guard = 0;
            while (child != null && guard++ < 40)
            {
                Add(child);
                child = child->PrevSiblingNode;
            }
        }

        Add(addon->UldManager.RootNode);
        var nodes = addon->UldManager.NodeList;
        var count = Math.Min((int)addon->UldManager.NodeListCount, 200);
        for (var i = 0; i < count; i++)
            Add(nodes[i]);

        return list;
    }

    private static unsafe string ReadNodeText(AtkResNode* node)
    {
        if (node->GetNodeType() == NodeType.Text)
            return ((AtkTextNode*)node)->NodeText.ToString()?.Trim() ?? "";

        if (node->GetNodeType() != NodeType.Component)
            return "";

        var component = ((AtkComponentNode*)node)->Component;
        if (component == null || component->GetComponentType() != ComponentType.Button)
            return "";

        var button = (AtkComponentButton*)component;
        return button->ButtonTextNode != null
            ? button->ButtonTextNode->NodeText.ToString()?.Trim() ?? ""
            : "";
    }

    private void LogNearbyOnce()
    {
        if (_loggedObjects)
            return;

        _loggedObjects = true;
        var player = _objects.LocalPlayer;
        if (player == null)
            return;

        var names = new List<string>();
        foreach (var obj in _objects.Actors)
        {
            if (obj.EntityId == player.EntityId || obj.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
                continue;

            var distance = Vector3.Distance(player.Position, obj.Position);
            if (distance > 40f)
                continue;
            var name = obj.Name.Trim();
            if (name.Length == 0)
                continue;
            var label = $"{name}({obj.BaseId})";
            if (!names.Contains(label))
                names.Add(label);
            if (names.Count >= 8)
                break;
        }

        Say(names.Count == 0 ? "附近没有可交互物体" : "附近物体：" + string.Join("、", names));
    }

    private static unsafe int CountMainInventoryItem(uint itemId)
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return -1;

        var total = 0;
        var loaded = false;
        foreach (var type in MainBags)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;

            loaded = true;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0 || slot->GetBaseItemId() != itemId)
                    continue;
                total += slot->Quantity;
            }
        }

        return loaded ? total : -1;
    }

    private unsafe AtkUnitBase* Addon(string name)
    {
        var address = _gui.GetAddonByName(name).Address;
        if (address == nint.Zero)
            return null;

        var addon = (AtkUnitBase*)address;
        return addon->IsVisible && addon->IsFullyLoaded() ? addon : null;
    }

    private bool CanAct() =>
        !_game.IsZoning()
        && !_condition[ConditionFlag.OccupiedInEvent]
        && !_condition[ConditionFlag.OccupiedInQuestEvent]
        && !_condition[ConditionFlag.Occupied33]
        && !_condition[ConditionFlag.Casting]
        && !_condition[ConditionFlag.WatchingCutscene];

    private void CountResult()
    {
        if (_countedResult)
            return;

        _countedResult = true;
        _collected++;
    }

    private void Go(Step step, string line)
    {
        _step = step;
        _stepSince = Now;
        _loggedObjects = false;
        _interactAttempts = 0;
        _emptyListSince = 0;
        _detailSince = 0;
        _partsMenuSince = 0;
        _partsCleanSince = 0;
        Say(line);
    }

    private void Finish(string note)
    {
        if (_step == Step.Done)
            return;

        var isError = note.Contains("没有找到", StringComparison.Ordinal)
            || note.Contains("没有部队房屋", StringComparison.Ordinal)
            || note.Contains("还没有建造", StringComparison.Ordinal)
            || note.Contains("没有部队工房或潜水艇操作权限", StringComparison.Ordinal)
            || note.Contains("传送到部队房屋失败", StringComparison.Ordinal)
            || note.Contains("没有传到", StringComparison.Ordinal)
            || note.Contains("没有进入", StringComparison.Ordinal)
            || note.Contains("没有打开", StringComparison.Ordinal)
            || note.Contains("出错", StringComparison.Ordinal)
            || note.Contains("未知的部队房屋", StringComparison.Ordinal);
        Failure = isError && _collected == 0 ? note : null;
        Note = _collected > 0 && Failure == null && !note.Contains("收取", StringComparison.Ordinal)
            ? CollectedNote() + "。" + note
            : note;
        _step = Step.Done;
        Status = Note;
        Say(Note);
    }

    private string CollectedNote() => $"收取了 {_collected} 艘潜水艇";

    private static bool IsShortage(string text)
    {
        if (text.Contains("背包已满", StringComparison.Ordinal)
            || text.Contains("水晶槽已满", StringComparison.Ordinal)
            || text.Contains("所持道具已满", StringComparison.Ordinal)
            || text.Contains("没有足够的空位", StringComparison.Ordinal)
            || text.Contains("持有数达到上限", StringComparison.Ordinal)
            || text.Contains("修理所必需的", StringComparison.Ordinal))
            return true;

        return text.Contains("不足", StringComparison.Ordinal)
            && (text.Contains("青磷", StringComparison.Ordinal)
                || text.Contains("修理材料", StringComparison.Ordinal)
                || text.Contains("背包", StringComparison.Ordinal)
                || text.Contains("空位", StringComparison.Ordinal));
    }

    private static string ShortageNote(string text)
    {
        if (text.Contains("修理", StringComparison.Ordinal))
            return "所持“魔导机械修理材料”数量不足，已停止收取";
        if (text.Contains("背包", StringComparison.Ordinal)
            || text.Contains("水晶槽", StringComparison.Ordinal)
            || text.Contains("空位", StringComparison.Ordinal)
            || text.Contains("已满", StringComparison.Ordinal)
            || text.Contains("持有数达到上限", StringComparison.Ordinal))
            return "背包空间不足，已停止收取";
        return "所持“桶装青磷水”数量不足，已停止收取";
    }

    private static bool IsDangerousPrompt(string text) =>
        GameActions.IsLogoutPrompt(text)
        || text.Contains("离开", StringComparison.Ordinal)
        || text.Contains("離開", StringComparison.Ordinal)
        || text.Contains("丢弃", StringComparison.Ordinal)
        || text.Contains("解体", StringComparison.Ordinal)
        || text.Contains("删除", StringComparison.Ordinal)
        || text.Contains("中止探索", StringComparison.Ordinal)
        || text.Contains("增建", StringComparison.Ordinal)
        || text.Contains("拆除", StringComparison.Ordinal)
        || text.Contains("禁止进入", StringComparison.Ordinal);

    private static bool IsRepairConfirmPrompt(string text) =>
        text.Contains("要修理下列部件", StringComparison.Ordinal)
        || text.Contains("要修理下列元件", StringComparison.Ordinal)
        || text.Contains("要修理下列組件", StringComparison.Ordinal)
        || text.Contains("修理しますか", StringComparison.Ordinal)
        || text.Contains("to repair your vessel", StringComparison.OrdinalIgnoreCase);

    private static bool AcceptPrompt(string text) =>
        !GameActions.IsExitGamePrompt(text)
        && !IsDangerousPrompt(text)
        && (IsRepairConfirmPrompt(text)
            || text.Contains("进入", StringComparison.Ordinal)
            || text.Contains("進入", StringComparison.Ordinal)
            || text.Contains("房屋", StringComparison.Ordinal)
            || text.Contains("再次前往", StringComparison.Ordinal)
            || text.Contains("再次出发", StringComparison.Ordinal)
            || text.Contains("再次出發", StringComparison.Ordinal)
            || text.Contains("传送", StringComparison.Ordinal)
            || text.Contains("傳送", StringComparison.Ordinal)
            || text.Contains("Enter", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Redeploy", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Repair", StringComparison.OrdinalIgnoreCase));

    private bool CanClick() => Now >= _nextActionAt;

    private void MarkClick(int delayMs) => _nextActionAt = Now + delayMs;

    private long Elapsed => Now - _stepSince;

    private static long Now => Environment.TickCount64;

    private static string Trim(string text)
    {
        var flat = text.Replace("\n", " ").Trim();
        return flat.Length <= 40 ? flat : flat[..40] + "…";
    }

    private void Say(string text)
    {
        Status = text;
        _lines.Add(text);
        if (_lines.Count > 30)
            _lines.RemoveAt(0);
    }


    private static readonly Regex PercentRegexField = new(@"^(\d{1,3})\s*[%％]$", RegexOptions.CultureInvariant);
    private static Regex PercentRegex() => PercentRegexField;

    private static readonly Regex RatioRegexField = new(@"^(\d+)\s*/\s*(\d+)$", RegexOptions.CultureInvariant);
    private static Regex RatioRegex() => RatioRegexField;
}

internal sealed class JewelryDrop
{
    public uint ItemId { get; set; }

    public string Name { get; set; } = "";

    public bool Hq { get; set; }

    public int Quantity { get; set; }

    public long UnitPrice { get; set; }

    public string Label => Hq ? Name + " HQ" : Name;
}

internal sealed class CollectRun
{
    public DateTime Time { get; set; }

    public ulong ContentId { get; set; }

    public string Character { get; set; } = "";

    public string World { get; set; } = "";

    public uint WorldId { get; set; }

    public List<JewelryDrop> Items { get; set; } = [];

    public long TotalValue { get; set; }
}

internal interface ICollectListener
{
    void OnCollectStarted(CharacterRecord character);

    void OnCollectFinished(CharacterRecord character);
}

internal sealed class CollectStatistics : ICollectListener
{
    private const uint DefaultCeruleum = 10155;
    private const uint DefaultRepair = 10373;

    // 潜水艇打捞首饰（杂货变卖用道具：沉船/上等沉船 戒指、手镯、耳饰、项链）
    private static readonly uint[] DefaultSalvageJewelryIds =
    [
        22500, // 沉船戒指
        22501, // 沉船手镯
        22502, // 沉船耳饰
        22503, // 沉船项链
        22504, // 上等沉船戒指
        22505, // 上等沉船手镯
        22506, // 上等沉船耳饰
        22507, // 上等沉船项链
    ];

    private static readonly Regex QuantityPattern = new(@"[×xX＊*]\s*(\d+)", RegexOptions.Compiled);

    private static readonly InventoryType[] MainBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];

    private static readonly InventoryType[] PlayerBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
        InventoryType.SaddleBag1,
        InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1,
        InventoryType.PremiumSaddleBag2,
    ];

    private readonly Configuration _config;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly System.Action _save;
    private readonly object _gate = new();
    private readonly Dictionary<(uint ItemId, bool Hq), int> _drops = [];
    private readonly Dictionary<uint, int> _startJewelry = [];
    private readonly Queue<(uint ItemId, bool Hq, int Quantity, long At)> _justRecorded = [];
    private HashSet<uint>? _accessories;
    private Dictionary<uint, string>? _names;
    private Dictionary<uint, long>? _vendorPrices;
    private uint _ceruleumId = DefaultCeruleum;
    private uint _repairId = DefaultRepair;
    private bool _watching;
    private bool _startSnapshotValid;
    private bool _supplyPending;
    private ulong _pendingSupplyId;
    private string _pendingSupplyName = "";
    private long _pendingSupplySince;

    public CollectStatistics(
        Configuration config,
        IDataManager data,
        IPluginLog log,
        System.Action save)
    {
        _config = config;
        _data = data;
        _log = log;
        _save = save;
        _config.Runs ??= [];
        if (ApplyVendorPrices())
            _save();
    }

    public long GrandTotal => _config.Runs.Sum(run => run.TotalValue);

    public void OnCollectStarted(CharacterRecord character)
    {
        EnsureCatalog();
        var snapOk = TrySnapshotSalvageJewelry(out var snapshot);
        lock (_gate)
        {
            _drops.Clear();
            _startJewelry.Clear();
            if (snapOk)
            {
                foreach (var (id, count) in snapshot)
                    _startJewelry[id] = count;
            }
            _startSnapshotValid = snapOk;
            _watching = true;
        }
    }

    public void ObserveChat(SeString message)
    {
        if (!IsObtainMessage(message.TextValue))
            return;

        Remember(ExtractItems(message, 1));
    }

    public void ObserveLog(ILogMessage message)
    {
        if (message.GameData is not { IsValid: true, Value: var row })
            return;
        if (!IsObtainMessage(row.Text.ToString()))
            return;

        var quantity = 1;
        for (var i = 0; i < message.ParameterCount; i++)
        {
            if (message.TryGetIntParameter(i, out var number) && number is > 0 and <= 999)
                quantity = number;
        }

        var recorded = new List<(uint ItemId, bool Hq, int Quantity)>();
        for (var i = 0; i < message.ParameterCount; i++)
        {
            if (!message.TryGetStringParameter(i, out ReadOnlySeString raw) || raw.IsEmpty)
                continue;

            try
            {
                recorded.AddRange(ExtractItems(SeString.Parse(raw.Data.Span), quantity));
            }
            catch (Exception exception)
            {
                _log.Warning(exception, "读取获得记录里的物品失败");
            }
        }

        Remember(recorded);
    }

    public void OnCollectFinished(CharacterRecord character)
    {
        RequestSupplySnapshot(character);
        Dictionary<(uint ItemId, bool Hq), int> gained;
        Dictionary<uint, int> before;
        bool hadBefore;
        lock (_gate)
        {
            if (!_watching)
                return;

            _watching = false;
            gained = new Dictionary<(uint ItemId, bool Hq), int>(_drops);
            before = new Dictionary<uint, int>(_startJewelry);
            hadBefore = _startSnapshotValid;
            _drops.Clear();
            _startJewelry.Clear();
            _startSnapshotValid = false;
        }

        // 优先使用收艇前后主背包的沉船首饰数量差值，不受聊天栏过滤/日志格式影响
        if (hadBefore && TrySnapshotSalvageJewelry(out var after))
        {
            var diffGained = new Dictionary<(uint ItemId, bool Hq), int>();
            foreach (var (itemId, afterCount) in after)
            {
                var beforeCount = before.GetValueOrDefault(itemId);
                var delta = afterCount - beforeCount;
                if (delta > 0)
                    diffGained[(itemId, false)] = delta;
            }

            if (diffGained.Count > 0 || gained.Count == 0)
                gained = diffGained;
        }

        var drops = new List<JewelryDrop>();
        foreach (var (key, quantity) in gained)
        {
            if (quantity <= 0)
                continue;

            drops.Add(new JewelryDrop
            {
                ItemId = key.ItemId,
                Hq = key.Hq,
                Name = ItemName(key.ItemId),
                Quantity = quantity,
                UnitPrice = VendorPrice(key.ItemId),
            });
        }

        drops.Sort((left, right) => string.Compare(left.Label, right.Label, StringComparison.Ordinal));
        var run = new CollectRun
        {
            Time = DateTime.Now,
            ContentId = character.ContentId,
            Character = character.Name,
            World = string.IsNullOrWhiteSpace(character.CurrentWorld) ? character.HomeWorld : character.CurrentWorld,
            WorldId = character.HomeWorldId > 0 ? (uint)character.HomeWorldId : 0,
            Items = drops,
            TotalValue = drops.Sum(drop => drop.UnitPrice * drop.Quantity),
        };
        _config.Runs.Insert(0, run);
        if (_config.Runs.Count > 200)
            _config.Runs.RemoveRange(200, _config.Runs.Count - 200);

        _save();
        _log.Information("{Character} 收艇首饰 {Count} 件，收购价合计 {Value}", character.Name, drops.Count, run.TotalValue);
    }

    public void TickSupplies()
    {
        if (!_supplyPending)
            return;

        if (!TryReadSupplies(out var tanks, out var parts) && Environment.TickCount64 - _pendingSupplySince < 10000)
            return;

        StoreSupplies(_pendingSupplyId, _pendingSupplyName, tanks, parts);
        _supplyPending = false;
    }

    public void Clear()
    {
        _config.Runs.Clear();
        _save();
    }

    private bool ApplyVendorPrices()
    {
        var changed = false;
        foreach (var run in _config.Runs)
        {
            long total = 0;
            foreach (var item in run.Items)
            {
                var price = VendorPrice(item.ItemId);
                if (item.UnitPrice != price)
                {
                    item.UnitPrice = price;
                    changed = true;
                }

                total += price * item.Quantity;
            }

            if (run.TotalValue != total)
            {
                run.TotalValue = total;
                changed = true;
            }
        }

        return changed;
    }

    private long VendorPrice(uint itemId)
    {
        EnsureCatalog();
        return _vendorPrices != null && _vendorPrices.TryGetValue(itemId, out var price) ? price : 0;
    }

    private void RequestSupplySnapshot(CharacterRecord character)
    {
        _pendingSupplyId = character.ContentId;
        _pendingSupplyName = character.Name;
        _pendingSupplySince = Environment.TickCount64;
        _supplyPending = true;
    }

    private void StoreSupplies(ulong contentId, string name, int tanks, int parts)
    {
        var updated = 0;
        foreach (var record in _config.Characters)
        {
            var sameId = contentId != 0 && record.ContentId == contentId;
            var sameName = contentId == 0 && !string.IsNullOrWhiteSpace(name) && record.Name == name;
            if (!sameId && !sameName)
                continue;

            record.CeruleumTanks = tanks;
            record.RepairMaterials = parts;
            record.SupplyRecorded = true;
            updated++;
        }

        _save();
        _log.Information("{Name} 背包青磷水 {Tanks}，修理材料 {Parts}，写入 {Count} 个角色", name, tanks, parts, updated);
    }

    private bool TryReadSupplies(out int tanks, out int parts)
    {
        tanks = 0;
        parts = 0;
        EnsureCatalog();
        if (!TryCountItem(_ceruleumId, out tanks) || !TryCountItem(_repairId, out parts))
            return false;

        return true;
    }

    private unsafe bool TryCountItem(uint itemId, out int total)
    {
        total = 0;
        if (itemId == 0)
            return false;

        var manager = InventoryManager.Instance();
        if (manager == null)
            return false;

        var loaded = false;
        foreach (var type in PlayerBags)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;

            loaded = true;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0)
                    continue;
                if (slot->GetBaseItemId() != itemId)
                    continue;

                total += slot->Quantity;
            }
        }

        return loaded;
    }

    private void Remember(List<(uint ItemId, bool Hq, int Quantity)> recorded)
    {
        if (recorded.Count == 0)
            return;

        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (!_watching)
                return;

            while (_justRecorded.Count > 0 && now - _justRecorded.Peek().At > 2000)
                _justRecorded.Dequeue();

            foreach (var (itemId, hq, quantity) in recorded)
            {
                if (quantity <= 0 || _accessories?.Contains(itemId) != true)
                    continue;
                if (AlreadyRecorded(itemId, hq, quantity, now))
                    continue;

                var key = (itemId, hq);
                _drops[key] = _drops.GetValueOrDefault(key) + quantity;
                _justRecorded.Enqueue((itemId, hq, quantity, now));
                _log.Information("获得首饰 {Name} ×{Quantity}", ItemName(itemId), quantity);
            }
        }
    }

    private bool AlreadyRecorded(uint itemId, bool hq, int quantity, long now)
    {
        foreach (var seen in _justRecorded)
        {
            if (seen.ItemId == itemId && seen.Hq == hq && seen.Quantity == quantity && now - seen.At < 250)
                return true;
        }

        return false;
    }

    private List<(uint ItemId, bool Hq, int Quantity)> ExtractItems(SeString message, int fallbackQuantity)
    {
        EnsureCatalog();
        var recorded = new List<(uint ItemId, bool Hq, int Quantity)>();
        var sawItemLink = false;
        uint pendingId = 0;
        var pendingHq = false;
        var pending = false;
        var trailing = "";

        void Flush()
        {
            if (!pending)
                return;

            var parsed = ParseQuantity(trailing);
            recorded.Add((pendingId, pendingHq, parsed > 1 ? parsed : Math.Max(1, fallbackQuantity)));
            pending = false;
            trailing = "";
        }

        foreach (var payload in message.Payloads)
        {
            if (payload is ItemPayload item)
            {
                Flush();
                sawItemLink = true;
                pendingId = item.ItemId;
                pendingHq = item.IsHQ;
                if (pendingId >= 1_000_000)
                {
                    pendingHq = true;
                    pendingId -= 1_000_000;
                }

                pending = true;
                continue;
            }

            if (pending && payload is TextPayload textPayload)
                trailing += textPayload.Text ?? "";
        }

        Flush();
        if (!sawItemLink)
        {
            foreach (var (itemId, hq, quantity) in MatchNamedJewelry(message.TextValue))
                recorded.Add((itemId, hq, quantity > 1 ? quantity : Math.Max(1, fallbackQuantity)));
        }

        return recorded;
    }

    private static bool IsObtainMessage(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        if (text.Contains("无法获得", StringComparison.Ordinal)
            || text.Contains("未能获得", StringComparison.Ordinal)
            || text.Contains("未获得", StringComparison.Ordinal)
            || text.Contains("没有获得", StringComparison.Ordinal))
            return false;

        return text.Contains("获得了", StringComparison.Ordinal) || text.Contains("你获得", StringComparison.Ordinal);
    }

    private static int ParseQuantity(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 1;

        var match = QuantityPattern.Match(text);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var quantity) && quantity > 0)
            return quantity;

        return 1;
    }

    private List<(uint ItemId, bool Hq, int Quantity)> MatchNamedJewelry(string text)
    {
        var found = new List<(uint ItemId, bool Hq, int Quantity)>();
        if (_accessories == null || _names == null)
            return found;

        var remaining = text;
        var names = _accessories
            .Select(id => (Id: id, Name: ItemName(id)))
            .Where(entry => entry.Name.Length >= 2)
            .OrderByDescending(entry => entry.Name.Length);
        foreach (var entry in names)
        {
            var index = remaining.IndexOf(entry.Name, StringComparison.Ordinal);
            if (index < 0)
                continue;

            var after = remaining[(index + entry.Name.Length)..];
            var hq = after.Contains("HQ", StringComparison.OrdinalIgnoreCase);
            found.Add((entry.Id, hq, ParseQuantity(after)));
            remaining = remaining.Remove(index, entry.Name.Length);
        }

        return found;
    }

    private unsafe bool TrySnapshotSalvageJewelry(out Dictionary<uint, int> counts)
    {
        counts = [];
        EnsureCatalog();
        var manager = InventoryManager.Instance();
        if (manager == null || _accessories == null)
            return false;

        var loaded = false;
        foreach (var type in MainBags)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;

            loaded = true;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0)
                    continue;
                var baseId = slot->GetBaseItemId();
                if (!_accessories.Contains(baseId))
                    continue;

                counts[baseId] = counts.GetValueOrDefault(baseId) + slot->Quantity;
            }
        }

        return loaded;
    }

    private void EnsureCatalog()
    {
        if (_accessories != null)
            return;

        _accessories = [.. DefaultSalvageJewelryIds];
        _names = [];
        _vendorPrices = [];
        var sheet = _data.GetExcelSheet<Item>();
        if (sheet == null)
            return;

        foreach (var row in sheet)
        {
            var name = row.Name.ToString();
            _names[row.RowId] = name;
            _vendorPrices[row.RowId] = row.PriceLow;
            if (name == "桶装青磷水")
                _ceruleumId = row.RowId;
            else if (name == "魔导机械修理材料")
                _repairId = row.RowId;

            // 潜水艇打捞的变卖用首饰属于杂货（ItemUICategory=61，EquipSlotCategory=0），不是可穿戴饰品
            if (row.ItemUICategory.RowId == 61 && row.PriceLow >= 5000 && name.Contains("沉船", StringComparison.Ordinal))
                _accessories.Add(row.RowId);
        }
    }

    private string ItemName(uint itemId)
    {
        EnsureCatalog();
        return _names != null && _names.TryGetValue(itemId, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : itemId.ToString();
    }

    public static string Gil(long value) => value.ToString("N0");
}

internal sealed class CharacterRecord
{
    public ulong ContentId { get; set; }

    public string Name { get; set; } = "";

    public string HomeWorld { get; set; } = "";

    public string CurrentWorld { get; set; } = "";

    public int HomeWorldId { get; set; }

    public bool SupplyRecorded { get; set; }

    public int CeruleumTanks { get; set; }

    public int RepairMaterials { get; set; }

    public void CopySupplyFrom(CharacterRecord other)
    {
        SupplyRecorded = other.SupplyRecorded;
        CeruleumTanks = other.CeruleumTanks;
        RepairMaterials = other.RepairMaterials;
    }

    public string SupplyLabel =>
        SupplyRecorded ? $"青磷水 {CeruleumTanks}　修理材料 {RepairMaterials}" : "—";

    public string WorldLabel =>
        string.IsNullOrWhiteSpace(CurrentWorld) || CurrentWorld == HomeWorld
            ? HomeWorld
            : $"{HomeWorld}（当前 {CurrentWorld}）";
}

internal enum QueueFinishAction
{
    Stay = 0,
    Logout = 1,
    ExitGame = 2,
}

internal sealed class Configuration
{
    public int Version { get; set; } = 1;

    public List<CharacterRecord> Characters { get; set; } = [];

    public List<ulong> Enabled { get; set; } = [];

    public string Command { get; set; } = "/pdr submarine";

    public int SettleSeconds { get; set; } = 8;

    public int IdleSeconds { get; set; } = 20;

    public int MaxSeconds { get; set; } = 240;

    public int GraceSeconds { get; set; } = 30;

    public QueueFinishAction FinishAction { get; set; } = QueueFinishAction.Stay;

    public List<CollectRun> Runs { get; set; } = [];

    public Dictionary<string, long> PriceCache { get; set; } = [];

    public bool IsEnabled(ulong contentId) => Enabled.Contains(contentId);

    public void SetEnabled(ulong contentId, bool enabled)
    {
        if (enabled)
        {
            if (!Enabled.Contains(contentId))
                Enabled.Add(contentId);
            return;
        }

        Enabled.Remove(contentId);
    }
}

internal sealed class GameActions
{
    private static readonly string[] CollectAddons =
    [
        "AirShipExploration",
        "AirShipExplorationResult",
        "AirShipExplorationDetail",
        "SubmarineExplorationMapSelect",
        "SubmarinePartsMenu",
        "CompanyCraftSupply",
        "AirShipPartsMenu",
        "SelectString",
        "SelectIconString",
        "SelectYesno",
        "Talk",
    ];

    private static readonly string[] CollectWorkAddons =
    [
        "AirShipExplorationResult",
        "AirShipExplorationDetail",
        "SubmarineExplorationMapSelect",
        "SubmarinePartsMenu",
        "CompanyCraftSupply",
        "AirShipPartsMenu",
        "SelectYesno",
        "Talk",
    ];

    private readonly IClientState _clientState;
    private readonly IPlayerState _player;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IDataManager _data;
    private Dictionary<uint, string>? _worldsById;
    private Dictionary<string, string>? _worldsByInternal;

    public GameActions(
        IClientState clientState,
        IPlayerState player,
        ICondition condition,
        IGameGui gameGui,
        IDataManager data)
    {
        _clientState = clientState;
        _player = player;
        _condition = condition;
        _gameGui = gameGui;
        _data = data;
    }

    public bool IsLoggedIn => _clientState.IsLoggedIn;

    public uint TerritoryType => _clientState.TerritoryType;

    public ulong CurrentContentId => _player.ContentId;

    public unsafe List<CharacterRecord>? ReadLobbyCharacters()
    {
        var lobby = AgentLobby.Instance();
        if (lobby == null || lobby->IsLoggedIn)
            return null;

        var entries = lobby->LobbyData.CharaSelectEntries;
        var count = entries.Count;
        if (count <= 0 || count > 64)
            return null;

        var list = new List<CharacterRecord>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = entries[i].Value;
            if (entry == null || entry->ContentId == 0)
                continue;

            list.Add(new CharacterRecord
            {
                ContentId = entry->ContentId,
                Name = Clean(entry->NameString),
                HomeWorld = ResolveWorldName(entry->HomeWorldId, entry->HomeWorldNameString),
                CurrentWorld = ResolveWorldName(entry->CurrentWorldId, entry->CurrentWorldNameString),
                HomeWorldId = entry->HomeWorldId,
            });
        }

        return list.Count == 0 ? null : list;
    }

    public unsafe CharacterRecord? ReadCurrentCharacter()
    {
        if (!_clientState.IsLoggedIn || !_player.IsLoaded)
            return null;

        var lobby = AgentLobby.Instance();
        if (lobby == null || !lobby->IsLoggedIn)
            return null;

        var contentId = lobby->LobbyData.ContentId != 0
            ? lobby->LobbyData.ContentId
            : _player.ContentId;
        if (contentId == 0)
            return null;

        var homeWorldId = _player.HomeWorld.RowId != 0
            ? _player.HomeWorld.RowId
            : lobby->LobbyData.HomeWorldId;
        var currentWorldId = _player.CurrentWorld.RowId != 0
            ? _player.CurrentWorld.RowId
            : lobby->LobbyData.CurrentWorldId;
        var name = _player.CharacterName;
        return new CharacterRecord
        {
            ContentId = contentId,
            Name = string.IsNullOrWhiteSpace(name) ? contentId.ToString("X") : name,
            HomeWorld = ResolveWorldName((int)homeWorldId, lobby->LobbyData.HomeWorldName.ToString()),
            CurrentWorld = ResolveWorldName((int)currentWorldId, lobby->LobbyData.CurrentWorldName.ToString()),
            HomeWorldId = (int)homeWorldId,
        };
    }

    public string ResolveWorldName(int worldId, string? rawName)
    {
        EnsureWorlds();
        if (worldId > 0 && _worldsById != null && _worldsById.TryGetValue((uint)worldId, out var byId))
            return byId;

        var cleaned = Clean(rawName);
        if (cleaned.Length > 0 && _worldsByInternal != null && _worldsByInternal.TryGetValue(cleaned, out var byInternal))
            return byInternal;

        return cleaned;
    }

    private void EnsureWorlds()
    {
        if (_worldsById != null)
            return;

        _worldsById = [];
        _worldsByInternal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sheet = _data.GetExcelSheet<World>();
        if (sheet == null)
            return;

        foreach (var row in sheet)
        {
            var name = Clean(row.Name.ToString());
            if (name.Length == 0)
                continue;

            _worldsById[row.RowId] = name;
            var internalName = Clean(row.InternalName.ToString());
            if (internalName.Length > 0)
                _worldsByInternal[internalName] = name;
        }
    }

    public bool IsPlayerReady()
    {
        if (!_clientState.IsLoggedIn || !_player.IsLoaded || _clientState.TerritoryType == 0)
            return false;

        return !IsZoning();
    }

    public bool IsCurrentCharacterReady(ulong contentId) =>
        IsPlayerReady() && _player.ContentId == contentId;

    public bool IsZoning() =>
        _condition[ConditionFlag.BetweenAreas]
        || _condition[ConditionFlag.BetweenAreas51]
        || _condition[ConditionFlag.LoggingOut];

    public bool IsCollectingBusy()
    {
        if (IsZoning()
            || _condition[ConditionFlag.OccupiedInEvent]
            || _condition[ConditionFlag.OccupiedInQuestEvent]
            || _condition[ConditionFlag.Occupied33]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _condition[ConditionFlag.Casting]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78])
            return true;

        foreach (var name in CollectAddons)
        {
            if (AddonVisible(name))
                return true;
        }

        return false;
    }

    public bool IsCollectWorkInProgress()
    {
        if (IsZoning()
            || _condition[ConditionFlag.Casting]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78])
            return true;

        foreach (var name in CollectWorkAddons)
        {
            if (AddonVisible(name))
                return true;
        }

        return false;
    }

    public bool IsVoyagePanelOpen() =>
        AddonVisible("SelectString")
        || AddonVisible("AirShipExploration")
        || AddonVisible("AirShipExplorationResult")
        || AddonVisible("AirShipExplorationDetail");

    public unsafe bool IsCharacterListReady()
    {
        if (ReadyAddon("_CharaSelectListMenu") == null
            || ReadyAddon("SelectYesno") != null
            || ReadyAddon("SelectOk") != null
            || ReadyAddon("NowLoading") != null)
            return false;

        var lobby = AgentLobby.Instance();
        if (lobby == null || lobby->IsLoggedIn || lobby->TemporaryLocked)
            return false;

        // 关闭游戏只负责回到主界面，真正退出由 ExitGame 完成。
        // 这个标记如果留着，下一次登录会在选角界面刷新时崩溃。
        lobby->LogoutShouldCloseGame = false;
        return ReadLobbyCharacters() is { Count: > 0 };
    }

    public unsafe bool ClearCloseGameRequest()
    {
        var lobby = AgentLobby.Instance();
        if (lobby == null || lobby->IsLoggedIn || !lobby->LogoutShouldCloseGame)
            return false;

        lobby->LogoutShouldCloseGame = false;
        return true;
    }

    public bool IsTitleMenuVisible() => AddonVisible("_TitleMenu");

    public bool IsWorldSelectVisible() => AddonVisible("_CharaSelectWorldServer");

    public unsafe bool IsCharacterListed(ulong contentId)
    {
        var lobby = AgentLobby.Instance();
        if (lobby == null || contentId == 0)
            return false;

        var entries = lobby->LobbyData.CharaSelectEntries;
        var count = entries.Count;
        if (count <= 0 || count > 64)
            return false;

        for (var i = 0; i < count; i++)
        {
            var entry = entries[i].Value;
            if (entry != null && entry->ContentId == contentId)
                return true;
        }

        return false;
    }

    public void OpenWorldSelect() => SendLobby(0, 36);

    public bool CanSwitchCharacter()
    {
        if (!IsLoggedIn || IsZoning())
            return false;

        return !_condition[ConditionFlag.Casting]
            && !_condition[ConditionFlag.WatchingCutscene]
            && !_condition[ConditionFlag.WatchingCutscene78]
            && !_condition[ConditionFlag.LoggingOut];
    }

    // 航行面板还开着时登出，游戏会在拆掉事件界面的刷新里访问空节点并崩溃。
    public bool NeedsVoyageDismiss()
    {
        if (!IsLoggedIn || IsZoning())
            return false;

        if (_condition[ConditionFlag.OccupiedInEvent]
            || _condition[ConditionFlag.OccupiedInQuestEvent]
            || _condition[ConditionFlag.Occupied33]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent])
            return true;

        foreach (var name in CollectAddons)
        {
            if (name == "SelectYesno")
                continue;
            if (AddonVisible(name))
                return true;
        }

        return false;
    }

    public unsafe bool TryDismissVoyageUi(out string? action)
    {
        action = null;
        if (!IsLoggedIn || IsZoning())
            return false;

        var detail = ReadyAddon("AirShipExplorationDetail");
        if (detail != null)
            return FireKnown(detail, -1, "关闭旅程详情", out action);
        var supply = ReadyAddon("CompanyCraftSupply");
        if (supply != null)
            return FireKnown(supply, 5, "关闭修理界面", out action);
        var airParts = ReadyAddon("AirShipPartsMenu");
        if (airParts != null)
            return FireKnown(airParts, 5, "关闭修理界面", out action);
        var subParts = ReadyAddon("SubmarinePartsMenu");
        if (subParts != null)
            return FireKnown(subParts, -1, "关闭配件界面", out action);
        var mapSelect = ReadyAddon("SubmarineExplorationMapSelect");
        if (mapSelect != null)
            return FireKnown(mapSelect, -1, "关闭海图界面", out action);
        var result = ReadyAddon("AirShipExplorationResult");
        if (result != null)
            return FireKnown(result, 0, "确认完毕并关闭远航报告", out action);
        var exploration = ReadyAddon("AirShipExploration");
        if (exploration != null)
            return FireKnown(exploration, -1, "关闭探索界面", out action);
        var menu = ReadyAddon("SelectString");
        if (menu != null)
            return ClickMenuCancel(menu, icon: false, "潜水艇列表", out action);
        var iconMenu = ReadyAddon("SelectIconString");
        if (iconMenu != null)
            return ClickMenuCancel(iconMenu, icon: true, "航行面板", out action);
        var talk = ReadyAddon("Talk");
        if (talk != null)
        {
            action = "继续对话";
            return AdvanceTalk(talk);
        }

        return false;
    }

    public unsafe void SendLogoutCommand()
    {
        if (!CanSwitchCharacter())
            return;

        var ui = UIModule.Instance();
        if (ui == null)
            return;

        var message = new Utf8String("/logout"u8);
        ui->ProcessChatBoxEntry(&message, (nint)(&message), false);
        message.Dtor();
    }

    public bool CanRequestLogout()
    {
        if (!IsLoggedIn || IsZoning())
            return false;

        if (_condition[ConditionFlag.OccupiedInEvent]
            || _condition[ConditionFlag.OccupiedInQuestEvent]
            || _condition[ConditionFlag.Occupied33]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent]
            || _condition[ConditionFlag.Casting]
            || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78]
            || _condition[ConditionFlag.LoggingOut])
            return false;

        foreach (var name in CollectAddons)
        {
            if (name == "SelectYesno")
                continue;
            if (AddonVisible(name))
                return false;
        }

        var prompt = ReadYesNoText();
        return prompt == null || IsLogoutPrompt(prompt);
    }

    public unsafe void RequestLogout()
    {
        if (!CanRequestLogout())
            return;

        var lobby = AgentLobby.Instance();
        if (lobby == null || !lobby->IsLoggedIn)
            return;

        lobby->LogoutShouldCloseGame = false;
        lobby->HandleLogout(false, 60);
    }

    public void RequestExitGame()
    {
        // 不要置 LogoutShouldCloseGame。那个标记关不掉客户端，
        // 回到主界面后再次登录会在选角界面的刷新里崩溃。
        RequestLogout();
    }

    public unsafe void ExitGame()
    {
        var ui = UIModule.Instance();
        if (ui == null)
            return;

        ui->ExitGame();
    }

    public void OpenCharacterSelect() => SendLobby(0, 4);

    public unsafe bool TryLoginCharacter(ulong contentId, out string? failure)
    {
        failure = null;
        if (!IsCharacterListReady())
            return false;

        var lobby = AgentLobby.Instance();
        if (lobby == null)
        {
            failure = "选角数据还没准备好";
            return false;
        }

        var entries = lobby->LobbyData.CharaSelectEntries;
        var count = entries.Count;
        if (count <= 0 || count > 64)
        {
            failure = "角色列表是空的";
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            var entry = entries[i].Value;
            if (entry == null || entry->ContentId != contentId)
                continue;

            if (!entry->IsNotLocked())
            {
                failure = "角色被锁定，不能登录";
                return false;
            }

            if (entry->IsInDifferentRegion())
            {
                failure = "角色在别的大区，不能从这里登录";
                return false;
            }

            // 与现有插件的选角事件一致：先指定角色，再确认登录。
            SendLobby(0, 21, i);
            SendLobby(3, 0);
            return true;
        }

        failure = "当前选角界面里没有这个角色";
        return false;
    }

    public unsafe bool TryChooseHomeWorld(string worldName, int worldId = 0)
    {
        var wanted = ResolveWorldName(worldId, worldName);
        if (string.IsNullOrWhiteSpace(wanted) || !IsWorldSelectReady())
            return false;

        var stage = AtkStage.Instance();
        if (stage == null)
            return false;

        var data = stage->GetStringArrayData(StringArrayType.CharaSelect);
        if (data == null)
            return false;

        var names = data->StringArray;
        var fallback = -1;
        for (var i = 0; i < 32; i++)
        {
            var item = names[i];
            if (!item.HasValue || item.Value == null)
                continue;

            var text = item.ToString().Trim();
            if (text.Length == 0)
                continue;

            if (text.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            {
                SendLobby(0, 25, 0, i);
                return true;
            }

            if (fallback < 0
                && (text.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                    || wanted.Contains(text, StringComparison.OrdinalIgnoreCase)))
                fallback = i;
        }

        if (fallback < 0)
            return false;

        SendLobby(0, 25, 0, fallback);
        return true;
    }

    private unsafe bool IsWorldSelectReady()
    {
        var address = _gameGui.GetAddonByName("_CharaSelectWorldServer").Address;
        if (address == nint.Zero)
            return false;

        var addon = (AtkUnitBase*)address;
        return addon->IsVisible && addon->IsFullyLoaded();
    }

    public unsafe string? ReadYesNoText()
    {
        var address = _gameGui.GetAddonByName("SelectYesno").Address;
        if (address == nint.Zero)
            return null;

        var addon = (AtkUnitBase*)address;
        if (!addon->IsVisible || !addon->IsFullyLoaded())
            return null;

        var node = addon->GetTextNodeById(2);
        if (node == null)
            return null;

        var text = node->NodeText.ToString().Replace("\n", string.Empty).Trim();
        return text.Length == 0 ? null : text;
    }

    public unsafe bool ClickYesNo(bool yes)
    {
        var address = _gameGui.GetAddonByName("SelectYesno").Address;
        if (address == nint.Zero)
            return false;

        var addon = (AtkUnitBase*)address;
        if (!addon->IsVisible || !addon->IsFullyLoaded())
            return false;

        var value = stackalloc AtkValue[1];
        value[0] = default;
        value[0].SetInt(yes ? 0 : 1);
        // 不要在这里强制关闭窗口。强制关闭会让正在刷新的界面拿到空节点，游戏直接崩溃。
        addon->FireCallback(1, value, false);
        return true;
    }

    private unsafe AtkUnitBase* ReadyAddon(string name)
    {
        var address = _gameGui.GetAddonByName(name).Address;
        if (address == nint.Zero)
            return null;

        var addon = (AtkUnitBase*)address;
        return addon->IsVisible && addon->IsFullyLoaded() ? addon : null;
    }

    private static unsafe bool FireKnown(AtkUnitBase* addon, int arg, string actionText, out string? action)
    {
        action = actionText;
        return FireSelect(addon, arg);
    }

    private static unsafe bool ClickMenuCancel(AtkUnitBase* addon, bool icon, string label, out string? action)
    {
        action = null;
        var entries = icon ? ReadIconEntries(addon) : ReadStringEntries(addon);
        for (var i = 0; i < entries.Count; i++)
        {
            if (!IsCancelLabel(entries[i]))
                continue;

            FireSelect(addon, i);
            action = $"点击{label}的「{entries[i].Trim()}」";
            return true;
        }

        action = $"{label}里没有「取消」，返回上一层";
        return FireSelect(addon, -1);
    }

    private static bool IsCancelLabel(string text) =>
        text.Contains("取消", StringComparison.Ordinal)
        || text.Contains("退出", StringComparison.Ordinal)
        || text.Equals("Cancel", StringComparison.OrdinalIgnoreCase)
        || text.Equals("Quit", StringComparison.OrdinalIgnoreCase);

    private static unsafe List<string> ReadStringEntries(AtkUnitBase* addon)
    {
        var result = new List<string>();
        var menu = (AddonSelectString*)addon;
        var count = menu->PopupMenu.PopupMenu.EntryCount;
        if (count <= 0 || count > 32)
            return result;

        var values = menu->AtkValues;
        for (var i = 0; i < count; i++)
            result.Add(ReadAtkString(values[i + 7]));

        return result;
    }

    private static unsafe List<string> ReadIconEntries(AtkUnitBase* addon)
    {
        var result = new List<string>();
        var menu = (AddonSelectIconString*)addon;
        var count = menu->PopupMenu.PopupMenu.EntryCount;
        if (count <= 0 || count > 32)
            return result;

        var values = menu->AtkValues;
        for (var i = 0; i < count; i++)
            result.Add(ReadAtkString(values[(i * 3) + 7]));

        return result;
    }

    private static unsafe string ReadAtkString(AtkValue value)
    {
        if (value.Type == 0 || !value.String.HasValue)
            return "";

        var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(value.String);
        return bytes.IsEmpty ? "" : Encoding.UTF8.GetString(bytes).Trim();
    }

    private static unsafe bool FireSelect(AtkUnitBase* addon, int arg)
    {
        if (addon == null)
            return false;

        var value = stackalloc AtkValue[1];
        value[0] = default;
        value[0].SetInt(arg);
        // 与收艇时点选菜单相同：close 必须为 true，游戏才会收下这次选择。
        // 登出要等菜单真正消失后再等几秒，避免刷新到正在关闭的窗口。
        addon->FireCallback(1, value, true);
        return true;
    }

    private static unsafe bool AdvanceTalk(AtkUnitBase* talk)
    {
        if (talk == null)
            return false;

        var evt = stackalloc AtkEvent[1];
        evt[0] = new AtkEvent
        {
            Listener = (AtkEventListener*)talk,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
            Target = &AtkStage.Instance()->AtkEventTarget,
        };
        var data = stackalloc AtkEventData[1];
        data[0] = default;
        talk->ReceiveEvent(AtkEventType.MouseClick, 0, evt, data);
        return true;
    }

    public static bool IsExitGamePrompt(string text) =>
        text.Contains("退出游戏", StringComparison.Ordinal)
        || text.Contains("结束游戏", StringComparison.Ordinal)
        || text.Contains("关闭游戏", StringComparison.Ordinal)
        || text.Contains("終了", StringComparison.Ordinal)
        || text.Contains("Exit Game", StringComparison.OrdinalIgnoreCase)
        || text.Contains("quit the game", StringComparison.OrdinalIgnoreCase);

    public static bool IsLogoutPrompt(string text) =>
        text.Contains("返回标题", StringComparison.Ordinal)
        || text.Contains("返回標題", StringComparison.Ordinal)
        || text.Contains("标题画面", StringComparison.Ordinal)
        || text.Contains("標題畫面", StringComparison.Ordinal)
        || text.Contains("角色选择", StringComparison.Ordinal)
        || text.Contains("角色選擇", StringComparison.Ordinal)
        || text.Contains("登出", StringComparison.Ordinal)
        || text.Contains("注销", StringComparison.Ordinal)
        || text.Contains("註銷", StringComparison.Ordinal)
        || text.Contains("log out", StringComparison.OrdinalIgnoreCase)
        || text.Contains("title screen", StringComparison.OrdinalIgnoreCase)
        || text.Contains("character select", StringComparison.OrdinalIgnoreCase);

    private bool AddonVisible(string name)
    {
        var address = _gameGui.GetAddonByName(name).Address;
        if (address == nint.Zero)
            return false;

        unsafe
        {
            return ((AtkUnitBase*)address)->IsVisible;
        }
    }

    private unsafe void SendLobby(ulong eventKind, params int[] args)
    {
        var lobby = AgentLobby.Instance();
        if (lobby == null || args.Length == 0)
            return;

        var values = stackalloc AtkValue[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            values[i] = default;
            values[i].SetInt(args[i]);
        }

        var result = stackalloc AtkValue[1];
        *result = default;
        lobby->ReceiveEvent(result, values, (uint)args.Length, eventKind);
    }

    private static string Clean(string? text) => text?.Trim() ?? "";
}

internal sealed class PluginWindow : Window
{
    private readonly Configuration _config;
    private readonly QueueRunner _runner;
    private readonly CollectStatistics _stats;
    private readonly System.Action _save;
    private int _selectedRun;

    public PluginWindow(Configuration config, QueueRunner runner, CollectStatistics stats, System.Action save)
        : base("收艇队列###SubmarineQueue")
    {
        _config = config;
        _runner = runner;
        _stats = stats;
        _save = save;
        RespectCloseHotkey = true;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(980, 360),
            MaximumSize = new Vector2(1280, 900),
        };
    }

    public override void Draw()
    {
        if (!ImGui.BeginTabBar("##SubmarineQueueTabs"))
            return;

        if (ImGui.BeginTabItem("队列"))
        {
            DrawQueue();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("统计"))
        {
            DrawStats();
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    private void DrawQueue()
    {
        ImGui.TextWrapped("按勾选顺序登录每个角色，传送到部队工房，收取已返航的潜水艇并按原来的航线再次出发，完成后再换下一个。只切换当前已登录账号里的角色，不保存密码。");
        ImGui.TextWrapped("每个角色收完后，会记下背包和坐骑行囊里剩余的桶装青磷水、魔导机械修理材料，显示在该角色后面。");
        ImGui.Spacing();
        ImGui.TextWrapped(_runner.Status);
        ImGui.Spacing();

        var running = _runner.IsRunning;
        if (running)
        {
            if (ImGui.Button("停止"))
                _runner.Stop();
        }
        else
        {
            var selected = Selected().ToList();
            ImGui.BeginDisabled(selected.Count == 0);
            if (ImGui.Button("开始"))
                _runner.Start(selected, _config);
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("全选"))
            {
                foreach (var character in _config.Characters)
                    _config.SetEnabled(character.ContentId, true);
                _save();
            }

            ImGui.SameLine();
            if (ImGui.Button("全不选"))
            {
                foreach (var character in _config.Characters)
                    _config.SetEnabled(character.ContentId, false);
                _save();
            }
        }

        ImGui.Spacing();
        if (_config.Characters.Count == 0)
        {
            ImGui.TextWrapped("还没有角色。打开一次角色选择界面，或先登录一个角色，列表会自动记下来。");
        }
        else if (ImGui.BeginTable("characters", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("启用", ImGuiTableColumnFlags.WidthFixed, 36);
            ImGui.TableSetupColumn("角色", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("服务器", ImGuiTableColumnFlags.WidthStretch, 0.5f);
            ImGui.TableSetupColumn("上次材料", ImGuiTableColumnFlags.WidthFixed, 420);
            ImGui.TableSetupColumn("本次", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("顺序", ImGuiTableColumnFlags.WidthFixed, 88);
            ImGui.TableHeadersRow();

            for (var i = 0; i < _config.Characters.Count; i++)
            {
                var character = _config.Characters[i];
                ImGui.PushID(character.ContentId.ToString());
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var enabled = _config.IsEnabled(character.ContentId);
                ImGui.BeginDisabled(running);
                if (ImGui.Checkbox("##enabled", ref enabled))
                {
                    _config.SetEnabled(character.ContentId, enabled);
                    _save();
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(character.Name);
                ImGui.TableNextColumn();
                ImGui.TextWrapped(character.WorldLabel);
                ImGui.TableNextColumn();
                ImGui.TextWrapped(character.SupplyLabel);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(RowStatus(character));
                ImGui.TableNextColumn();
                if (ImGui.SmallButton("上移") && !running && i > 0)
                {
                    (_config.Characters[i - 1], _config.Characters[i]) = (_config.Characters[i], _config.Characters[i - 1]);
                    _save();
                }

                ImGui.SameLine();
                if (ImGui.SmallButton("下移") && !running && i < _config.Characters.Count - 1)
                {
                    (_config.Characters[i + 1], _config.Characters[i]) = (_config.Characters[i], _config.Characters[i + 1]);
                    _save();
                }

                ImGui.EndDisabled();
                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("设置"))
        {
            ImGui.BeginDisabled(running);
            DrawSeconds("登录后等待（秒）", _config.SettleSeconds, 3, 30, value => _config.SettleSeconds = value);
            DrawSeconds("收完后静止（秒）", _config.IdleSeconds, 5, 120, value => _config.IdleSeconds = value);
            DrawSeconds("单角色最长（秒）", _config.MaxSeconds, 30, 600, value => _config.MaxSeconds = value);
            DrawSeconds("没反应就跳过（秒）", _config.GraceSeconds, 10, 120, value => _config.GraceSeconds = value);
            var finish = (int)_config.FinishAction;
            string[] finishOptions = ["停在当前角色", "返回角色选择", "关闭游戏"];
            if (ImGui.Combo("全部结束后", ref finish, finishOptions, finishOptions.Length))
            {
                _config.FinishAction = (QueueFinishAction)finish;
                _save();
            }

            ImGui.EndDisabled();
            ImGui.TextWrapped("角色之间会先退出航行面板，等界面稳定后再切换。全部结束后按上面的选项处理：默认停在最后一个角色；也可以返回角色选择，或直接关闭游戏。面板还开着就登出或关游戏，会让游戏崩溃。");
        }

        if (_runner.Lines.Count > 0 && ImGui.CollapsingHeader("记录", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var start = Math.Max(0, _runner.Lines.Count - 8);
            for (var i = start; i < _runner.Lines.Count; i++)
                ImGui.TextWrapped(_runner.Lines[i]);
        }
    }

    private void DrawStats()
    {
        _config.Runs ??= [];
        ImGui.TextWrapped($"全部合计  {CollectStatistics.Gil(_stats.GrandTotal)} 金币    共 {_config.Runs.Count} 次");
        ImGui.TextWrapped("按聊天栏里的获得信息统计这次收艇的耳饰、项链、手镯、戒指。价值按物品的固定收购价计算。");
        ImGui.Spacing();

        ImGui.BeginDisabled(_runner.IsRunning || _config.Runs.Count == 0);
        if (ImGui.Button("清空统计"))
        {
            _stats.Clear();
            _selectedRun = 0;
        }

        ImGui.EndDisabled();
        ImGui.Spacing();

        if (_config.Runs.Count == 0)
        {
            ImGui.TextWrapped("还没有记录。队列每收完一个角色，这里会记下那一次拿到的首饰和价值。");
            return;
        }

        if (_selectedRun >= _config.Runs.Count)
            _selectedRun = 0;

        if (ImGui.BeginTable("runs", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, 110);
            ImGui.TableSetupColumn("角色", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("首饰", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("价值", ImGuiTableColumnFlags.WidthFixed, 130);
            ImGui.TableHeadersRow();
            for (var i = 0; i < _config.Runs.Count; i++)
            {
                var run = _config.Runs[i];
                ImGui.PushID(i);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.Selectable(run.Time.ToString("MM-dd HH:mm"), _selectedRun == i, ImGuiSelectableFlags.SpanAllColumns))
                    _selectedRun = i;
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(string.IsNullOrWhiteSpace(run.World) ? run.Character : $"{run.Character}@{run.World}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Summarize(run));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(PriceText(run));
                ImGui.PopID();
            }

            ImGui.EndTable();
        }

        var selected = _config.Runs[_selectedRun];
        ImGui.Spacing();
        ImGui.TextUnformatted($"{selected.Character}  {selected.Time:yyyy-MM-dd HH:mm}  合计 {PriceText(selected)}");
        if (selected.Items.Count == 0)
        {
            ImGui.TextWrapped("这一次没有新增首饰。");
            return;
        }

        if (ImGui.BeginTable("drops", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("首饰", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("数量", ImGuiTableColumnFlags.WidthFixed, 50);
            ImGui.TableSetupColumn("收购价", ImGuiTableColumnFlags.WidthFixed, 110);
            ImGui.TableSetupColumn("小计", ImGuiTableColumnFlags.WidthFixed, 120);
            ImGui.TableHeadersRow();
            foreach (var item in selected.Items)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.Label);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.Quantity.ToString());
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(CollectStatistics.Gil(item.UnitPrice));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(CollectStatistics.Gil(item.UnitPrice * item.Quantity));
            }

            ImGui.EndTable();
        }
    }

    private static string Summarize(CollectRun run)
    {
        if (run.Items.Count == 0)
            return "没有首饰";

        var text = string.Join("，", run.Items.Select(item => $"{item.Label}×{item.Quantity}"));
        return text.Length <= 42 ? text : text[..42] + "…";
    }

    private static string PriceText(CollectRun run) => CollectStatistics.Gil(run.TotalValue);

    private IEnumerable<CharacterRecord> Selected() =>
        _config.Characters.Where(character => _config.IsEnabled(character.ContentId));

    private string RowStatus(CharacterRecord character)
    {
        if (_runner.ActiveContentId == character.ContentId)
            return "进行中";
        return _runner.Notes.TryGetValue(character.ContentId, out var note) ? note : "";
    }

    private void DrawSeconds(string label, int current, int min, int max, Action<int> assign)
    {
        var value = current;
        if (!ImGui.SliderInt(label, ref value, min, max) || value == current)
            return;

        assign(value);
        _save();
    }
}

internal sealed class QueueRunner
{
    private enum Phase
    {
        Idle,
        Switch,
        WaitLogout,
        OpenList,
        Login,
        WaitWorld,
        Settle,
        Collect,
        WaitFinish,
    }

    private readonly GameActions _game;
    private readonly SubmarineCollector _collector;
    private readonly IPluginLog _log;
    private readonly List<string> _lines = [];
    private readonly Dictionary<ulong, string> _notes = [];

    private List<CharacterRecord> _queue = [];
    private Phase _phase = Phase.Idle;
    private int _index;
    private int _settleMs = 8000;
    private int _idleMs = 20000;
    private int _maxMs = 240000;
    private int _graceMs = 30000;
    private long _phaseSince;
    private long _readySince;
    private long _idleSince;
    private long _lastDialogClick;
    private bool _logoutConfirmed;
    private string? _logoutPrompt;
    private long _logoutPromptSince;
    private long _logoutReadySince;
    private long _lastDismiss;
    private int _loginAttempts;
    private int _openListAttempts;
    private bool _worldChosen;
    private bool _serverChosen;
    private int _worldOpenAttempts;
    private long _worldOpenAt;
    private long _worldVisibleSince;
    private bool _sawWork;
    private bool _sawPanel;
    private bool _stopMessage;
    private bool _exitRequested;
    private long _lobbySince;
    private QueueFinishAction _finishAction;

    private readonly ICollectListener _collect;

    public QueueRunner(
        GameActions game,
        SubmarineCollector collector,
        IPluginLog log,
        ICollectListener collect)
    {
        _game = game;
        _collector = collector;
        _log = log;
        _collect = collect;
    }

    public bool IsRunning => _phase != Phase.Idle;

    public string Status { get; private set; } = "等待开始";

    public ulong ActiveContentId { get; private set; }

    public IReadOnlyDictionary<ulong, string> Notes => _notes;

    public IReadOnlyList<string> Lines => _lines;

    public void Start(IReadOnlyList<CharacterRecord> characters, Configuration config)
    {
        if (IsRunning || characters.Count == 0)
            return;

        _queue = characters.ToList();
        _index = 0;
        _settleMs = Math.Clamp(config.SettleSeconds, 3, 60) * 1000;
        _idleMs = Math.Clamp(config.IdleSeconds, 5, 120) * 1000;
        _maxMs = Math.Clamp(config.MaxSeconds, 30, 600) * 1000;
        _graceMs = Math.Clamp(config.GraceSeconds, 10, 120) * 1000;
        _finishAction = config.FinishAction;
        _exitRequested = false;
        _lobbySince = 0;
        _notes.Clear();
        _phase = Phase.Switch;
        _phaseSince = Now;
        ActiveContentId = 0;
        AddLine($"开始，共 {_queue.Count} 个角色。");
        Status = "开始切换角色";
    }

    public void Stop()
    {
        _collector.Stop();
        if (!IsRunning)
            return;

        NotifyCollected();
        AddLine("已手动停止。");
        Finish("已停止");
    }

    public void ObserveChat(string text)
    {
        if (_phase != Phase.Collect)
            return;

        _collector.Observe(text);
        if (text.Contains("已停止收取", StringComparison.Ordinal) || text.Contains("数量不足", StringComparison.Ordinal))
            _stopMessage = true;
    }

    public void Tick()
    {
        if (!IsRunning)
            return;

        _collector.Drain(AddLine);
        try
        {
            switch (_phase)
            {
                case Phase.Switch:
                    TickSwitch();
                    break;
                case Phase.WaitLogout:
                    TickLogout();
                    break;
                case Phase.OpenList:
                    TickOpenList();
                    break;
                case Phase.Login:
                    TickLogin();
                    break;
                case Phase.WaitWorld:
                    TickWaitWorld();
                    break;
                case Phase.Settle:
                    TickSettle();
                    break;
                case Phase.Collect:
                    TickCollect();
                    break;
                case Phase.WaitFinish:
                    TickWaitFinish();
                    break;
            }
        }
        catch (Exception exception)
        {
            _log.Error(exception, "收艇队列中断");
            Skip("执行出错，已停止");
            Finish("出错后已停止");
        }
    }

    private void TickSwitch()
    {
        if (_index >= _queue.Count)
        {
            if (_game.IsLoggedIn && _game.NeedsVoyageDismiss())
            {
                Status = "全部角色已跑完，退出航行面板";
                if (Now - _lastDismiss >= 900 && _game.TryDismissVoyageUi(out var action))
                {
                    _lastDismiss = Now;
                    if (!string.IsNullOrEmpty(action))
                        AddLine(action);
                }

                if (Elapsed > 20000)
                {
                    AddLine("航行面板没有退出，队列已停止。");
                    Finish("全部角色已跑完，航行面板未退出");
                }

                return;
            }

            switch (_finishAction)
            {
                case QueueFinishAction.Logout:
                    BeginFinalLogout(closeGame: false);
                    return;
                case QueueFinishAction.ExitGame:
                    BeginFinalLogout(closeGame: true);
                    return;
                default:
                    AddLine("全部勾选角色已跑完。");
                    Finish("全部角色已跑完");
                    return;
            }
        }

        var target = _queue[_index];
        ActiveContentId = target.ContentId;
        Status = $"准备 {Label(target)}（{_index + 1}/{_queue.Count}）";
        if (_game.IsCurrentCharacterReady(target.ContentId))
        {
            EnterSettle();
            return;
        }

        if (!_game.IsLoggedIn)
        {
            _openListAttempts = 0;
            Enter(Phase.OpenList);
            return;
        }

        if (!_game.CanSwitchCharacter())
        {
            _logoutReadySince = 0;
            Status = "等待可以登出";
            if (Elapsed > 90000)
            {
                AddLine("一直无法登出，队列已停止。");
                Finish("无法登出");
            }

            return;
        }

        if (_game.NeedsVoyageDismiss())
        {
            _logoutReadySince = 0;
            Status = "先关闭航行面板，再登出";
            if (Now - _lastDismiss >= 900 && _game.TryDismissVoyageUi(out var action))
            {
                _lastDismiss = Now;
                if (!string.IsNullOrEmpty(action))
                    AddLine($"{target.Name} {action}");
            }

            if (Elapsed > 90000)
            {
                AddLine("航行面板关不掉，队列已停止。");
                Finish("无法关闭航行面板");
            }

            return;
        }

        if (_logoutReadySince == 0)
            _logoutReadySince = Now;
        if (Now - _logoutReadySince < 6000)
        {
            Status = "航行面板已关闭，等待界面稳定后再登出";
            return;
        }

        _game.RequestLogout();
        AddLine($"{target.Name} 航行面板已关闭，返回角色选择");
        _lastDialogClick = 0;
        _logoutConfirmed = false;
        _logoutPrompt = null;
        _logoutPromptSince = 0;
        Enter(Phase.WaitLogout);
    }

    private void BeginFinalLogout(bool closeGame)
    {
        if (_logoutReadySince == 0)
            _logoutReadySince = Now;
        if (Now - _logoutReadySince < 6000)
        {
            Status = closeGame
                ? "全部角色已跑完，等待界面稳定后关闭游戏"
                : "全部角色已跑完，等待界面稳定后返回角色选择";
            return;
        }

        if (closeGame)
            _game.RequestExitGame();
        else
            _game.RequestLogout();

        AddLine(closeGame ? "全部角色已跑完，正在关闭游戏" : "全部角色已跑完，正在返回角色选择");
        _lastDialogClick = 0;
        _logoutConfirmed = false;
        _logoutPrompt = null;
        _logoutPromptSince = 0;
        _exitRequested = false;
        _lobbySince = 0;
        Enter(Phase.WaitFinish);
    }

    private void TickWaitFinish()
    {
        var closeGame = _finishAction == QueueFinishAction.ExitGame;
        Status = closeGame ? "正在关闭游戏" : "正在返回角色选择";
        if (!closeGame && _game.IsZoning() && !_game.IsLoggedIn)
        {
            Finish("已返回角色选择");
            return;
        }

        var text = _game.ReadYesNoText();
        if (text == null)
        {
            _logoutPrompt = null;
            _logoutPromptSince = 0;
        }
        else if (!string.Equals(text, _logoutPrompt, StringComparison.Ordinal))
        {
            _logoutPrompt = text;
            _logoutPromptSince = Now;
        }
        else if (!_logoutConfirmed && Now - _logoutPromptSince >= 800 && Now - _lastDialogClick > 1000)
        {
            var accept = closeGame
                ? GameActions.IsExitGamePrompt(text) || GameActions.IsLogoutPrompt(text)
                : GameActions.IsLogoutPrompt(text);
            if (accept && _game.ClickYesNo(true))
            {
                _logoutConfirmed = true;
                _lastDialogClick = Now;
                AddLine(closeGame ? "确认关闭游戏" : "确认返回角色选择");
            }
            else if (!closeGame && GameActions.IsExitGamePrompt(text) && _game.ClickYesNo(false))
            {
                _lastDialogClick = Now;
                AddLine("出现的是退出游戏，已取消。");
                Finish("已返回到确认框，没有关闭游戏");
                return;
            }
        }

        if (!_game.IsLoggedIn)
        {
            if (!closeGame)
            {
                Finish("已返回角色选择");
                return;
            }

            if (_game.IsZoning())
            {
                Status = "正在返回主界面";
                return;
            }

            if (_lobbySince == 0)
                _lobbySince = Now;

            if (!_exitRequested && Now - _lobbySince >= 1500)
            {
                _game.ExitGame();
                _exitRequested = true;
                _lastDialogClick = Now;
                AddLine("已回到主界面，正在关闭游戏");
            }

            return;
        }

        if (Elapsed > (closeGame ? 90000 : 45000))
        {
            AddLine(closeGame ? "关闭游戏超时，队列已停止。" : "返回角色选择超时，队列已停止。");
            Finish(closeGame ? "关闭游戏超时" : "返回角色选择超时");
        }
    }

    private void TickLogout()
    {
        var target = Current;
        Status = $"正在登出，下一个是 {target.Name}";
        if (_game.IsZoning())
        {
            if (!_game.IsLoggedIn)
            {
                _openListAttempts = 0;
                Enter(Phase.OpenList);
            }

            return;
        }

        var text = _game.ReadYesNoText();
        if (text == null)
        {
            _logoutPrompt = null;
            _logoutPromptSince = 0;
        }
        else if (!string.Equals(text, _logoutPrompt, StringComparison.Ordinal))
        {
            _logoutPrompt = text;
            _logoutPromptSince = Now;
        }
        else if (!_logoutConfirmed && Now - _logoutPromptSince >= 800 && Now - _lastDialogClick > 1000)
        {
            if (GameActions.IsExitGamePrompt(text))
            {
                _game.ClickYesNo(false);
                AddLine("登出对话框是退出游戏，已取消。");
                Finish("已取消，没有退出游戏");
                return;
            }

            if (GameActions.IsLogoutPrompt(text))
            {
                if (_game.ClickYesNo(true))
                {
                    _logoutConfirmed = true;
                    _lastDialogClick = Now;
                }
            }
            else
            {
                Status = $"出现对话框，没有自动点击：{text}";
            }
        }

        if (!_game.IsLoggedIn)
        {
            _openListAttempts = 0;
            Enter(Phase.OpenList);
            return;
        }

        // 登出确认框已经出现时，底层航行界面如果还在，确认登出会在界面刷新里崩溃。
        if (_game.NeedsVoyageDismiss())
        {
            Status = "登出前关闭航行面板";
            if (Now - _lastDismiss >= 900 && _game.TryDismissVoyageUi(out var action))
            {
                _lastDismiss = Now;
                if (!string.IsNullOrEmpty(action))
                    AddLine(action);
            }
            if (Elapsed > 45000)
            {
                AddLine("登出前航行面板关不掉，队列已停止。");
                Finish("无法关闭航行面板");
            }

            return;
        }

        if (Elapsed > 45000)
        {
            AddLine("登出超时，队列已停止。");
            Finish("登出超时");
        }
    }

    private void TickOpenList()
    {
        Status = "等待角色选择界面";
        if (_game.IsCharacterListReady())
        {
            _loginAttempts = 0;
            _serverChosen = false;
            _worldOpenAttempts = 0;
            _worldOpenAt = Now;
            _worldVisibleSince = 0;
            Enter(Phase.Login);
            return;
        }

        if (_game.ClearCloseGameRequest())
            AddLine("已清除上次关闭游戏留下的状态");

        if (_game.IsTitleMenuVisible() && _openListAttempts < 5 && Elapsed > (_openListAttempts + 1) * 2000)
        {
            _game.OpenCharacterSelect();
            _openListAttempts++;
        }

        if (Elapsed > 45000)
        {
            AddLine("没有进入选角界面，队列已停止。");
            Finish("没有进入选角界面");
        }
    }

    private void TickLogin()
    {
        var target = Current;
        if (_game.IsCharacterListed(target.ContentId))
        {
            Status = $"登录 {Label(target)}";
            if (!_game.IsCharacterListReady())
                return;

            if (!_game.TryLoginCharacter(target.ContentId, out var failure))
            {
                if (failure == null)
                    return;

                Skip(failure);
                return;
            }

            AddLine($"登录 {Label(target)}");

            _loginAttempts = 1;
            _worldChosen = false;
            Enter(Phase.WaitWorld);
            return;
        }

        var world = _game.ResolveWorldName(
            target.HomeWorldId,
            string.IsNullOrWhiteSpace(target.HomeWorld) ? target.CurrentWorld : target.HomeWorld);
        Status = $"选择服务器 {world}";
        if (_game.IsWorldSelectVisible())
        {
            if (_worldVisibleSince == 0)
                _worldVisibleSince = Now;

            if (!_serverChosen && _game.TryChooseHomeWorld(world, target.HomeWorldId))
            {
                _serverChosen = true;
                AddLine($"{target.Name} 选择服务器 {world}");
            }
            else if (!_serverChosen && Now - _worldVisibleSince > 8000)
            {
                Skip($"登录界面的服务器列表里没有 {world}");
            }

            return;
        }

        _worldVisibleSince = 0;
        if (_serverChosen)
        {
            if (Elapsed > 20000)
                Skip("切换服务器后仍然没有这个角色");
            return;
        }

        if (_worldOpenAttempts < 3 && Now - _worldOpenAt > 1500)
        {
            _game.OpenWorldSelect();
            _worldOpenAttempts++;
            _worldOpenAt = Now;
            if (_worldOpenAttempts == 1)
                AddLine($"{target.Name} 不在当前服务器，打开服务器列表");
        }

        if (Elapsed > 25000)
            Skip("没有打开登录界面的服务器列表");
    }

    private void TickWaitWorld()
    {
        var target = Current;
        Status = $"正在进入 {Label(target)}";
        if (_game.IsWorldSelectVisible() && !_worldChosen)
            _worldChosen = _game.TryChooseHomeWorld(target.HomeWorld, target.HomeWorldId);

        if (_game.IsCurrentCharacterReady(target.ContentId))
        {
            EnterSettle();
            return;
        }

        if (_loginAttempts < 2
            && !_game.IsWorldSelectVisible()
            && _game.IsCharacterListReady()
            && Elapsed > 8000)
        {
            _loginAttempts++;
            _game.TryLoginCharacter(target.ContentId, out _);
            _phaseSince = Now;
        }

        if (Elapsed > 90000)
            Skip("登录超时");
    }

    private void TickSettle()
    {
        var target = Current;
        Status = $"{target.Name} 已登录，等待可以操作";
        if (!_game.IsCurrentCharacterReady(target.ContentId))
        {
            _readySince = 0;
            if (Elapsed > 90000)
                Skip("进入世界超时");
            return;
        }

        if (_readySince == 0)
            _readySince = Now;

        if (Now - _readySince < _settleMs)
            return;

        _sawWork = false;
        _sawPanel = false;
        _stopMessage = false;
        _idleSince = 0;
        _collector.Start();
        AddLine($"{target.Name} 开始收取潜水艇");
        try
        {
            _collect.OnCollectStarted(target);
        }
        catch (Exception exception)
        {
            _log.Error(exception, "开始记录收艇收益失败");
        }

        Enter(Phase.Collect);
    }

    private void TickCollect()
    {
        var target = Current;
        _collector.Tick();
        _collector.Drain(AddLine);
        if (_stopMessage)
            _sawWork = true;
        if (_game.IsVoyagePanelOpen())
            _sawPanel = true;

        if (!string.IsNullOrEmpty(_collector.Failure))
        {
            Skip(_collector.Failure);
            return;
        }

        if (!_collector.IsDone && (_collector.IsBusy || _game.IsCollectWorkInProgress()))
        {
            _sawWork = true;
            _idleSince = 0;
            Status = $"{target.Name} {_collector.Status}";
        }
        else if (_collector.IsDone || _sawWork || _sawPanel || _stopMessage)
        {
            _sawWork = true;
            if (_idleSince == 0)
                _idleSince = Now;

            if (Now - _idleSince >= _idleMs)
            {
                Status = $"{target.Name} 静止结束，准备切换下一个角色";
                Complete(string.IsNullOrWhiteSpace(_collector.Note) ? "收艇结束" : _collector.Note);
            }
            else
            {
                Status = $"{target.Name} 收取已停，静止后切换下一个角色";
            }
        }
        else if (Elapsed > _graceMs)
        {
            Skip("没有开始收艇。确认这个角色的部队有工房，并且当前可以传送");
        }

        if (_phase == Phase.Collect && !_collector.IsDone && Elapsed > _maxMs)
            Skip("收艇超时，已切到下一个");
    }

    private void EnterSettle()
    {
        _readySince = 0;
        Enter(Phase.Settle);
    }

    private void Complete(string note)
    {
        _collector.Stop();
        NotifyCollected();
        var target = Current;
        _notes[target.ContentId] = note;
        AddLine($"{target.Name}：{note}");
        _index++;
        Enter(Phase.Switch);
    }

    private void Skip(string reason)
    {
        if (_index >= _queue.Count)
        {
            Finish(reason);
            return;
        }

        _collector.Stop();
        NotifyCollected();
        var target = Current;
        _notes[target.ContentId] = reason;
        AddLine($"{target.Name}：{reason}");
        _index++;
        Enter(Phase.Switch);
    }

    private void NotifyCollected()
    {
        if (_phase != Phase.Collect || _queue.Count == 0 || _index >= _queue.Count)
            return;

        try
        {
            _collect.OnCollectFinished(Current);
        }
        catch (Exception exception)
        {
            _log.Error(exception, "记录收艇收益失败");
        }
    }

    private void Finish(string status)
    {
        _phase = Phase.Idle;
        ActiveContentId = 0;
        Status = status;
    }

    private void Enter(Phase phase)
    {
        _phase = phase;
        _phaseSince = Now;
        if (phase == Phase.Switch)
        {
            _logoutReadySince = 0;
            _lastDismiss = 0;
        }
    }

    private CharacterRecord Current => _queue[_index];

    private long Elapsed => Now - _phaseSince;

    private static long Now => Environment.TickCount64;

    private void AddLine(string text)
    {
        _lines.Add($"{DateTime.Now:HH:mm:ss}  {text}");
        if (_lines.Count > 40)
            _lines.RemoveAt(0);
        _log.Information(text);
    }

    private static string Label(CharacterRecord character) =>
        string.IsNullOrWhiteSpace(character.HomeWorld)
            ? character.Name
            : $"{character.Name}@{character.HomeWorld}";
}
