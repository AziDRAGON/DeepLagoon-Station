"""Repository invariants that prevent CI setup from masking content test results."""
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

import yaml

ROOT = Path(__file__).resolve().parents[1]
WORKFLOWS = ROOT / ".github/workflows"


def workflow(name):
    return yaml.load((WORKFLOWS / name).read_text(encoding="utf-8"), Loader=yaml.BaseLoader) or {}


class WorkflowContracts(unittest.TestCase):
    def test_changelog_reads_merged_backlog_on_main_without_triggering_itself(self):
        data = workflow("changelog.yml")
        self.assertEqual({"push", "workflow_dispatch"}, set(data["on"]))
        push = data["on"]["push"]
        self.assertEqual(["main"], push["branches"])
        job = data["jobs"]["changelog"]
        self.assertEqual([job["env"]["CHANGELOG_DIR"]], push["paths-ignore"])
        self.assertNotIn("PR_NUMBER", job["env"])
        self.assertNotIn("github.event.pull_request", job.get("if", ""))
        self.assertEqual("main", job["steps"][0]["with"]["ref"])

    def test_every_workflow_is_an_enabled_valid_mapping(self):
        for path in WORKFLOWS.glob("*.yml"):
            with self.subTest(workflow=path.name):
                data = workflow(path.name)
                self.assertIsInstance(data, dict)
                self.assertTrue(data.get("on"), "Commented-out workflows must not remain as empty .yml files")
                self.assertTrue(data.get("jobs"))
                self.assertNotIn("pull_request_target", data["on"])

    def test_checks_cancel_superseded_revisions_and_skip_closed_pr_jobs(self):
        for path in WORKFLOWS.glob("*.yml"):
            data = workflow(path.name)
            if "pull_request" not in data["on"] or path.name == "pr-event.yml":
                continue
            with self.subTest(workflow=path.name):
                self.assertIn("closed", data["on"]["pull_request"]["types"])
                self.assertEqual("true", data["concurrency"]["cancel-in-progress"])
                # On a merged PR github.ref switches to the base branch. Never cancel its push.
                group = data["concurrency"]["group"]
                if path.name == "map-diff-render.yml":
                    self.assertEqual("map-diff-render-${{ github.event.pull_request.number }}", group)
                else:
                    self.assertEqual("${{ github.workflow }}-${{ github.event_name == 'pull_request' && "
                                     "format('refs/pull/{0}/merge', github.event.number) || github.ref }}", group)
                for job in data["jobs"].values():
                    self.assertIn("github.event.action != 'closed'", job["if"])

    def test_aggregate_checks_report_failures_without_blocking_cancellation(self):
        for name in ("build-test-debug.yml", "build-map-renderer.yml", "nf-shipyard-tests.yml"):
            with self.subTest(workflow=name):
                job = workflow(name)["jobs"]["ci-success"]
                self.assertEqual("${{ !cancelled() && github.event.action != 'closed' && needs.build.result != 'skipped' }}",
                                 job["if"])
                self.assertEqual('test "${{ needs.build.result }}" = success', job["steps"][0]["run"])

    def test_shipyard_checks_deeplagoon_vessels_and_grids(self):
        paths = workflow("nf-shipyard-tests.yml")["on"]["pull_request"]["paths"]
        self.assertIn("Resources/Prototypes/_DeepLagoon/Shipyard/**/*.yml", paths)
        self.assertIn("Resources/SharedMaps/_DeepLagoon/Shuttles/**/*.yml", paths)

    def test_stock_client_tests_do_not_build_the_fork_server(self):
        project = "Content.Client.CompatibilityTests/Content.Client.CompatibilityTests.csproj"
        steps = workflow("official-client-compatibility.yml")["jobs"]["stock-client"]["steps"]
        command = next(step["run"] for step in steps if step.get("name") == "Check JSON parser and stock sandbox contracts")
        self.assertIn("dotnet build " + project, command)
        self.assertIn("dotnet test " + project, command)
        self.assertIn("FullyQualifiedName~TguiActionDataTests", command)
        self.assertIn("FullyQualifiedName~ClientSandboxTest.ClientModulesPassEngineTypeChecks", command)
        tree = ET.parse(ROOT / project)
        references = [node.get("Include", "") for node in tree.iter("ProjectReference")]
        self.assertTrue(any("Content.Client/" in path for path in references))
        self.assertFalse(any("Content.Server/" in path or "Content.IntegrationTests/" in path for path in references))
        imports = [node.get("Project", "") for node in tree.iter("Import")]
        self.assertFalse(any(path.endswith(("Server.props", "Testing.props")) for path in imports))
        self.assertEqual(2, len(list(tree.iter("Compile"))))

    def test_engine_sync_validates_the_client_without_building_stock_server(self):
        project = "Content.Client.CompatibilityTests/Content.Client.CompatibilityTests.csproj"
        steps = workflow("sync-engine.yml")["jobs"]["sync"]["steps"]
        command = next(step['run'] for step in steps if step.get('name') == 'Validate content against official client source')
        self.assertIn('dotnet build ' + project, command)
        self.assertIn('dotnet test ' + project, command)
        self.assertNotIn('Content.Tests/Content.Tests.csproj', command)
        self.assertIn('bin/Content.Client.CompatibilityTests/', command)

    def test_engine_sync_checks_regressions_before_publishing_the_pointer(self):
        steps = workflow("sync-engine.yml")["jobs"]["sync"]["steps"]
        verify = next(step for step in steps if step.get("name") == "Verify candidate PVS, physics and codec regressions")
        publish = next(step for step in steps if step.get("name") == "Publish verified engine pointer")
        self.assertLess(steps.index(verify), steps.index(publish))
        for fixture in ("GameStates", "PvsComponentCandidateTests", "ContactRegistrationTests", "NetComponentDeltaWriterTests"):
            self.assertIn(fixture, verify["run"])
        self.assertEqual("steps.engine.outputs.changed == 'true'", verify["if"])
    def test_map_renderer_runs_the_built_release_without_recompiling(self):
        steps = workflow("build-map-renderer.yml")["jobs"]["build"]["steps"]
        command = next(step["run"] for step in steps if step.get("name") == "Run Map Renderer")
        self.assertIn("--configuration Release --no-build -- Dev", command)

    def test_content_builds_prepare_the_engine_before_dotnet(self):
        for name in ("build-test-debug.yml", "build-map-renderer.yml", "yaml-linter.yml",
                     "test-packaging.yml", "nf-shipyard-tests.yml", "publish.yml", "publish-testing.yml"):
            with self.subTest(workflow=name):
                ready = False
                for step in workflow(name)["jobs"]["build"]["steps"]:
                    ready |= step.get("uses") == "./.github/actions/prepare-engine"
                    if "dotnet " in step.get("run", ""):
                        self.assertTrue(ready, f"{name} must prepare the official engine baseline before dotnet")

    def test_label_and_comment_automation_has_explicit_write_permissions(self):
        actions = ("actions-ecosystem/action-add-labels@", "actions-ecosystem/action-remove-labels@",
                   "pascalgn/size-label-action@", "eps1lon/actions-label-merge-conflict@",
                   "peter-evans/create-or-update-comment@", "superbrothers/close-pull-request@")
        for path in WORKFLOWS.glob("*.yml"):
            data = workflow(path.name)
            for name, job in data.get("jobs", {}).items():
                if not any(step.get("uses", "").startswith(actions) for step in job.get("steps", [])):
                    continue
                with self.subTest(workflow=path.name, job=name):
                    permissions = job.get("permissions", data.get("permissions", {}))
                    self.assertEqual("write", permissions.get("pull-requests"))
                    if "issues" in data.get("on", {}):
                        self.assertEqual("write", permissions.get("issues"))

    def test_issue_triage_only_writes_issues(self):
        data = workflow("labeler-untriaged.yml")
        self.assertEqual({"issues": {"types": ["opened"]}}, data["on"])
        self.assertEqual({"issues": "write"}, data["permissions"])
        self.assertEqual("github.event.issue.labels[0] == null", data["jobs"]["add_label"]["steps"][0]["if"])

    def test_pr_metadata_event_needs_no_credentials_or_checkout(self):
        source = workflow("pr-event.yml")
        self.assertEqual({}, source["permissions"])
        self.assertEqual("PR ${{ github.event.number }} ${{ github.event.action }}", source["run-name"])
        self.assertEqual({"opened", "edited", "reopened", "synchronize", "ready_for_review", "review_requested"},
                         set(source["on"]["pull_request"]["types"]))
        self.assertFalse(any("uses" in step for step in source["jobs"]["notify"]["steps"]))

    def test_pr_writer_needs_no_repository_secret_or_untrusted_checkout(self):
        data = workflow("pr-automation.yml")
        self.assertEqual({"workflow_run", "schedule"}, set(data["on"]))
        self.assertEqual([workflow("pr-event.yml")["name"]], data["on"]["workflow_run"]["workflows"])
        self.assertEqual({"contents": "read", "pull-requests": "write"}, data["permissions"])
        job = data["jobs"]["metadata"]
        for condition in ("event == 'pull_request'", "conclusion == 'success'", "path == '.github/workflows/pr-event.yml'"):
            self.assertIn(condition, job["if"])
        steps = job["steps"]
        self.assertTrue(steps[0]["uses"].startswith("actions/checkout@"))
        for step in steps:
            if step.get("uses", "").startswith("actions/checkout@"):
                self.assertNotIn("ref", step.get("with", {}))
                self.assertEqual("false", step["with"]["persist-credentials"])
            self.assertFalse(step.get("uses", "").startswith("actions/download-artifact@"))
        title = next(step for step in steps if step.get("name") == "Change title")
        self.assertEqual("${{ github.token }}", title["env"]["GITHUB_TOKEN"])
        self.assertEqual("${{ steps.pr.outputs.title }}", title["env"]["PR_NUMBER"])
        label = next(step for step in steps if step.get("uses", "").startswith("actions/labeler@"))
        self.assertEqual("${{ steps.pr.outputs.label }}", label["with"]["pr-number"])

    def test_full_release_packaging_verifies_the_official_signed_webview(self):
        for name in ("test-packaging.yml", "publish.yml", "publish-testing.yml"):
            with self.subTest(workflow=name):
                ready = False
                for step in workflow(name)["jobs"]["build"]["steps"]:
                    ready |= step.get("uses") == "./.github/actions/prepare-signed-webview"
                    if "dotnet run --project Content.Packaging" in step.get("run", ""):
                        self.assertTrue(ready, f"{name} must verify the signed module before FullRelease")
        action = yaml.safe_load((ROOT / ".github/actions/prepare-signed-webview/action.yml").read_text())
        commands = "\n".join(step.get("run", "") for step in action["runs"]["steps"])
        self.assertIn("Tools/prepare_signed_webview.py", commands)
        self.assertIn("WebViewSignedReference=", commands)

    def test_integration_tests_release_compiler_memory_without_reducing_coverage(self):
        steps = workflow("build-test-debug.yml")["jobs"]["build"]["steps"]
        shutdown = next(i for i, step in enumerate(steps) if step.get("run") == "dotnet build-server shutdown")
        integrations = next(i for i, step in enumerate(steps) if step.get("name") == "Run Content.IntegrationTests")
        self.assertLess(shutdown, integrations)
        command = steps[integrations]["run"]
        self.assertIn("Tools/run_integration_tests.py", command)
        runner = (ROOT / "Tools/run_integration_tests.py").read_text()
        self.assertIn('DOTNET_gcServer="0"', runner)
        self.assertIn("NUnit.NumberOfTestWorkers=1", runner)
        self.assertIn('BASE_FILTER = "FullyQualifiedName!~ShipyardTest"', runner)
        self.assertIn("NUnit.MapWarningTo=Failed", runner)

    def test_shard_zero_runs_postgres_contracts_on_a_disposable_database(self):
        steps = workflow("build-test-debug.yml")["jobs"]["build"]["steps"]
        start = next(step for step in steps if step.get('name') == 'Start isolated PostgreSQL for exchange tests')
        units = next(step for step in steps if step.get('name') == 'Run Content.Tests')
        cleanup = next(step for step in steps if step.get('name') == 'Remove isolated PostgreSQL')
        integration = next(step for step in steps if step.get('name') == 'Run Content.IntegrationTests')
        self.assertEqual('matrix.shard == 0', start['if'])
        self.assertIn('127.0.0.1:15432:5432', start['run'])
        self.assertIn('POSTGRES_DB=exchange_test_ci', start['run'])
        self.assertIn('Database=exchange_test_ci;', units['env']['DL_EXCHANGE_TEST_PG'])
        self.assertEqual('always() && matrix.shard == 0', cleanup['if'])
        self.assertLess(steps.index(start), steps.index(units))
        self.assertLess(steps.index(units), steps.index(cleanup))
        self.assertLess(steps.index(cleanup), steps.index(integration))

    def test_shipyard_uses_the_same_non_rendering_memory_budget(self):
        steps = workflow("nf-shipyard-tests.yml")["jobs"]["build"]["steps"]
        test = next(step for step in steps if step.get("name") == "Run Shipyard Tests")
        self.assertEqual('0', test['env']['DOTNET_gcServer'])
        self.assertEqual('0x140000000', test['env']['DOTNET_GCHeapHardLimit'])
        self.assertEqual('9', test['env']['DOTNET_GCConserveMemory'])
        self.assertEqual('1', test['env']['DEEPLAGOON_HEADLESS_TESTS'])
        self.assertIn('FullyQualifiedName~ShipyardTest', test['run'])
        self.assertTrue(any(step.get('run') == 'dotnet build-server shutdown' for step in steps[:steps.index(test)]))

    def test_ci_shard_matrix_matches_the_runner_and_keeps_unique_reports(self):
        job = workflow("build-test-debug.yml")["jobs"]["build"]
        shards = job["strategy"]["matrix"]["shard"]
        self.assertEqual(8, len(shards))
        self.assertEqual("4", job["strategy"]["max-parallel"])
        builds = [step for step in job["steps"] if step.get("run", "").startswith("dotnet build ")]
        self.assertEqual(["matrix.shard == 0", "matrix.shard != 0"], [step["if"] for step in builds])
        self.assertIn("dotnet build --configuration DebugOpt", builds[0]["run"])
        self.assertIn("dotnet build Content.IntegrationTests/Content.IntegrationTests.csproj", builds[1]["run"])
        self.assertEqual([str(index) for index in range(len(shards))], shards)
        integration = next(step for step in job["steps"] if step.get("name") == "Run Content.IntegrationTests")
        self.assertIn("--shard-index ${{ matrix.shard }}", integration["run"])
        self.assertIn(f"--shard-count {len(shards)}", integration["run"])
        reports = next(step for step in job["steps"] if step.get("uses", "").startswith("actions/upload-artifact@"))
        self.assertEqual("${{ !cancelled() }}", reports["if"])
        self.assertIn("${{ matrix.shard }}", reports["with"]["name"])
        self.assertEqual("false", job["strategy"]["fail-fast"])

    def test_benchmarks_use_the_checked_out_fork_and_keep_results(self):
        job = workflow("benchmarks.yml")["jobs"]["benchmark"]
        steps = job["steps"]
        commands = "\n".join(step.get("run", "") for step in steps)
        self.assertTrue(any(step.get("uses") == "./.github/actions/prepare-engine" for step in steps))
        self.assertFalse(any("ssh-action" in step.get("uses", "") for step in steps))
        self.assertNotIn("space-wizards/space-station-14", commands)
        self.assertIn('--filter "$BENCHMARK_FILTER"', commands)
        self.assertIn("--configuration Release --no-build", commands)
        artifacts = next(step for step in steps if step.get("uses", "").startswith("actions/upload-artifact@"))
        self.assertEqual("always()", artifacts["if"])
        self.assertEqual("BenchmarkDotNet.Artifacts/**", artifacts["with"]["path"])
    def test_yaml_linter_runs_the_configuration_it_built(self):
        steps = workflow("yaml-linter.yml")["jobs"]["build"]["steps"]
        commands = [step.get("run", "") for step in steps]
        self.assertTrue(any("dotnet build --configuration Release" in command for command in commands))
        self.assertTrue(any("Content.YAMLLinter.csproj --configuration Release --no-build" in command for command in commands))


if __name__ == "__main__":
    unittest.main()
