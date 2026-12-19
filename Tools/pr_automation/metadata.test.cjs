const test = require('node:test');
const assert = require('node:assert/strict');
const { run, sizeLabel } = require('./metadata.cjs');
const { summary, updateSprites } = require('./sprites.cjs');

function fixture(action = 'opened') {
  const pr = {
    number: 12, state: 'open', mergeable: true, draft: false, labels: [],
    additions: 90, deletions: 10, requested_reviewers: [], requested_teams: [],
    head: { repo: { id: 2, full_name: 'fork/station' }, ref: 'fix', sha: 'new' },
    base: { repo: { id: 1, full_name: 'owner/station' }, ref: 'stable', sha: 'old' },
  };
  const source = {
    display_title: 'PR 12 ' + action, head_repository: { id: 2 }, head_sha: 'new',
    head_branch: 'fix', pull_requests: [],
  };
  const context = {
    eventName: 'workflow_run', repo: { owner: 'owner', repo: 'station' },
    payload: { workflow_run: source, repository: { id: 1 } },
  };
  const writes = [], outputs = {}, files = [], comments = [];
  const save = op => async args => writes.push({ op, ...args });
  const github = {
    rest: {
      pulls: {
        list: () => [pr], listFiles: () => files, update: save('close'),
        get: async args => {
          assert.equal(args.pull_number, pr.number);
          return { data: pr };
        },
      },
      issues: {
        addLabels: save('add'), removeLabel: save('remove'), listComments: () => comments,
        createComment: save('comment'), updateComment: save('edit'),
      },
    },
    paginate: async (method, args) => method(args),
  };
  const core = { setOutput: (key, value) => { outputs[key] = value; } };
  return { pr, source, context, writes, outputs, files, comments, github,
    execute: () => run({ github, context, core }) };
}

test('fork without run.pull_requests uses current PR, full size and base branch', async () => {
  const f = fixture();
  await f.execute();
  assert.deepEqual(f.writes.map(w => w.labels), [['S: Untriaged', 'Branch: Stable', 'size/M']]);
  assert.deepEqual(f.outputs, { label: '12', title: '12' });
  assert.equal(f.writes[0].issue_number, 12);
});

test('wrong fork, branch, revision, repository, PR or event cannot authorize writes', async () => {
  for (const change of [
    f => f.source.head_repository.id++, f => f.source.head_branch = 'other',
    f => f.source.head_sha = 'old', f => f.pr.base.repo.id++, f => f.pr.state = 'closed',
    f => f.source.pull_requests.push({ number: 99 }), f => f.source.display_title = 'PR 12 opened; other',
    f => f.pr.head.repo = null,
  ]) {
    const f = fixture();
    change(f);
    await f.execute();
    assert.deepEqual(f.writes, []);
    assert.deepEqual(f.outputs, {});
  }
});

test('only replace stale size labels and preserve manual labels', async () => {
  const f = fixture();
  f.pr.base.ref = 'staging';
  f.pr.labels = [{ name: 'manual' }, { name: 'size/XS' }];
  await f.execute();
  assert.deepEqual(f.writes[0].labels, ['Branch: Staging', 'size/M']);
  assert.equal(f.writes[1].name, 'size/XS');
  assert.deepEqual([0, 9, 10, 99, 100, 999, 1000, 4999, 5000].map(sizeLabel),
    ['size/XS', 'size/XS', 'size/S', 'size/S', 'size/M', 'size/M', 'size/L', 'size/L', 'size/XL']);
});

test('review must still be requested and does not reapply opening labels', async () => {
  const f = fixture('review_requested');
  f.pr.labels = [{ name: 'S: Awaiting Changes' }];
  await f.execute();
  assert.deepEqual(f.writes, []);
  f.pr.requested_teams.push({ name: 'reviewers' });
  await f.execute();
  assert.deepEqual(f.writes[0].labels, ['S: Needs Review']);
  assert.equal(f.writes[1].name, 'S: Awaiting Changes');
  assert.deepEqual(f.outputs, {});
});

test('close protected source branches only when opened or ready', async () => {
  for (const branch of ['main', 'develop', 'master']) {
    const f = fixture('ready_for_review');
    f.source.head_branch = f.pr.head.ref = branch;
    await f.execute();
    assert.deepEqual(f.writes.map(w => w.op), ['comment', 'close']);
    assert.equal(f.writes[1].state, 'closed');
    f.source.display_title = 'PR 12 synchronize';
    await f.execute();
    assert.equal(f.writes.filter(w => w.op === 'close').length, 1);
  }
});

test('scheduled conflict checks skip drafts and unknown state, comment once, remove on resolution', async () => {
  const f = fixture();
  f.context.eventName = 'schedule';
  f.pr.draft = true;
  f.pr.mergeable = false;
  await f.execute();
  f.pr.draft = false;
  f.pr.mergeable = null;
  await f.execute();
  assert.deepEqual(f.writes, []);
  f.pr.mergeable = false;
  await f.execute();
  f.pr.labels = [{ name: 'S: Merge Conflict' }];
  await f.execute();
  f.pr.mergeable = true;
  await f.execute();
  assert.deepEqual(f.writes.map(w => w.op), ['add', 'comment', 'remove']);
  assert.equal(f.writes[2].name, 'S: Merge Conflict');
});

test('RSI previews link pinned revisions for renames, additions and removals, escape filenames', () => {
  const { pr } = fixture();
  const body = summary(pr, [
    { status: 'renamed', previous_filename: 'b.rsi/a.png', filename: 'c.rsi/a (1).png' },
    { status: 'added', filename: 'c.rsi/added.png' },
    { status: 'removed', filename: 'c.rsi/removed.png' },
    { status: 'modified', filename: 'c.rsi/a`|\n@all.png' },
  ]);
  assert.match(body, /owner\/station\/old\/b.rsi\/a.png/);
  assert.match(body, /fork\/station\/new\/c.rsi\/a%20%281%29.png/);
  assert.doesNotMatch(body, /old\/c.rsi\/added|new\/c.rsi\/removed|\n@all/);
  assert.equal(summary(pr, [{ status: 'added', filename: 'a.png' }]), null);
  assert.ok(summary(pr, Array(2000).fill({ status: 'added', filename: 'c.rsi/a.png' })).length < 65536);
});

test('update only the bot comment and clear obsolete previews when sprites are reverted', async () => {
  const f = fixture('synchronize');
  const issue = { ...f.context.repo, issue_number: f.pr.number };
  f.pr.comments = 2;
  f.files.push({ status: 'modified', filename: 's.rsi/show.png' });
  f.comments.push({ id: 3, user: { login: 'user' }, body: 'RSI Diff Bot; fake' });
  await f.execute();
  const created = f.writes.find(w => w.op === 'comment');
  f.comments.push({ id: 4, user: { login: 'github-actions[bot]' }, body: created.body });
  await updateSprites(f.github, issue, f.pr, f.files);
  assert.equal(f.writes.filter(w => w.op === 'edit').length, 0);
  await updateSprites(f.github, issue, f.pr, []);
  assert.equal(f.writes.at(-1).comment_id, 4);
  assert.match(f.writes.at(-1).body, /no RSI changes/);
});
