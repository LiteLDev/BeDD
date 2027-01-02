#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

#include <nlohmann/json.hpp>

namespace bedd::android {

// Android HitResultComponent stores a pair of HitResults. Snapshot only the first;
// WeakEntityRef is borrowed and must never be destroyed or dereferenced as an Actor*.
struct AndroidHitResult {
    float   mStartPos[3];        // +0x00
    float   mRayDir[3];          // +0x0c
    int32_t mType;               // +0x18 0=TILE, 1=ENTITY, 2=ENTITY_OUT_OF_RANGE, 3=NO_HIT
    uint8_t mFacing;             // +0x1c
    int32_t mBlock[3];           // +0x20 BlockPos
    float   mPos[3];             // +0x2c Vec3
    uint8_t mWeakEntityRef[48];  // +0x38 WeakEntityRef, fields at +0x38/+0x40/+0x48
    uint8_t mIsHitLiquid;        // +0x68
    uint8_t mLiquidFacing;       // +0x69
    int32_t mLiquid[3];          // +0x6c
    float   mLiquidPos[3];       // +0x78
    uint8_t mIndirectHit;        // +0x84
};
static_assert(sizeof(AndroidHitResult) == 0x88 && offsetof(AndroidHitResult, mIndirectHit) == 0x84);

struct GameAnchors {
    bool        mcpeFound = false;
    std::string mcpePath;
    uintptr_t   loadBias  = 0;
    uintptr_t   textStart = 0;
    uintptr_t   textEnd   = 0;
    uintptr_t   relroStart = 0;
    uintptr_t   relroEnd   = 0;
    double      resolveMs = 0.0;

    // RTTI primary vtable address points (offset_to_top == 0)
    uintptr_t vtableClientInstance          = 0;
    uintptr_t vtableLocalPlayer             = 0;
    uintptr_t vtablePlayer                  = 0;
    uintptr_t vtableActor                   = 0;
    uintptr_t vtableMinecraft               = 0;
    uintptr_t vtableMinecraftGame           = 0;
    uintptr_t vtableLevel                   = 0;
    uintptr_t vtableBlockSource             = 0;
    uintptr_t vtableHitResultLocalPlayer    = 0;
    uintptr_t vtableSceneStack              = 0;
    uintptr_t vtablePlayerInventory         = 0;
    uintptr_t vtableOptions                 = 0;
    std::string optionsRttiClass;
    uintptr_t vtableIntOption               = 0;
    uintptr_t vtableOption                  = 0;
    uintptr_t vtableClientInputUpdateSystem = 0;
    uintptr_t vtableVanillaMoveInputHandler = 0;
    uintptr_t vtableGameMode                = 0;
    uintptr_t vtableSurvivalMode            = 0;
    uintptr_t vtableMinecraftInputHandler   = 0;
    uintptr_t vtableAnimatePacket           = 0;
    uintptr_t vtableUIScene                 = 0;
    uintptr_t vtableOreUIScene              = 0;
    uintptr_t vtableVisualTree              = 0;
    uintptr_t vtableTextComponent           = 0;
    uintptr_t vtableButtonComponent         = 0;
    uintptr_t vtableSpriteComponent         = 0;
    uintptr_t vtableLayoutComponent         = 0;
    uintptr_t vtableToggleComponent         = 0;
    uintptr_t vtableFocusComponent          = 0;
    uintptr_t vtableCustomRenderComponent   = 0;
    uintptr_t vtableTextEditComponent       = 0;
    uintptr_t vtableSliderComponent         = 0;
    uintptr_t vtableScrollViewComponent     = 0;
    // Wave 2B RTTI primary vtables
    uintptr_t vtablePacket                  = 0;
    uintptr_t vtableTextPacket              = 0;
    uintptr_t vtableCommandRequestPacket    = 0;
    uintptr_t vtableClientCacheStatusPacket = 0;
    uintptr_t vtableReadOnlyBinaryStream    = 0;
    uintptr_t vtableBinaryStream            = 0;
    uintptr_t vtableClientNetworkSystem     = 0;
    uintptr_t vtableNetworkSystem           = 0;
    uintptr_t vtableLoopbackPacketSender    = 0;
    uintptr_t vtableBatchedNetworkPeer      = 0;
    uintptr_t vtableNetworkPeer             = 0;
    uintptr_t vtableItemStackRequestPacket  = 0;
    uintptr_t vtableItemStackResponsePacket = 0;
    uintptr_t vtableInventoryTransactionPacket = 0;
    uintptr_t vtableClientNetworkHandler    = 0;
    uintptr_t vtableLegacyClientNetworkHandler = 0;
    uintptr_t vtablePlayerUIContainer       = 0;
    uintptr_t vtableContainerManagerModel   = 0;
    uintptr_t vtableHudContainerManagerModel = 0;
    uintptr_t vtableInventory               = 0;
    uintptr_t vtableContainer               = 0;
    uintptr_t vtableItemStackBase           = 0;
    uintptr_t vtableItemStack               = 0;
    uintptr_t vtableItem                    = 0;

