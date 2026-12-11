"""Validate the review contract and retain proof of a successful posting."""
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time


# At least as broad as the marker pattern in scripts/AssertPrGreenReviewHeuristics.ps1,
# which ignores case and accepts indentation and line breaks inside the comment.
MARKER_IN_TEXT = re.compile(r'^[^\S\n]*<!--\s*REVIEW_VERDICT:\s*[^\n]*?\s*-->[^\S\n]*$', re.IGNORECASE | re.MULTILINE)


def review_body(output):
    """Build the comment from the structured output. Only its verdict field decides the marker."""
    if not output.strip():
        raise ValueError('no review was produced: the review action returned no structured output '
                         '(see the review job for the reason)')
    try:
        data = json.loads(output)
    except json.JSONDecodeError:
        raise ValueError('the review action returned structured output that is not JSON') from None
    if not isinstance(data, dict) or not isinstance(data.get('review'), str):
        raise ValueError('the structured output has no review text')
    if data.get('verdict') not in ('CLEAR', 'BLOCKING'):
        raise ValueError('the structured output has no CLEAR or BLOCKING verdict')
    review = '\n'.join(data['review'].splitlines())
    # Removing a marker can join the text around it into another one.
    while MARKER_IN_TEXT.search(review):
        review = MARKER_IN_TEXT.sub('', review)
    if not review.strip():
        raise ValueError('the structured output has no review text')
    return f'{review.rstrip()}\n\n<!-- REVIEW_VERDICT: {data["verdict"]} -->'


def verdict(body):
    lines = body.rstrip().splitlines()
    marker = re.fullmatch(r'<!-- REVIEW_VERDICT: (CLEAR|BLOCKING) -->', lines[-1]) if lines else None
    marker_lines = [line for line in lines if re.fullmatch(r'<!-- REVIEW_VERDICT: .* -->', line)]
    if marker is None or len(marker_lines) != 1:
        raise ValueError('review must end with exactly one CLEAR or BLOCKING verdict marker')
    if not '\n'.join(lines[:-1]).strip():
        raise ValueError('review must contain an explanation before its verdict')
    fence = None
    for line in lines[:-1]:
        match = re.match(r' {0,3}(`{3,}|~{3,})(.*)$', line)
        if match:
            delimiter, suffix = match.groups()
            if fence is None:
                fence = delimiter
            elif delimiter[0] == fence[0] and len(delimiter) >= len(fence) and not suffix.strip():
                fence = None
    if fence is not None:
        raise ValueError('review verdict must be outside a code fence')
    return marker[1]


def verify_receipt(receipt, repo, pr):
    data = json.loads(receipt.read_text(encoding='utf-8'))
    if (not isinstance(data, dict) or data.get('repository') != repo or data.get('pr') != pr
            or data.get('verdict') not in ('CLEAR', 'BLOCKING')
            or data.get('head_sha') != os.environ['REVIEW_HEAD_SHA']):
        raise ValueError('no validated review was posted to this pull request')
    identity = comment_identity(data.get('comment_url', ''), repo, pr)
    comment = github_json(f'repos/{repo}/issues/comments/{identity}')
    api_url = os.environ.get('GITHUB_API_URL', 'https://api.github.com').rstrip('/')
    if (comment['issue_url'] != f'{api_url}/repos/{repo}/issues/{pr}'
            or comment['user']['login'] != 'github-actions[bot]'):
        raise ValueError('review comment has the wrong pull request or author')
    created = datetime.fromisoformat(comment['created_at'].replace('Z', '+00:00'))
    started = datetime.fromisoformat(os.environ['REVIEW_STARTED_AT'].replace('Z', '+00:00'))
    if created < started:
        raise ValueError('review comment predates this invocation')
    body = comment['body']
    if not body.startswith(review_binding() + '\n\n'):
        raise ValueError('review comment belongs to another invocation or head')
    if verdict(body) != data['verdict'] or hashlib.sha256(body.encode()).hexdigest() != data.get('body_sha256'):
        raise ValueError('posted review body differs from the receipt')
    if github_json(f'repos/{repo}/pulls/{pr}')['head']['sha'] != os.environ['REVIEW_HEAD_SHA']:
        raise ValueError('pull request head changed after review started')


# Seconds to wait after each failed attempt, about 30 s in total. Tests shorten them.
RETRY_DELAYS = (5, 10, 15)

# gh reports HTTP failures as "HTTP 504: ..." and network failures with Go's error text.
TRANSIENT_FAILURE = re.compile(r'\bHTTP 5\d\d\b|connection reset|connection refused|broken pipe|\bEOF\b'
                               r'|timeout|timed out|temporary failure|no such host', re.IGNORECASE)


