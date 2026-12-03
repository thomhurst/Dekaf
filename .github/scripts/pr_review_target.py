"""Resolve an open review target using GitHub metadata before granting write access."""
import json
import os
from pathlib import Path
import re
import subprocess


def resolve(event, get_pull):
    run = event.get('workflow_run')
    if run is None:
        number = str(event['inputs']['pr_number'])
    elif len(run['pull_requests']) == 1:
        number = str(run['pull_requests'][0]['number'])
    else:
        # Fork runs can omit pull_requests. The title is only a lookup hint;
        # the run's GitHub-supplied source identity must match the live PR.
        match = re.fullmatch(r'Check repository artifacts for PR #([1-9][0-9]*)', run['display_title'])
        if not match:
            raise ValueError('Expected the PR number in the artifact-policy run title')
        number = match[1]
        if run['pull_requests'] and not any(str(pr['number']) == number for pr in run['pull_requests']):
            return None

    if not re.fullmatch(r'[1-9][0-9]*', number):
        raise ValueError('Expected a positive pull request number')
    pr = get_pull(number)
    if pr['state'] != 'open' or pr['base']['repo']['id'] != event['repository']['id']:
        return None
    head = pr['head']
    if run is not None:
        if (not head['repo'] or not run['head_repository']
                or head['repo']['id'] != run['head_repository']['id']
                or head['ref'] != run['head_branch'] or head['sha'] != run['head_sha']
                or pr['user']['login'] == 'dependabot[bot]' or head['ref'].startswith('renovate/')):
            return None
    return {'number': number, 'head': head['sha'], 'base': pr['base']['sha']}


def get_pull(number):
    result = subprocess.run(['gh', 'api', f'repos/{os.environ["GITHUB_REPOSITORY"]}/pulls/{number}'],
                            check=True, capture_output=True, text=True)
    return json.loads(result.stdout)


if __name__ == '__main__':
    target = resolve(json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text()), get_pull)
    if target is None:
        print('Skipping review: the run has no matching eligible open pull request.')
    else:
        with open(os.environ['GITHUB_OUTPUT'], 'a') as output:
            for name, value in target.items():
                print(f'{name}={value}', file=output)