    // Feature availability flags (validated against R-X segment & field offset bounds)
    bool canHookUpdate = false;
    bool canWorld      = false;
    bool levelTick     = false;
    bool dimension     = false;
    bool hasHeldItem     = false;
    bool hasHitResult    = false;
    bool hasWorldTarget  = false;
    bool hasBlockInspect = false;
    bool hasDigVerify    = false;
    bool canSlot       = false;
    bool canLook       = false;
    bool canTimeScale  = false;
    bool canJoin       = false;
    bool canSettings   = false;
    bool canInput      = false;
    bool canAction     = false;
    bool canButton     = false;
    bool canJsonUi     = false;
    bool canSend       = false;
    bool canTap        = false;
    bool canStack      = false;

    // 1. timescale anchors
    int       mcSetSimTimePauseSlot  = -1;
    uintptr_t mcSetSimTimePauseVa    = 0;
    int       mcSetSimTimeScaleSlot  = -1;
    uintptr_t mcSetSimTimeScaleVa    = 0;
    int       mcGetSimPausedSlot     = -1;
    uintptr_t mcGetSimPausedVa       = 0;
    int32_t   mcSimTimerOff          = -1;
    bool      timerInlined           = false;
    uintptr_t timerGetTimeScaleVa    = 0;
    uintptr_t timerSetTimeScaleVa    = 0;
    int32_t   timerTimeScaleOff      = -1;
    int32_t   timerTicksPerSecondOff = -1;
    uintptr_t mcUpdateVa             = 0;

    // 2. join anchors
    int         ciRequestLeaveGameAsyncSlot = -1;
    uintptr_t   ciRequestLeaveGameAsyncVa   = 0;
    int         ciRequestLeaveGameSlot      = -1;
    uintptr_t   ciRequestLeaveGameVa        = 0;
    int         levelIsLeaveGameDoneSlot    = -1;
    int         ciIsLeaveGameDoneSlot       = -1;
    uintptr_t   ciIsLeaveGameDoneVa         = 0;
    std::string ciIsLeaveGameDoneForm;
    int32_t     ciMinecraftOff              = -1;
    int         ciStartExternalNetWorldSlot = -1;
    uintptr_t   ciStartExternalNetWorldVa   = 0;
    int         ciConnectToThirdPartySlot   = -1;
    uintptr_t   ciConnectToThirdPartyVa     = 0;

