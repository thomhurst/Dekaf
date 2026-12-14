"""CI dispatch contract for TUnit.Impact. Run from the repository root."""
import json
import os
import subprocess
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from unittest.mock import patch

import impact


def row(directory):
    return dict(version=1, project=impact.project(directory),
                isTest=directory in impact.HOSTS.values(), buildOnly=False, targetFrameworks=['*'])


class ImpactTests(unittest.TestCase):
    def test_every_tunit_host_has_impact_and_a_job(self):
        hosts = set()
        for project in Path('.').glob('*/*/*.csproj'):
            contents = project.read_text(encoding='utf-8-sig')
            if 'Include="TUnit"' in contents:
                self.assertIn('Include="TUnit.Impact"', contents, str(project))
                hosts.add(project.as_posix())
        self.assertEqual(hosts, set(map(impact.project, impact.HOSTS.values())))

    def test_single_host_and_combined_plans(self):
        for job, directory in impact.HOSTS.items():
            with self.subTest(job=job):
                selected = impact.jobs([row(directory)])
                expected = {job + '10', job + '11'} if job in ('unit', 'integration') else {job}
                if job == "integration":
                    expected.add("gssapi")
                self.assertEqual(expected, {name for name, enabled in selected.items() if enabled})
        shared = impact.jobs([row(impact.HOSTS[name]) for name in ('unit', 'integration')])
        self.assertEqual(shared, dict(unit10=True, unit11=True, integration10=True, integration11=True, gssapi=True,
                                      stress=False, aspire=False, aot=False))

    def test_framework_specific_packages_route_independently(self):
        for version in ('10', '11'):
            plan = [row(impact.HOSTS[name]) | dict(targetFrameworks=[f'net{version}.0'])
                    for name in ('unit', 'integration')]
            self.assertEqual({name for name, enabled in impact.jobs(plan).items() if enabled},
                             {'unit' + version, 'integration' + version, 'gssapi'})

    def test_native_console_apps_are_not_test_hosts(self):
        for directory in impact.SMOKE:
            self.assertTrue(impact.jobs([row(directory)])['aot'])
        self.assertFalse(any(impact.jobs([row('tests/Dekaf.DocTests')]).values()))

    def test_invalid_plans_never_skip_jobs(self):
        host = row(impact.HOSTS['unit'])
        for plan in (None, [], {}, [None], [host, {}], [host | dict(version=2)],
                     [host | dict(targetFrameworks=[])], [host | dict(targetFrameworks=['net12.0'])],
                     [host | dict(buildOnly=True)], [host | dict(isTest=False)],
                     [host | dict(project='missing.csproj')]):
            with self.subTest(plan=plan), self.assertRaises(ValueError):
                impact.jobs(plan)

    @patch.dict(os.environ, {}, clear=True)
    @patch('impact.subprocess.run')
    @patch('sys.argv', ['impact.py', 'HEAD'])
    def test_failure_or_timeout_leaves_outputs_unset(self, run):
        for error in (subprocess.TimeoutExpired('dotnet', 180),
                      subprocess.CalledProcessError(1, 'dotnet'), FileNotFoundError()):
            run.side_effect = error
            with patch('builtins.print') as report:
                impact.main()
                self.assertIn('::warning::', report.call_args.args[0])

    def test_runtime_links_reference_real_projects_and_inputs(self):
        config = json.loads(Path('tunit.impact.json').read_text())
        for component in config['components'].values():
            for path in component.get('projects', []) + component['tests']:
                self.assertTrue(Path(path).is_file(), path)
            for pattern in component.get('files', []):
                self.assertTrue(any(Path('.').glob(pattern)), pattern)
            for dependency in component.get('dependsOn', []):
                self.assertIn(dependency, config['components'])

    def test_shared_proto_is_included_by_both_hosts(self):
        shared = Path('tests/Dekaf.Tests.Unit/Protos/confluent/meta.proto')
        self.assertTrue(shared.is_file())
        for name in ('integration', 'unit'):
            project = Path(impact.project(impact.HOSTS[name]))
            inputs = ET.parse(project).iterfind('.//Protobuf')
            paths = {p.resolve() for item in inputs for p in
                     project.parent.glob(item.attrib['Include'].replace('\\', '/'))}
            self.assertIn(shared.resolve(), paths)
