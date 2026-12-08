"""The paths ci.yml excludes from the integration lanes must not reach the integration tests."""
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CI = (ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8')
INTEGRATION = ROOT / 'tests/Dekaf.Tests.Integration/Dekaf.Tests.Integration.csproj'
INCLUDE = re.compile(r'<(?:ProjectReference|Compile|None|Content|EmbeddedResource)\s+Include="([^"]+)"')


def included_directories(project, seen=None):
    """Top-level project directories (src/X, tests/X, tools/X) that a project references or links."""
    seen = set() if seen is None else seen
    directory = '/'.join(project.relative_to(ROOT).parts[:2])
    if project in seen:
        return set()
    seen.add(project)
    found = {directory}
    for include in INCLUDE.findall(project.read_text(encoding='utf-8-sig')):
        include = include.replace('\\', '/')
        if not include.startswith('..'):
            continue
        target = (project.parent / include).resolve()
        if target.suffix == '.csproj':
            found |= included_directories(target, seen)
        else:
            found.add('/'.join(target.relative_to(ROOT).parts[:2]))
    return found


class IntegrationPathTests(unittest.TestCase):
    def setUp(self):
        block = re.search(r'^            integration:\n((?:              - .*\n)+)', CI, re.MULTILINE).group(1)
        self.patterns = re.findall(r"- '(.*)'", block)

    def test_everything_runs_integration_unless_excluded(self):
        self.assertEqual('**', self.patterns[0])
        self.assertTrue(all(pattern.startswith('!') for pattern in self.patterns[1:]), self.patterns)
        # Without `every`, a file matches when any one pattern does, and `**` would match every file.
        self.assertIn('predicate-quantifier: every', CI)

    def test_excluded_projects_are_not_used_by_the_integration_tests(self):
        used = included_directories(INTEGRATION)
        self.assertIn('src/Dekaf', used)
        self.assertIn('src/Dekaf.Streams', used)
        excluded = [pattern[1:-3] for pattern in self.patterns if re.match(r'!(src|tests|tools)/', pattern)]
        self.assertIn('src/Dekaf.Testing', excluded)
        for pattern in excluded:
            matches = [path for path in ROOT.glob(pattern) if path.is_dir()]
            self.assertTrue(matches, f'{pattern} matches no directory')
            for path in matches:
                self.assertNotIn(path.relative_to(ROOT).as_posix(), used)


if __name__ == '__main__':
    unittest.main()