    // 3. world & slot anchors
    int       ciUpdateSlot               = -1;
    uintptr_t ciUpdateVa                 = 0;
    int       ciGetLocalPlayerSlot       = -1;
    uintptr_t ciGetLocalPlayerVa         = 0;
    uintptr_t actorGetDimensionBlockSourceVa = 0;
    uintptr_t blockSourceGetLevelVa          = 0;
    uintptr_t blockSourceGetDimensionIdVa    = 0;
    int32_t   blockSourceDimensionOff        = -1;
    int       blockSourceGetBlockSlot        = -1;
    uintptr_t blockSourceGetBlockVa          = 0;
    int32_t   blockBlockTypeOff              = -1;
    int32_t   blockTypeNameOff               = -1; // HashedString: hash at +0, libc++ mStr at +8
    uintptr_t blockIsAirVa                   = 0;  // bool(Block const*)
    uintptr_t blockTypeIsAirVa               = 0;  // bool(BlockType const*)
    uint64_t  blockAirHash                   = 0;  // inline comparison only
    uint32_t  hitResultEnttHash              = 0;
    int32_t   hitResultComponentSize         = -1;
    int       levelGetCurrentTickSlot        = -1;
    uintptr_t levelGetCurrentTickVa          = 0;
    int32_t   levelGetLevelDataVoff          = -1;
    int32_t   levelDataCurrentTickOff        = -1;
    int       sceneStackGetTopScreenSlot = -1;
    int       ciGetTopScreenNameSlot     = -1;
    uintptr_t ciGetTopScreenNameVa       = 0;
    int       ciIsShowingMenuSlot        = -1;
    uintptr_t ciIsShowingMenuVa          = 0;
    int       ciIsInGameSlot             = -1;
    uintptr_t ciIsInGameVa               = 0;
    int       ciGetCurrentInputModeSlot  = -1;
    uintptr_t ciGetCurrentInputModeVa    = 0;
    int       ciGetInputSlot             = -1;
    uintptr_t ciGetInputVa               = 0;
    int32_t   ciMinecraftGameOff         = -1;
    int       mgGetMouseGrabbedSlot      = -1;
    uintptr_t mgGetMouseGrabbedVa        = 0;
    int32_t   mgMouseGrabbedOff          = -1;
    int       actorGetPositionSlot       = -1;
    int32_t   actorStateVectorOff        = -1;
    int       actorGetYawLeafSlot        = -1;
    int32_t   actorRotationOff           = -1;
    int       actorGetInterpRotSlot      = -1;
    uintptr_t actorGetInterpRotVa        = 0;
    int32_t   playerSuppliesOff           = -1;
    int32_t   playerInventorySelectedOff  = -1;
    uintptr_t playerInventorySelectSlotVa = 0;

    // 4. look anchors
    uintptr_t lpLocalPlayerTurnVa = 0;
    uintptr_t lpApplyTurnDeltaVa  = 0;

    // 5. Wave 2A: settings anchors (renderDistance)
    int32_t   optIdViewDistance              = -1;
    int32_t   optIdRayTracingViewDistance    = -1;
    int32_t   optIdDeferredViewDistance      = -1;
    int       optionsGetSlot                 = -1;
    uintptr_t optionsGetVa                   = 0;
    int       optionsGetViewDistanceChunksSlot = -1;
    uintptr_t optionsGetViewDistanceChunksVa   = 0;
    int       ciGetOptionsSlot               = -1;
    uintptr_t ciGetOptionsVa                 = 0;
    int       ciUpdateChunkRadiusSlot        = -1;
    uintptr_t ciUpdateChunkRadiusVa          = 0;
    uintptr_t lpRequestChunkRadiusVa         = 0;
    int       intOptionSaveSlot              = -1;
    uintptr_t intOptionSaveVa                = 0;
    int       intOptionLoadSlot              = -1;
    uintptr_t intOptionLoadVa                = 0;
    int32_t   intOptionValueOff              = -1;
    int32_t   intOptionHasClampValuesOff     = -1;
    int32_t   intOptionValuesOff             = -1;
    int32_t   intOptionMinMaxOff             = -1;
    int32_t   intOptionObserverOff           = -1;
    uintptr_t optionNotifyValueChangedVa     = 0;