def retry_delays():
    delays = os.environ.get('REVIEW_RETRY_DELAYS')
    return tuple(float(delay) for delay in delays.split(',')) if delays else RETRY_DELAYS


def is_transient(error):
    """A 5xx response or a network failure; 4xx responses and other failures are final."""
    return TRANSIENT_FAILURE.search(error.stderr or '') is not None


def gh(*arguments):
    return subprocess.run(['gh', *arguments], check=True, capture_output=True, text=True)


def github_json(endpoint):
    """Read an API endpoint, retrying transient failures: a read has no side effect."""
    for delay in retry_delays():
        try:
            return json.loads(gh('api', endpoint).stdout)
        except subprocess.CalledProcessError as error:
            if not is_transient(error):
                raise
        time.sleep(delay)
    return json.loads(gh('api', endpoint).stdout)


def posted_comment_url(repo, pr, body):
    """Find this invocation's comment: a post that failed with a 5xx or a timeout may still have landed."""
    listed = gh('api', f'repos/{repo}/issues/{pr}/comments?per_page=100', '--paginate', '--jq', '.[] | tojson')
    for line in listed.stdout.splitlines():
        comment = json.loads(line)
        if comment['user']['login'] == 'github-actions[bot]' and comment['body'] == body:
            return comment['html_url']
    return None


def post_comment(repo, pr, body):
    """Post the review, retrying transient failures without ever posting it twice."""
    may_post = True
    for delay in retry_delays():
        if may_post:
            try:
                return gh('pr', 'comment', pr, '--repo', repo, '--body', body).stdout.strip()
            except subprocess.CalledProcessError as post_error:
                if not is_transient(post_error):
                    raise
                error = post_error
        time.sleep(delay)
        try:
            url = posted_comment_url(repo, pr, body)
        except subprocess.CalledProcessError as lookup_error:
            if not is_transient(lookup_error):
                raise
            error = lookup_error
            # Posting again before the lookup succeeds could duplicate the comment.
            may_post = False
            continue
        if url is not None:
            return url
        may_post = True
    raise error


def review_binding():
    return (f'<!-- REVIEW_RUN: {os.environ["GITHUB_RUN_ID"]}/{os.environ["GITHUB_RUN_ATTEMPT"]}; '
            f'HEAD: {os.environ["REVIEW_HEAD_SHA"]} -->')


def comment_identity(url, repo, pr):
    match = re.fullmatch(r'https://[^/\s]+/' + re.escape(repo) + r'/pull/' + re.escape(pr) + r'#issuecomment-(\d+)', url)
    if match is None:
        raise ValueError('GitHub did not return the posted review comment URL')
    return match[1]


GH_STDERR_LIMIT = 2000


def failed_gh_call(error):
    """Name the failed gh call and its stderr, but never the full command: it can include the review body."""
    # Every call puts the subcommand in the first three arguments: 'gh pr comment' or 'gh api <endpoint>'.
    call = ' '.join(str(argument) for argument in error.cmd[:3])
    stderr = (error.stderr or '').strip()
    if len(stderr) > GH_STDERR_LIMIT:
        stderr = stderr[:GH_STDERR_LIMIT] + ' [truncated]'
    return f'`{call}` exited with {error.returncode}: {stderr or "(no stderr)"}'


def main():
    repo, pr = os.environ['GH_REPO'], os.environ['PR_NUMBER']
    receipt = Path(os.environ['REVIEW_RECEIPT'])
    if sys.argv[1:] == ['--verify-receipt']:
        verify_receipt(receipt, repo, pr)
        return
    # An unsuccessful final attempt must not reuse an earlier successful receipt.
    receipt.unlink(missing_ok=True)
    body = review_body(sys.argv[2] if len(sys.argv) == 3 and sys.argv[1] == 'post' else '')
    result = verdict(body)
    # Bind the public evidence to this run.
    body = review_binding() + '\n\n' + body
    url = post_comment(repo, pr, body)
    comment_identity(url, repo, pr)
    receipt.write_text(json.dumps(dict(repository=repo, pr=pr, verdict=result, comment_url=url,
                                      head_sha=os.environ['REVIEW_HEAD_SHA'],
                                      body_sha256=hashlib.sha256(body.encode()).hexdigest())), encoding='utf-8')
    print(url)


if __name__ == '__main__':
    try:
        main()
    except ValueError as error:
        print(f'review posting failed: {error}', file=sys.stderr)
        sys.exit(1)
    except subprocess.CalledProcessError as error:
        print(f'review posting failed: {failed_gh_call(error)}', file=sys.stderr)
        sys.exit(1)
    except (KeyError, OSError) as error:
        print(f'review posting failed: {type(error).__name__}', file=sys.stderr)
        sys.exit(1)
