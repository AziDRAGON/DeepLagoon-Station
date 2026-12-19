import argparse
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import patch

import run_integration_tests as runner


class IntegrationRunnerTests(unittest.TestCase):
    def test_explicit_suites_methods_and_cases_cannot_trigger_an_empty_run_all(self):
        root = ET.fromstring("""
            <NUnitXml><test-run><test-suite>
              <test-suite type="TestFixture" runstate="Explicit"><test-case fullname="manual-fixture"/></test-suite>
              <test-suite type="ParameterizedMethod" runstate="Explicit"><test-case fullname="manual(1)"/></test-suite>
              <test-case runstate="Explicit" fullname="manual-case"/>
              <test-case runstate="Runnable" fullname="normal"/>
              <test-case runstate="Ignored" fullname="ignored"/>
              <test-case runstate="NotRunnable" fullname="invalid"/>
            </test-suite></test-run></NUnitXml>""")
        self.assertEqual(["normal", "ignored", "invalid"], list(runner.automated_cases(root)))

    def test_filters_partition_every_fixture_and_keep_the_shipyard_exclusion(self):
        examples = {
            'prototype-client': 'Content.IntegrationTests.Tests.PrototypeTests.PrototypeTests.ClientPrototypeSaveLoadSaveTest',
            'prototype-server': 'Content.IntegrationTests.Tests.PrototypeTests.PrototypeTests.TestAllServerPrototypesAreSerializable',
            'prototype-spawn': 'Content.IntegrationTests.Tests.PrototypeSaveTest.UninitializedSaveTest',
            'maps': 'Content.IntegrationTests.Tests.PostMapInitTest.GameMapsLoadableTest',
            'entities': 'Content.IntegrationTests.Tests.EntityTest.SpawnAndDeleteAllEntitiesInTheSameSpot',
            'fork-content': 'Content.IntegrationTests.Tests._DeepLagoon.CharacterEditorTests.Example',
            'interactions': 'Content.IntegrationTests.Tests.Chemistry.Example',
            'remaining': 'Content.IntegrationTests.Tests.NewFixture.NewTest',
        }
        for expected, name in examples.items():
            self.assertEqual(expected, runner.group_for(name))
        for expression in runner.filters().values():
            self.assertTrue(expression.startswith(runner.BASE_FILTER))
        remaining = runner.filters()['remaining']
        for terms in runner.GROUPS.values():
            for term in terms:
                self.assertIn('&FullyQualifiedName!~' + term, remaining)

    def test_manual_explicit_fixture_never_becomes_an_empty_run_all_batch(self):
        automated = 'Content.IntegrationTests.Tests.NewFixture.NewTest'
        manual = 'Content.IntegrationTests.Tests.Power.StationPowerTests.TestStationStartingPowerWindow("Fland")'
        manual_names = [manual] + ["Content.IntegrationTests." + name for name in runner.MANUAL_TESTS]
        discovered = runner.discover_fixtures('\n'.join('    ' + name for name in [automated, *manual_names]))
        selections = discovered['remaining'].values()
        self.assertTrue(any(any(prefix in automated for prefix in prefixes) for prefixes in selections))
        for name in manual_names:
            self.assertFalse(any(any(prefix in name for prefix in prefixes) for prefixes in selections))
        self.assertIn('FullyQualifiedName!~' + runner.MANUAL_FIXTURE, runner.BASE_FILTER)

    def test_fixture_parser_ignores_parameter_dots_quotes_and_generic_types(self):
        examples = {
            'Content.IntegrationTests.Tests.Sample.Test(0.5,"a.b)]")': 'Content.IntegrationTests.Tests.Sample.',
            'Content.IntegrationTests.Tests.Sample("a.b").Test(1)': 'Content.IntegrationTests.Tests.Sample',
            'Content.IntegrationTests.Tests.Sample[System.String].Test(1)': 'Content.IntegrationTests.Tests.Sample',
        }
        for name, expected in examples.items():
            self.assertEqual(expected, runner.fixture_prefix(name))

    def test_discovery_merges_overlaps_and_keeps_every_new_fixture(self):
        names = [
            'Content.IntegrationTests.Tests.Sample[System.String].One(0.5)',
            'Content.IntegrationTests.Tests.SampleExtra.Two()',
            'Content.IntegrationTests.Tests.FutureFixture.NewCase()',
            'Content.IntegrationTests.Tests._DeepLagoon.NewFeature.Example()',
        ]
        discovered = runner.discover_fixtures('\n'.join('    ' + name for name in names))
        for name in names:
            selections = discovered[runner.group_for(name)].values()
            self.assertEqual(1, sum(any(prefix in name for prefix in prefixes) for prefixes in selections))
        self.assertEqual(2, len(discovered['remaining']))
        self.assertEqual(1, len(discovered['fork-content']))
        with self.assertRaises(RuntimeError):
            runner.discover_fixtures('No tests were discovered')

    def test_fork_methods_release_worlds_between_methods_and_keep_all_cases(self):
        names = [
            'Content.IntegrationTests.Tests._DeepLagoon.Example.First(True)',
            'Content.IntegrationTests.Tests._DeepLagoon.Example.First(False)',
            'Content.IntegrationTests.Tests._DeepLagoon.Example.Second()',
        ]
        selected = runner.discover_fixtures("\n".join(names))["fork-content"]
        self.assertEqual(2, len(selected))
        for name in names:
            self.assertEqual(1, sum(any(prefix in name for prefix in prefixes) for prefixes in selected.values()))

    def test_ftl_methods_release_destructive_worlds_between_methods(self):
        names = [
            'Content.IntegrationTests.Tests.Shuttle.FtlArrivalSafetyTests.Dock(False)',
            'Content.IntegrationTests.Tests.Shuttle.FtlArrivalSafetyTests.Dock(True)',
            'Content.IntegrationTests.Tests.Shuttle.FtlArrivalSafetyTests.Proximity(0,0)',
        ]
        selected = runner.discover_fixtures("\n".join(names))["remaining"]
        self.assertEqual(2, len(selected))
        for name in names:
            self.assertEqual(1, sum(any(prefix in name for prefix in prefixes) for prefixes in selected.values()))

    def test_batches_bound_large_parameter_sets_and_keep_exact_escaped_names(self):
        names = [f'Content.IntegrationTests.Tests.PostMapInitTest.GameMapsLoadableTest("Map{i}")' for i in range(7)]
        names += [f'Content.IntegrationTests.Tests._DeepLagoon.Example.Many("case{i}")' for i in range(9)]
        names += ["Content.IntegrationTests.Tests.NewFixture.Test(\"a'b\")"]
        args = argparse.Namespace(group=None, target='tests.csproj', configuration='DebugOpt')
        with patch.object(runner, 'discover_cases', return_value="\n".join(names)):
            batches = list(runner.test_batches(args, {}))
        maps = [selection for name, selection, _ in batches if name.startswith('maps-')]
        fork = [selection for name, selection, _ in batches if name.startswith('fork-content-')]
        self.assertEqual(7, len(maps))
        self.assertEqual([1] * 9, [selection.count("test == ") for selection in fork])
        self.assertEqual(len(names), sum(selection.count("test == ") for _, selection, _ in batches))
        self.assertTrue(any("a\\'b" in selection for _, selection, _ in batches))

    def test_small_map_checks_recycle_one_pair_but_full_stations_stay_isolated(self):
        names = [f'Content.IntegrationTests.Tests.PostMapInitTest.NoSavedPostMapInitTest("Map{i}")' for i in range(33)]
        names += [f'Content.IntegrationTests.Tests.PostMapInitTest.ShuttlesLoadableTest("Ship{i}")' for i in range(17)]
        names += [f'Content.IntegrationTests.Tests.PostMapInitTest.GameMapsLoadableTest("Station{i}")' for i in range(2)]
        args = argparse.Namespace(group="maps", target="tests.csproj", configuration="DebugOpt")
        with patch.object(runner, "discover_cases", return_value="\n".join(names)):
            batches = list(runner.test_batches(args, {}))
        sizes = lambda method: [selection.count("test == ") for _, selection, fixture in batches if fixture.endswith(method)]
        self.assertEqual([32, 1], sizes("NoSavedPostMapInitTest"))
        self.assertEqual([8, 8, 1], sizes("ShuttlesLoadableTest"))
        self.assertEqual([1, 1], sizes("GameMapsLoadableTest"))
        self.assertEqual(len(names), sum(selection.count("test == ") for _, selection, _ in batches))

    def test_exact_case_selection_is_forwarded_to_nunit(self):
        selection = "test == 'Content.IntegrationTests.Tests.Example.One(1)'"
        with patch('builtins.print'), patch('sys.argv', ['runner']), patch.object(runner.Path, 'mkdir'), \
                patch.object(runner.Path, 'unlink'), patch.object(runner, 'results_reported', return_value=True), \
                patch.object(runner, 'test_batches', return_value=[('case', selection, 'case')]), \
                patch.object(runner.subprocess, 'run', return_value=argparse.Namespace(returncode=0)) as run:
            self.assertEqual(0, runner.main())
            command = run.call_args.args[0]
            self.assertNotIn('--filter', command)
            self.assertIn('NUnit.Where=' + selection, command)

    def test_failed_group_fails_the_run_without_skipping_later_groups(self):
        batches = [(name, expression, name) for name, expression in runner.filters().items()]
        with patch('builtins.print'), patch('sys.argv', ['runner']), patch.object(runner.Path, 'mkdir'), \
                patch.object(runner.Path, 'unlink'), patch.object(runner, 'results_reported', return_value=True), \
                patch.object(runner, 'test_batches', return_value=batches), \
                patch.object(runner.subprocess, 'run') as run:
            run.side_effect = [argparse.Namespace(returncode=int(i == 1)) for i in range(len(batches))]
            self.assertEqual(1, runner.main())
            self.assertEqual(len(batches), run.call_count)
            for call in run.call_args_list:
                self.assertIn('NUnit.MapWarningTo=Failed', call.args[0])
                self.assertIn('NUnit.ExplicitMode=None', call.args[0])
                self.assertEqual('0', call.kwargs['env']['DOTNET_gcServer'])
                self.assertEqual('0x140000000', call.kwargs['env']['DOTNET_GCHeapHardLimit'])
                self.assertEqual('9', call.kwargs['env']['DOTNET_GCConserveMemory'])
                self.assertEqual('1', call.kwargs['env']['DEEPLAGOON_HEADLESS_TESTS'])
                self.assertTrue(Path(call.kwargs['env']['SS14_MERGE_TEST_PYTHON']).is_file())

    def test_shards_are_disjoint_and_cover_all_batches(self):
        batches = [(str(index), 'filter-' + str(index), str(index)) for index in range(13)]
        selected = []
        for shard in range(4):
            with patch('builtins.print'), patch('sys.argv', ['runner', '--shard-index', str(shard), '--shard-count', '4']), \
                    patch.object(runner.Path, 'unlink'), patch.object(runner, 'results_reported', return_value=True), \
                    patch.object(runner.Path, 'mkdir'), patch.object(runner, 'test_batches', return_value=batches), \
                    patch.object(runner.subprocess, 'run', return_value=argparse.Namespace(returncode=0)) as run:
                self.assertEqual(0, runner.main())
                selected.extend(call.args[0][call.args[0].index('--filter') + 1] for call in run.call_args_list)
        self.assertEqual(sorted(expression for _, expression, _ in batches), sorted(selected))

    def test_successful_process_with_no_tests_still_fails_the_group(self):
        with patch('builtins.print'), patch('sys.argv', ['runner']), patch.object(runner.Path, 'mkdir'), \
                patch.object(runner.Path, 'unlink'), patch.object(runner, 'results_reported', return_value=False), \
                patch.object(runner, 'test_batches', return_value=[('empty', 'filter', 'empty')]), \
                patch.object(runner.subprocess, 'run', return_value=argparse.Namespace(returncode=0)):
            self.assertEqual(1, runner.main())

    def test_missing_empty_or_corrupt_reports_cannot_claim_test_coverage(self):
        with tempfile.TemporaryDirectory() as directory:
            report = Path(directory) / 'results.trx'
            self.assertFalse(runner.results_reported(report))
            for xml in ('<TestRun/>', '<TestRun>'):
                report.write_text(xml)
                self.assertFalse(runner.results_reported(report))
            report.write_text('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
                              '<Results><UnitTestResult outcome="Passed"/></Results></TestRun>')
            self.assertTrue(runner.results_reported(report))


if __name__ == '__main__':
    unittest.main()