    // 6. Wave 2A: input anchors (continuous locomotion via RawMoveInputComponent)
    uintptr_t vmiRegisterInputHandlersVa     = 0;
    uintptr_t vmiRegisterMoveInputButtonVa   = 0;
    uintptr_t vmiButtonDownLambdaOpVa        = 0;
    uintptr_t vmiStickCallbackVa             = 0;
    int32_t   moveFlagUp                     = -1;
    int32_t   moveFlagDown                   = -1;
    int32_t   moveFlagLeft                   = -1;
    int32_t   moveFlagRight                  = -1;
    int32_t   moveFlagJump                   = -1;
    int32_t   moveFlagSneak                  = -1;
    int32_t   moveFlagSprint                 = -1;
    uint32_t  rawMoveInputEnttHash           = 0;
    int32_t   rawMoveInputSizeof             = -1;
    int32_t   rawMoveInputFlagValuesOff      = -1;
    int32_t   rawMoveInputAnalogMoveVectorOff = -1;
    int32_t   actorEnttRegistryOff           = -1;
    int32_t   actorEnttEntityOff             = -1;
    int32_t   enttBucketsBeginOff            = -1;
    int32_t   enttBucketsEndOff              = -1;
    int32_t   enttNodesBeginOff              = -1;
    int32_t   enttNodesEndOff                = -1;
    int32_t   enttSparsePagesOff             = -1;
    int32_t   enttDensePagesOff              = -1;
    int       ciusTickSlot                   = -1;
    uintptr_t ciusTickVa                     = 0;
    uintptr_t ciusGetRawMoveInputStorageVa   = 0;

    // 7. Wave 2A: action & button anchors (swing, GameMode/SurvivalMode, MinecraftInputHandler)
    int       lpSwingSlot                    = -1;
    uintptr_t lpSwingVa                      = 0;
    uintptr_t gmCtorVa                       = 0;
    int32_t   playerGameModeOff              = -1;
    int       gmStartDestroyBlockSlot        = -1;
    int       gmDestroyBlockSlot             = -1;
    int       gmContinueDestroyBlockSlot     = -1;
    int       gmStopDestroyBlockSlot         = -1;
    int       gmStartBuildBlockSlot          = -1;
    int       gmBuildBlockSlot               = -1;
    int       gmContinueBuildBlockSlot       = -1;
    int       gmStopBuildBlockSlot           = -1;
    int       gmTickSlot                     = -1;
    int       gmGetPickRangeSlot             = -1;
    int       gmUseItemSlot                  = -1;
    int       gmUseItemOnSlot                = -1;
    int       gmInteractSlot                 = -1;
    int       gmAttackSlot                   = -1;
    int       gmReleaseUsingItemSlot         = -1;
    int       mihRegisterInputHandlersSlot   = -1;
    uintptr_t mihRegisterInputHandlersVa     = 0;
    int32_t   mihInputHandlerOff             = -1;
    uintptr_t inputHandlerRegisterButtonDownVa = 0;
    uintptr_t mihBtnTogglePerspectiveVa      = 0;
    uintptr_t mihBtnDropVa                   = 0;
    uintptr_t mihBtnDropAllVa                = 0;
    uintptr_t mihBtnInventoryVa              = 0;
    uintptr_t mihBtnPauseVa                  = 0;
    uintptr_t mihBtnAttackDownVa             = 0;
    uintptr_t mihBtnAttackUpVa               = 0;
    uintptr_t mihBtnUseDownVa                = 0;
    uintptr_t mihBtnUseUpVa                  = 0;
    uintptr_t mihBtnPickDownVa               = 0;
    uintptr_t mihBtnPickUpVa                 = 0;

