"""Generated results skip PR runs while their squash still triggers docs deployment."""
import re
import unittest
from pathlib import Path

WORKFLOWS = Path(__file__).resolve().parents[1] / 'workflows'


class ResultsPublicationTests(unittest.TestCase):
    def test_only_generated_files_get_a_skip_commit_and_main_gets_a_clean_message(self):
        for workflow, paths in (
            ('benchmarks', ['docs/docs/benchmarks.md']),
            ('stress-tests', ['docs/docs/stress-tests.md', '.github/stress-history.json']),
        ):
            with self.subTest(workflow=workflow):
                text = (WORKFLOWS / f'{workflow}.yml').read_text(encoding='utf-8')
                job = text.split('\n  publish-to-docs:\n', 1)[1]
                job = re.split(r'^  [\w-]+:', job, maxsplit=1, flags=re.MULTILINE)[0]
                create, merge = job.split('- name: Auto-merge Pull Request')
                inputs = create.split('uses: peter-evans/create-pull-request@', 1)[1]
                self.assertRegex(inputs, r'commit-message: .*\[skip ci\]')
                files = re.search(r'add-paths: \|\n((?:            \S+\n)+)', inputs)
                self.assertIsNotNone(files)
                self.assertCountEqual(paths, files[1].split())
                self.assertIn('gh pr merge "$PR_NUMBER" --squash --delete-branch --admin', merge)
                self.assertIn('outputs.pull-request-head-sha', merge)
                self.assertIn('--match-head-commit "$PR_HEAD"', merge)
                self.assertIn('--subject ', merge)
                self.assertIn('--body ', merge)
                self.assertNotIn('[skip ci]', merge)

    def test_ordinary_ready_pr_still_requires_ci_even_on_a_results_branch(self):
        ci = (WORKFLOWS / 'ci.yml').read_text(encoding='utf-8')
        trigger = ci.split('\n  pull_request:\n', 1)[1].split('\n  release:', 1)[0]
        self.assertIn('branches: [main]', trigger)
        self.assertRegex(trigger, r'types: \[opened, synchronize, reopened, ready_for_review,')
        self.assertNotRegex(trigger, r'paths(-ignore)?:')
        self.assertNotRegex(ci, r'github\.head_ref|pull_request\.head\.ref|docs/(benchmark|stress-test)-results')
        ready = "github.event_name != 'pull_request' || github.event.pull_request.draft == false"
        self.assertIn(f'    if: {ready}\n', ci.split('\n  changes:\n', 1)[1].split('    steps:', 1)[0])
        gate = ci.split('\n  ci-passed:\n', 1)[1]
        self.assertIn(f'    if: always() && ({ready})\n', gate)
        self.assertIn("needs.changes.result == 'success' && 'CI Passed'", gate)
