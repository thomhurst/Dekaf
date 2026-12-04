"""Clear an inherited fork auto-merge request, or verify it with a read-only token."""
from datetime import datetime
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time


def gh_json(*args):
    return json.loads(subprocess.check_output(['gh', *args], text=True))


def inherited_request(pr, run_created_at):
    # Both timestamps come from GitHub in UTC. A re-arm after the CI run was created
    # belongs to a later explicit request. A tie conservatively requires disarming.
    request = pr['autoMergeRequest']
    return request is not None and datetime.fromisoformat(request['enabledAt']) <= datetime.fromisoformat(run_created_at)


def disarm(run):
    # The fork controls the title. Use it only to look up a PR, then match GitHub's
    # run metadata against the live PR before exercising the default branch's token.
    match = re.fullmatch(r'Disarm fork PR #([1-9][0-9]*)', run['display_title'])
    if not match:
        raise ValueError('Invalid fork PR number in run title')
    number = match[1]
    pr = gh_json('pr', 'view', number, '--json',
                 'state,baseRefName,isCrossRepository,headRepository,headRefName,headRefOid,autoMergeRequest')
    if (pr['state'] != 'OPEN' or pr['baseRefName'] != 'main' or not pr['isCrossRepository']
            or not pr['headRepository'] or pr['headRepository']['id'] != run['head_repository']['node_id']
            or pr['headRefName'] != run['head_branch'] or pr['headRefOid'] != run['head_sha']):
        print('Skipping a stale or unrelated fork CI run.')
        return
    if inherited_request(pr, run['created_at']):
        subprocess.run(['gh', 'pr', 'merge', number, '--disable-auto'], check=True)


def verify(number, run_created_at):
    # GitHub may already have disarmed a contributor push. Otherwise allow the
    # independently scheduled default-branch workflow time to do so.
    deadline = time.monotonic() + 240
    while True:
        pr = gh_json('pr', 'view', number, '--json', 'autoMergeRequest')
        if not inherited_request(pr, run_created_at):
            return
        if time.monotonic() >= deadline:
            raise RuntimeError(f'Fork PR #{number} still has its previous auto-merge request. '
                               'Check the Disarm fork auto-merge run before retrying CI.')
        time.sleep(5)


if __name__ == '__main__':
    event = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text())
    if sys.argv[1:] == ['disarm'] and os.environ['GITHUB_EVENT_NAME'] == 'workflow_run':
        disarm(event['workflow_run'])
    elif sys.argv[1:] == ['verify'] and os.environ['GITHUB_EVENT_NAME'] == 'pull_request':
        run = gh_json('api', f'repos/{os.environ["GH_REPO"]}/actions/runs/{os.environ["GITHUB_RUN_ID"]}')
        verify(str(event['number']), run['created_at'])
    else:
        sys.exit('Expected disarm on workflow_run or verify on pull_request')
