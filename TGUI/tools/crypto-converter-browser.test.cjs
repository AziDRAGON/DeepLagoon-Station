const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const resources = path.resolve(__dirname, '../../Resources/Web/DeepLagoon');
(async () => {
  const server = http.createServer((req, res) => {
    const file = path.resolve(resources, '.' + new URL(req.url, 'http://localhost').pathname);
    if (!file.startsWith(resources + path.sep) || !fs.existsSync(file) || !fs.statSync(file).isFile()) return res.writeHead(404).end();
    res.setHeader('Content-Type', ({ '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.woff2': 'font/woff2' })[path.extname(file)] || 'application/octet-stream');
    res.end(fs.readFileSync(file));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  let browser;
  try {
    browser = await chromium.launch({ channel: 'msedge', headless: true });
    const page = await browser.newPage({ viewport: { width: 500, height: 650 } });
    const errors = []; page.on('pageerror', error => errors.push(String(error)));
    await page.addInitScript(() => {
      window.__sent = []; const Original = window.Image;
      window.Image = class extends Original { set src(value) {
        if (!value.startsWith('res://deeplagoon/Web/DeepLagoon/bridge?')) { super.src = value; return; }
        const [type, payload] = value.split('?')[1].split('&');
        window.__sent.push({ type: decodeURIComponent(type), payload: JSON.parse(decodeURIComponent(payload)) });
        queueMicrotask(() => this.onload?.(new Event('load')));
      } };
    });
    await page.goto(`http://127.0.0.1:${server.address().port}/interface.html`);
    await page.waitForFunction(() => window.__tguiAppBooted__);
    const labels = { title: 'GOI → TC', online: 'Работает', offline: 'Нет питания', wallet: 'Кошелёк', unbound: 'Не подключён',
      balance: 'Баланс', spot: 'Курс', average: 'Средний курс', chance: 'Шанс', cost: 'Только при успехе',
      remaining: 'До попытки', produced: 'Выдано', bind: 'Подключить', stop: 'Отключить', refresh: 'Обновить' };
    const data = { labels, bound: false, powered: true, busy: false, canControl: false,
      asset: 'GOI', reward: 'TC', coins: 10, produced: 0, remaining: 600, spot: '20000', average: '20000', chance: '25%', balance: '30', address: 'ABC123' };
    const publish = () => page.evaluate(data => window.update(JSON.stringify({ type: 'update', payload: {
      replaceData: true, replaceStaticData: true, resetPartialData: true,
      config: { interface: 'CryptoConverter', title: 'GOI → TC', status: 2, window: { key: 'deeplagoon', fancy: false } }, static_data: {}, data,
    } })), data);
    await publish();
    await page.getByText('10 GOI → 1 TC', { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Подключить', exact: true }).click();
    assert.equal(await page.evaluate(() => window.__sent.some(m => m.type === 'act/bind')), true);
    data.bound = true; await publish();
    assert.equal(await page.getByRole('button', { name: 'Отключить', exact: true }).isDisabled(), true, 'Another character must not control a bound machine.');
    data.canControl = true; data.remaining = 599; await publish();
    await page.getByText('9:59', { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Отключить', exact: true }).click();
    assert.equal(await page.evaluate(() => window.__sent.some(m => m.type === 'act/stop')), true);
    data.busy = true; await publish();
    assert.equal(await page.getByRole('button', { name: 'Подключить', exact: true }).isDisabled(), true);
    for (const width of [500, 360]) {
      await page.setViewportSize({ width, height: 650 });
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    }
    assert.deepEqual(errors, []);
    console.log('Converter: connection/stop bridge, owner controls, countdown, busy state and narrow layout passed.');
  } finally { await browser?.close(); await new Promise(resolve => server.close(resolve)); }
})().catch(error => { console.error(error); process.exitCode = 1; });
