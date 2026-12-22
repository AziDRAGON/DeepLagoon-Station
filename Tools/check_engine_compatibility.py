#!/usr/bin/env python3
"""Validate server revisions against an official engine release, without commit pins.

Authentication, wire contracts, loader and version sources stay official.
Reviewed implementation fixes include UDP backpressure, PVS acknowledgements and physics.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
# Changes to these files must be reviewed byte-for-byte, never by path alone.
# 299.1.0: handshake packet ownership and failed-send handling, plus server
# pacing of bulk creation states. Local input origin and compression timing
# never enter the packet. Login decisions and wire layouts stay official.
REVIEWED_SOURCE_SHA256 = {
    "Robust.Shared/Network/Messages/MsgEntity.cs":
        "af667314f58be6ed01fb4c0134ba9bc289de13e56f9857a04299a0c865e944e9",
    "Robust.Shared/Network/Messages/MsgState.cs":
        "065260fa22cd1d1eb221670da57e31efe49aeaa3b840507dc54a9c16a13d07bd",
    "Robust.Shared/Network/NetManager.ClientConnect.cs":
        "06ec6b56c353a42f33e538e6f607b9781ebd1919748326b4664efbcf9c44b6d5",
    "Robust.Shared/Network/NetManager.ServerAuth.cs":
        "8e1d8550aef43bc42184cb6f9f4dc1f079557173ab6c97b6afa1ffb2c693baf8",
    # Keep map sources on the server while preserving the resource transfer format.
    "Robust.Server/Upload/NetworkResourceManager.cs":
        "44a5233d090a7543d4dea2add326a5ce5a3309ab6c9fa98b297b1a6ed8f8d4fc",
    "Robust.Server/Upload/UploadedMap.cs":
        "f39c0bbb5670fc7386b6a296cf256e34f72039e241018c53e0d14233031e5725",
    "Robust.Shared/Upload/SharedNetworkResourceManager.cs":
        "699a38c96282de59f58b1e9b6474f7f0d459fb367231ceef6d095abd453f9262",
    # Bound remote input and Toolshed recursion. Completion warnings and moderation
    # are server-only. The request and response wire formats are unchanged.
    "Robust.Server/Console/ConGroupController.cs":
        "720922f79c112dfe98e76e3598ea83aa1ba4902ad123732ee97cbc312f2eff70",
    "Robust.Server/Console/IConGroupControllerImplementation.cs":
        "43c4c917ce4f577e153b7290622b792a38f7168fbfb699ee3d5014d0b3cb508c",
    "Robust.Shared/Network/Messages/MsgConCmd.cs":
        "7d6a45d249ebcca24979291d26b9804b6fa4a9d229687949acddfd04eb4868b8",
    "Robust.Shared/Network/Messages/MsgConCompletion.cs":
        "da2fcdd780f67dc3527e16c1effde8beb58e86dd1dae365485eee491313195c9",
    "Robust.Shared/Toolshed/Syntax/Expression.cs":
        "7bce8b8e11ca58478de83060a1226b1f9d2a783e35fc9598c72b4bdc4caa0adc",
    "Robust.Shared/Toolshed/Syntax/ParserContext.cs":
        "4fb07a26a2164521dec8bea64b6c8284c0a6e58f470847079e607968cb2fc9fa",
    "Robust.Shared/Toolshed/ToolshedManager.cs":
        "9be212a35f31eede858a88d5af40946e51f51ee05c59a3e54dd10c893c76a993",
    "Robust.Shared.IntegrationTests/Networking/RemoteConsoleTest.cs":
        "c8ed571d54789c0f6e32e931168b0e33727e37a6f43f119f5fad40b46d80f12f",
    "Robust.Shared.IntegrationTests/Toolshed/ToolshedParserTest.Depth.cs":
        "d3d2ed8003e405a9cac1ab6489eaef0c62bc03520e0f493c458dc82f503e18a2",
}


def matches_reviewed_source(path: str, content: bytes) -> bool:
    expected = REVIEWED_SOURCE_SHA256.get(path)
    return expected is not None and hashlib.sha256(content.replace(b"\r\n", b"\n")).hexdigest() == expected


def _reviewed_source(engine: Path, path: str) -> bool:
    source = engine / path
    if path not in REVIEWED_SOURCE_SHA256 or not source.is_file() or source.is_symlink():
        return False
    return matches_reviewed_source(path, source.read_bytes())


REVIEWED_ENGINE_PATHS = frozenset({
    # Fork documentation/ownership; no executable build inputs are exempted.
    ".github/CODEOWNERS",
    "AGENTS.md",
    "README.md",
    # Sprite initialization and absolute mouse-button position fixes.
    "Robust.Client/GameObjects/EntitySystems/SpriteSystem.cs",
    "Robust.Client/Graphics/Clyde/Windowing/Sdl3.Event.cs",
    "Robust.Client/Graphics/Clyde/Windowing/Sdl3.RawEvent.cs",
    "Robust.UnitTesting/Client/Graphics/MouseButtonPositionTest.cs",
    # Bound the client console queue and repeated missing-RSI diagnostics.
    "Robust.Client/GameObjects/EntitySystems/SpriteSystem.Helpers.cs",
    "Robust.Client/UserInterface/CustomControls/DebugConsole.xaml.cs",
    "Robust.Client.IntegrationTests/Sprite/SpriteErrorLoggingTest.cs",
    "Robust.Client.IntegrationTests/UserInterface/DebugConsoleTest.cs",
    "Robust.Shared/Prototypes/PrototypeManager.cs",
    "Robust.Shared.IntegrationTests/Prototypes/PrototypeReloadTests.cs",
    "Robust.Shared/Physics/Systems/FixtureSystem.cs",
    "Robust.Shared/Physics/Systems/FixtureSystem.Validation.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.Components.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.Queries.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.GridSubsteps.cs",
    # Reconcile duplicate joint instances after PVS re-entry; joint state/wire fields stay unchanged.
    "Robust.Shared/Physics/Systems/SharedJointSystem.cs",
    "Robust.Shared.IntegrationTests/Physics/GridMotionSubstepTests.cs",
    "Robust.Client/UserInterface/UserInterfaceManager.Scaling.cs",
    "Robust.Client.Tests/UserInterface/UIScaleTest.cs",
    "Robust.Shared/Physics/Events/InvalidPhysicsFixtureEvent.cs",
    "Robust.Shared.IntegrationTests/Physics/InvalidFixtureTests.cs",
    "Robust.Shared/GameObjects/Systems/SharedPointLightSystem.cs",
    "Robust.Shared/GameStates/ChunkEntitySystem.cs",
    "Robust.Shared/Serialization/Manager/SerializationManager.Reading.cs",
    "Robust.Shared/Serialization/Manager/SerializationManager.SerializerProvider.cs",
    "Robust.Shared/Serialization/Manager/SerializationManager.cs",
    "Robust.Shared/Serialization/TypeSerializers/Implementations/EntProtoIdSerializer.cs",
    "Robust.Shared/Toolshed/ReflectionExtensions.cs",
    "Robust.Shared.IntegrationTests/Serialization/SerializationTests/GeneratedDefinitionReadingTests.cs",
    # Fork CI targets main and checks out the engine under test alongside content.
    ".github/workflows/build-all-configurations.yml",
    ".github/workflows/build-test.yml",
    ".github/workflows/codeql.yml",
    ".github/workflows/test-content.yml",
    ".github/workflows/test-template-singleplayer.yml",
    ".github/workflows/test-template.yml",
    # Reviewed DeepLagoon transport integration and its dependency update workflow.
    ".github/workflows/update-lidgren.yml",
    ".gitmodules",
    "Lidgren.Network/CursedHorrorsBeyondOurWildestImagination.cs",
    "Lidgren.Network/Lidgren.Network",
    "Robust.Shared/CVars.cs",
    "Robust.Shared/Network/NetManager.cs",
    # Bounded server queues, async approval ownership and per-channel encryption accounting.
    "Robust.Shared/Network/NetManager.Send.cs",
    "Robust.Shared/Network/NetManager.NetChannel.cs",
    # Bounded server-only relay admission rules; no wire or authentication changes.
    "Robust.Shared/Network/NetManager.RelayConnectionLimits.cs",
    "Robust.Shared.Tests/Networking/RelayConnectionLimitsTest.cs",
    "Robust.Shared.Tests/Networking/RelayConnectionLimitsSocketTest.cs",
    "docs/Relay Connection Limits.md",
    "Robust.Shared.IntegrationTests/Networking/SendBackpressureTests.cs",
    "Robust.Shared.IntegrationTests/Robust.Shared.IntegrationTests.csproj",
    # Reliable enqueueing is not an acknowledgement of an applied PVS state.
    "Robust.Server/GameStates/PvsSystem.Send.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsReliableAckTest.cs",
    # Pace the initial reliable snapshot until a real client ACK; server-only scheduling.
    "Robust.Server/GameStates/PvsData.cs",
    "Robust.Server/GameStates/PvsSystem.Serialize.cs",
    # Preserve PVS entry budgets across ticks deferred by transport backpressure.
    "Robust.Server/GameStates/PvsSystem.Session.cs",
    "Robust.Server/GameStates/PvsSystem.ToSendSet.cs",
    "Robust.Server.IntegrationTests/GameStates/InitialStateBacklogTest.cs",
    # Server-only tick/PVS timing; no client, wire format or scheduling changes.
    "Robust.Server/BaseServer.cs",
    "Robust.Server/GameStates/PvsSystem.cs",
    "Robust.Server/GameStates/ServerGameStateManager.cs",
    "Robust.Server/ServerIoC.cs",
    "Robust.Server/ServerTickTiming.cs",
    "Robust.Server.Testing/RobustServerSimulation.cs",
    "Robust.Server.IntegrationTests/GameStates/ServerTickTimingTest.cs",
    # Opt-in server diagnostics for YAML loads and procedural entity spawns.
    "Robust.Shared/EntitySerialization/MapLoadTimings.cs",
    "Robust.Shared/EntitySerialization/Options.cs",
    "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.Load.cs",
    "Robust.Shared/GameObjects/EntityManager.Spawn.cs",
    "Robust.Shared/GameObjects/EntitySpawnTimings.cs",
    "Robust.Shared/GameObjects/IEntityManager.Spawn.cs",
    # Reject entity messages until the server session is ready and after it is replaced.
    "Robust.Server/GameObjects/ServerEntityManager.cs",
    "Robust.Server.IntegrationTests/GameObjects/ServerEntityNetworkManagerTest.cs",
    # Deduplicate grid deletions in the existing delta format.
    "Robust.Shared/GameObjects/Systems/SharedMapSystem.Grid.cs",
    "Robust.Shared.IntegrationTests/Map/GridSplit_Tests.cs",
    # Complete grid-split bookkeeping even when a server-side listener throws.
    "Robust.Server/Physics/GridFixtureSystem.cs",
    # Ordered ECS dispatch and prototype component copying keep their public contracts.
    "Robust.Shared/GameObjects/EntityEventBus.Directed.cs",
    "Robust.Shared/GameObjects/EntityEventBus.Ordering.cs",
    "Robust.Shared/Serialization/Manager/SerializationManager.Copying.cs",
    "Robust.Shared.IntegrationTests/GameObjects/EntityEventBusTests.OrderedEvents.cs",
    "Robust.Shared.IntegrationTests/GameObjects/EntityManagerCopyTests.cs",
    # Grid lookup, collision broadphase, and solver changes use the existing synchronized fields.
    "Robust.Shared/GameObjects/Systems/EntityLookupSystem.PreparedFixtureMoves.cs",
    "Robust.Shared/GameObjects/Systems/EntityLookupSystem.cs",
    "Robust.Shared/GameObjects/Systems/SharedGridTraversalSystem.cs",
    "Robust.Shared/GameObjects/Systems/SharedMapSystem.Grid.Queries.cs",
    "Robust.Shared/GameObjects/Systems/SharedTransformSystem.Component.cs",
    "Robust.Shared/Map/Components/GridTreeComponent.cs",
    "Robust.Shared/Map/Components/MapGridComponent.cs",
    "Robust.Shared/Physics/B2DynamicTree.cs",
    "Robust.Shared/Physics/BroadPhase/DynamicTreeBroadPhase.cs",
    "Robust.Shared/Physics/Components/PhysicsComponent.Physics.cs",
    "Robust.Shared/Physics/Dynamics/Contacts/Contact.cs",
    "Robust.Shared/Physics/Systems/SharedBroadphaseSystem.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.Contacts.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.LocalSubsteps.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.Solver.cs",
    "Robust.Shared.IntegrationTests/Physics/Broadphase_Test.cs",
    "Robust.Shared.IntegrationTests/Physics/PreparedBodyMoveTests.cs",
    "Robust.Shared.IntegrationTests/TransformTests/GridTraversalTest.cs",
    "Robust.Shared.Tests/Physics/B2DynamicTree_Test.cs",
    # Test-only transport-pressure injection; not part of shipped client/server modules.
    "Robust.UnitTesting/RobustIntegrationTest.NetManager.cs",
    "Robust.UnitTesting/Pool/TestPair.Recycle.cs",
    # Return temporary lone-island collections to their existing pools.
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.Island.cs",
    "Robust.Shared.IntegrationTests/Physics/IslandAllocationTests.cs",
    # Server-only attribution for console spawns and successful VV edits; no wire/client changes.
    "Robust.Server/Console/Commands/AddComponentCommand.cs",
    "Robust.Server/Console/Commands/RemoveComponentCommand.cs",
    "Robust.Server/Console/IServerConsoleHost.cs",
    "Robust.Server/Console/ServerConsoleHost.cs",
    "Robust.Server/ViewVariables/ServerViewVariablesManager.cs",
    "Robust.Server/ViewVariables/ViewVariablesSession.cs",
    "Robust.Server/ViewVariables/ViewVariablesModifiedEvent.cs",
    "Robust.Server.IntegrationTests/ViewVariables/ViewVariablesModificationTest.cs",
    # Reviewed opt-in tick/ECS/PVS diagnostics; existing wire and authentication contracts.
    "Robust.Server/BaseServer.Performance.cs",
    # Reviewed opt-in server memory counters/captures and offline analysis tools.
    # These add no client messages, authentication fields, or module-loading rules.
    "Robust.Server/BaseServer.Memory.cs",
    "Robust.Server/Console/Commands/MemoryDiagnosticsCommand.cs",
    "Robust.Server/Diagnostics/MemoryDiagnosticCounters.cs",
    "Robust.Server/Diagnostics/ServerMemoryDiagnostics.Capture.cs",
    "Robust.Server/Diagnostics/ServerMemoryDiagnostics.cs",
    "Robust.Server/GameStates/PvsSystem.Memory.cs",
    "Robust.UnitTesting/Server/MemoryDiagnosticsTest.cs",
    "Tools/Diagnostics/README.md",
    "Tools/Diagnostics/analyze-memory.py",
    "Tools/Diagnostics/dotnet-tools.json",
    "Tools/Diagnostics/test_analyze_memory.py",
    # Local audio-source ownership fixes; serialized audio state and wire fields are unchanged.
    "Robust.Client/Audio/AudioSystem.Limits.cs",
    "Robust.Client/Audio/AudioSystem.cs",
    "Robust.UnitTesting/Client/Audio/AudioConcurrencyTest.cs",
    "Robust.Server/ServerTickTiming.Diagnostics.cs",
    "Robust.Server/ServerTickTiming.Network.cs",
    "Robust.Server/ServerTickTiming.PvsTransport.cs",
    "Robust.Shared.IntegrationTests/Networking/PacketDrainBudgetTest.cs",
    "Robust.Shared.IntegrationTests/Networking/StateSendAdmissionTest.cs",
    "Robust.Server/ServerTickTiming.Performance.cs",
    "Robust.Server/ServerTickTiming.PerformanceOutput.cs",
    "Robust.Server/ServerTickTiming.PvsPerformance.cs",
    "Robust.Server/GameStates/PvsOverrideSystem.cs",
    "Robust.Server/GameStates/PvsSystem.GetStates.cs",
    "Robust.Server/GameStates/PvsSystem.Overrides.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsSystemTests.cs",
    "Robust.Server.IntegrationTests/GameStates/ServerPerformanceLoggingTest.cs",
    # Reviewed ECS lookups and deferred-removal fixes; no serialized state or wire changes.
    "Robust.Shared/GameObjects/EntityManager.Components.cs",
    "Robust.Shared/Utility/UniqueIndexHkm.cs",
    "Robust.Shared.IntegrationTests/GameObjects/EntityManager_Components_Tests.cs",
    "Robust.Shared/GameObjects/EntityManager.cs",
    "Robust.Shared/GameObjects/EntitySystemManager.cs",
    "Robust.Shared/Physics/Controllers/VirtualController.cs",
    "Robust.Shared/Spawners/SharedTimedDespawnSystem.cs",
    "Robust.Shared/Spawners/TimedDespawnComponent.cs",
    "docs/Server Performance Logging.md",
    # Reviewed sparse writer cache/preparation and incremental map loading; native formats retained.
    "Robust.Shared/Serialization/Manager/SerializationManager.WriterPreparation.cs",
    "Robust.Shared/Serialization/Manager/SerializationManager.Writing.cs",
    "Robust.Shared/EntitySerialization/EntitySerializer.cs",
    "Robust.Shared/EntitySerialization/EntitySerializer.Incremental.cs",
    "Robust.Shared.IntegrationTests/Serialization/IncrementalEntityWriterTests.cs",
    "Robust.Shared/EntitySerialization/EntityDeserializer.cs",
    "Robust.Shared/EntitySerialization/EntityDeserializer.Incremental.cs",
    # Opt-in live snapshot loading preserves saved timer epochs while yielding between entities.
    "Robust.Shared/Serialization/TypeSerializers/Implementations/Custom/TimeOffsetSerializer.cs",
    "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.Incremental.cs",
    "Robust.Shared/GameObjects/Systems/SharedMapSystem.MapInit.cs",
    "Robust.Shared/GameObjects/Systems/EntityLookupSystem.ComponentQueries.cs",
    "Robust.Shared.IntegrationTests/Serialization/CompactSerializerProviderTest.cs",
    "Robust.Shared.IntegrationTests/Serialization/WriterPreparationTest.cs",
    "Robust.Shared.IntegrationTests/Physics/PhysicsReplicationHotfixTests.cs",
    "Robust.Shared.IntegrationTests/Physics/TypedLookupMapTests.cs",
    # Reviewed PVS scheduling/deletion isolation and CEF resource lifetime; no loader/trust changes.
    "Robust.Client.WebView/Cef/BrowserLifetime.cs",
    "Robust.Client.WebView/Cef/ImageBuffer.cs",
    "Robust.Client.WebView/Cef/RobustCefClient.cs",
    "Robust.Client.WebView/Cef/WebViewGeometry.cs",
    "Robust.Client.WebView/Cef/WebViewManagerCef.BrowserWindow.cs",
    "Robust.Client.WebView/Cef/WebViewManagerCef.Control.cs",
    "Robust.Client.WebView/Cef/WebViewManagerCef.cs",
    "Robust.Client.WebView/Properties/AssemblyInfo.cs",
    "Robust.Client.WebView.Tests/BrowserLifetimeTests.cs",
    "Robust.Client.WebView.Tests/ClosingRenderHandlerTests.cs",
    "Robust.Client.WebView.Tests/ImageBufferTests.cs",
    "Robust.Client.WebView.Tests/Robust.Client.WebView.Tests.csproj",
    "Robust.Server/GameStates/PvsDeletionHistory.cs",
    "Robust.Server/GameStates/PvsSystem.Chunks.cs",
    "Robust.Server/GameStates/PvsSystem.Entity.cs",
    "Robust.Server/GameStates/PvsSystem.Session.cs",
    "Robust.Server/GameStates/PvsSystem.ToSendSet.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsDeletionHistoryTests.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsDeletionIsolationTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsEntryByteBudgetTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsSnapshotRetryTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsViewerDataTests.cs",
    "Robust.Shared/Physics/Systems/GridFixtureBoundsCache.cs",
    "Robust.Server.IntegrationTests/Physics/GridFixtureBoundsCacheTests.cs",
    "RobustToolbox.slnx",

    # Reviewed pooling, bus-local indices and incremental map loading; no wire or trust changes.
    'Robust.Benchmarks/Networking/PvsComponentPoolBenchmark.cs',
    'Robust.Server.IntegrationTests/Robust.Server.IntegrationTests.csproj',
    'Robust.Server/GameStates/PvsChunk.cs',
    'Robust.Server/GameStates/PvsComponentChangePool.cs',
    'Robust.Server/GameStates/PvsStateSizeCounter.cs',
    'Robust.Server/GameStates/PvsSystem.Dirty.cs',
    'Robust.Server/GameStates/PvsSystem.Pooling.cs',
    'Robust.Shared.IntegrationTests/GameObjects/EntityEventBusTests.CompactEventIndices.cs',
    'Robust.Shared.IntegrationTests/GameState/DeferredInitializationNetworkingTests.cs',
    'Robust.Shared.IntegrationTests/GameState/MemoryStreamPoolRetentionTests.cs',
    'Robust.Shared.IntegrationTests/GameState/PvsChunkFailureRetentionTests.cs',
    'Robust.Shared.IntegrationTests/GameState/PvsStatePreparationProfileTests.cs',
    'Robust.Shared.IntegrationTests/GameState/PvsStateSizeCounterTests.cs',
    'Robust.Shared.IntegrationTests/Physics/BroadphaseQueryTransformCacheTests.cs',
    'Robust.Shared.IntegrationTests/Physics/CrossBroadphaseContactCacheTests.cs',
    'Robust.Shared.IntegrationTests/Physics/MovingGridSleepTests.cs',
    'Robust.Shared.IntegrationTests/Serialization/IncrementalEntityLoadTests.cs',
    'Robust.Shared.IntegrationTests/Threading/ParallelManagerConfigurationTests.cs',
    'Robust.Shared/EntitySerialization/EntitySerializer.Runtime.cs',
    'Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.IncrementalEntity.cs',
    'Robust.Shared/GameObjects/EntityEventBus.Common.cs',
    'Robust.Shared/GameObjects/RobustMemoryManager.cs',
    'Robust.Shared/Threading/ParallelManager.cs',
    # Reviewed ACK/worker scheduling and bounded recipient filters; authorization is per recipient.
    # Delta codecs retain identical bytes, hashes and readers; category traversal retains set semantics.
    "Robust.Server.IntegrationTests/GameStates/ChunkEntitySystemTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsCachedLifecycleTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsComponentCandidateTests.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsDisconnectCleanupTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsStableVisibilityTest.cs",
    "Robust.Server/GameStates/PvsSystem.Ack.cs",
    "Robust.Server/GameStates/PvsSystem.ComponentCandidates.cs",
    # Opt-in, bounded server-side snapshots of recipient-independent native components.
    "Robust.Server/GameStates/PvsSystem.CommonStates.cs",
    "Robust.Server/GameStates/PvsSystem.Leave.cs",
    "Robust.Shared.IntegrationTests/Physics/ContactRegistrationTests.cs",
    "Robust.Shared.IntegrationTests/Physics/LocalHierarchyLookupTests.cs",
    "Robust.Shared.IntegrationTests/Prototypes/PrototypeManagerCategoriesTest.cs",
    "Robust.Shared.Tests/Serialization/NetComponentDeltaWriterTests.cs",
    "Robust.Shared/GameObjects/EntityManager.ComponentDeltas.cs",
    "Robust.Shared/Prototypes/PrototypeManager.Categories.cs",
    "Robust.Shared/Serialization/IRobustSerializer.cs",
    "Robust.Shared/Serialization/NetComponentDeltaStateSerializer.cs",
    "Robust.Shared/Serialization/RobustSerializer.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsComponentCandidateTests.cs",
    # Reviewed per-recipient deferred-update ACK baselines and lifecycle cleanup.
    # Scheduling is opt-in; serialized state layouts and client readers are unchanged.
    "Robust.Server/GameStates/PvsSystem.UpdateBudget.cs",
    "Robust.Server/GameStates/PvsSystem.DataStorage.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsUpdateBudgetTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsAckSchedulingTest.cs",
    # Server-only isolated-body dormancy and existing native delta-field indices.
    "Robust.Shared.IntegrationTests/Physics/PhysicsDormancyTests.cs",
    "Robust.Shared.IntegrationTests/GameState/NativeDirtyFieldMaskTests.cs",
    # The preload opt-out is limited to ClydeHeadless with preloading disabled.
    "Robust.Client/ResourceManagement/ResourceCache.Preload.cs",
    "Robust.Shared.IntegrationTests/ContentPack/HeadlessTexturePreloadTests.cs",
    "Robust.Shared.IntegrationTests/Testing/EngineTestErrorLogFails.cs",
})

# Reviewed in cb6fed23842de455619a22988da117a571265667: byte-identical PVS
# payload buffering/counting, independent tile snapshots and broadphase refits.
# Existing client readers, wire layouts and sandbox/trust checks are unchanged.
REVIEWED_ENGINE_PATHS = REVIEWED_ENGINE_PATHS | frozenset({
    "Robust.Server/GameStates/PvsNetComponentSetPool.cs",
    "Robust.Server/GameStates/PvsWriteBuffer.cs",
    "Robust.Shared.IntegrationTests/GameState/MapChunkSnapshotTests.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsComponentChangePoolTests.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsCrossAckStateTests.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsNetComponentSetPoolTests.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsOverrideParentCacheTests.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsStringSizeCounterTests.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsWriteBufferTests.cs",
    "Robust.Shared.IntegrationTests/Physics/DynamicTreeRefitTests.cs",
    "Robust.Shared/Map/MapChunk.cs",
    "Robust.Shared/Physics/DynamicTree.cs",
    "Robust.Shared/Serialization/ISerializationByteCounter.cs",
    "Robust.Shared/Serialization/RobustMappedStringSerializer.MappedStringDict.cs",
    # Reviewed c9325533 runtime-region/map loading and closed-graph joint restoration.
    # Native YAML schemas and network state readers remain unchanged.
    "Robust.Shared/EntitySerialization/EntitySerializer.MapAlias.cs",
    "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.IncrementalMap.cs",
    "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.IncrementalRegion.cs",
    "Robust.Shared/Physics/Systems/SharedJointSystem.MapTransfer.cs",
    # Server-only stationary-grid contact bookkeeping; clients retain normal prediction.
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.StaticGridContacts.cs",
    "Robust.Shared.IntegrationTests/Physics/StaticGridContactSleepTests.cs",
    # Recover complete legacy YAML fixture layouts without changing geometry or wire types.
    "Robust.Shared/Physics/FixtureSerializer.cs",
    "Robust.Shared.IntegrationTests/Serialization/LegacyFixtureShapeTests.cs",
    "Robust.Shared.IntegrationTests/EntitySerialization/LegacyFixtureShapeGridTests.cs",
    "Robust.Shared.IntegrationTests/GameObjects/EntityEventBusTests.PrototypeCapacity.cs",
    # Reviewed through 25ff6a69d: server PVS storage and opt-in event timing.
    # The shared event bus retains its normal dispatch path and wire types.
    "Robust.Server.IntegrationTests/GameObjects/EntityNetDiagnosticsTest.cs",
    "Robust.Server.IntegrationTests/GameObjects/EntityNetProfileTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsMemoryCycleTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsMemoryPhasesTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsReusedIndexAckTest.cs",
    "Robust.Server/GameObjects/EntityNetDiagnostics.cs",
    "Robust.Server/GameStates/PvsSessionMemory.cs",
    "Robust.Server/Replays/ReplayRecordingManager.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsSendWorkersTests.cs",
    "Robust.Shared/GameObjects/EntityEventBus.Broadcast.cs",
    "Robust.Shared/GameObjects/EventBusExt.cs",
    # 299.1.0 regressions and server-side paired grid queries with stable traversal order.
    "Robust.Shared.IntegrationTests/GameObjects/EntityEventBusTests.Move.cs",
    "Robust.Shared.IntegrationTests/Physics/Fixtures_Test.cs",
    "Robust.Shared.IntegrationTests/Physics/AwakeBodyLifecycleTests.cs",
    "Robust.Shared/Physics/Systems/SharedBroadphaseSystem.GridContacts.cs",
    "Robust.Shared.IntegrationTests/Physics/MovedGridContactsTests.cs",
    # Opt-in physics timing and standalone profiling fixtures.
    "Robust.Shared.IntegrationTests/Physics/FixtureMoveProfileTests.cs",
    "Robust.Shared/Physics/Systems/SharedPhysicsSystem.ContactDiagnostics.cs",
    "Tools/PhysicsProfileRunner/PhysicsProfileRunner.csproj",
    "Tools/PhysicsProfileRunner/Program.cs",
    # b7aefefcb pages grids server-side using the existing full and delta component states.
    "Robust.Server/GameStates/PvsSystem.GridBudget.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsGridBudgetTest.cs",
    # 53a9aedfc preallocates component storage and adds server stream pooling and opt-in GC settings.
    "Robust.Shared/Prototypes/EntityPrototype.cs",
    "Robust.Shared/Prototypes/EntitySpawnPlan.cs",
    "Robust.Server/Robust.Server.csproj",
    # Reuse native position deltas only when valid for the recipient's ACK baseline.
    "Robust.Server/GameStates/PvsSystem.PositionDeltas.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsDelayedAckTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsExplicitResetRetryTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsFragmentLossTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsPositionDeltaTest.cs",
    "Robust.Server.IntegrationTests/GameStates/PvsRecoveryTest.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsMovingGridTests.cs",
    "Robust.Shared.IntegrationTests/Networking/FragmentPacingConfigurationTest.cs",
    "Robust.Server.IntegrationTests/Upload/NetworkResourceDistributionTest.cs",
})

# Explicit local development only; never accepted as release metadata.
REVIEWED_DEVELOPMENT_ENGINE_PATHS = frozenset({
    # Local MoveEvent dispatch and regression tests. Transform state and event schema are unchanged.
    "Robust.Shared/GameObjects/Components/Transform/TransformComponent.cs",
    "Robust.Shared/GameObjects/Systems/SharedTransformSystem.cs",
    # Independent row-major grid tile snapshots, same tile fields and wire ordering.
    "Robust.Shared/Map/MapChunk.cs",
    "Robust.Shared/GameObjects/Systems/SharedMapSystem.Grid.cs",
    "Robust.Shared.IntegrationTests/GameState/MapChunkSnapshotTests.cs",
    # Internal count-only string payload shortcut; native headers and real payload writers unchanged.
    "Robust.Shared/Serialization/ISerializationByteCounter.cs",
    "Robust.Shared/Serialization/RobustMappedStringSerializer.MappedStringDict.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsStringSizeCounterTests.cs",
    # Bounded empty server-side component-ID storage; no states, ACK or authorization cached.
    "Robust.Server/GameStates/PvsNetComponentSetPool.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsNetComponentSetPoolTests.cs",
    # Server-only batching of native codec writes; identical payload bytes and ACK rules.
    "Robust.Server/GameStates/PvsWriteBuffer.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsWriteBufferTests.cs",
    # Local regression for native cross-ACK state identity; no shipped API or wire change.
    "Robust.Shared.IntegrationTests/GameState/PvsCrossAckStateTests.cs",
    # Exact in-branch refitting, equivalent to the existing fixture broadphase path.
    # No widened bounds, changed contacts, client protocol or trust changes.
    "Robust.Shared/Physics/DynamicTree.cs",
    "Robust.Shared.IntegrationTests/Physics/DynamicTreeRefitTests.cs",
    # Test-only global override parent ordering; no shipped API or wire changes.
    "Robust.Shared.IntegrationTests/GameState/PvsOverrideParentCacheTests.cs",
    # Bound PVS worker queues without dropping work; release session references after disconnection.
    "Robust.Server/GameStates/PvsSystem.Chunks.cs",
    # Read-only broadphase query transform reuse, discarded before contact callbacks.
    "Robust.Shared/Physics/Systems/SharedBroadphaseSystem.cs",
    "Robust.Shared.IntegrationTests/Physics/BroadphaseQueryTransformCacheTests.cs",
    # Byte counting only; emitted data and PVS budgets stay unchanged.
    "Robust.Server/GameStates/PvsStateSizeCounter.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsStateSizeCounterTests.cs",
    # The transport regression fixture directly uses Lidgren types.
    "Robust.Server.IntegrationTests/Robust.Server.IntegrationTests.csproj",
    # Private bus-local event IDs preserve dispatch and remove per-entity Type references.
    "Robust.Shared/GameObjects/EntityEventBus.Common.cs",
    "Robust.Shared/GameObjects/EntityEventBus.Directed.cs",
    "Robust.Shared/GameObjects/EntityEventBus.Ordering.cs",
    "Robust.Shared.IntegrationTests/GameObjects/EntityEventBusTests.CompactEventIndices.cs",
    # Select CPU parallelism without changing the process-wide ThreadPool limits.
    "Robust.Shared/Threading/ParallelManager.cs",
    "Robust.Shared.IntegrationTests/Threading/ParallelManagerConfigurationTests.cs",
    # Bound idle serialization buffers and expose scalar pool counters.
    "Robust.Shared/GameObjects/RobustMemoryManager.cs",
    "Robust.Shared.IntegrationTests/GameState/MemoryStreamPoolRetentionTests.cs",
    "Robust.Server/GameStates/PvsChunk.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsChunkFailureRetentionTests.cs",
    # Local contact-transform memoization and empty worker-local PVS list storage.
    # No states are cached, and no wire/visibility/ACK, loader or trust rules change.
    "Robust.Server/GameStates/PvsComponentChangePool.cs",
    "Robust.Server/GameStates/PvsSystem.Pooling.cs",
    "Robust.Shared.IntegrationTests/Physics/CrossBroadphaseContactCacheTests.cs",
    "Robust.Shared.IntegrationTests/Physics/MovingGridSleepTests.cs",
    "Robust.Benchmarks/Networking/PvsComponentPoolBenchmark.cs",
    "Robust.Shared.IntegrationTests/GameState/PvsStatePreparationProfileTests.cs",
    # Bounded server-side empty-list reuse; no client or wire-contract changes.
    "Robust.Shared.IntegrationTests/GameState/PvsComponentChangePoolTests.cs",
    # Native single-entity incremental staging; no client API dependency or trust changes.
    "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.IncrementalEntity.cs",
    "Robust.Shared/EntitySerialization/EntitySerializer.Runtime.cs",
    "Robust.Shared.IntegrationTests/Serialization/IncrementalEntityLoadTests.cs",
    # Deferred ECS allocations become network-visible only after initialization.
    # Server scheduling and regression tests only; no wire, client or loader changes.
    "Robust.Server/GameStates/PvsSystem.Dirty.cs",
    "Robust.Shared.IntegrationTests/GameState/DeferredInitializationNetworkingTests.cs",
    "Robust.Client/Audio/AudioSystem.cs",
    "Robust.Client/Audio/AudioSystem.Limits.cs",
    "Robust.Server/BaseServer.Memory.cs",
    "Robust.Server/Console/Commands/MemoryDiagnosticsCommand.cs",
    "Robust.Server/Diagnostics/MemoryDiagnosticCounters.cs",
    "Robust.Server/Diagnostics/ServerMemoryDiagnostics.Capture.cs",
    "Robust.Server/Diagnostics/ServerMemoryDiagnostics.cs",
    "Robust.Server/GameStates/PvsSystem.Memory.cs",
    "Robust.UnitTesting/Client/Audio/AudioConcurrencyTest.cs",
    "Robust.UnitTesting/Server/MemoryDiagnosticsTest.cs",
    "Tools/Diagnostics/README.md",
    "Tools/Diagnostics/analyze-memory.py",
    "Tools/Diagnostics/dotnet-tools.json",
    "Tools/Diagnostics/test_analyze_memory.py",
})


class CompatibilityError(RuntimeError):
    pass


def find_git() -> str:
    executable = shutil.which("git")
    if executable:
        return executable
    # Editor tasks may inherit a PATH without Git even when Git for Windows is installed.
    if sys.platform == "win32":
        locations = (
            ("ProgramW6432", "Git/cmd/git.exe"),
            ("ProgramFiles", "Git/cmd/git.exe"),
            ("ProgramFiles(x86)", "Git/cmd/git.exe"),
            ("LocalAppData", "Programs/Git/cmd/git.exe"),
        )
        for variable, relative in locations:
            directory = os.environ.get(variable)
            if directory:
                candidate = Path(directory) / relative
                if candidate.is_file():
                    return str(candidate)
    raise CompatibilityError("Git was not found. Install Git or add its cmd directory to PATH, then restart the editor")


def _git(root: Path, *args: str) -> str:
    command = [find_git(), "-c", f"safe.directory={root.as_posix()}", "-C", str(root), *args]
    try:
        result = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace", check=False)
    except OSError as exc:
        raise CompatibilityError(f"Cannot start Git ({command[0]}): {exc}") from exc
    if result.returncode:
        raise CompatibilityError(f"Cannot verify engine source: git {' '.join(args[:2])} failed: " +
                                 (result.stderr.strip() or f"exit code {result.returncode}"))
    return result.stdout.strip()


def read_contract(root: Path) -> dict:
    try:
        contract = json.loads((root / "ENGINE-COMPATIBILITY.json").read_text(encoding="utf-8"))
        if contract["schema_version"] != 2:
            raise ValueError("unsupported schema")
        if set(contract) != {"schema_version", "official_engine_version"}:
            raise ValueError("contract must declare only the official engine version")
        if not re.fullmatch(r"\d+\.\d+\.\d+", contract["official_engine_version"]):
            raise ValueError("official engine version must be exact")
        return contract
    except (OSError, ValueError, KeyError, TypeError) as exc:
        raise CompatibilityError(f"Invalid ENGINE-COMPATIBILITY.json: {exc}") from exc


def check(root: Path = ROOT, *, allow_stock: bool = False, development_engine: Path | None = None) -> dict:
    root = root.resolve()
    engine = development_engine.resolve() if development_engine is not None else root / "RobustToolbox"
    if development_engine is not None and allow_stock:
        raise CompatibilityError("Development engine cannot be stock validation")
    contract = read_contract(root)
    if development_engine is None and _git(engine, "status", "--porcelain", "--untracked-files=all", "--ignore-submodules=none"):
        raise CompatibilityError("Engine checkout or its dependencies have uncommitted changes")
    release = "refs/tags/v" + contract["official_engine_version"]
    revision = [] if development_engine is not None else ["HEAD"]
    changed = set(filter(None, _git(engine, "diff", "--no-ext-diff", "--no-textconv", "--name-only", release, *revision, "--").splitlines()))
    reviewed = REVIEWED_ENGINE_PATHS
    if development_engine is not None:
        changed.update(filter(None, _git(engine, "ls-files", "--others", "--exclude-standard").splitlines()))
        if _git(engine, "submodule", "foreach", "--quiet", "--recursive", "git status --porcelain --untracked-files=all"):
            raise CompatibilityError("Development engine dependencies must remain clean")
        reviewed = reviewed | REVIEWED_DEVELOPMENT_ENGINE_PATHS
    unexpected = {path for path in changed - reviewed if not _reviewed_source(engine, path)}
    if unexpected:
        raise CompatibilityError("Unreviewed engine changes relative to the official client baseline: " +
                                 ", ".join(sorted(unexpected)))
    if allow_stock and changed:
        raise CompatibilityError("Stock validation requires unmodified official release source")
    try:
        version = ET.parse(engine / "MSBuild/Robust.Engine.Version.props").findtext("./PropertyGroup/Version")
    except (OSError, ET.ParseError) as exc:
        raise CompatibilityError("Cannot read the engine version") from exc
    if version != contract["official_engine_version"]:
        raise CompatibilityError(f"Engine version {version!r} is not official {contract['official_engine_version']}")
    for name in ("DeepLagoon.Network.targets", "DeepLagoon.WebView.targets", "DeepLagoon.FuzzySearch.targets"):
        if (root / "MSBuild" / name).exists():
            raise CompatibilityError(f"Station must not patch engine implementations: {name}")
    forbidden = re.compile(r"\b(WebViewJson|ReadPostBody|SetSubImageBottomUp)\b")
    for path in (root / "Content.Client").rglob("*.cs"):
        if any(part in ("bin", "obj") for part in path.relative_to(root).parts):
            continue
        if forbidden.search(path.read_text(encoding="utf-8-sig")):
            raise CompatibilityError(f"Fork-only client API reference: {path.relative_to(root)}")
    return {
        "schema_version": 2,
        "engine_version": contract["official_engine_version"],
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=ROOT)
    parser.add_argument("--allow-stock", action="store_true", help="CI-only validation against unmodified official release source")
    parser.add_argument("--metadata-output", type=Path)
    parser.add_argument("--development-engine", type=Path, help="Explicit local source tree; checks tracked AND untracked changes, cannot produce release metadata")
    args = parser.parse_args()
    try:
        if args.allow_stock and args.metadata_output:
            raise CompatibilityError("Stock validation cannot produce release metadata")
        if args.development_engine is not None and args.metadata_output:
            raise CompatibilityError("Development engine cannot produce release metadata")
        metadata = check(args.root, allow_stock=args.allow_stock, development_engine=args.development_engine)
        if args.metadata_output:
            args.metadata_output.parent.mkdir(parents=True, exist_ok=True)
            args.metadata_output.write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
        mode = "Local development engine checked against official version" if args.development_engine is not None else "Official engine compatibility"
        print(f"{mode}: {metadata['engine_version']}")
        return 0
    except CompatibilityError as exc:
        print(f"Engine compatibility check failed: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
