const { updateSprites } = require('./sprites.cjs');

const conflict = 'S: Merge Conflict';
const branches = new Map([['stable', 'Branch: Stable'], ['staging', 'Branch: Staging']]);

function sizeLabel(lines) {
  return 'size/' + (lines < 10 ? 'XS' : lines < 100 ? 'S' : lines < 1000 ? 'M' : lines < 5000 ? 'L' : 'XL');
}

async function applyLabels(github, issue, pr, add, remove) {
  const labels = pr.labels.map(label => label.name);
  const missing = add.filter(name => !labels.includes(name));
  if (missing.length)
    await github.rest.issues.addLabels({ ...issue, labels: missing });
  for (const name of remove.filter(name => labels.includes(name))) {
    try {
      await github.rest.issues.removeLabel({ ...issue, name });
    } catch (error) {
      if (error.status !== 404) throw error; // Already removed by a concurrent update.
    }
  }
}

async function checkConflict(github, repo, pr) {
  if (pr.draft || pr.state !== 'open' || pr.mergeable == null) return;
  const issue = { ...repo, issue_number: pr.number };
  if (pr.mergeable) {
    await applyLabels(github, issue, pr, [], [conflict]);
  } else if (!pr.labels.some(label => label.name === conflict)) {
    await applyLabels(github, issue, pr, [conflict], []);
    await github.rest.issues.createComment({
      ...issue, body: 'This pull request has conflicts, please resolve those before we can evaluate the pull request.',
    });
  }
}

async function run({ github, context, core }) {
  const repo = context.repo;
  const pulls = github.rest.pulls;
  if (context.eventName === 'schedule') {
    const open = await github.paginate(pulls.list, { ...repo, state: 'open', per_page: 100 });
    for (const item of open) {
      if (item.draft) continue;
      const { data } = await pulls.get({ ...repo, pull_number: item.number });
      await checkConflict(github, repo, data);
    }
    return;
  }

  // Fork runs may have an empty pull_requests array. The run title is only a hint:
  // verify the PR against GitHub's run identity before performing any write.
  const source = context.payload.workflow_run;
  const match = /^PR ([1-9]\d{0,9}) (opened|reopened|synchronize|edited|ready_for_review|review_requested)$/.exec(source.display_title);
  if (!match || !source.head_repository) return;
  const [, number, action] = match;
  const pull = { ...repo, pull_number: Number(number) };
  const { data: pr } = await pulls.get(pull);
  if (pr.state !== 'open' || pr.head.repo?.id !== source.head_repository.id ||
      pr.head.ref !== source.head_branch || pr.head.sha !== source.head_sha ||
      pr.base.repo.id !== context.payload.repository.id ||
      (source.pull_requests?.length && !source.pull_requests.some(p => p.number === pr.number))) return;

  const issue = { ...repo, issue_number: pr.number };
  if (['opened', 'ready_for_review'].includes(action) && ['master', 'main', 'develop'].includes(pr.head.ref)) {
    await github.rest.issues.createComment({
      ...issue,
      body: `Thank you for contributing to DeepLagoon Station. Please submit your pull request from a feature branch instead of \`${pr.head.ref}\`. You can keep your work with \`git switch -c <branch_name>\`. See [our git usage documentation](https://docs.spacestation14.com/en/general-development/setup/git-for-the-ss14-developer.html).`,
    });
    await pulls.update({ ...pull, state: 'closed' });
    return;
  }

  const add = [], remove = [];
  if (action === 'opened') {
    if (!pr.labels.length) add.push('S: Untriaged');
    if (branches.has(pr.base.ref)) add.push(branches.get(pr.base.ref));
  }
  if (action === 'review_requested' && (pr.requested_reviewers.length || pr.requested_teams.length)) {
    add.push('S: Needs Review');
    remove.push('S: Awaiting Changes');
  }
  const changed = ['opened', 'synchronize', 'reopened'].includes(action);
  if (changed || action === 'edited') {
    const size = sizeLabel(pr.additions + pr.deletions);
    add.push(size);
    remove.push(...pr.labels.map(l => l.name).filter(name => name.startsWith('size/') && name !== size));
  }
  await applyLabels(github, issue, pr, add, remove);
  if (changed || action === 'ready_for_review') await checkConflict(github, repo, pr);
  if (changed) {
    core.setOutput('label', number);
    const files = await github.paginate(pulls.listFiles, { ...pull, per_page: 100 });
    await updateSprites(github, issue, pr, files);
  }
  if (['opened', 'edited', 'synchronize'].includes(action)) core.setOutput('title', number);
}

module.exports = { run, sizeLabel };
