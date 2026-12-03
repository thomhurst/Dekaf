import unittest
from unittest.mock import Mock

from pr_review_target import resolve


class ReviewTargetTests(unittest.TestCase):
    def setUp(self):
        self.run = dict(display_title='Check repository artifacts for PR #42', pull_requests=[],
                        head_repository={'id': 2}, head_branch='topic', head_sha='a' * 40)
        self.event = {'workflow_run': self.run, 'repository': {'id': 1}}
        self.pr = dict(state='open', user={'login': 'contributor'},
                       head=dict(repo={'id': 2}, sha='a' * 40, ref='topic'),
                       base=dict(repo={'id': 1}, sha='b' * 40))
        self.get_pull = Mock(return_value=self.pr)
        self.target = dict(number='42', head='a' * 40, base='b' * 40)

    def test_fork_without_associated_pr_uses_verified_target(self):
        self.assertEqual(resolve(self.event, self.get_pull), self.target)
        self.get_pull.assert_called_once_with('42')

    def test_associated_pr_takes_precedence_over_untrusted_title(self):
        self.run.update(display_title='Something else', pull_requests=[{'number': 42}])
        self.assertEqual(resolve(self.event, self.get_pull), self.target)

    def test_unrelated_associated_prs_skip_lookup(self):
        self.run['pull_requests'] = [{'number': 11}, {'number': 12}]
        self.assertIsNone(resolve(self.event, self.get_pull))
        self.get_pull.assert_not_called()

    def test_malformed_title_rejected_before_lookup(self):
        self.run['display_title'] += '\nhead=another'
        with self.assertRaises(ValueError):
            resolve(self.event, self.get_pull)
        self.get_pull.assert_not_called()

    def test_stale_closed_or_unrelated_target_is_skipped(self):
        for obj, key, replacement in (
                (self.pr, 'state', 'closed'), (self.pr['base']['repo'], 'id', 2),
                (self.run, 'head_branch', 'other'), (self.run, 'head_sha', 'c' * 40),
                (self.run, 'head_repository', {'id': 3}), (self.pr['head'], 'repo', None)):
            with self.subTest(key=key):
                previous = obj[key]
                obj[key] = replacement
                self.assertIsNone(resolve(self.event, self.get_pull))
                obj[key] = previous

    def test_automatic_bot_exclusions_and_manual_override(self):
        manual = dict(repository=self.event['repository'], inputs={'pr_number': '42'})
        self.pr['user']['login'] = 'dependabot[bot]'
        self.assertIsNone(resolve(self.event, self.get_pull))
        self.assertEqual(resolve(manual, self.get_pull), self.target)

        self.pr['user']['login'] = 'contributor'
        self.pr['head']['ref'] = self.run['head_branch'] = 'renovate/pkg'
        self.assertIsNone(resolve(self.event, self.get_pull))
        self.assertEqual(resolve(manual, self.get_pull), self.target)
