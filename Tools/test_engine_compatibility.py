import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import check_engine_compatibility as gate


class GitDependencyTests(unittest.TestCase):
    def test_git_on_path_takes_precedence(self):
        with patch.object(gate.shutil, "which", return_value="custom/git"):
            self.assertEqual("custom/git", gate.find_git())

    def test_windows_install_is_found_without_path(self):
        for variable, relative in (("ProgramFiles", "Git/cmd/git.exe"),
                                   ("LocalAppData", "Programs/Git/cmd/git.exe")):
            with self.subTest(variable=variable), tempfile.TemporaryDirectory() as directory:
                executable = Path(directory) / relative
                executable.parent.mkdir(parents=True)
                executable.touch()
                with patch.object(gate.shutil, "which", return_value=None), \
                        patch.object(gate.sys, "platform", "win32"), \
                        patch.dict(os.environ, {variable: directory}, clear=True):
                    self.assertEqual(str(executable), gate.find_git())

    def test_missing_git_fails_closed_with_actionable_message(self):
        with patch.object(gate.shutil, "which", return_value=None), \
                patch.dict(os.environ, {}, clear=True), \
                self.assertRaisesRegex(gate.CompatibilityError, "Git was not found"):
            gate._git(Path("."), "rev-parse", "HEAD")

    def test_git_start_failure_is_reported(self):
        with patch.object(gate, "find_git", return_value="git"), \
                patch.object(gate.subprocess, "run", side_effect=FileNotFoundError("missing executable")), \
                self.assertRaisesRegex(gate.CompatibilityError, "Cannot start Git.*missing executable"):
            gate._git(Path("."), "rev-parse", "HEAD")

    def test_git_error_preserves_the_diagnostic(self):
        result = subprocess.CompletedProcess([], 128, "", "fatal: bad revision\n")
        with patch.object(gate, "find_git", return_value="git"), \
                patch.object(gate.subprocess, "run", return_value=result), \
                self.assertRaisesRegex(gate.CompatibilityError, "fatal: bad revision"):
            gate._git(Path("."), "rev-parse", "HEAD")


class EngineCompatibilityTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.contract = gate.read_contract(gate.ROOT)
        self.engine = self.root / "RobustToolbox"
        (self.engine / "MSBuild").mkdir(parents=True)
        (self.root / "MSBuild").mkdir()
        (self.root / "Content.Client").mkdir()
        self.version = self.engine / "MSBuild/Robust.Engine.Version.props"
        self.version.write_text("<Project><PropertyGroup><Version>" + self.contract["official_engine_version"] +
                                "</Version></PropertyGroup></Project>")
        self.save_contract()
        self.dirty = ""
        self.untracked = ""
        self.dependency_dirty = ""
        self.changed = ["Robust.Shared/Physics/Systems/FixtureSystem.cs"]
        self.mock = patch.object(gate, "_git", self.git)
        self.mock.start()
        self.addCleanup(self.mock.stop)

    def save_contract(self):
        (self.root / "ENGINE-COMPATIBILITY.json").write_text(json.dumps(self.contract))

    def git(self, root, *args):
        if args[0] == "status":
            return self.dirty
        if args[0] == "diff":
            self.assertIn("refs/tags/v" + self.contract["official_engine_version"], args)
            return "\n".join(self.changed)
        if args[0] == "ls-files":
            return self.untracked
        if args[0] == "submodule":
            return self.dependency_dirty
        self.fail(f"Unexpected Git request (commit pins must not be used): {args}")

    def test_metadata_depends_only_on_release_version(self):
        self.assertEqual({"schema_version": 2, "engine_version": self.contract["official_engine_version"]},
                         gate.check(self.root))

    def test_other_server_revision_in_same_release_needs_no_contract_change(self):
        first = gate.check(self.root)
        self.changed.append("Robust.Shared/Serialization/Manager/SerializationManager.Reading.cs")
        self.assertEqual(first, gate.check(self.root))

    def test_stock_validation_requires_official_source(self):
        with self.assertRaisesRegex(gate.CompatibilityError, "Stock validation"):
            gate.check(self.root, allow_stock=True)
        self.changed = []
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root, allow_stock=True)["engine_version"])

    def test_modified_or_untracked_engine_is_rejected(self):
        for state in (" M Robust.Client/Graphics/OwnedTexture.cs", "?? Robust.Client/NewApi.cs", " M cefglue"):
            with self.subTest(state=state):
                self.dirty = state
                with self.assertRaisesRegex(gate.CompatibilityError, "uncommitted"):
                    gate.check(self.root)

    def test_explicit_development_source_checks_local_diagnostics(self):
        self.dirty = " M Robust.Server/BaseServer.cs"
        self.changed = ["Robust.Server/BaseServer.cs"]
        self.untracked = "Robust.Server/Diagnostics/ServerMemoryDiagnostics.cs"
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])

    def test_console_guard_requires_content_review(self):
        for path in (
            "Robust.Server/Console/ConGroupController.cs",
            "Robust.Server/Console/IConGroupControllerImplementation.cs",
            "Robust.Shared/Network/Messages/MsgConCmd.cs",
            "Robust.Shared/Network/Messages/MsgConCompletion.cs",
            "Robust.Shared/Toolshed/Syntax/Expression.cs",
            "Robust.Shared/Toolshed/Syntax/ParserContext.cs",
            "Robust.Shared/Toolshed/ToolshedManager.cs",
        ):
            with self.subTest(path=path):
                self.assertIn(path, gate.REVIEWED_SOURCE_SHA256)
                self.assertNotIn(path, gate.REVIEWED_DEVELOPMENT_ENGINE_PATHS)

    def test_reviewed_contact_and_pvs_pool_experiments_are_accepted(self):
        self.changed = [
            "Robust.Server/GameStates/PvsComponentChangePool.cs",
            "Robust.Server/GameStates/PvsSystem.Pooling.cs",
            "Robust.Shared.IntegrationTests/Physics/CrossBroadphaseContactCacheTests.cs",
            "Robust.Shared.IntegrationTests/Physics/MovingGridSleepTests.cs",
            "Robust.Benchmarks/Networking/PvsComponentPoolBenchmark.cs",
            "Robust.Shared.IntegrationTests/GameState/PvsStatePreparationProfileTests.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])
        self.changed.append("Robust.Server/GameStates/UnreviewedPool.cs")
        with self.assertRaisesRegex(gate.CompatibilityError, "Unreviewed"):
            gate.check(self.root, development_engine=self.engine)

    def test_reviewed_pvs_byte_counting_is_accepted(self):
        for path in (
            "Robust.Server/GameStates/PvsStateSizeCounter.cs",
            "Robust.Shared.IntegrationTests/GameState/PvsStateSizeCounterTests.cs",
            "Robust.Server.IntegrationTests/Robust.Server.IntegrationTests.csproj",
        ):
            with self.subTest(path=path):
                self.changed = [path]
                self.assertEqual(self.contract["official_engine_version"],
                                 gate.check(self.root, development_engine=self.engine)["engine_version"])
                self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_memory_stream_pool_changes_are_accepted(self):
        self.changed = [
            "Robust.Shared/GameObjects/EntityEventBus.Common.cs",
            "Robust.Shared/GameObjects/EntityEventBus.Directed.cs",
            "Robust.Shared/GameObjects/EntityEventBus.Ordering.cs",
            "Robust.Shared.IntegrationTests/GameObjects/EntityEventBusTests.CompactEventIndices.cs",
            "Robust.Shared/Threading/ParallelManager.cs",
            "Robust.Shared.IntegrationTests/Threading/ParallelManagerConfigurationTests.cs",
            "Robust.Shared/GameObjects/RobustMemoryManager.cs",
            "Robust.Shared.IntegrationTests/GameState/MemoryStreamPoolRetentionTests.cs",
            "Robust.Server/GameStates/PvsChunk.cs",
            "Robust.Shared.IntegrationTests/GameState/PvsChunkFailureRetentionTests.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_incremental_entity_staging_is_accepted(self):
        for path in (
            "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.IncrementalEntity.cs",
            "Robust.Shared/EntitySerialization/EntitySerializer.Runtime.cs",
            "Robust.Shared.IntegrationTests/Serialization/IncrementalEntityLoadTests.cs",
        ):
            with self.subTest(path=path):
                self.changed = [path]
                self.assertEqual(self.contract["official_engine_version"],
                                 gate.check(self.root, development_engine=self.engine)["engine_version"])
                self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_pvs_ack_and_leave_fast_paths_are_accepted(self):
        self.changed = [
            "Robust.Server/GameStates/PvsSystem.Ack.cs",
            "Robust.Server/GameStates/PvsSystem.Leave.cs",
            "Robust.Server.IntegrationTests/GameStates/PvsCachedLifecycleTest.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_pvs_worker_queue_and_disconnect_cleanup_are_accepted(self):
        self.changed = [
            "Robust.Server/GameStates/PvsSystem.Chunks.cs",
            "Robust.Server.IntegrationTests/GameStates/PvsDisconnectCleanupTest.cs",
            "Robust.Server.IntegrationTests/GameStates/PvsStableVisibilityTest.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_delta_mask_and_category_optimizations_are_accepted(self):
        self.changed = [
            "Robust.Shared/Prototypes/PrototypeManager.Categories.cs",
            "Robust.Shared.IntegrationTests/Prototypes/PrototypeManagerCategoriesTest.cs",
            "Robust.Server.IntegrationTests/GameStates/ChunkEntitySystemTest.cs",
            "Robust.Shared/GameObjects/EntityManager.ComponentDeltas.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_ecs_lookup_and_deferred_removal_are_accepted(self):
        self.changed = [
            "Robust.Shared/GameObjects/EntityManager.Components.cs",
            "Robust.Shared/Utility/UniqueIndexHkm.cs",
            "Robust.Shared.IntegrationTests/GameObjects/EntityManager_Components_Tests.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_delta_writer_optimization_are_accepted(self):
        self.changed = [
            "Robust.Shared/Serialization/NetComponentDeltaStateSerializer.cs",
            "Robust.Shared.Tests/Serialization/NetComponentDeltaWriterTests.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_dry_run_codec_and_local_hierarchy_are_reviewed(self):
        self.changed = [
            "Robust.Shared/Serialization/IRobustSerializer.cs",
            "Robust.Shared/Serialization/RobustSerializer.cs",
            "Robust.Shared.IntegrationTests/Physics/LocalHierarchyLookupTests.cs",
            "Robust.Server/GameStates/PvsSystem.ComponentCandidates.cs",
            "Robust.Server.IntegrationTests/GameStates/PvsComponentCandidateTests.cs",
            "Robust.Shared.IntegrationTests/GameState/PvsComponentCandidateTests.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_contact_regression_fixture_is_reviewed(self):
        self.changed = ["Robust.Shared.IntegrationTests/Physics/ContactRegistrationTests.cs"]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_development_source_rejects_protected_tracked_or_untracked_files(self):
        for tracked in (True, False):
            with self.subTest(tracked=tracked):
                self.changed = ["Robust.Client/Entry.cs"] if tracked else []
                self.untracked = "" if tracked else "Robust.Client/Entry.cs"
                with self.assertRaisesRegex(gate.CompatibilityError, "Unreviewed"):
                    gate.check(self.root, development_engine=self.engine)

    def test_reviewed_legacy_fixture_recovery_is_accepted(self):
        for path in (
            "Robust.Shared/Physics/FixtureSerializer.cs",
            "Robust.Shared.IntegrationTests/Serialization/LegacyFixtureShapeTests.cs",
            "Robust.Shared.IntegrationTests/EntitySerialization/LegacyFixtureShapeGridTests.cs",
        ):
            with self.subTest(path=path):
                self.changed = [path]
                self.assertEqual(self.contract["official_engine_version"],
                                 gate.check(self.root, development_engine=self.engine)["engine_version"])
                self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_development_source_rejects_dirty_dependencies(self):
        self.dependency_dirty = " M NetSerializer.cs"
        with self.assertRaisesRegex(gate.CompatibilityError, "dependencies must remain clean"):
            gate.check(self.root, development_engine=self.engine)

    def test_reviewed_prototype_event_capacity_regression_is_accepted(self):
        self.changed = ["Robust.Shared.IntegrationTests/GameObjects/EntityEventBusTests.PrototypeCapacity.cs"]
        self.assertEqual(self.contract["official_engine_version"],
                         gate.check(self.root, development_engine=self.engine)["engine_version"])
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_runtime_persistence_keeps_wire_and_unknown_paths_blocked(self):
        reviewed = [
            "Robust.Shared/EntitySerialization/EntitySerializer.MapAlias.cs",
            "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.IncrementalMap.cs",
            "Robust.Shared/EntitySerialization/Systems/MapLoaderSystem.IncrementalRegion.cs",
            "Robust.Shared/Physics/Systems/SharedJointSystem.MapTransfer.cs",
            "Robust.Shared/Physics/Systems/SharedPhysicsSystem.StaticGridContacts.cs",
            "Robust.Shared.IntegrationTests/Physics/StaticGridContactSleepTests.cs",
        ]
        self.changed = reviewed
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])
        for forbidden in ("Robust.Shared/Network/Messages/MsgState.cs",
                          "Robust.Shared/Network/Messages/MsgEntity.cs",
                          "Robust.LoaderApi/Loader.cs", "Robust.Shared/Physics/UnsafeShapeReader.cs"):
            with self.subTest(path=forbidden):
                self.changed = reviewed + [forbidden]
                with self.assertRaisesRegex(gate.CompatibilityError, "Unreviewed"):
                    gate.check(self.root)

    def test_development_source_cannot_be_stock_validation(self):
        with self.assertRaisesRegex(gate.CompatibilityError, "cannot be stock"):
            gate.check(self.root, allow_stock=True, development_engine=self.engine)

    def test_development_source_still_requires_official_version(self):
        self.version.write_text("<Project><PropertyGroup><Version>0.0.0</Version></PropertyGroup></Project>")
        with self.assertRaisesRegex(gate.CompatibilityError, "Engine version"):
            gate.check(self.root, development_engine=self.engine)

    def test_development_source_cannot_emit_release_metadata(self):
        output = self.root / "must-not-exist.json"
        with patch.object(gate.sys, "argv", ["check", "--development-engine", str(self.engine),
                                            "--metadata-output", str(output)]):
            self.assertEqual(1, gate.main())
        self.assertFalse(output.exists())

    def test_reviewed_flight_safety_implementation_paths_are_accepted(self):
        self.changed = [
            "Robust.Client/UserInterface/UserInterfaceManager.Scaling.cs",
            "Robust.Client.Tests/UserInterface/UIScaleTest.cs",
            "Robust.Shared/Physics/Systems/SharedPhysicsSystem.cs",
            "Robust.Shared/Physics/Systems/SharedPhysicsSystem.GridSubsteps.cs",
            "Robust.Shared.IntegrationTests/Physics/GridMotionSubstepTests.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])
    def test_bounded_relay_server_policy_and_regressions_are_reviewed(self):
        self.changed = [
            "Lidgren.Network/CursedHorrorsBeyondOurWildestImagination.cs",
            "Lidgren.Network/Lidgren.Network",
            "Robust.Shared/CVars.cs",
            "Robust.Shared/Network/NetManager.cs",
            "Robust.Shared/Network/NetManager.RelayConnectionLimits.cs",
            "Robust.Shared.Tests/Networking/RelayConnectionLimitsTest.cs",
            "Robust.Shared.Tests/Networking/RelayConnectionLimitsSocketTest.cs",
            "docs/Relay Connection Limits.md",
        ]
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_protected_edits_require_the_reviewed_contents(self):
        for path in gate.REVIEWED_SOURCE_SHA256:
            with self.subTest(path=path):
                self.assertNotIn(path, gate.REVIEWED_ENGINE_PATHS)
                self.changed = [path]
                source = self.engine / path
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_text("changed after review")
                with self.assertRaisesRegex(gate.CompatibilityError, "Unreviewed"):
                    gate.check(self.root)
                with self.assertRaisesRegex(gate.CompatibilityError, "Unreviewed"):
                    gate.check(self.root, development_engine=self.engine)

    def test_protected_sources_cannot_be_changed(self):
        for path in ("Robust.Client/Entry.cs", "Robust.Shared/Network/NetManager.ServerAuth.cs", "Robust.LoaderApi",
                     "Robust.Shared/Network/NetManager.ClientConnect.cs", "Robust.Shared/Network/Messages/Handshake/MsgLoginStart.cs",
                     "MSBuild/Robust.Engine.Version.props", "Robust.Client/Sandbox.yml",
                     "Robust.Client/Graphics/Clyde/Windowing/Other.cs", ".github/workflows/build.yml",
                     "Robust.Shared/Serialization/TypeSerializers/Implementations/OtherSerializer.cs"):
            with self.subTest(path=path):
                self.changed = [path]
                with self.assertRaisesRegex(gate.CompatibilityError, "Unreviewed"):
                    gate.check(self.root)

    def test_reviewed_sprite_mouse_and_fork_documentation_are_accepted(self):
        self.changed = [
            ".github/CODEOWNERS", "AGENTS.md", "README.md",
            "Robust.Client/GameObjects/EntitySystems/SpriteSystem.cs",
            "Robust.Client/Graphics/Clyde/Windowing/Sdl3.Event.cs",
            "Robust.Client/Graphics/Clyde/Windowing/Sdl3.RawEvent.cs",
            "Robust.UnitTesting/Client/Graphics/MouseButtonPositionTest.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_reviewed_udp_pvs_and_island_fixes_are_accepted(self):
        self.changed = [
            ".github/workflows/update-lidgren.yml", ".gitmodules",
            "Lidgren.Network/CursedHorrorsBeyondOurWildestImagination.cs",
            "Lidgren.Network/Lidgren.Network", "Robust.Shared/CVars.cs",
            "Robust.Shared/Network/NetManager.cs",
            "Robust.Shared.IntegrationTests/Networking/SendBackpressureTests.cs",
            "Robust.Shared.IntegrationTests/Robust.Shared.IntegrationTests.csproj",
            "Robust.Server/GameStates/PvsSystem.Send.cs",
            "Robust.Server.IntegrationTests/GameStates/PvsReliableAckTest.cs",
            "Robust.Shared/Physics/Systems/SharedPhysicsSystem.Island.cs",
            "Robust.Shared.IntegrationTests/Physics/IslandAllocationTests.cs",
            "Robust.Server.IntegrationTests/Upload/NetworkResourceDistributionTest.cs",
        ]
        self.assertEqual(self.contract["official_engine_version"], gate.check(self.root)["engine_version"])

    def test_contract_does_not_accept_commit_or_blob_pins(self):
        for field in ("engine_commit", "official_engine_commit", "allowed_engine_changes"):
            with self.subTest(field=field):
                self.contract[field] = "a" * 40
                self.save_contract()
                with self.assertRaisesRegex(gate.CompatibilityError, "only the official engine version"):
                    gate.read_contract(self.root)
                del self.contract[field]

    def test_version_mismatch_is_rejected(self):
        self.version.write_text("<Project><PropertyGroup><Version>0.0.0</Version></PropertyGroup></Project>")
        with self.assertRaisesRegex(gate.CompatibilityError, "Engine version"):
            gate.check(self.root)

    def test_missing_release_tag_fails_closed(self):
        with patch.object(gate, "_git", side_effect=gate.CompatibilityError("missing release tag")):
            with self.assertRaisesRegex(gate.CompatibilityError, "missing release tag"):
                gate.check(self.root)

    def test_engine_patch_target_cannot_return_to_station(self):
        (self.root / "MSBuild/DeepLagoon.Network.targets").write_text("<Project/>")
        with self.assertRaisesRegex(gate.CompatibilityError, "must not patch"):
            gate.check(self.root)

    def test_fork_only_content_dependency_is_rejected(self):
        for symbol in ("WebViewJson.ParseScalars", "context.ReadPostBody", "texture.SetSubImageBottomUp"):
            (self.root / "Content.Client/NewApi.cs").write_text(symbol)
            with self.subTest(symbol=symbol), self.assertRaisesRegex(gate.CompatibilityError, "Fork-only"):
                gate.check(self.root)


if __name__ == "__main__":
    unittest.main()
