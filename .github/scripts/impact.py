"""Translate TUnit Impact's repository plan into switches for the existing CI jobs."""
import json
import os
import subprocess
import sys
from pathlib import Path

# Job ownership only. MSBuild and tunit.impact.json own change selection.
HOSTS = {
    'unit': 'tests/Dekaf.Tests.Unit',
    'stress': 'tools/Dekaf.StressTests.Tests',
    'integration': 'tests/Dekaf.Tests.Integration',
    'aspire': 'tests/Dekaf.Tests.Aspire.Hosting',
}
SMOKE = ('tests/Dekaf.Tests.Aot', 'tests/Dekaf.Tests.Aot.AvroPoco',
         'tests/Dekaf.Tests.Aot.DependencyInjection')


def project(directory):
    return f'{directory}/{Path(directory).name}.csproj'


def jobs(plan):
    if not isinstance(plan, list) or not plan:
        raise ValueError('No project plan')
    hosts = {project(directory) for directory in HOSTS.values()}
    selected = {}
    for row in plan:
        if (not isinstance(row, dict) or row.get('version') != 1
                or not isinstance(row.get('project'), str)
                or not Path(row['project']).is_file()
                or row.get('isTest') is not (row['project'] in hosts)
                or row.get('buildOnly') is not False):
            raise ValueError('Unexpected Impact project or plan format')
        targets = row.get('targetFrameworks')
        if (not isinstance(targets, list) or not targets
                or any(t not in ('*', 'net10.0', 'net11.0') for t in targets)):
            raise ValueError('Unexpected Impact target frameworks')
        selected.setdefault(row['project'], set()).update(targets)

    switches = {}
    for name, directory in HOSTS.items():
        targets = selected.get(project(directory), set())
        if name in ('unit', 'integration'):
            for version in ('10', '11'):
                switches[name + version] = '*' in targets or f'net{version}.0' in targets
        else:
            switches[name] = bool(targets)
    # Authenticated GSSAPI package round trips exercise both framework assets.
    switches['gssapi'] = switches['integration10'] or switches['integration11']
    switches['aot'] = any(project(directory) in selected for directory in SMOKE)
    return switches


def main():
    try:
        result = subprocess.run([
            'dotnet', 'tests/Dekaf.Tests.Unit/bin/Release/net10.0/Dekaf.Tests.Unit.dll',
            'impact', '--action', 'list', '--configuration', 'Release',
            '--base', sys.argv[1], '--json',
        ], capture_output=True, text=True, check=True, timeout=180)
        plan = json.loads(result.stdout)
        switches = jobs(plan)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f'::warning::Impact unavailable ({error}). Running all jobs.')
        return

    # Only emit fixed keys and booleans. Project names and reasons can contain PR input.
    with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as output:
        for name, enabled in switches.items():
            print(f'{name}={str(enabled).lower()}', file=output)
    with open(os.environ['GITHUB_STEP_SUMMARY'], 'a', encoding='utf-8') as summary:
        print('### TUnit Impact', file=summary)
        for name, enabled in switches.items():
            print(f'- {name} — {"run" if enabled else "skip"}', file=summary)
        print(f'\nImpact selected {len(plan)} projects.', file=summary)


if __name__ == '__main__':
    main()