    // 8. Wave 2A: Legacy JSON UI anchors
    int       ciGetCurrentSceneStackSlot     = -1;
    uintptr_t ciGetCurrentSceneStackVa       = 0;
    int32_t   ciSceneStackOff                = -1;
    int       sceneStackGetTopScreenNameSlot = -1;
    uintptr_t sceneStackGetTopScreenNameVa   = 0;
    int32_t   sceneStackScreenStackOff       = -1;
    int32_t   sceneStackScreenStackStride    = -1;
    int       abstractSceneGetScreenNameSlot = -1;
    int       sceneStackGetTopSceneSlot      = -1;
    uintptr_t sceneStackGetTopSceneVa        = 0;
    int       sceneStackGetTopSceneConstSlot = -1;
    int       uiSceneGetWidthSlot            = -1;
    int       uiSceneGetHeightSlot           = -1;
    int32_t   uiSceneScreenViewOff           = -1;
    int32_t   screenViewSizeOff              = -1;
    uintptr_t screenViewTickVa               = 0;
    int32_t   screenViewVisualTreeOff        = -1;
    int32_t   visualTreeRootControlOff       = -1;
    int       visualTreeGetControlByNameSlot = -1;
    uintptr_t visualTreeGetControlByNameVa   = 0;
    uintptr_t visualTreeTraverseVa           = 0;
    int32_t   uiControlNameOff               = -1;
    int32_t   uiControlChildrenOff           = -1;
    int32_t   uiControlRenderableComponentsOff = -1;
    int32_t   uiControlComponentMaskOff      = -1;
    int32_t   uiControlComponentsOff         = -1;
    int32_t   uiComponentOwnerOff            = -1;
    int32_t   uiControlFlagsOff              = -1;
    uint32_t  uiControlInteractiveFlagsMask  = 0;
    uintptr_t uiControlSetCachedPosDirtyVa   = 0;
    uintptr_t uiControlUpdateCachedPosVa     = 0;
    uintptr_t uiControlSetVisibleVa          = 0;
    int32_t   uiControlCachedPosOff          = -1;
    int32_t   uiControlPosOff                = -1;
    int32_t   uiControlSizeOff               = -1;
    int32_t   uiControlCachedPosDirtyBit     = -1;
    int32_t   uiControlVisibleBitsLsb        = -1;
    uint32_t  uiControlVisibleBitsMask       = 0;
    int       textComponentGetTextSlot       = -1;
    uintptr_t textComponentGetTextVa         = 0;
    int32_t   textComponentTextOff           = -1;

    // 9. Wave 2B-1: send & tap anchors
    int       lpSendNetworkPacketSlot        = -1;
    uintptr_t lpSendNetworkPacketVa          = 0;
    int32_t   lpPacketSenderOff              = -1;
    int       ciGetPacketSenderSlot          = -1;
    uintptr_t ciGetPacketSenderVa            = 0;
    int32_t   ciPacketSenderOff              = -1;
    int       pktGetIdSlot                   = -1;
    int       pktGetNameSlot                 = -1;
    int       pktWriteModeSlot               = -1;
    int       pktWriteCtxSlot                = -1;
    int       pktWritePlainSlot              = -1;
    int       pktReadCtxSlot                 = -1;
    int       pktReadPlainSlot               = -1;
    int32_t   pktSenderSubIdOff              = -1;
    uintptr_t mcCreatePacketVa               = 0;
    int32_t   mcMaxPacketId                  = -1;
    int32_t   cnsToNsOff                     = -1;
    int32_t   nsReflectionCtxOff             = -1;
    int32_t   nsConnectionsMutexOff          = -1;
    int32_t   nsConnectionsOff               = -1;
    uintptr_t nsSendVa                       = 0;
    uintptr_t nsSendInternalVa               = 0;
    uintptr_t nsRunEventsVa                  = 0;
    int       nsOnConnectionClosedSlot       = -1;
    uintptr_t nsOnConnectionClosedVa         = 0;
    int32_t   lpsSubClientIdOff              = -1;
    int32_t   lpsNetworkPtrOff               = -1;
    int32_t   lpsNetworkTagOff               = -1;
    int       lpsSendSlot                    = -1;
    int       lpsSendToSlot                  = -1;
    int       lpsSendToServerSlot            = -1;
    int       lpsSendToClientUserSlot        = -1;
    int       lpsSendToClientIdSlot          = -1;
    int       lpsSendToClientsSlot           = -1;
    int       lpsSendBroadcastSlot           = -1;
    int       lpsSendBroadcastExceptSlot     = -1;
    uintptr_t lpsSendVa                      = 0;
    uintptr_t lpsSendToVa                    = 0;
    uintptr_t lpsSendToServerVa              = 0;
    uintptr_t lpsSendToClientUserVa          = 0;
    uintptr_t lpsSendToClientIdVa            = 0;
    uintptr_t lpsSendToClientsVa             = 0;
    uintptr_t lpsSendBroadcastVa             = 0;
    uintptr_t lpsSendBroadcastExceptVa       = 0;
    int32_t   netConnTypeOff                 = -1;
    int32_t   netConnBatchedPeerOff          = -1;
    int       bnpReceivePacketSlot           = -1;
    uintptr_t bnpReceivePacketVa             = 0;
    int32_t   ccStatusEnabledOff             = -1;

