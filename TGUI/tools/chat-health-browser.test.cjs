// Exercise the standalone production chat entry point and its native health bridge.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const root = path.resolve(__dirname, '../../Resources/Web/DeepLagoon');
const bridgeAck = Buffer.from('R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7', 'base64');

(async () => {
  const received = [];
  const server = http.createServer((request, response) => {
    const url = new URL(request.url, 'http://localhost');
    if (url.pathname === '/bridge') {
      const type = decodeURIComponent(url.search.slice(1).split('&', 1)[0]);
      received.push(type);
      // Exercise the legacy Image transport with real browser caching.
      response.writeHead(200, { 'Content-Type': 'image/gif', 'Cache-Control': 'max-age=3600' }).end(bridgeAck);
      return;
    }
    const file = path.resolve(root, '.' + url.pathname);
    if (!file.startsWith(root + path.sep) || !fs.existsSync(file)) {
      response.writeHead(404).end();
      return;
    }
    response.setHeader('Content-Type', ({ '.html': 'text/html', '.js': 'application/javascript',
      '.css': 'text/css', '.woff2': 'font/woff2' })[path.extname(file)] || 'application/octet-stream');
    response.end(fs.readFileSync(file));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  let browser;
  try {
    browser = await chromium.launch({ channel: process.env.BROWSER_CHANNEL || 'msedge', headless: true });
    const page = await browser.newPage();
    const errors = [];
    page.on('pageerror', error => errors.push(String(error)));
    await page.addInitScript(() => {
      const NativeImage = window.Image;
      window.Image = class extends NativeImage {
        set src(value) {
          const prefix = 'res://deeplagoon/Web/DeepLagoon/bridge?';
          super.src = value.startsWith(prefix) ? '/bridge?' + value.slice(prefix.length) : value;
        }
      };
    });
    for (let reload = 0; reload < 2; reload++) {
      received.length = 0;
      if (reload) await page.reload();
      else await page.goto(`http://127.0.0.1:${server.address().port}/chat.html`);
      await page.waitForFunction(() => window.__tguiAppBooted__ === true, null, { timeout: 5000 });
      const waitForRequests = async (type, count) => {
        const deadline = Date.now() + 3000;
        while (received.filter(message => message === type).length < count && Date.now() < deadline) {
          await new Promise(resolve => setTimeout(resolve, 10));
        }
        assert.equal(received.filter(message => message === type).length, count, `Requests reaching the bridge for ${type}`);
      };
      await waitForRequests('ready', 1);
      for (let tick = 0; tick < 18; tick++) {
        await page.evaluate(tick => {
          window.update(JSON.stringify({ type: 'chat/replace', payload: [
            { type: 'system', html: `Chat health message ${tick}` },
          ] }));
          window.DeepLagoonHealth.ping();
        }, tick);
        await waitForRequests('health/pong', tick + 1);
      }
      await page.getByText('Chat health message 17', { exact: true }).waitFor();
      assert(!received.includes('health/error'));
    }
    const overlap = await page.evaluate(() => {
      const renderer = window.__chatRenderer__;
      const replace = lines => window.update(JSON.stringify({ type: 'chat/replace', payload: lines.map(
        text => ({ type: 'localchat', text, html: '<span class="say">' + text + '</span>' })) }));
      replace(['Один', 'Два', 'Три', 'Три']);
      const first = renderer.messages[0].node;
      replace(['Один', 'Новый', 'Три']);
      const retained = renderer.messages[0].node === first;
      const lines = renderer.visibleMessages.map(line => line.node.textContent);
      renderer.searchMessages('Один');
      replace(['Один', 'Новый', 'Три']);
      const searchClean = !renderer.rootNode.querySelector('.Chat__searchMatch');
      renderer.clearSearch();
      renderer.enableTimestamps = true;
      replace(['Один']);
      const timestamp = !!renderer.rootNode.querySelector('.ChatMessage__timestamp');
      renderer.enableTimestamps = false;
      replace(['Один']);
      return { retained, lines, searchClean, timestamp, cleared: !renderer.rootNode.querySelector('.ChatMessage__timestamp') };
    });
    assert.deepEqual(overlap, { retained: true, lines: ['Один', 'Новый', 'Три'],
      searchClean: true, timestamp: true, cleared: true });
    const history = await page.evaluate(() => {
      const renderer = window.__chatRenderer__;
      let played = 0, batches = 0;
      renderer.events.on('batchProcessed', () => batches++);
      renderer.playHighlightSound = () => { played++; };
      renderer.setHighlightSound(true);
      renderer.setHighlight('маяк', '#00ff00', false, false);
      renderer.enableTimestamps = true;
      const rows = Array.from({ length: 2500 }, (_, i) => ({
        type: 'localchat', html: '<span class="say">Строка ' + i + '</span>', text: 'Строка ' + i,
      }));
      rows[1].html = '<span class="say"><span style="font-weight:bold;">Маяк</span><br>&lt;test&gt;</span>';
      rows[2].html = '<span class="linkify">https://example.org/</span>';
      rows[3].html = '<span class="say">Маяк 🐟</span>';
      const replace = () => window.update(JSON.stringify({ type: 'chat/replace', payload: rows }));
      replace();
      replace();
      const nodes = renderer.rootNode.querySelectorAll('.ChatMessage');
      const result = {
        length: nodes.length, first: nodes[0].querySelector('span > .say').textContent,
        last: nodes[2499].querySelector('.say').textContent,
        rich: nodes[1].querySelector('.say').textContent,
        lineBreak: !!nodes[1].querySelector('br'), bold: nodes[1].querySelector('.say > span').style.fontWeight,
        link: nodes[2].querySelector('.linkify a').href,
        highlighted: nodes[3].querySelector('.Chat__highlight').textContent,
        timestamp: !!nodes[0].querySelector('.ChatMessage__timestamp'),
        matches: renderer.searchMessages('маяк').total, played, batches,
      };
      renderer.clearSearch();
      const live = { type: 'localchat', html: '<span class="say">Маяк онлайн</span>' };
      window.update(JSON.stringify({ type: 'chat/message', payload: [live, live] }));
      result.live = [played, batches, renderer.visibleMessages.at(-1).times];
      return result;
    });
    assert.deepEqual(history, {
      length: 2500, first: 'Строка 0', last: 'Строка 2499', rich: 'Маяк<test>', lineBreak: true,
      bold: 'bold', link: 'https://example.org/', highlighted: 'Маяк', timestamp: true,
      matches: 2, played: 0, batches: 0, live: [1, 1, 2],
    });
    assert.deepEqual(errors, []);
    console.log('PASS: production chat renders history and answers 36 health pings across reload without script errors');
  } finally {
    await browser?.close();
    await new Promise(resolve => server.close(resolve));
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
