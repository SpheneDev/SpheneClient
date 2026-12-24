using Dalamud.Game;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using Sphene.API.Dto.CharaData;
using Sphene.Interop;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Models;
using Sphene.PlayerData.Handlers;
using Sphene.Services.Mediator;
using Sphene.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections;
using System.Numerics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Sphene.Services;

public class DalamudUtilService : IHostedService, IMediatorSubscriber
{
    private readonly List<uint> _classJobIdsIgnoredForPets = [30];
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IDataManager _gameData;
    private readonly IGameConfig _gameConfig;
    private readonly BlockedCharacterHandler _blockedCharacterHandler;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ILogger<DalamudUtilService> _logger;
    private readonly IObjectTable _objectTable;
    private readonly IPartyList _partyList;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly SpheneConfigService _configService;
    private uint? _classJobId = 0;
    private DateTime _delayedFrameworkUpdateCheck = DateTime.UtcNow;
    private string _lastGlobalBlockPlayer = string.Empty;
    private string _lastGlobalBlockReason = string.Empty;
    private uint _lastZone = 0;
    private readonly Dictionary<string, (string Name, nint Address)> _playerCharas = new(StringComparer.Ordinal);
    private readonly List<string> _notUpdatedCharas = [];
    private bool _sentBetweenAreas = false;
    private bool _wasInDuty = false;
    private Lazy<ulong> _cid;
    private readonly Dictionary<uint, byte[]> _plotSizesByLandSetRowId = new();
    private readonly Dictionary<uint, byte[]> _plotSizesByTerritoryIdExact = new();
    private readonly Dictionary<uint, uint> _housingLandSetRowIdByTerritoryId = new();
    private bool _attemptedLoadHousingLandSet = false;
    private string? _plotSizeSourceTypeName;
    private readonly Dictionary<uint, byte[]> _plotSizesByHousingTerritoryTypeIdFromMemory = new();
    private uint _lastPlotSizesMemoryTerritoryId = 0;
    private bool _loadedPlotSizesFromConfig = false;
    private string? _lastInteriorLocationKey;
    private uint _lastInteriorMapId;

    private enum InteriorFloorKind
    {
        Unknown = 0,
        Ground = 1,
        Basement = 2,
        Second = 3
    }

    public DalamudUtilService(ILogger<DalamudUtilService> logger, IClientState clientState, IObjectTable objectTable, IFramework framework,
        IGameGui gameGui, ICondition condition, IDataManager gameData, ITargetManager targetManager, IGameConfig gameConfig, IPartyList partyList,
        BlockedCharacterHandler blockedCharacterHandler, SpheneMediator mediator, PerformanceCollectorService performanceCollector,
        SpheneConfigService configService)
    {
        _logger = logger;
        _clientState = clientState;
        _objectTable = objectTable;
        _framework = framework;
        _gameGui = gameGui;
        _condition = condition;
        _gameData = gameData;
        _gameConfig = gameConfig;
        _partyList = partyList;
        _blockedCharacterHandler = blockedCharacterHandler;
        Mediator = mediator;
        _performanceCollector = performanceCollector;
        _configService = configService;
        WorldData = new(() =>
        {
            return gameData.GetExcelSheet<Lumina.Excel.Sheets.World>(Dalamud.Game.ClientLanguage.English)!
                .Where(w => !w.Name.IsEmpty && w.DataCenter.RowId != 0 && (w.IsPublic || char.IsUpper(w.Name.ToString()[0])))
                .ToDictionary(w => (ushort)w.RowId, w => w.Name.ToString());
        });
        JobData = new(() =>
        {
            return gameData.GetExcelSheet<ClassJob>(Dalamud.Game.ClientLanguage.English)!
                .ToDictionary(k => k.RowId, k => k.NameEnglish.ToString());
        });
        TerritoryData = new(() =>
        {
            return gameData.GetExcelSheet<TerritoryType>(Dalamud.Game.ClientLanguage.English)!
            .Where(w => w.RowId != 0)
            .ToDictionary(w => w.RowId, w =>
            {
                StringBuilder sb = new();
                sb.Append(w.PlaceNameRegion.Value.Name);
                if (w.PlaceName.ValueNullable != null)
                {
                    sb.Append(" - ");
                    sb.Append(w.PlaceName.Value.Name);
                }
                return sb.ToString();
            });
        });
        MapData = new(() =>
        {
            return gameData.GetExcelSheet<Map>(Dalamud.Game.ClientLanguage.English)!
            .Where(w => w.RowId != 0)
            .ToDictionary(w => w.RowId, w =>
            {
                StringBuilder sb = new();
                sb.Append(w.PlaceNameRegion.Value.Name);
                if (w.PlaceName.ValueNullable != null)
                {
                    sb.Append(" - ");
                    sb.Append(w.PlaceName.Value.Name);
                }
                if (w.PlaceNameSub.ValueNullable != null && !string.IsNullOrEmpty(w.PlaceNameSub.Value.Name.ToString()))
                {
                    sb.Append(" - ");
                    sb.Append(w.PlaceNameSub.Value.Name);
                }
                return (w, sb.ToString());
            });
        });
        mediator.Subscribe<TargetPairMessage>(this, (msg) =>
        {
            if (clientState.IsPvP) return;
            var name = msg.Pair.PlayerName;
            if (string.IsNullOrEmpty(name)) return;
            var addr = _playerCharas.FirstOrDefault(f => string.Equals(f.Value.Name, name, StringComparison.Ordinal)).Value.Address;
            if (addr == nint.Zero) return;
            var useFocusTarget = _configService.Current.UseFocusTarget;
            _ = RunOnFrameworkThread(() =>
            {
                if (useFocusTarget)
                    targetManager.FocusTarget = CreateGameObject(addr);
                else
                    targetManager.Target = CreateGameObject(addr);
            }).ConfigureAwait(false);
        });
        IsWine = Util.IsWine();
        _cid = RebuildCID();
    }

    private Lazy<ulong> RebuildCID() =>  new(GetCID);

    public bool IsWine { get; init; }

    public static unsafe GameObject* GposeTarget
    {
        get => TargetSystem.Instance()->GPoseTarget;
        set => TargetSystem.Instance()->GPoseTarget = value;
    }

    private static unsafe bool HasGposeTarget => GposeTarget != null;
    private static unsafe int GPoseTargetIdx => !HasGposeTarget ? -1 : GposeTarget->ObjectIndex;