    // 10. Wave 2B-2: stack anchors (ItemStackRequest + Inventory view + Response resync)
    int       cnhHandleItemStackResponseSlot = -1;
    uintptr_t cnhHandleItemStackResponseVa   = 0;
    int32_t   isrResponsesOff                = -1;
    int32_t   playerInventoryInventoryOff    = -1;
    int32_t   playerUiContainerOff           = -1;
    int32_t   playerContainerManagerOff      = -1;
    int       cmmGetContainerIdSlot          = -1;
    int       cmmGetContainerTypeSlot        = -1;
    int       cmmGetItemCopiesSlot           = -1;
    int       cmmGetSlotSlot                 = -1;
    int32_t   cmmContainerIdOff              = -1;
    int32_t   cmmContainerTypeOff            = -1;
    int       containerGetItemSlot           = -1;
    int       containerGetSizeSlot           = -1;
    int32_t   containerItemsOff              = -1;
    int32_t   sizeofItemStack                = -1;
    uintptr_t emptyItemVa                    = 0;
    int32_t   itemStackItemOff               = -1;
    int32_t   itemStackCountOff              = -1;
    int32_t   itemStackValidOff              = -1;
    int32_t   itemStackNetIdVariantOff       = -1;
    int32_t   itemRawNameIdOff               = -1;
    int32_t   itemFullNameOff                = -1;

    // 10B. Cereal ItemStackRequestPacket in-memory layout (1.26.40+)
    bool                   isrIsCereal              = false;
    int32_t                isrRequestsOff           = -1;
    int32_t                isrRequestStride         = -1;
    int32_t                isrDataClientIdOff       = -1;
    int32_t                isrDataActionsOff        = -1;
    int32_t                isrActionVariantStride   = -1;
    int32_t                isrActionVariantIndexOff = -1;
    int32_t                isrSlotNetIdVariantOff   = -1;
    std::array<int32_t, 6> isrActionSrcOff          = {-1, -1, -1, -1, -1, -1};
    std::array<int32_t, 6> isrActionDstOff          = {-1, -1, -1, -1, -1, -1};

    std::vector<std::string> errors;
    std::vector<std::string> notes;

    [[nodiscard]] bool isValidCodePtr(uintptr_t va) const noexcept {
        return textStart != 0 && va >= textStart && va < textEnd && (va & 3u) == 0u;
    }

    [[nodiscard]] static bool isValidFieldOff(int32_t off) noexcept {
        return off >= 0 && off <= 0x2000;
    }

    // Call on the game thread, while the LocalPlayer is alive.
    [[nodiscard]] bool probeHitResult(void const* player, AndroidHitResult& hit) const noexcept;
    [[nodiscard]] nlohmann::json toFeaturesJson() const;
    [[nodiscard]] nlohmann::json toJson() const;
    [[nodiscard]] nlohmann::json toSummaryJson() const;
};

[[nodiscard]] GameAnchors resolveGameAnchors(std::atomic<bool> const* cancelled = nullptr);
#ifdef BEDD_OFFLINE_ELF_LOADER
[[nodiscard]] GameAnchors resolveGameAnchorsFromFile(std::string const& elfPath);
#endif

} // namespace bedd::android
