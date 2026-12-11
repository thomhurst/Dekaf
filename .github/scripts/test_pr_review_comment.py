"""Exercise the trusted posting entry point without contacting GitHub."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parent
BASH = shutil.which('bash')


@unittest.skipIf(os.name == 'nt', 'The posting helper runs on Linux; use the Linux container test command.')
class ReviewPostingTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.folder = Path(self.directory.name)
        self.arguments = self.folder / 'arguments.txt'
        self.receipt = self.folder / 'receipt.json'
        self.comment = self.folder / 'comment.json'
        self.calls = self.folder / 'calls'
        gh = self.folder / 'gh'
        # FAKE_GH_<KIND>_FAILURES fails the first calls of that kind with FAKE_GH_<KIND>_STDERR,
        # or FAKE_GH_STDERR when that is unset.
        # FAKE_GH_POST_LANDS creates the comment even when its post fails.
        gh.write_text(f'#!{sys.executable}\n' + '''import json, os, sys
from pathlib import Path
def fail(code, kind=''):
    sys.stderr.write(os.environ.get(f'FAKE_GH_{kind.upper()}_STDERR', os.environ.get('FAKE_GH_STDERR', '')))
    sys.exit(code)
def failing(kind):
    calls = Path(os.environ['FAKE_GH_CALLS'] + '.' + kind)
    count = int(calls.read_text()) + 1 if calls.exists() else 1
    calls.write_text(str(count))
    return count <= int(os.environ.get(f'FAKE_GH_{kind.upper()}_FAILURES', '0'))
if os.environ['FAKE_GH_EXIT'] != '0':
    fail(int(os.environ['FAKE_GH_EXIT']))
comment = Path(os.environ['FAKE_COMMENT'])
if sys.argv[1] == 'api':
    if failing('api'):
        fail(1, 'api')
    if sys.argv[2] == 'repos/example/repo/pulls/42':
        print(json.dumps({'head': {'sha': os.environ['FAKE_HEAD_SHA']}}))
    elif sys.argv[2] == 'repos/example/repo/issues/comments/123':
        print(comment.read_text())
    elif sys.argv[2] == 'repos/example/repo/issues/42/comments?per_page=100':
        # What --paginate --jq '.[] | tojson' prints: one comment per line.
        if comment.exists():
            print(json.dumps(dict(json.loads(comment.read_text()), html_url=os.environ['FAKE_GH_URL'])))
    else: sys.exit(1)
else:
    post_fails = failing('post')
    if post_fails and os.environ.get('FAKE_GH_POST_LANDS') != '1':
        fail(1, 'post')
    Path(os.environ['FAKE_GH_ARGUMENTS']).write_text('\\n'.join(sys.argv[1:]) + '\\n')
    comment.write_text(json.dumps({
        'body': sys.argv[-1], 'user': {'login': os.environ.get('FAKE_GH_AUTHOR', 'github-actions[bot]')},
        'created_at': '2026-09-10T00:01:00Z',
        'issue_url': 'https://api.github.com/repos/example/repo/issues/42'}))
    if post_fails:
        fail(1, 'post')
    print(os.environ['FAKE_GH_URL'])
''')
        gh.chmod(0o755)
        # Use the test interpreter when the helper invokes python3.
        python = self.folder / 'python3'
        python.write_text(f'#!/usr/bin/env bash\nexec "{Path(sys.executable).as_posix()}" "$@"\n')
        python.chmod(0o755)
        self.env = dict(os.environ, PATH=str(self.folder) + os.pathsep + os.environ['PATH'],
                        PR_NUMBER='42', GH_REPO='example/repo', REVIEW_RECEIPT=str(self.receipt),
                        FAKE_GH_ARGUMENTS=str(self.arguments), FAKE_GH_EXIT='0',
                        FAKE_COMMENT=str(self.comment), FAKE_HEAD_SHA='a' * 40,
                        REVIEW_HEAD_SHA='a' * 40, REVIEW_STARTED_AT='2026-09-10T00:00:00Z',
                        GITHUB_RUN_ID='1234', GITHUB_RUN_ATTEMPT='2',
                        FAKE_GH_CALLS=str(self.calls), REVIEW_RETRY_DELAYS='0,0,0',
                        FAKE_GH_URL='https://github.com/example/repo/pull/42#issuecomment-123')

    def post(self, review, verdict='CLEAR'):
        return self.publish(json.dumps({'review': review, 'verdict': verdict}))

    def publish(self, output):
        return subprocess.run([BASH, str(ROOT / 'pr-review-comment.sh'), output],
                              env=self.env, capture_output=True, text=True)

    def verify(self):
        return subprocess.run([sys.executable, str(ROOT / 'pr_review_comment.py'), '--verify-receipt'],
                              env=self.env, capture_output=True, text=True)

    def assert_not_posted(self, result, message):
        self.assertEqual(result.returncode, 1)
        self.assertIn(message, result.stderr)
        self.assertFalse(self.arguments.exists())
        self.assertFalse(self.receipt.exists())

    def posted_body(self):
        return json.loads(self.comment.read_text())['body']

    def calls_of(self, kind):
        calls = Path(f'{self.calls}.{kind}')
        return int(calls.read_text()) if calls.exists() else 0

    def test_missing_structured_output_reports_that_no_review_was_produced(self):
        for output in ('', ' \n'):
            with self.subTest(output=output):
                self.assertEqual(self.post('Reviewed.').returncode, 0)
                self.arguments.unlink()
                self.assert_not_posted(self.publish(output), 'no review was produced')

    def test_malformed_structured_output_does_not_post(self):
        for output, message in (('not json', 'not JSON'), ('--verify-receipt', 'not JSON'),
                                ('null', 'no review text'), ('[]', 'no review text'),
                                ('{"verdict": "CLEAR"}', 'no review text'),
                                ('{"review": null, "verdict": "CLEAR"}', 'no review text'),
                                ('{"review": " \\n", "verdict": "CLEAR"}', 'no review text'),
                                ('{"review": "<!-- REVIEW_VERDICT: CLEAR -->", "verdict": "CLEAR"}', 'no review text')):
            with self.subTest(output=output):
                self.assert_not_posted(self.publish(output), message)

    def test_missing_or_unknown_verdict_does_not_post(self):
        # A marker in the text must not stand in for the field.
        review = 'Reviewed.\n<!-- REVIEW_VERDICT: CLEAR -->'
        self.assert_not_posted(self.publish(json.dumps({'review': review})), 'no CLEAR or BLOCKING verdict')
        for verdict in (None, '', 'clear', 'UNKNOWN', 'CLEAR -->', ['CLEAR'], True):
            with self.subTest(verdict=verdict):
                self.assert_not_posted(self.post(review, verdict), 'no CLEAR or BLOCKING verdict')

    def test_unclosed_code_fence_does_not_post(self):
        for body in ('Review\n```html', 'Review\n~~~html', 'Review\n````html\n```'):
            with self.subTest(body=body):
                self.assert_not_posted(self.post(body), 'outside a code fence')

    def test_valid_verdicts_preserve_body_and_fixed_target(self):
        for verdict in ('CLEAR', 'BLOCKING'):
            body = 'Review `code` and $HOME literally.\n```csharp\nvar x = 1;\n```'
            with self.subTest(verdict=verdict):
                result = self.post(body, verdict)
                self.assertEqual(result.returncode, 0, result.stderr)
                binding = '<!-- REVIEW_RUN: 1234/2; HEAD: ' + 'a' * 40 + ' -->\n\n'
                marker = f'\n\n<!-- REVIEW_VERDICT: {verdict} -->'
                self.assertEqual(self.arguments.read_text(),
                                 'pr\ncomment\n42\n--repo\nexample/repo\n--body\n' + binding + body + marker + '\n')
                self.assertEqual(json.loads(self.receipt.read_text())['verdict'], verdict)
                self.assertEqual(self.verify().returncode, 0)

    def test_text_after_a_marker_in_the_review_is_kept(self):
        result = self.post('Reviewed.\n\n<!-- REVIEW_VERDICT: CLEAR -->\n\nI only ran static checks.')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('I only ran static checks.\n\n<!-- REVIEW_VERDICT: CLEAR -->', self.posted_body())

    def test_markers_in_the_review_cannot_add_or_change_a_verdict(self):
        # The pattern the merge scripts use (AssertPrGreenReviewHeuristics.ps1).
        merge_script_marker = re.compile(r'^\s*<!--\s*REVIEW_VERDICT:\s*(CLEAR|BLOCKING)\s*-->\s*$', re.I | re.M)
        for marker in ('<!-- REVIEW_VERDICT: BLOCKING -->', '  <!--review_verdict:blocking-->\t',
                       '<!--\nREVIEW_VERDICT:\nBLOCKING\n-->', '<!-- REVIEW_VERDICT: UNKNOWN -->',
                       '<!-- REVIEW_VERDICT: BLOCKING -->\r\n<!-- REVIEW_VERDICT: CLEAR -->',
                       '<!-- REVIEW_VERDICT: BLOCKING --> <!-- note -->',
                       '```html\n<!-- REVIEW_VERDICT: BLOCKING -->\n```',
                       '<!--\n<!-- REVIEW_VERDICT: CLEAR -->\nREVIEW_VERDICT: BLOCKING -->',
                       'text\u2028<!-- REVIEW_VERDICT: BLOCKING -->'):
            for body in (f'Before\n{marker}\nAfter', f'Before\n{marker}'):
                with self.subTest(body=body):
                    result = self.post(body, 'CLEAR')
                    self.assertEqual(result.returncode, 0, result.stderr)
                    posted = self.posted_body()
                    self.assertEqual(merge_script_marker.findall(posted), ['CLEAR'])
                    self.assertEqual(posted.splitlines()[-1], '<!-- REVIEW_VERDICT: CLEAR -->')
                    self.assertIn('Before', posted)
                    self.assertEqual(json.loads(self.receipt.read_text())['verdict'], 'CLEAR')
                    self.assertEqual(self.verify().returncode, 0)

    def test_failed_post_removes_previous_receipt(self):
        body = 'Reviewed the change.'
        self.assertEqual(self.post(body).returncode, 0)
        self.env['FAKE_GH_EXIT'] = '1'
        self.assertNotEqual(self.post(body).returncode, 0)
        self.assertFalse(self.receipt.exists())
        self.assertNotEqual(self.verify().returncode, 0)

    def test_failed_gh_call_reports_the_call_and_its_stderr_without_the_body(self):
        body = 'Secret review body that must stay out of the log.'
        self.env['FAKE_GH_EXIT'] = '1'
        self.env['FAKE_GH_STDERR'] = '\nHTTP 422: Validation Failed (https://api.github.com/repos/example/repo)\n'
        result = self.post(body)
        self.assertEqual(result.returncode, 1)
        self.assertIn('review posting failed: `gh pr comment` exited with 1: '
                      'HTTP 422: Validation Failed (https://api.github.com/repos/example/repo)', result.stderr)
        self.assertNotIn(body, result.stderr + result.stdout)
        self.assertNotIn('--body', result.stderr)

    def test_failed_gh_api_call_names_the_endpoint_and_caps_stderr(self):
        self.assertEqual(self.post('Reviewed.').returncode, 0)
        self.env['FAKE_GH_EXIT'] = '4'
        self.env['FAKE_GH_STDERR'] = 'x' * 5000
        result = self.verify()
        self.assertEqual(result.returncode, 1)
        self.assertIn('`gh api repos/example/repo/issues/comments/123` exited with 4: ' + 'x' * 2000 + ' [truncated]',
                      result.stderr)
        self.assertNotIn('x' * 2001, result.stderr)

    def test_failed_gh_call_without_stderr_says_so(self):
        self.env['FAKE_GH_EXIT'] = '1'
        result = self.post('Reviewed.')
        self.assertEqual(result.returncode, 1)
        self.assertIn('`gh pr comment` exited with 1: (no stderr)', result.stderr)

    def test_review_can_discuss_the_verdict_token(self):
        body = 'The helper writes `<!-- REVIEW_VERDICT: BLOCKING -->` from the verdict field.'
        result = self.post(body)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn(body, self.posted_body())
        self.assertEqual(self.verify().returncode, 0)

    def test_missing_malformed_or_wrong_target_receipt_fails(self):
        self.assertNotEqual(self.verify().returncode, 0)
        self.receipt.write_text('not json')
        self.assertNotEqual(self.verify().returncode, 0)
        self.assertEqual(self.post('Reviewed.').returncode, 0)
        self.env['PR_NUMBER'] = '43'
        self.assertNotEqual(self.verify().returncode, 0)

    def test_invalid_followup_removes_previous_receipt(self):
        self.assertEqual(self.post('Reviewed.').returncode, 0)
        self.assertNotEqual(self.publish('--verify-receipt').returncode, 0)
        self.assertFalse(self.receipt.exists())

    def test_missing_or_wrong_posted_url_does_not_create_receipt(self):
        for url in ('', 'https://github.com/example/repo/pull/43#issuecomment-123', 'not a URL'):
            with self.subTest(url=url):
                self.env['FAKE_GH_URL'] = url
                self.assertNotEqual(self.post('Reviewed.').returncode, 0)
                self.assertFalse(self.receipt.exists())

    def test_forged_receipt_without_a_github_comment_fails(self):
        self.receipt.write_text(json.dumps(dict(repository='example/repo', pr='42', verdict='CLEAR',
                                               comment_url=self.env['FAKE_GH_URL'], head_sha='a' * 40,
                                               body_sha256=hashlib.sha256(b'Reviewed.\n<!-- REVIEW_VERDICT: CLEAR -->').hexdigest())))
        self.assertNotEqual(self.verify().returncode, 0)

    def test_changed_deleted_stale_or_wrong_author_comment_fails(self):
        for change in ('body', 'deleted', 'created_at', 'user', 'issue_url'):
            with self.subTest(change=change):
                self.assertEqual(self.post('Reviewed.').returncode, 0)
                data = json.loads(self.comment.read_text())
                if change == 'deleted':
                    self.comment.unlink()
                else:
                    data[change] = {'body': 'Changed.\n<!-- REVIEW_VERDICT: CLEAR -->',
                                    'created_at': '2026-09-09T23:00:00Z',
                                    'user': {'login': 'someone-else'},
                                    'issue_url': 'https://api.github.com/repos/example/repo/issues/43'}[change]
                    self.comment.write_text(json.dumps(data))
                self.assertNotEqual(self.verify().returncode, 0)

    def test_changed_pr_head_fails(self):
        self.assertEqual(self.post('Reviewed.').returncode, 0)
        self.env['FAKE_HEAD_SHA'] = 'b' * 40
        self.assertNotEqual(self.verify().returncode, 0)

    def test_forged_receipt_cannot_reuse_another_runs_comment(self):
        self.assertEqual(self.post('Reviewed.').returncode, 0)
        comment = json.loads(self.comment.read_text())
        comment['body'] = comment['body'].replace('REVIEW_RUN: 1234/2;', 'REVIEW_RUN: 9999/2;')
        self.comment.write_text(json.dumps(comment))
        receipt = json.loads(self.receipt.read_text())
        receipt['body_sha256'] = hashlib.sha256(comment['body'].encode()).hexdigest()
        self.receipt.write_text(json.dumps(receipt))
        self.assertNotEqual(self.verify().returncode, 0)

    GATEWAY_TIMEOUT = 'HTTP 504: 504 Gateway Timeout (https://api.github.com/graphql)\n'

    def test_transient_post_failure_is_retried(self):
        for stderr in (self.GATEWAY_TIMEOUT, 'Post "https://api.github.com/graphql": read: connection reset by peer',
                       'Post "https://api.github.com/graphql": EOF', 'Post "https://api.github.com/graphql": unexpected EOF'):
            with self.subTest(stderr=stderr):
                self.comment.unlink(missing_ok=True)
                Path(f'{self.calls}.post').unlink(missing_ok=True)
                self.env.update(FAKE_GH_POST_FAILURES='1', FAKE_GH_STDERR=stderr)
                result = self.post('Reviewed.')
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(self.calls_of('post'), 2)
                self.assertEqual(result.stdout.strip(), self.env['FAKE_GH_URL'])
                self.assertEqual(self.verify().returncode, 0)

    def test_transient_failure_after_the_comment_landed_adopts_it_instead_of_posting_again(self):
        self.env.update(FAKE_GH_POST_FAILURES='1', FAKE_GH_POST_LANDS='1', FAKE_GH_STDERR=self.GATEWAY_TIMEOUT)
        result = self.post('Reviewed.')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls_of('post'), 1)
        self.assertEqual(result.stdout.strip(), self.env['FAKE_GH_URL'])
        self.assertEqual(self.verify().returncode, 0)

    def test_matching_comment_from_another_author_is_not_adopted(self):
        self.env.update(FAKE_GH_POST_FAILURES='1', FAKE_GH_POST_LANDS='1', FAKE_GH_STDERR=self.GATEWAY_TIMEOUT,
                        FAKE_GH_AUTHOR='someone-else')
        result = self.post('Reviewed.')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls_of('post'), 2)

    def test_failed_lookup_is_retried_before_posting_again(self):
        self.env.update(FAKE_GH_POST_FAILURES='1', FAKE_GH_POST_LANDS='1', FAKE_GH_API_FAILURES='1',
                        FAKE_GH_STDERR=self.GATEWAY_TIMEOUT)
        result = self.post('Reviewed.')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls_of('post'), 1)
        self.assertEqual(self.calls_of('api'), 2)

    def test_client_error_is_not_retried(self):
        self.env.update(FAKE_GH_POST_FAILURES='1',
                        FAKE_GH_STDERR='HTTP 422: Validation Failed (https://api.github.com/graphql)')
        result = self.post('Reviewed.')
        self.assertEqual(result.returncode, 1)
        self.assertEqual(self.calls_of('post'), 1)
        self.assertEqual(self.calls_of('api'), 0)
        self.assertFalse(self.receipt.exists())

    def test_exhausted_retries_fail_with_the_last_error(self):
        self.env.update(FAKE_GH_POST_FAILURES='99', FAKE_GH_STDERR=self.GATEWAY_TIMEOUT)
        result = self.post('Reviewed.')
        self.assertEqual(result.returncode, 1)
        self.assertIn('review posting failed: `gh pr comment` exited with 1: HTTP 504: 504 Gateway Timeout', result.stderr)
        self.assertEqual(self.calls_of('post'), 3)
        self.assertEqual(self.calls_of('api'), 3)
        self.assertFalse(self.receipt.exists())

    def test_exhausted_lookups_fail_with_the_last_lookup_error(self):
        self.env.update(FAKE_GH_POST_FAILURES='99', FAKE_GH_API_FAILURES='99', FAKE_GH_POST_STDERR='net/http: timeout',
                        FAKE_GH_API_STDERR='gh: Bad Gateway (HTTP 502)')
        result = self.post('Reviewed.')
        self.assertEqual(result.returncode, 1)
        self.assertIn('exited with 1: gh: Bad Gateway (HTTP 502)', result.stderr)
        self.assertNotIn('net/http: timeout', result.stderr)
        self.assertEqual(self.calls_of('post'), 1)
        self.assertEqual(self.calls_of('api'), 3)
        self.assertFalse(self.receipt.exists())

    def test_transient_read_failure_during_verification_is_retried(self):
        self.assertEqual(self.post('Reviewed.').returncode, 0)
        self.env.update(FAKE_GH_API_FAILURES='2', FAKE_GH_STDERR='gh: Bad Gateway (HTTP 502)')
        result = self.verify()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.calls_of('api'), 4)

    def test_exhausted_read_retries_fail_verification(self):
        self.assertEqual(self.post('Reviewed.').returncode, 0)
        self.env.update(FAKE_GH_API_FAILURES='99', FAKE_GH_STDERR='gh: Bad Gateway (HTTP 502)')
        result = self.verify()
        self.assertEqual(result.returncode, 1)
        self.assertIn('`gh api repos/example/repo/issues/comments/123` exited with 1: gh: Bad Gateway (HTTP 502)',
                      result.stderr)
        self.assertEqual(self.calls_of('api'), 4)


if __name__ == '__main__':
    unittest.main()
