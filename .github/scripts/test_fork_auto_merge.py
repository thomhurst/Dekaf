import unittest
from unittest.mock import patch

import fork_auto_merge as gate


class ForkAutoMergeTests(unittest.TestCase):
    def setUp(self):
        self.run = dict(display_title='Disarm fork PR #42', created_at='2026-12-03T20:12:51Z',
                        head_repository={'node_id': 'fork'}, head_branch='topic', head_sha='abc')
        self.pr = dict(state='OPEN', baseRefName='main', isCrossRepository=True, headRepository={'id': 'fork'},
                       headRefName='topic', headRefOid='abc', autoMergeRequest={'enabledAt': self.run['created_at']})
        self.read = self.enterContext(patch.object(gate, 'gh_json', return_value=self.pr))
        self.write = self.enterContext(patch.object(gate.subprocess, 'run'))

    def test_disarm_inherited_request_on_verified_fork_head(self):
        gate.disarm(self.run)
        self.write.assert_called_once_with(['gh', 'pr', 'merge', '42', '--disable-auto'], check=True)

    def test_disarmed_or_freshly_rearmed_needs_no_write_and_passes_ci(self):
        for request in (None, {'enabledAt': '2026-12-03T20:12:52Z'}):
            with self.subTest(request=request):
                self.pr['autoMergeRequest'] = request
                gate.disarm(self.run)
                gate.verify('42', self.run['created_at'])
                self.write.assert_not_called()

    def test_unrelated_or_superseded_run_cannot_disarm(self):
        for field, other in (('state', 'CLOSED'), ('baseRefName', 'release'), ('isCrossRepository', False),
                             ('headRepository', None), ('headRepository', {'id': 'another fork'}),
                             ('headRefName', 'other'), ('headRefOid', 'newer')):
            with self.subTest(field=field):
                self.read.return_value = {**self.pr, field: other}
                gate.disarm(self.run)
                self.write.assert_not_called()

    def test_malformed_hint_rejected_before_lookup(self):
        self.run['display_title'] += ' extra'
        with self.assertRaises(ValueError):
            gate.disarm(self.run)
        self.read.assert_not_called()
        self.write.assert_not_called()

    def test_ci_observes_delayed_disarm_with_read_only_calls(self):
        self.read.side_effect = [self.pr, {'autoMergeRequest': None}]
        with patch.object(gate.time, 'sleep') as sleep:
            gate.verify('42', self.run['created_at'])
        sleep.assert_called_once()
        self.write.assert_not_called()

    def test_ci_fails_on_inherited_request_or_unavailable_state(self):
        with patch.object(gate.time, 'monotonic', side_effect=[0, 300]), self.assertRaises(RuntimeError):
            gate.verify('42', self.run['created_at'])
        self.read.side_effect = OSError('API unavailable')
        with self.assertRaises(OSError):
            gate.verify('42', self.run['created_at'])
        self.write.assert_not_called()
