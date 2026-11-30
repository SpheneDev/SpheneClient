using Sphene.API.Dto.Group;
using Sphene.SpheneConfiguration;
using Sphene.PlayerData.Pairs;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.UI.Components;
using Sphene.UI.Handlers;
using Sphene.WebAPI;
using System.Collections.Immutable;

namespace Sphene.UI;

public class DrawEntityFactory
{
    private readonly ApiController _apiController;
    private readonly SpheneMediator _mediator;
    private readonly SelectPairForTagUi _selectPairForTagUi;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiSharedService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly CharaDataManager _charaDataManager;
    private readonly SelectTagForPairUi _selectTagForPairUi;
    private readonly SpheneConfigService _configService;
    private readonly TagHandler _tagHandler;
    private readonly IdDisplayHandler _uidDisplayHandler;
#if SPHENE_DEV_BRIDGE || SPHENE_UI_WORKBENCH
    /// Presentation-state access to the shared name-display handler singleton.
    internal IdDisplayHandler DevIdDisplayHandler => _uidDisplayHandler;
#endif
    private readonly PairManager _pairManager;
    private readonly AreaBoundSyncshellService _areaBoundSyncshellService;
#if SPHENE_EMOTE_SYNC
    private readonly LocalPairEmoteForceSyncService _localPairEmoteForceSyncService;
#endif
    private readonly SpheneProfileManager _spheneProfileManager;
    private readonly ChatService _chatService;

    public DrawEntityFactory(ApiController apiController, IdDisplayHandler uidDisplayHandler,
        SelectTagForPairUi selectTagForPairUi, SpheneMediator mediator,
        TagHandler tagHandler, SelectPairForTagUi selectPairForTagUi,
        ServerConfigurationManager serverConfigurationManager, UiSharedService uiSharedService,
        PlayerPerformanceConfigService playerPerformanceConfigService, CharaDataManager charaDataManager,
        PairManager pairManager, SpheneConfigService configService, AreaBoundSyncshellService areaBoundSyncshellService,
        SpheneProfileManager spheneProfileManager,
        ChatService chatService)
    {
        _apiController = apiController;
        _uidDisplayHandler = uidDisplayHandler;
        _selectTagForPairUi = selectTagForPairUi;
        _mediator = mediator;
        _tagHandler = tagHandler;
        _selectPairForTagUi = selectPairForTagUi;
        _serverConfigurationManager = serverConfigurationManager;
        _uiSharedService = uiSharedService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _charaDataManager = charaDataManager;
        _pairManager = pairManager;
        _configService = configService;
        _areaBoundSyncshellService = areaBoundSyncshellService;
#if SPHENE_EMOTE_SYNC
        _localPairEmoteForceSyncService = localPairEmoteForceSyncService;
#endif
        _spheneProfileManager = spheneProfileManager;
        _chatService = chatService;
    }

    public DrawFolderGroup CreateDrawGroupFolder(GroupFullInfoDto groupFullInfoDto,
        Dictionary<Pair, List<GroupFullInfoDto>> filteredPairs,
        IImmutableList<Pair> allPairs, bool isSyncshellFolder = false)
    {
        return new DrawFolderGroup(groupFullInfoDto.Group.GID, groupFullInfoDto, _apiController,
            filteredPairs.Select(p => CreateDrawPair(groupFullInfoDto.Group.GID + p.Key.UserData.UID, p.Key, p.Value, groupFullInfoDto)).ToImmutableList(),
            allPairs, _tagHandler, _uidDisplayHandler, _mediator, _uiSharedService, _areaBoundSyncshellService, _configService, _pairManager, isSyncshellFolder);
    }

    public DrawFolderTag CreateDrawTagFolder(string tag,
        Dictionary<Pair, List<GroupFullInfoDto>> filteredPairs,
        IImmutableList<Pair> allPairs)
    {
        return new(tag, filteredPairs.Select(u => CreateDrawPair(tag, u.Key, u.Value, null)).ToImmutableList(),
            allPairs, _tagHandler, _apiController, _selectPairForTagUi, _uiSharedService);
    }

    public DrawUserPair CreateDrawPair(string id, Pair user, List<GroupFullInfoDto> groups, GroupFullInfoDto? currentGroup)
    {
        return new DrawUserPair(
            id + user.UserData.UID,
            user,
            groups,
            currentGroup,
            _apiController,
            _uidDisplayHandler,
            _mediator,
            _selectTagForPairUi,
            _serverConfigurationManager,
            _uiSharedService,
            _playerPerformanceConfigService,
            _charaDataManager,
            _pairManager,
            _configService,
#if SPHENE_EMOTE_SYNC
            _localPairEmoteForceSyncService,
#endif
            _spheneProfileManager,
            _chatService);
    }
}
