const marker = 'RSI Diff Bot';
const isSprite = path => /\.rsi\/[^/]+\.png$/i.test(path);

function image(ref, path) {
  if (!isSprite(path)) return '—';
  const encoded = path.split('/').map(part => encodeURIComponent(part)
    .replace(/[!'()*]/g, c => '%' + c.charCodeAt(0).toString(16))).join('/');
  return `![](https://raw.githubusercontent.com/${ref.repo.full_name}/${ref.sha}/${encoded})`;
}

function summary(pr, files) {
  let body = `${marker}; head commit ${pr.head.sha} merging into ${pr.base.sha}\n\nState | Before | After\n--- | --- | ---\n`;
  let count = 0;
  for (const { status, filename, previous_filename } of files) {
    const before = status === 'added' ? null : previous_filename || filename;
    const after = status === 'removed' ? null : filename;
    if (!isSprite(before) && !isSprite(after)) continue;
    const name = (isSprite(after) ? after : before).replace(/[`|\r\n]/g, '_');
    const row = `\`${name}\` | ${image(pr.base, before)} | ${image(pr.head, after)}\n`;
    if (body.length + row.length > 64000)
      return body + '\nSee Files changed for the remaining sprites.';
    body += row;
    count++;
  }
  return count ? body : null;
}

async function updateSprites(github, issue, pr, files) {
  const body = summary(pr, files);
  if (!body && !pr.comments) return;
  const issues = github.rest.issues;
  const comments = await github.paginate(issues.listComments, { ...issue, per_page: 100 });
  const existing = comments.find(c => c.user?.login === 'github-actions[bot]' && c.body?.startsWith(marker + ';'));
  if (!existing) {
    if (body) await issues.createComment({ ...issue, body });
    return;
  }
  const updated = body || `${marker}; no RSI changes at ${pr.head.sha}.`;
  if (existing.body !== updated)
    await issues.updateComment({ owner: issue.owner, repo: issue.repo, comment_id: existing.id, body: updated });
}

module.exports = { summary, updateSprites };