    public async Task<IGameObject?> GetGposeTargetGameObjectAsync()
    {
        if (!HasGposeTarget)
            return null;

        return await _framework.RunOnFrameworkThread(() => _objectTable[GPoseTargetIdx]).ConfigureAwait(true);
    }
    public bool IsAnythingDrawing { get; private set; } = false;
    public bool IsInCutscene { get; private set; } = false;
    public bool IsInGpose { get; private set; } = false;
    public bool IsLoggedIn { get; private set; }
    public bool IsOnFrameworkThread => _framework.IsInFrameworkUpdateThread;
    public bool IsZoning => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];
    public bool IsInDuty => _condition[ConditionFlag.BoundByDuty];
    public bool IsInCombatOrPerforming { get; private set; } = false;
    public bool HasModifiedGameFiles => _gameData.HasModifiedGameDataFiles;
    public uint ClassJobId => _classJobId!.Value;
    public Lazy<Dictionary<uint, string>> JobData { get; private set; }
    public Lazy<Dictionary<ushort, string>> WorldData { get; private set; }
    public Lazy<Dictionary<uint, string>> TerritoryData { get; private set; }
    public Lazy<Dictionary<uint, (Map Map, string MapName)>> MapData { get; private set; }
    public bool IsLodEnabled { get; private set; }
    public SpheneMediator Mediator { get; }

    public IGameObject? CreateGameObject(IntPtr reference)
    {
        EnsureIsOnFramework();
        return _objectTable.CreateObjectReference(reference);
    }

    public async Task<IGameObject?> CreateGameObjectAsync(IntPtr reference)
    {
        return await RunOnFrameworkThread(() => _objectTable.CreateObjectReference(reference)).ConfigureAwait(false);
    }

    public void EnsureIsOnFramework()
    {
        if (!_framework.IsInFrameworkUpdateThread) throw new InvalidOperationException("Can only be run on Framework");
    }

    public ICharacter? GetCharacterFromObjectTableByIndex(int index)
    {
        EnsureIsOnFramework();
        var objTableObj = _objectTable[index];
        if (objTableObj!.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc) return null;
        return (ICharacter)objTableObj;
    }

    public unsafe IntPtr GetCompanionPtr(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        var mgr = CharacterManager.Instance();
        playerPointer ??= GetPlayerPtr();
        if (playerPointer == IntPtr.Zero || (IntPtr)mgr == IntPtr.Zero) return IntPtr.Zero;
        return (IntPtr)mgr->LookupBuddyByOwnerObject((BattleChara*)playerPointer);
    }

    public async Task<IntPtr> GetCompanionAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetCompanionPtr(playerPointer)).ConfigureAwait(false);
    }

    public async Task<ICharacter?> GetGposeCharacterFromObjectTableByNameAsync(string name, bool onlyGposeCharacters = false)
    {
        return await RunOnFrameworkThread(() => GetGposeCharacterFromObjectTableByName(name, onlyGposeCharacters)).ConfigureAwait(false);
    }

    public ICharacter? GetGposeCharacterFromObjectTableByName(string name, bool onlyGposeCharacters = false)
    {
        EnsureIsOnFramework();
        return (ICharacter?)_objectTable
            .FirstOrDefault(i => (!onlyGposeCharacters || i.ObjectIndex >= 200) && string.Equals(i.Name.ToString(), name, StringComparison.Ordinal));
    }

    public IEnumerable<ICharacter?> GetGposeCharactersFromObjectTable()
    {
        return _objectTable.Where(o => o.ObjectIndex > 200 && o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc).Cast<ICharacter>();
    }

    public bool GetIsPlayerPresent()
    {
        EnsureIsOnFramework();
        return _objectTable.LocalPlayer != null && _objectTable.LocalPlayer.IsValid();
    }

    public async Task<bool> GetIsPlayerPresentAsync()
    {
        return await RunOnFrameworkThread(GetIsPlayerPresent).ConfigureAwait(false);
    }

    public unsafe IntPtr GetMinionOrMountPtr(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        playerPointer ??= GetPlayerPtr();
        if (playerPointer == IntPtr.Zero) return IntPtr.Zero;
        return _objectTable.GetObjectAddress(((GameObject*)playerPointer)->ObjectIndex + 1);
    }

    public async Task<IntPtr> GetMinionOrMountAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetMinionOrMountPtr(playerPointer)).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the type identity (Mount or Companion sheet row id) of the minion/mount currently
    /// associated with the given character from its object table entry. Mount takes precedence:
    /// the minion stays reported while mounted but only the mount occupies the spawn slot.
    /// Returns null when the character has neither or is not in the object table.
    /// </summary>
    public (bool IsMount, uint TypeId, ushort ModelId)? GetMinionMountTypeIdentity(IntPtr characterAddress)
    {
        EnsureIsOnFramework();
        if (characterAddress == IntPtr.Zero) return null;
        for (int i = 0; i < 200; i += 2)
        {
            var obj = _objectTable[i];
            if (obj == null || obj.Address != characterAddress || obj is not ICharacter character)
                continue;
            if (character.CurrentMount is { IsValid: true } mount)
                return (true, mount.RowId, GetMountModelId(mount.RowId));
            if (character.CurrentMinion is { IsValid: true } minion)
                return (false, minion.RowId, GetCompanionModelId(minion.RowId));
            return null;
        }
        return null;
    }

    private ushort GetMountModelId(uint rowId)
    {
        var row = _gameData.GetExcelSheet<Mount>()?.GetRow(rowId) ?? default;
        if (row.RowId == 0) return 0;
        var model = row.ModelChara.ValueNullable;
        return model.HasValue ? model.Value.Model : (ushort)0;
    }

    private ushort GetCompanionModelId(uint rowId)
    {
        var row = _gameData.GetExcelSheet<Lumina.Excel.Sheets.Companion>()?.GetRow(rowId) ?? default;
        if (row.RowId == 0) return 0;
        var model = row.Model.ValueNullable;
        return model.HasValue ? model.Value.Model : (ushort)0;
    }

    public async Task<(bool IsMount, uint TypeId, ushort ModelId)?> GetMinionMountTypeIdentityAsync(IntPtr characterAddress)
    {
        return await RunOnFrameworkThread(() => GetMinionMountTypeIdentity(characterAddress)).ConfigureAwait(false);
    }

    public unsafe IntPtr GetPetPtr(IntPtr? playerPointer = null)
    {
        EnsureIsOnFramework();
        if (_classJobIdsIgnoredForPets.Contains(_classJobId ?? 0)) return IntPtr.Zero;
        var mgr = CharacterManager.Instance();
        playerPointer ??= GetPlayerPtr();
        if (playerPointer == IntPtr.Zero || (IntPtr)mgr == IntPtr.Zero) return IntPtr.Zero;
        return (IntPtr)mgr->LookupPetByOwnerObject((BattleChara*)playerPointer);
    }

    public async Task<IntPtr> GetPetAsync(IntPtr? playerPointer = null)
    {
        return await RunOnFrameworkThread(() => GetPetPtr(playerPointer)).ConfigureAwait(false);
    }

    public async Task<IPlayerCharacter> GetPlayerCharacterAsync()
    {
        return await RunOnFrameworkThread(GetPlayerCharacter).ConfigureAwait(false);
    }

    public IPlayerCharacter GetPlayerCharacter()
    {
        EnsureIsOnFramework();
        return _objectTable.LocalPlayer!;
    }

    public IntPtr GetPlayerCharacterFromCachedTableByIdent(string characterName)
    {
        if (_playerCharas.TryGetValue(characterName, out var pchar)) return pchar.Address;
        return IntPtr.Zero;
    }

    public string GetPlayerName()
    {
        EnsureIsOnFramework();
        return _objectTable.LocalPlayer?.Name.ToString() ?? "--";
    }

    public async Task<string> GetPlayerNameAsync()
    {
        return await RunOnFrameworkThread(GetPlayerName).ConfigureAwait(false);
    }

    public async Task<ulong> GetCIDAsync()
    {
        return await RunOnFrameworkThread(GetCID).ConfigureAwait(false);
    }

    public unsafe ulong GetCID()
    {
        EnsureIsOnFramework();
        var playerChar = GetPlayerCharacter();
        return ((BattleChara*)playerChar.Address)->Character.ContentId;
    }

    public async Task<string> GetPlayerNameHashedAsync()
    {
        return await RunOnFrameworkThread(() => _cid.Value.ToString().GetHash256()).ConfigureAwait(false);
    }

    private unsafe static string GetHashedCIDFromPlayerPointer(nint ptr)
    {
        return ((BattleChara*)ptr)->Character.ContentId.ToString().GetHash256();
    }

    public IntPtr GetPlayerPtr()
    {
        EnsureIsOnFramework();
        return _objectTable.LocalPlayer?.Address ?? IntPtr.Zero;
    }

    public async Task<IntPtr> GetPlayerPointerAsync()
    {
        return await RunOnFrameworkThread(GetPlayerPtr).ConfigureAwait(false);
    }

    public uint GetHomeWorldId()
    {
        EnsureIsOnFramework();
        return _objectTable.LocalPlayer?.HomeWorld.RowId ?? 0;
    }

    public uint GetWorldId()
    {
        EnsureIsOnFramework();
        return _objectTable.LocalPlayer?.CurrentWorld.RowId ?? 0;
    }

    public unsafe LocationInfo GetMapData()
    {
        EnsureIsOnFramework();
        var agentMap = AgentMap.Instance();
        var houseMan = HousingManager.Instance();
        uint serverId = 0;
        if (_objectTable.LocalPlayer == null) serverId = 0;
        else serverId = _objectTable.LocalPlayer.CurrentWorld.RowId;
        uint mapId = agentMap == null ? 0 : agentMap->CurrentMapId;
        uint territoryId = agentMap == null ? 0 : agentMap->CurrentTerritoryId;
        uint divisionId = houseMan == null ? 0 : (uint)(houseMan->GetCurrentDivision());
        uint wardId = 0;
        uint houseId = 0;
        uint roomId = houseMan == null ? 0 : (uint)(houseMan->GetCurrentRoom());

        if (houseMan != null)
        {
            var currentHouseId = houseMan->GetCurrentHouseId();
            if (currentHouseId.Id != 0)
            {
                var terr = (uint)currentHouseId.TerritoryTypeId;
                var wardIndex = (int)currentHouseId.WardIndex;
                var plotIndex = (int)currentHouseId.PlotIndex;

                var terrValid = terr != 0 && terr != 65535;
                var wardValid = wardIndex is >= 0 and <= 29;
                var plotValid = plotIndex is >= 0 and <= 59;

                if (terrValid && (currentHouseId.IsApartment ? wardValid : (wardValid && plotValid)))
                {
                    territoryId = terr;
                    wardId = (uint)(wardIndex + 1);
                    if (currentHouseId.IsApartment)
                    {
                        divisionId = currentHouseId.ApartmentDivision;
                        houseId = 100;
                        if (!currentHouseId.IsWorkshop)
                        {
                            roomId = (uint)currentHouseId.RoomNumber;
                        }
                    }
                    else
                    {
                        houseId = (uint)(plotIndex + 1);
                        if (!currentHouseId.IsWorkshop && currentHouseId.RoomNumber > 0)
                        {
                            roomId = (uint)currentHouseId.RoomNumber;
                        }
                    }
                }
            }

            if (wardId == 0)
            {
                wardId = (uint)(houseMan->GetCurrentWard() + 1);
            }
        }
        
        // Detect if player is inside a house
        bool isIndoor = houseMan != null && houseMan->IsInside();

        return new LocationInfo()
        {
            ServerId = serverId,
            MapId = mapId,
            TerritoryId = territoryId,
            DivisionId = divisionId,
            WardId = wardId,
            HouseId = houseId,
            RoomId = roomId,
            IsIndoor = isIndoor
        };
    }

    public unsafe void SetMarkerAndOpenMap(Vector3 position, Map map)
    {
        EnsureIsOnFramework();
        var agentMap = AgentMap.Instance();
        if (agentMap == null) return;
        agentMap->OpenMapByMapId(map.RowId);
        agentMap->SetFlagMapMarker(map.TerritoryType.RowId, map.RowId, position);
    }

    /// <summary>Opens the map without a flag marker - used when a destination
    /// has no reliable position to pin.</summary>
    public unsafe void OpenMap(Map map)
    {
        EnsureIsOnFramework();
        var agentMap = AgentMap.Instance();
        if (agentMap == null) return;
        agentMap->OpenMapByMapId(map.RowId);
    }

    public async Task<LocationInfo> GetMapDataAsync()
    {
        return await RunOnFrameworkThread(GetMapData).ConfigureAwait(false);
    }

    public async Task<uint> GetWorldIdAsync()
    {
        return await RunOnFrameworkThread(GetWorldId).ConfigureAwait(false);
    }

    public async Task<uint> GetHomeWorldIdAsync()
    {
        return await RunOnFrameworkThread(GetHomeWorldId).ConfigureAwait(false);
    }

    public unsafe bool IsGameObjectPresent(IntPtr key)
    {
        return _objectTable.Any(f => f.Address == key);
    }

    public bool IsObjectPresent(IGameObject? obj)
    {
        EnsureIsOnFramework();
        return obj != null && obj.IsValid();
    }

    public async Task<bool> IsObjectPresentAsync(IGameObject? obj)
    {
        return await RunOnFrameworkThread(() => IsObjectPresent(obj)).ConfigureAwait(false);
    }

    public async Task RunOnFrameworkThread(System.Action act, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
    {
        var fileName = Path.GetFileNameWithoutExtension(callerFilePath);
        await _performanceCollector.LogPerformance(this, $"RunOnFramework:Act/{fileName}>{callerMember}:{callerLineNumber}", async () =>
        {
            if (!_framework.IsInFrameworkUpdateThread)
            {
                // the continuation deliberately does not propagate failures to the awaiting
                // caller: dozens of long application chains rely on continuing after transient
                // IPC failures inside framework actions. the exception is still observed here
                // so the faulted task does not die unobserved on the finalizer thread.
                await _framework.RunOnFrameworkThread(act).ContinueWith((t) =>
                {
                    if (t.Exception != null)
                    {
                        _logger.LogDebug(t.Exception, "Framework action failed in RunOnFrameworkThread");
                    }
                }).ConfigureAwait(false);
                while (_framework.IsInFrameworkUpdateThread) // yield the thread again, should technically never be triggered
                {
                    _logger.LogTrace("Still on framework");
                    await Task.Delay(1).ConfigureAwait(false);
                }
            }
            else
                act();
        }).ConfigureAwait(false);
    }

    public async Task<T> RunOnFrameworkThread<T>(Func<T> func, [CallerMemberName] string callerMember = "", [CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = 0)
    {
        var fileName = Path.GetFileNameWithoutExtension(callerFilePath);
        return await _performanceCollector.LogPerformance(this, $"RunOnFramework:Func<{typeof(T)}>/{fileName}>{callerMember}:{callerLineNumber}", async () =>
        {
            if (!_framework.IsInFrameworkUpdateThread)
            {
                var result = await _framework.RunOnFrameworkThread(func).ContinueWith((task) => task.Result).ConfigureAwait(false);
                while (_framework.IsInFrameworkUpdateThread) // yield the thread again, should technically never be triggered
                {
                    _logger.LogTrace("Still on framework");
                    await Task.Delay(1).ConfigureAwait(false);
                }
                return result;
            }

            return func.Invoke();
        }).ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting DalamudUtilService");
        _wasInDuty = IsInDuty;
        _framework.Update += FrameworkOnUpdate;
        if (IsLoggedIn)
        {
            _classJobId = _objectTable.LocalPlayer!.ClassJob.RowId;
        }

        _logger.LogInformation("Started DalamudUtilService");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogTrace("Stopping {type}", GetType());

        Mediator.UnsubscribeAll(this);
        _framework.Update -= FrameworkOnUpdate;
        return Task.CompletedTask;
    }

    public async Task WaitWhileCharacterIsDrawing(ILogger logger, GameObjectHandler handler, Guid redrawId, int timeOut = 5000, CancellationToken? ct = null)
    {
        if (!_clientState.IsLoggedIn) return;

        if (ct == null)
            ct = CancellationToken.None;

        const int tick = 250;
        int curWaitTime = 0;
        try
        {
            logger.LogTrace("[{redrawId}] Starting wait for {handler} to draw", redrawId, handler);
            await Task.Delay(tick, ct.Value).ConfigureAwait(true);
            curWaitTime += tick;

            while ((!ct.Value.IsCancellationRequested)
                   && curWaitTime < timeOut
                   && await handler.IsBeingDrawnRunOnFrameworkAsync().ConfigureAwait(false)) // 0b100000000000 is "still rendering" or something
            {
                logger.LogTrace("[{redrawId}] Waiting for {handler} to finish drawing", redrawId, handler);
                curWaitTime += tick;
                await Task.Delay(tick).ConfigureAwait(true);
            }

            logger.LogTrace("[{redrawId}] Finished drawing after {curWaitTime}ms", redrawId, curWaitTime);
        }
        catch (OperationCanceledException)
        {
            // cancellation is expected, no action needed
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(ex, "Invalid operation accessing {handler}, object likely despawned (Zoning={zoning}, Cutscene={cutscene}, Gpose={gpose})",
                handler, IsZoning, IsInCutscene, IsInGpose);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Access lost for {handler}, object likely despawned (Zoning={zoning}, Cutscene={cutscene}, Gpose={gpose})",
                handler, IsZoning, IsInCutscene, IsInGpose);
        }
    }

    public unsafe void WaitWhileGposeCharacterIsDrawing(IntPtr characterAddress, int timeOut = 5000)
    {
        Thread.Sleep(500);
        var obj = (GameObject*)characterAddress;
        const int tick = 250;
        int curWaitTime = 0;
        _logger.LogTrace("RenderFlags: {flags}", ((int)obj->RenderFlags).ToString("X"));
        while (PlayerData.Handlers.RenderFlagDrawState.IsLoadingRenderFlags((int)obj->RenderFlags) && curWaitTime < timeOut)
        {
            _logger.LogTrace($"Waiting for gpose actor to finish drawing");
            curWaitTime += tick;
            Thread.Sleep(tick);
        }

        Thread.Sleep(tick * 2);
    }

    public Vector2 WorldToScreen(IGameObject? obj)
    {
        if (obj == null) return Vector2.Zero;
        return _gameGui.WorldToScreen(obj.Position, out var screenPos) ? screenPos : Vector2.Zero;
    }

    internal (string Name, nint Address) FindPlayerByNameHash(string ident)
    {
        _playerCharas.TryGetValue(ident, out var result);
        return result;
    }

    private unsafe void CheckCharacterForDrawing(nint address, string characterName)
    {
        var gameObj = (GameObject*)address;
        var drawObj = gameObj->DrawObject;
        bool isDrawing = false;
        bool isDrawingChanged = false;
        if ((nint)drawObj != IntPtr.Zero)
        {
            var renderFlags = (int)gameObj->RenderFlags;
            isDrawing = PlayerData.Handlers.RenderFlagDrawState.IsLoadingRenderFlags(renderFlags);
            if (!isDrawing)
            {
                isDrawing = ((CharacterBase*)drawObj)->HasModelInSlotLoaded != 0;
                if (!isDrawing)
                {
                    isDrawing = ((CharacterBase*)drawObj)->HasModelFilesInSlotLoaded != 0;
                    if (isDrawing && !string.Equals(_lastGlobalBlockPlayer, characterName, StringComparison.Ordinal)
                        && !string.Equals(_lastGlobalBlockReason, "HasModelFilesInSlotLoaded", StringComparison.Ordinal))
                    {
                        _lastGlobalBlockPlayer = characterName;
                        _lastGlobalBlockReason = "HasModelFilesInSlotLoaded";
                        isDrawingChanged = true;
                    }
                }
                else
                {
                    if (!string.Equals(_lastGlobalBlockPlayer, characterName, StringComparison.Ordinal)
                        && !string.Equals(_lastGlobalBlockReason, "HasModelInSlotLoaded", StringComparison.Ordinal))
                    {
                        _lastGlobalBlockPlayer = characterName;
                        _lastGlobalBlockReason = "HasModelInSlotLoaded";
                        isDrawingChanged = true;
                    }
                }
            }
            else
            {
                if (!string.Equals(_lastGlobalBlockPlayer, characterName, StringComparison.Ordinal)
                    && !string.Equals(_lastGlobalBlockReason, "RenderFlags", StringComparison.Ordinal))
                {
                    _lastGlobalBlockPlayer = characterName;
                    _lastGlobalBlockReason = "RenderFlags";
                    isDrawingChanged = true;
                }
            }
        }

        if (isDrawingChanged)
        {
            _logger.LogTrace("Global draw block: START => {name} ({reason})", characterName, _lastGlobalBlockReason);
        }

        IsAnythingDrawing |= isDrawing;
    }

    private void FrameworkOnUpdate(IFramework framework)
    {
        _performanceCollector.LogPerformance(this, $"FrameworkOnUpdate", FrameworkOnUpdateInternal);
    }

    private unsafe void FrameworkOnUpdateInternal()
    {
        if ((_objectTable.LocalPlayer?.IsDead ?? false) && _condition[ConditionFlag.BoundByDuty])
        {
            return;
        }

        bool isNormalFrameworkUpdate = DateTime.UtcNow < _delayedFrameworkUpdateCheck.AddSeconds(1);

        _performanceCollector.LogPerformance(this, $"FrameworkOnUpdateInternal+{(isNormalFrameworkUpdate ? "Regular" : "Delayed")}", () =>
        {
            EnsurePlotSizesLoadedFromConfig();
            UpdateHousingPlotSizesFromMemory();
            UpdateHousingInteriorFloorMapIdsFromCurrentLocation();
            IsAnythingDrawing = false;
            _performanceCollector.LogPerformance(this, $"ObjTableToCharas",
                () =>
                {
                    _notUpdatedCharas.AddRange(_playerCharas.Keys);

                    for (int i = 0; i < 200; i += 2)
                    {
                        var chara = _objectTable[i];
                        if (chara == null || chara.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
                            continue;

                        if (_blockedCharacterHandler.IsCharacterBlocked(chara.Address, out bool firstTime) && firstTime)
                        {
                            _logger.LogTrace("Skipping character {addr}, blocked/muted", chara.Address.ToString("X"));
                            continue;
                        }

                        var charaName = ((GameObject*)chara.Address)->NameString;
                        var hash = GetHashedCIDFromPlayerPointer(chara.Address);
                        if (!IsAnythingDrawing)
                            CheckCharacterForDrawing(chara.Address, charaName);
                        _notUpdatedCharas.Remove(hash);
                        _playerCharas[hash] = (charaName, chara.Address);
                    }

                    foreach (var notUpdatedChara in _notUpdatedCharas)
                    {
                        _playerCharas.Remove(notUpdatedChara);
                    }

                    _notUpdatedCharas.Clear();
                });

            if (!IsAnythingDrawing && !string.IsNullOrEmpty(_lastGlobalBlockPlayer))
            {
                _logger.LogTrace("Global draw block: END => {name}", _lastGlobalBlockPlayer);
                _lastGlobalBlockPlayer = string.Empty;
                _lastGlobalBlockReason = string.Empty;
            }

            if (_clientState.IsGPosing && !IsInGpose)
            {
                _logger.LogDebug("Gpose start");
                IsInGpose = true;
                Mediator.Publish(new GposeStartMessage());
            }
            else if (!_clientState.IsGPosing && IsInGpose)
            {
                _logger.LogDebug("Gpose end");
                IsInGpose = false;
                Mediator.Publish(new GposeEndMessage());
            }

            if ((_condition[ConditionFlag.Performing] || _condition[ConditionFlag.InCombat]) && !IsInCombatOrPerforming)
            {
                _logger.LogDebug("Combat/Performance start");
                IsInCombatOrPerforming = true;
                Mediator.Publish(new CombatOrPerformanceStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsInCombatOrPerforming)));
            }
            else if ((!_condition[ConditionFlag.Performing] && !_condition[ConditionFlag.InCombat]) && IsInCombatOrPerforming)
            {
                _logger.LogDebug("Combat/Performance end");
                IsInCombatOrPerforming = false;
                Mediator.Publish(new CombatOrPerformanceEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsInCombatOrPerforming)));
            }

            if ((_condition[ConditionFlag.WatchingCutscene] || _condition[ConditionFlag.OccupiedInCutSceneEvent]) && !IsInCutscene)
            {
                _logger.LogDebug("Cutscene start");
                IsInCutscene = true;
                Mediator.Publish(new CutsceneStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(IsInCutscene)));
            }
            else if (!(_condition[ConditionFlag.WatchingCutscene] || _condition[ConditionFlag.OccupiedInCutSceneEvent]) && IsInCutscene)
            {
                _logger.LogDebug("Cutscene end");
                IsInCutscene = false;
                Mediator.Publish(new CutsceneEndMessage());
                Mediator.Publish(new ResumeScanMessage(nameof(IsInCutscene)));
            }

            if (IsInCutscene)
            {
                Mediator.Publish(new CutsceneFrameworkUpdateMessage());
                return;
            }

            bool isInDuty = _condition[ConditionFlag.BoundByDuty];
            if (isInDuty && !_wasInDuty)
            {
                _logger.LogDebug("Duty start");
                _wasInDuty = true;
                Mediator.Publish(new DutyStartMessage());
            }
            else if (!isInDuty && _wasInDuty)
            {
                _logger.LogDebug("Duty end");
                _wasInDuty = false;
                Mediator.Publish(new DutyEndMessage());
            }

            if ((_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51]) && !_sentBetweenAreas)
            {
                _logger.LogDebug("Zone switch start");
                _sentBetweenAreas = true;
                Mediator.Publish(new ZoneSwitchStartMessage());
                Mediator.Publish(new HaltScanMessage(nameof(ConditionFlag.BetweenAreas)));
                return;
            }

            if (_sentBetweenAreas)
            {
                // Update the last known zone while transitioning
                var zone = _clientState.TerritoryType;
                if (_lastZone != zone)
                    _lastZone = zone;

                if (!(_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51]))
                {
                    _logger.LogDebug("Zone switch end");
                    _sentBetweenAreas = false;
                    Mediator.Publish(new ZoneSwitchEndMessage());
                    Mediator.Publish(new ResumeScanMessage(nameof(ConditionFlag.BetweenAreas)));
                }
            }

            var localPlayer = _objectTable.LocalPlayer;
            if (localPlayer != null)
            {
                _classJobId = localPlayer.ClassJob.RowId;
            }

            if (!IsInCombatOrPerforming)
                Mediator.Publish(new FrameworkUpdateMessage());

            Mediator.Publish(new PriorityFrameworkUpdateMessage());

            if (isNormalFrameworkUpdate)
                return;

            // Avoid emitting login/logout during area transitions to prevent connection churn
            var isBetweenAreas = _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];
            if (!isBetweenAreas)
            {
                if (localPlayer != null && !IsLoggedIn)
                {
                    _logger.LogDebug("Logged in");
                    IsLoggedIn = true;
                    _lastZone = _clientState.TerritoryType;
                    _cid = RebuildCID();
                    Mediator.Publish(new DalamudLoginMessage());
                }
                else if (localPlayer == null && IsLoggedIn)
                {
                    _logger.LogDebug("Logged out");
                    IsLoggedIn = false;
                    Mediator.Publish(new DalamudLogoutMessage());
                }
            }

            if (_gameConfig != null
                && _gameConfig.TryGet(Dalamud.Game.Config.SystemConfigOption.LodType_DX11, out bool lodEnabled))
            {
                IsLodEnabled = lodEnabled;
            }

            if (IsInCombatOrPerforming)
                Mediator.Publish(new FrameworkUpdateMessage());

            Mediator.Publish(new DelayedFrameworkUpdateMessage());

            _delayedFrameworkUpdateCheck = DateTime.UtcNow;
        });
    }

    public string GetHousingPlotSizeLabel(LocationInfo location)
    {
        if (location.HouseId == 100)
        {
            return location.RoomId > 0 ? "Apartment (Room)" : "Apartment";
        }

        if (location.RoomId > 0)
        {
            return "Interior";
        }

        if (location.HouseId is < 1 or > 60)
        {
            return "Unknown";
        }

        if (TryGetPlotSizeFromMemory(location, out var memSize))
        {
            return memSize;
        }

        if (TryGetPlotSizeFromExcel(location, out var size))
        {
            return size;
        }

        return "Unknown";
    }

    private bool TryGetPlotSizeFromMemory(LocationInfo location, out string size)
    {
        size = "Unknown";
        var territoryId = GetNormalizedHousingTerritoryId(location);
        if (territoryId == 0 || location.HouseId is < 1 or > 60)
        {
            return false;
        }

        if (!_plotSizesByHousingTerritoryTypeIdFromMemory.TryGetValue(territoryId, out var plotSizes) || plotSizes.Length <= location.HouseId)
        {
            return false;
        }

        var raw = plotSizes[location.HouseId];
        size = raw switch
        {
            0 => "Small",
            1 => "Medium",
            2 => "Large",
            _ => "Unknown"
        };

        return !string.Equals(size, "Unknown", StringComparison.Ordinal);
    }

    private bool TryGetPlotSizeFromExcel(LocationInfo location, out string size)
    {
        size = "Unknown";
        if (location.TerritoryId == 0 || location.HouseId is < 1 or > 60)
        {
            return false;
        }

        EnsureHousingPlotSizesLoaded();
        var normalizedTerritoryId = GetNormalizedHousingTerritoryId(location);
        if (_plotSizesByTerritoryIdExact.TryGetValue(normalizedTerritoryId, out var exact) && exact.Length > location.HouseId)
        {
            var rawExact = exact[location.HouseId];
            size = rawExact switch
            {
                0 => "Small",
                1 => "Medium",
                2 => "Large",
                _ => "Unknown"
            };
            return !string.Equals(size, "Unknown", StringComparison.Ordinal);
        }

        var landSetRowId = GetHousingLandSetRowIdForTerritory(normalizedTerritoryId);
        if (landSetRowId == 0)
        {
            return false;
        }

        if (!_plotSizesByLandSetRowId.TryGetValue(landSetRowId, out var plotSizes) || plotSizes.Length <= location.HouseId)
        {
            return false;
        }

        var raw = plotSizes[location.HouseId];
        size = raw switch
        {
            0 => "Small",
            1 => "Medium",
            2 => "Large",
            _ => "Unknown"
        };

        return !string.Equals(size, "Unknown", StringComparison.Ordinal);
    }

    private static uint GetNormalizedHousingTerritoryId(LocationInfo location)
    {
        if (location.TerritoryId != 0)
        {
            return location.TerritoryId;
        }

        if (location.WardId > 0)
        {
            var original = HousingManager.GetOriginalHouseTerritoryTypeId();
            if (original != 0)
            {
                return original;
            }
        }

        return 0;
    }

    private void EnsureHousingPlotSizesLoaded()
    {
        if (_attemptedLoadHousingLandSet)
        {
            return;
        }

        _attemptedLoadHousingLandSet = true;
        try
        {
            var luminaSheetsAssembly = typeof(Lumina.Excel.Sheets.World).Assembly;
            var sheetType = luminaSheetsAssembly.GetType("Lumina.Excel.Sheets.HousingLandSet")
                           ?? luminaSheetsAssembly.GetType("Lumina.Excel.GeneratedSheets.HousingLandSet");

            if (sheetType == null)
            {
                var getExcelSheetFallback = _gameData.GetType()
                    .GetMethods()
                    .FirstOrDefault(m => string.Equals(m.Name, "GetExcelSheet", StringComparison.Ordinal)
                                         && m.IsGenericMethodDefinition
                                         && m.GetParameters().Length == 1);
                if (getExcelSheetFallback != null)
                {
                    ScanExcelForPlotSizesFallback(getExcelSheetFallback);
                }
                return;
            }

            if (sheetType == null)
            {
                return;
            }

            var getExcelSheet = _gameData.GetType()
                .GetMethods()
                .FirstOrDefault(m => string.Equals(m.Name, "GetExcelSheet", StringComparison.Ordinal)
                                     && m.IsGenericMethodDefinition
                                     && m.GetParameters().Length == 1);

            if (getExcelSheet == null)
            {
                return;
            }

            var sheet = getExcelSheet.MakeGenericMethod(sheetType).Invoke(_gameData, [Dalamud.Game.ClientLanguage.English]);
            if (sheet is not IEnumerable enumerable)
            {
                return;
            }

            var loadedAny = false;
            foreach (var row in enumerable)
            {
                if (row == null)
                {
                    continue;
                }

                var territoryId = TryGetTerritoryIdFromHousingLandSetRow(row);
                if (territoryId == 0)
                {
                    // HousingLandSet sometimes doesn't expose territory directly; still store by its own RowId
                    var ownRowId = TryGetRowId(row);
                    if (ownRowId == 0)
                    {
                        continue;
                    }
                }

                var sizes = TryGetPlotSizesFromHousingLandSetRow(row);
                if (sizes == null)
                {
                    continue;
                }

                var packed = new byte[61];
                for (var i = 0; i < 60 && i < sizes.Count; i++)
                {
                    packed[i + 1] = sizes[i];
                }

                if (territoryId != 0)
                {
                    _plotSizesByTerritoryIdExact[territoryId] = packed;
                }
                else
                {
                    var ownRow = TryGetRowId(row);
                    if (ownRow != 0)
                    {
                        _plotSizesByLandSetRowId[ownRow] = packed;
                    }
                }
                loadedAny = true;
            }
            if (!loadedAny)
            {
                ScanExcelForPlotSizesFallback(getExcelSheet);
            }
            _plotSizeSourceTypeName = sheetType.FullName;
        }
        catch (TargetInvocationException ex)
        {
            _logger.LogDebug(ex, "Target invocation failed loading HousingLandSet plot sizes");
        }
        catch (MissingMethodException ex)
        {
            _logger.LogDebug(ex, "Missing method loading HousingLandSet plot sizes");
        }
        catch (AmbiguousMatchException ex)
        {
            _logger.LogDebug(ex, "Ambiguous match loading HousingLandSet plot sizes");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load HousingLandSet plot sizes");
            try
            {
                var getExcelSheet = _gameData.GetType()
                    .GetMethods()
                    .FirstOrDefault(m => string.Equals(m.Name, "GetExcelSheet", StringComparison.Ordinal)
                                         && m.IsGenericMethodDefinition
                                         && m.GetParameters().Length == 1);
                if (getExcelSheet != null)
                {
                    ScanExcelForPlotSizesFallback(getExcelSheet);
                }
            }
            catch (Exception innerEx)
            {
                _logger.LogDebug(innerEx, "Fallback scan for plot sizes after primary load failure also failed");
            }
        }
    }

    private void ScanExcelForPlotSizesFallback(System.Reflection.MethodInfo getExcelSheet)
    {
        try
        {
            var asm = typeof(Lumina.Excel.Sheets.World).Assembly;
            foreach (var t in asm.GetTypes())
            {
                if (t.Namespace == null) continue;
                if (!t.Namespace.Contains("Lumina.Excel", StringComparison.Ordinal)) continue;
                object? sheetObj = null;
                try
                {
                    sheetObj = getExcelSheet.MakeGenericMethod(t).Invoke(_gameData, [Dalamud.Game.ClientLanguage.English]);
                }
                catch
                {
                    continue;
                }
                if (sheetObj is not IEnumerable enumerable) continue;

                var anyRow = false;
                foreach (var row in enumerable)
                {
                    if (row == null) continue;
                    var sizes = TryGetPlotSizesFromHousingLandSetRow(row);
                    if (sizes == null) continue;
                    var terr = TryGetTerritoryIdFromHousingLandSetRow(row);
                    if (terr == 0) continue;

                    var packed = new byte[61];
                    for (var i = 0; i < 60 && i < sizes.Count; i++)
                    {
                        packed[i + 1] = sizes[i];
                    }
                    _plotSizesByTerritoryIdExact[terr] = packed;
                    _plotSizeSourceTypeName = t.FullName;
                    anyRow = true;
                }
                if (anyRow) break;
            }
        }
        catch (TargetInvocationException ex)
        {
            _logger.LogDebug(ex, "Target invocation failed during fallback scan for plot sizes");
        }
        catch (MissingMethodException ex)
        {
            _logger.LogDebug(ex, "Missing method during fallback scan for plot sizes");
        }
        catch (AmbiguousMatchException ex)
        {
            _logger.LogDebug(ex, "Ambiguous match during fallback scan for plot sizes");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Fallback scan for plot sizes failed");
        }
    }

    private static uint TryGetTerritoryIdFromHousingLandSetRow(object row)
    {
        var rowType = row.GetType();

        var rowIdProp = rowType.GetProperty("RowId");
        if (rowIdProp != null)
        {
            var rowIdValue = rowIdProp.GetValue(row);
            if (rowIdValue is uint rowU32)
            {
                return rowU32;
            }
            if (rowIdValue is ushort rowU16)
            {
                return rowU16;
            }
        }

        var territoryIdProp = rowType.GetProperty("TerritoryTypeId")
                            ?? rowType.GetProperty("TerritoryType");

        if (territoryIdProp != null)
        {
            var value = territoryIdProp.GetValue(row);
            if (value is uint u32)
            {
                return u32;
            }

            if (value is ushort u16)
            {
                return u16;
            }

            if (value != null)
            {
                var valueRowIdProp = value.GetType().GetProperty("RowId");
                var rowIdVal = valueRowIdProp?.GetValue(value);
                if (rowIdVal is uint ru32)
                {
                    return ru32;
                }
                if (rowIdVal is ushort ru16)
                {
                    return ru16;
                }
            }
        }

        return 0;
    }

    private static uint TryGetRowId(object row)
    {
        var rowType = row.GetType();
        var rowIdProp = rowType.GetProperty("RowId");
        if (rowIdProp == null) return 0;
        var rowIdValue = rowIdProp.GetValue(row);
        return rowIdValue switch
        {
            uint u32 => u32,
            ushort u16 => u16,
            _ => 0
        };
    }

    private uint GetHousingLandSetRowIdForTerritory(uint territoryId)
    {
        if (territoryId == 0)
        {
            return 0;
        }

        if (_housingLandSetRowIdByTerritoryId.TryGetValue(territoryId, out var cached))
        {
            return cached;
        }

        try
        {
            var territorySheet = _gameData.GetExcelSheet<TerritoryType>(Dalamud.Game.ClientLanguage.English);
            if (territorySheet == null)
            {
                _housingLandSetRowIdByTerritoryId[territoryId] = 0;
                return 0;
            }

            var territoryRow = territorySheet.FirstOrDefault(t => t.RowId == territoryId);
            if (territoryRow.RowId == 0)
            {
                _housingLandSetRowIdByTerritoryId[territoryId] = 0;
                return 0;
            }

            var landSetRowId = TryGetHousingLandSetRowIdFromTerritoryTypeRow(territoryRow);
            _housingLandSetRowIdByTerritoryId[territoryId] = landSetRowId;
            return landSetRowId;
        }
        catch
        {
            _housingLandSetRowIdByTerritoryId[territoryId] = 0;
            return 0;
        }
    }

    private static uint TryGetHousingLandSetRowIdFromTerritoryTypeRow(TerritoryType territoryRow)
    {
        var props = typeof(TerritoryType).GetProperties();
        var landSetProp =
            props.FirstOrDefault(p => p.PropertyType.IsGenericType
                                      && p.PropertyType.GetGenericArguments().Length == 1
                                      && string.Equals(p.PropertyType.GetGenericArguments()[0].Name, "HousingLandSet", StringComparison.Ordinal))
            ?? props.FirstOrDefault(p => p.Name.Contains("HousingLandSet", StringComparison.OrdinalIgnoreCase)
                                         || p.PropertyType.Name.Contains("HousingLandSet", StringComparison.OrdinalIgnoreCase))
            ?? props.FirstOrDefault(p => p.Name.Contains("HousingLandSetId", StringComparison.OrdinalIgnoreCase))
            ?? props.FirstOrDefault(p => p.Name.Contains("LandSet", StringComparison.OrdinalIgnoreCase)
                                         || p.PropertyType.Name.Contains("LandSet", StringComparison.OrdinalIgnoreCase));

        if (landSetProp == null)
        {
            return 0;
        }

        var value = landSetProp.GetValue(territoryRow);
        if (value == null)
        {
            return 0;
        }

        if (value is uint u32)
        {
            return u32;
        }

        if (value is ushort u16)
        {
            return u16;
        }

        var rowIdProp = value.GetType().GetProperty("RowId");
        var rowIdVal = rowIdProp?.GetValue(value);
        if (rowIdVal is uint ru32)
        {
            return ru32;
        }
        if (rowIdVal is ushort ru16)
        {
            return ru16;
        }

        return 0;
    }

    private static IReadOnlyList<byte>? TryGetPlotSizesFromHousingLandSetRow(object row)
    {
        var rowType = row.GetType();
        var props = rowType.GetProperties();

        var plotSizeProp = rowType.GetProperty("PlotSize")
                           ?? props.FirstOrDefault(p => p.Name.Contains("PlotSize", StringComparison.OrdinalIgnoreCase));

        var plotProp = rowType.GetProperty("Plots")
                      ?? rowType.GetProperty("Plot")
                      ?? props.FirstOrDefault(p => p.Name.Equals("Plots", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("Plot", StringComparison.OrdinalIgnoreCase));

        if (plotSizeProp != null)
        {
            var sizesFromPlotSize = TryReadByteList(plotSizeProp.GetValue(row));
            if (sizesFromPlotSize != null && sizesFromPlotSize.Count > 0)
            {
                return sizesFromPlotSize;
            }
        }

        if (plotProp != null)
        {
            var plotsValue = plotProp.GetValue(row);
            if (plotsValue is IEnumerable plotsEnumerable)
            {
                var list = new List<byte>(64);
                foreach (var plot in plotsEnumerable)
                {
                    if (plot == null)
                    {
                        continue;
                    }

                    if (plot is byte pb)
                    {
                        list.Add(pb);
                        continue;
                    }

                    if (plot.GetType().IsEnum)
                    {
                        list.Add((byte)Convert.ToInt32(plot));
                        continue;
                    }

                    var sizeProp = plot.GetType().GetProperty("Size");
                    var sizeValue = sizeProp?.GetValue(plot);
                    var sizeByte = TryReadByte(sizeValue);
                    if (sizeByte.HasValue)
                    {
                        list.Add(sizeByte.Value);
                    }
                }

                if (list.Count > 0)
                {
                    return list;
                }
            }
        }

        foreach (var p in props)
        {
            if (!p.Name.Contains("Size", StringComparison.OrdinalIgnoreCase) && !p.Name.Contains("Plot", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = TryReadByteList(p.GetValue(row));
            if (candidate != null && candidate.Count >= 60)
            {
                return candidate;
            }
        }

        return null;
    }

    private static IReadOnlyList<byte>? TryReadByteList(object? value)
    {
        if (value == null)
        {
            return null;
        }

        if (value is IReadOnlyList<byte> roBytes)
        {
            return roBytes;
        }

        if (value is IEnumerable<byte> bytes)
        {
            return bytes.ToList();
        }

        if (value is IEnumerable anyEnum)
        {
            var list = new List<byte>(64);
            foreach (var item in anyEnum)
            {
                var b = TryReadByte(item);
                if (b.HasValue)
                {
                    list.Add(b.Value);
                }
            }

            return list;
        }

        return null;
    }

    private static byte? TryReadByte(object? value)
    {
        if (value == null)
        {
            return null;
        }

        if (value is byte b)
        {
            return b;
        }

        if (value is int i)
        {
            return (byte)i;
        }

        if (value is uint u)
        {
            return (byte)u;
        }

        if (value is ushort us)
        {
            return (byte)us;
        }

        if (value.GetType().IsEnum)
        {
            return (byte)Convert.ToInt32(value);
        }

        var rowIdProp = value.GetType().GetProperty("RowId");
        var rowIdVal = rowIdProp?.GetValue(value);
        if (rowIdVal is byte rb)
        {
            return rb;
        }
        if (rowIdVal is int ri)
        {
            return (byte)ri;
        }
        if (rowIdVal is uint ru)
        {
            return (byte)ru;
        }

        var valueProp = value.GetType().GetProperty("Value");
        var inner = valueProp?.GetValue(value);
        if (!ReferenceEquals(inner, null))
        {
            return TryReadByte(inner);
        }

        return null;
    }

    public bool HasAttemptedHousingLandSetLoad()
    {
        return _attemptedLoadHousingLandSet;
    }

    public int GetLoadedHousingLandSetCount()
    {
        return _plotSizesByLandSetRowId.Count;
    }

    public int GetLoadedHousingTerritoryPlotSizeCount()
    {
        return _plotSizesByTerritoryIdExact.Count;
    }

    public int GetLoadedHousingPlotSizeMemoryTerritoryCount()
    {
        return _plotSizesByHousingTerritoryTypeIdFromMemory.Count;
    }

    public uint GetLastHousingPlotSizeMemoryTerritoryId()
    {
        return _lastPlotSizesMemoryTerritoryId;
    }

    public uint GetHousingLandSetIdForTerritory(uint territoryId)
    {
        return GetHousingLandSetRowIdForTerritory(territoryId);
    }

    public string GetPlotSizeSourceTypeName()
    {
        return _plotSizeSourceTypeName ?? string.Empty;
    }

    public void ResetPlotSizeCaches()
    {
        _attemptedLoadHousingLandSet = false;
        _plotSizeSourceTypeName = null;
        _plotSizesByLandSetRowId.Clear();
        _plotSizesByTerritoryIdExact.Clear();
        _housingLandSetRowIdByTerritoryId.Clear();
        _plotSizesByHousingTerritoryTypeIdFromMemory.Clear();
        _lastPlotSizesMemoryTerritoryId = 0;
    }

    private void UpdateHousingInteriorFloorMapIdsFromCurrentLocation()
    {
        LocationInfo location;
        try
        {
            location = GetMapData();
        }
        catch
        {
            return;
        }

        if (!location.IsIndoor || location.RoomId > 0 || location.WardId <= 0 || location.HouseId is < 1 or > 60 || location.MapId == 0 || location.TerritoryId == 0)
        {
            return;
        }

        var key = $"{location.ServerId}_{location.TerritoryId}_{location.WardId}_{location.HouseId}";
        if (string.Equals(_lastInteriorLocationKey, key, StringComparison.Ordinal) && _lastInteriorMapId == location.MapId)
        {
            return;
        }

        _lastInteriorLocationKey = key;
        _lastInteriorMapId = location.MapId;

        var sizeLabel = GetHousingPlotSizeLabel(location);
        var sizeIndex = sizeLabel switch
        {
            "Small" => 0,
            "Medium" => 1,
            "Large" => 2,
            _ => -1
        };

        if (sizeIndex < 0)
        {
            return;
        }

        var mapKey = $"{location.TerritoryId}:{sizeIndex}";
        if (!_configService.Current.HousingInteriorFloorMapIdsByTerritoryAndSize.TryGetValue(mapKey, out var maps))
        {
            maps = new HousingInteriorFloorMapIds();
            _configService.Current.HousingInteriorFloorMapIdsByTerritoryAndSize[mapKey] = maps;
        }

        if (!maps.ObservedMapIds.Contains(location.MapId))
        {
            maps.ObservedMapIds.Add(location.MapId);
        }

        var mapName = MapData.Value.TryGetValue(location.MapId, out var mapData) ? mapData.MapName : string.Empty;
        var kind = GetInteriorFloorKind(mapName);
        if (sizeIndex == 0 && kind == InteriorFloorKind.Second)
        {
            kind = InteriorFloorKind.Basement;
        }

        if (kind == InteriorFloorKind.Ground)
        {
            if (maps.GroundMapId == 0 || maps.GroundMapId != location.MapId)
            {
                maps.GroundMapId = location.MapId;
                _configService.Save();
            }
            return;
        }

        if (kind == InteriorFloorKind.Basement)
        {
            if (maps.BasementMapId == 0 || maps.BasementMapId != location.MapId)
            {
                maps.BasementMapId = location.MapId;
                if (maps.GroundMapId == location.MapId) maps.GroundMapId = 0;
                if (maps.SecondFloorMapId == location.MapId) maps.SecondFloorMapId = 0;
                _configService.Save();
            }
            return;
        }

        if (kind == InteriorFloorKind.Second)
        {
            if (maps.SecondFloorMapId == 0 || maps.SecondFloorMapId != location.MapId)
            {
                maps.SecondFloorMapId = location.MapId;
                if (maps.GroundMapId == location.MapId) maps.GroundMapId = 0;
                if (maps.BasementMapId == location.MapId) maps.BasementMapId = 0;
                _configService.Save();
            }
            return;
        }

        if (maps.GroundMapId == 0)
        {
            maps.GroundMapId = location.MapId;
            _configService.Save();
            return;
        }

        if (location.MapId == maps.GroundMapId)
        {
            return;
        }

        if (sizeIndex == 0)
        {
            if (maps.BasementMapId == 0 && maps.SecondFloorMapId != 0)
            {
                maps.BasementMapId = maps.SecondFloorMapId;
                maps.SecondFloorMapId = 0;
            }

            if (maps.BasementMapId == 0)
            {
                maps.BasementMapId = location.MapId;
                if (maps.SecondFloorMapId == location.MapId)
                {
                    maps.SecondFloorMapId = 0;
                }
                _configService.Save();
            }

            return;
        }

        if (maps.BasementMapId == 0 && location.MapId == maps.GroundMapId - 1)
        {
            maps.BasementMapId = location.MapId;
            _configService.Save();
            return;
        }

        if (maps.SecondFloorMapId == 0 && location.MapId == maps.GroundMapId + 1)
        {
            maps.SecondFloorMapId = location.MapId;
            _configService.Save();
            return;
        }

        if (maps.BasementMapId == 0 && location.MapId < maps.GroundMapId)
        {
            maps.BasementMapId = location.MapId;
            _configService.Save();
            return;
        }

        if (maps.SecondFloorMapId == 0 && location.MapId > maps.GroundMapId)
        {
            maps.SecondFloorMapId = location.MapId;
            _configService.Save();
        }
    }

    private static InteriorFloorKind GetInteriorFloorKind(string mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName))
        {
            return InteriorFloorKind.Unknown;
        }

        if (mapName.Contains("Basement", StringComparison.OrdinalIgnoreCase)
            || mapName.Contains("Cellar", StringComparison.OrdinalIgnoreCase)
            || mapName.Contains("Cellarage", StringComparison.OrdinalIgnoreCase))
        {
            return InteriorFloorKind.Basement;
        }

        if (mapName.Contains("Second", StringComparison.OrdinalIgnoreCase)
            || mapName.Contains("Upper", StringComparison.OrdinalIgnoreCase))
        {
            return InteriorFloorKind.Second;
        }

        if (mapName.Contains("Ground", StringComparison.OrdinalIgnoreCase)
            || mapName.Contains("First", StringComparison.OrdinalIgnoreCase))
        {
            return InteriorFloorKind.Ground;
        }

        return InteriorFloorKind.Unknown;
    }

    private unsafe void UpdateHousingPlotSizesFromMemory()
    {
        var manager = HousingManager.Instance();
        if (manager == null)
        {
            return;
        }

        var outdoorPtr = *(nint*)((byte*)manager + 0x08);
        if (outdoorPtr == 0)
        {
            return;
        }

        var houseId = *(HouseId*)((byte*)outdoorPtr + 0x96A0);
        if (houseId.Id == 0)
        {
            return;
        }

        var territoryId = (uint)houseId.TerritoryTypeId;
        if (territoryId == 0)
        {
            return;
        }

        if (_plotSizesByHousingTerritoryTypeIdFromMemory.ContainsKey(territoryId))
        {
            _lastPlotSizesMemoryTerritoryId = territoryId;
            return;
        }

        var plotBase = (byte*)outdoorPtr + 0x96B8;
        var packed = new byte[61];
        for (var plotId = 1; plotId <= 60; plotId++)
        {
            var idx = plotId - 1;
            var sizeByte = *(plotBase + (idx * 0x10) + 0x01);
            if (sizeByte > 2)
            {
                return;
            }
            packed[plotId] = sizeByte;
        }

        _plotSizesByHousingTerritoryTypeIdFromMemory[territoryId] = packed;
        _lastPlotSizesMemoryTerritoryId = territoryId;
        SavePlotSizesForTerritoryToConfig(territoryId, packed);
    }

    public IReadOnlyDictionary<string, List<byte>> GetHousingPlotSizesByTerritoryId()
    {
        return _configService.Current.HousingPlotSizesByTerritoryId;
    }

    public IReadOnlyDictionary<string, HousingInteriorFloorMapIds> GetHousingInteriorFloorMapIdsByTerritoryAndSize()
    {
        return _configService.Current.HousingInteriorFloorMapIdsByTerritoryAndSize;
    }

    private void EnsurePlotSizesLoadedFromConfig()
    {
        if (_loadedPlotSizesFromConfig)
        {
            return;
        }
        _loadedPlotSizesFromConfig = true;
        try
        {
            var dict = _configService.Current.HousingPlotSizesByTerritoryId;
            foreach (var builtin in HousingPlotSizeDefaults.ByTerritoryId)
            {
                var key = builtin.Key.ToString();
                if (!dict.ContainsKey(key) && builtin.Value.Length == 30)
                {
                    dict[key] = builtin.Value.ToList();
                }
            }

            foreach (var kv in dict)
            {
                if (uint.TryParse(kv.Key, out var terr) && kv.Value is { Count: > 0 })
                {
                    var packed = new byte[61];
                    if (kv.Value.Count >= 60)
                    {
                        for (var i = 0; i < 60; i++)
                        {
                            packed[i + 1] = kv.Value[i];
                        }
                    }
                    else if (kv.Value.Count >= 30)
                    {
                        for (var i = 0; i < 30; i++)
                        {
                            packed[i + 1] = kv.Value[i];
                            packed[i + 31] = kv.Value[i];
                        }
                    }
                    else
                    {
                        continue;
                    }
                    _plotSizesByHousingTerritoryTypeIdFromMemory[terr] = packed;
                }
            }

            if (dict.Count > 0)
            {
                _configService.Save();
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "IO error loading HousingPlotSizesByTerritoryId from config");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to load HousingPlotSizesByTerritoryId from config");
        }
    }

    private void SavePlotSizesForTerritoryToConfig(uint territoryId, byte[] packed)
    {
        try
        {
            var dict = _configService.Current.HousingPlotSizesByTerritoryId;
            var storeThirty = true;
            for (var i = 1; i <= 30; i++)
            {
                if (packed[i] != packed[i + 30])
                {
                    storeThirty = false;
                    break;
                }
            }

            var newList = storeThirty ? new List<byte>(30) : new List<byte>(60);
            if (storeThirty)
            {
                for (var i = 1; i <= 30; i++) newList.Add(packed[i]);
            }
            else
            {
                for (var i = 1; i <= 60; i++) newList.Add(packed[i]);
            }

            if (!dict.TryGetValue(territoryId.ToString(), out var list) || !list.SequenceEqual(newList))
            {
                dict[territoryId.ToString()] = newList;
                _configService.Save();
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "IO error saving HousingPlotSizesByTerritoryId for {Territory}", territoryId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to save HousingPlotSizesByTerritoryId for {Territory}", territoryId);
        }
    }

    /// <summary>
    /// Checks if the player is currently in a party
    /// </summary>
    public bool IsInParty => _partyList?.Length > 1;

    /// <summary>
    /// Gets the current party size (including the player)
    /// </summary>
    public int PartySize => _partyList?.Length ?? 1;

    /// <summary>
    /// Gets the party leader's name, or null if not in party
    /// </summary>
    public string? PartyLeaderName
    {
        get
        {
            if (_partyList == null || _partyList.Length <= 1) return null;
            var leaderIndex = (int)_partyList.PartyLeaderIndex;
            if (leaderIndex >= 0 && leaderIndex < _partyList.Length)
            {
                return _partyList[leaderIndex]?.Name?.TextValue;
            }
            return null;
        }
    }

    /// <summary>
    /// Gets all party member names (excluding the player)
    /// </summary>
    public List<string> GetPartyMemberNames()
    {
        var members = new List<string>();
        if (_partyList == null || _partyList.Length <= 1) return members;

        for (int i = 0; i < _partyList.Length; i++)
        {
            var member = _partyList[i];
            if (member != null && !string.IsNullOrEmpty(member.Name?.TextValue) &&
                member.EntityId != _objectTable.LocalPlayer?.EntityId)
            {
                members.Add(member.Name.TextValue);
            }
        }
        return members;
    }

    /// <summary>
    /// Checks if a specific player is in the current party
    /// </summary>
    public bool IsPlayerInParty(string playerName)
    {
        if (_partyList == null || _partyList.Length <= 1 || string.IsNullOrEmpty(playerName)) return false;

        for (int i = 0; i < _partyList.Length; i++)
        {
            var member = _partyList[i];
            if (member?.Name?.TextValue?.Equals(playerName, StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }
        }
        return false;
    }

    public uint GetDynamicAroundRangeMode()
    {
        if (_gameConfig != null
            && _gameConfig.TryGet(Dalamud.Game.Config.SystemConfigOption.DynamicAroundRangeMode, out uint mode))
        {
            return mode;
        }
        return 0u;
    }

    public float GetDynamicAroundRangeMeters()
    {
        var mode = GetDynamicAroundRangeMode();
        return mode switch
        {
            0u => 100f,
            1u => 200f,
            2u => 200f,
            _ => 100f,
        };
    }

    public float GetDynamicAroundRangeMetersForLocation(LocationInfo location)
    {
        var mode = GetDynamicAroundRangeMode();
        bool isHousing = location.WardId > 0;
        float baseMeters = mode switch
        {
            0u => 100f,
            1u => 200f,
            2u => 330f,
            _ => 100f,
        };

        // Use smaller ranges in housing areas (close-quarters scenario)
        if (isHousing)
        {
            const float housingScale = 1.0f;
            baseMeters *= housingScale;
        }

        return baseMeters;
    }
}
