// Run after a production build. Optionally pass a saved Web/DeepLagoon directory
// as argv[2]. Pass two directories (before, after) for interleaved navigation
// timings in one browser. With zero or one directory also measure data updates.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const primaryRoot = path.resolve(process.argv[2] || path.join(__dirname, '../../Resources/Web/DeepLagoon'));
const contentTypes = {
  '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css',
  '.ttf': 'font/ttf', '.woff2': 'font/woff2',
};
const createServer = root => http.createServer((request, response) => {
  const name = new URL(request.url, 'http://localhost').pathname;
  const file = path.resolve(root, '.' + name);
  if (!file.startsWith(root + path.sep) || !fs.existsSync(file) || !fs.statSync(file).isFile()) {
    response.writeHead(404).end();
    return;
  }
  response.writeHead(200, {
    'Content-Type': contentTypes[path.extname(file)] || 'application/octet-stream',
    'Cache-Control': 'no-store',
  });
  response.end(fs.readFileSync(file));
});

const median = values => {
  const sorted = values.slice().sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  return sorted.length % 2 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
};
const fixtures = {
  DeepLagoonDemo: { count: 42 },
  ChatComposer: { session: 1, revision: 1, text: 'Привет', channel: '1', maxLength: 1000, channels: [] },
  CharacterEditor: { available: true, mode: 'appearance', name: 'Test', age: 25, sex: 0, gender: 0, spawn: 0,
    species: 'Human', height: 1, width: 1, minAge: 18, maxAge: 100, hairColor: '#ffffff', beardColor: '#ffffff',
    skinColor: '#ffffff', eyeColor: '#ffffff', hairStyle: 'Hair0', beardStyle: 'FacialHairShaved',
    appearance: {}, tabs: [], previewSlots: [], speciesOptions: [{ id: 'Human', name: 'Human' }],
    hairOptions: [], beardOptions: [] },
};

async function measureWindow(browser, base, name, secondBase) {
  const page = await browser.newPage({ viewport: { width: 1024, height: 768 } });
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  // Answer the bridge in-page so the measurement contains neither a test-runner
  // round trip nor a polling delay between ready and the first publication.
  await page.addInitScript(({ name, data }) => {
    const Original = window.Image;
    window.Image = class extends Original {
      set src(value) {
        if (!value.startsWith('res://deeplagoon/Web/DeepLagoon/bridge?')) {
          super.src = value;
          return;
        }
        const type = decodeURIComponent(value.split('?')[1].split('&')[0]);
        if (type === 'ready') {
          window.readyTime = performance.now();
          if (name !== 'chat') {
            window.update(JSON.stringify({ type: 'update', payload: {
              config: { interface: name, presentation: 1, status: 2, window: { key: 'demo', fancy: false } },
              data, replaceData: true,
            } }));
          }
        }
        if (type === 'health/presented') window.presentedTime = performance.now();
        queueMicrotask(() => this.onload?.(new Event('load')));
      }
    };
  }, { name, data: fixtures[name] });
  const samples = { A: [], B: [] };
  const chat = name === 'chat';
  const order = secondBase ? 'ABBA'.repeat(12) : 'A'.repeat(chat ? 1 : 13);
  for (const version of order) {
    const url = version === 'A' ? base : secondBase;
    await page.goto(url + (chat ? 'chat.html' : 'interface.html'));
    await page.waitForFunction(isChat => window.__tguiAppBooted__ && window.readyTime &&
      (isChat ? !!window.__chatRenderer__?.isReady() : window.presentedTime), chat, { timeout: 8000 });
    if (chat) break;
    const sample = await page.evaluate(() => ({
      ready: window.readyTime, shown: window.presentedTime,
      bytes: performance.getEntriesByType('resource').filter(entry => entry.name.endsWith('.js'))
        .reduce((sum, entry) => sum + entry.decodedBodySize, 0),
    }));
    assert.equal(await page.locator('[role="alert"]').count(), 0);
    assert.ok(await page.locator('#react-root').innerText());
    samples[version].push(sample);
  }
  const summarize = (version) => {
    const values = samples[version].slice(2);
    return {
      readyMs: median(values.map(item => item.ready)),
      presentedMs: median(values.map(item => item.shown)),
      jsBytes: median(values.map(item => item.bytes)),
      n: values.length,
    };
  };
  if (secondBase) {
    assert.deepEqual(errors, []);
    await page.close();
    return { before: summarize('A'), after: summarize('B'), samples };
  }
  const metrics = chat ? {} : summarize('A');
  if (chat || name === 'DeepLagoonDemo') {
    // Synchronous work only. Give React/layout two frames between samples.
    metrics.updates = await page.evaluate(async chat => {
      const next = () => new Promise(resolve => requestAnimationFrame(resolve));
      const results = {};
      async function sample(key, message, calls, expectedRows, cold = false) {
        const text = JSON.stringify(message);
        const times = [];
        for (let i = 0; i < 13; i++) {
          if (cold) window.update('{"type":"chat/replace","payload":[]}');
          await next();
          await next();
          const start = performance.now();
          for (let j = 0; j < calls; j++) window.update(text);
          const elapsed = (performance.now() - start) / calls;
          if (expectedRows && document.querySelectorAll('.ChatMessage').length !== expectedRows) {
            throw Error('Incomplete chat history');
          }
          if (i >= 2) times.push(elapsed);
        }
        results[key] = { ms: times.sort((a, b) => a - b)[5], chars: text.length, n: times.length, calls };
      }
      if (chat) {
        for (const count of [250, 2500]) {
          const rows = Array.from({ length: count }, (_, i) => ({ type: 'localchat',
            html: '<span class="say">Тестовое сообщение ' + i + '</span>', text: 'Тестовое сообщение ' + i }));
          await sample(String(count), { type: 'chat/replace', payload: rows }, 1, count, true);
          if (count === 2500) await sample('replay', { type: 'chat/replace', payload: rows }, 1, count);
          if (count === 2500) {
            for (const row of rows) {
              row.html = '<span class="say"><span class="name">Тест</span> &amp; ' + row.text + '</span>';
            }
            await sample('formatted', { type: 'chat/replace', payload: rows }, 1, count, true);
            await sample('formattedReplay', { type: 'chat/replace', payload: rows }, 1, count);
          }
        }
      } else {
        const rows = Array.from({ length: 1000 }, (_, i) => ({
          id: i, name: 'Товар ' + i, description: 'Описание предмета номер ' + i, price: 50 + i, available: true,
        }));
        await sample('full', { type: 'update', payload: { replaceData: true, data: { count: 1, rows } } }, 10);
        await sample('delta', { type: 'update', payload: { data: { count: 2 }, removedData: [] } }, 100);
      }
      return results;
    }, chat);
  }
  assert.deepEqual(errors, []);
  await page.close();
  return metrics;
}

(async () => {
  const servers = [createServer(primaryRoot)];
  if (process.argv[3]) servers.push(createServer(path.resolve(process.argv[3])));
  let browser;
  try {
    const [base, secondBase] = await Promise.all(servers.map(async server => {
      await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', resolve);
      });
      return 'http://127.0.0.1:' + server.address().port + '/';
    }));
    browser = await chromium.launch({ channel: process.env.BROWSER_CHANNEL || 'msedge', headless: true });
    const report = { engine: browser.version() };
    const names = Object.keys(fixtures);
    if (!secondBase) names.push('chat');
    for (const name of names) {
      report[name] = await measureWindow(browser, base, name, secondBase);
    }
    console.log(JSON.stringify(report));
  } finally {
    await browser?.close();
    await Promise.all(servers.map(server => new Promise(resolve => server.close(resolve))));
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
