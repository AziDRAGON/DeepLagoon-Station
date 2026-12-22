// Production-bundle browser check. Run after building TGUI; requires Playwright and a browser.
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const playwright = require(process.env.TATTOO_PLAYWRIGHT || 'playwright');
const root = path.resolve(__dirname, '../..');
const assets = path.join(root, 'Resources/Web/DeepLagoon');
const output = path.join(root, '.local/codex/tattoo-editor/browser');
fs.mkdirSync(output, { recursive: true });
const torsoPng = fs.readFileSync(path.join(root, 'Resources/Textures/Mobs/Species/Human/parts.rsi/torso_m.png')).toString('base64');
let masks;
let state = { tattoos: [], parts: [{ id: 'Chest', name: 'Грудь', color: '#D6AB91FF', covered: false,
  frames: [] }], maxTattoos: 8, maxStrokes: 64, maxPoints: 512, machine: false };
const messages = [];
const errors = []; let bakeChunks = [];
let exportedTattoo;
let acceptNewImport = false;
let delayBake = false, releaseBake;
let testInterface = 'TattooStudio';
const server = http.createServer((request, response) => {
  if (request.url === '/') {
    response.setHeader('Content-Type', 'text/html');
    response.end(`<!doctype html><meta charset="utf-8"><link rel="stylesheet" href="/tgui.bundle.css">
      <div id="react-root"></div><script>
      window.__windowId__='test';window.__updateQueue__=[];window.update=m=>window.__updateQueue__.push(m);
      window.Byond={parseJson:v=>typeof v==='string'?JSON.parse(v):v,topic:v=>window.testTopic(v),winset:()=>{},
        winget:(_id,key)=>Promise.resolve(key==='size'?'920,720':'0,0'),command:()=>{},loadCss:()=>{},loadJs:()=>{}};
      </script><script type="module" src="/tgui.bundle.js"></script>`);
    return;
  }
  const file = path.resolve(assets, '.' + request.url);
  if (!file.startsWith(assets + path.sep) || !fs.existsSync(file)) { response.writeHead(404).end(); return; }
  response.setHeader('Content-Type', file.endsWith('.js') ? 'text/javascript' : 'text/css');
  fs.createReadStream(file).pipe(response);
});

(async () => {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const browser = await playwright.chromium.launch({ headless: true,
    channel: process.env.TATTOO_BROWSER_CHANNEL || (process.platform === 'win32' ? 'msedge' : undefined) });
  const page = await browser.newPage({ viewport: { width: 920, height: 760 } });
  page.on('pageerror', error => errors.push(error.message));
  const publish = () => page.evaluate(({ data, interfaceName }) => window.update(JSON.stringify({ type: 'update', payload: {
    replaceData: true, config: { interface: interfaceName, title: 'Тату-машинка', status: 2, window: { key: 'test', fancy: false } }, data,
  } })), { data: state, interfaceName: testInterface });
  await page.exposeFunction('testTopic', async value => {
    if (!value.type?.startsWith('act/')) return;
    const action = value.type.slice(4), args = typeof value.payload === 'string' ? JSON.parse(value.payload) : value.payload;
    messages.push({ action, args });
    const tattooData = state.tattooEditor || state;
    let tattoo = tattooData.tattoos.find(t => t.id === args.id);
    const newTattoo = ({ part, direction }) => ({ id: randomUUID().replaceAll('-', ''), part, direction, name: part,
      x: .5, y: .5, scale: 1, rotation: 0, opacity: 1, strokes: [], normalBitmap: '', glowBitmap: '', mirrored: false });
    if (action === 'tattoo-export' && tattoo) exportedTattoo = { normal: tattoo.normalBitmap, glow: tattoo.glowBitmap };
    else if (action === 'tattoo-import' && tattoo && exportedTattoo) {
      tattoo.normalBitmap = exportedTattoo.normal; tattoo.glowBitmap = exportedTattoo.glow; tattoo.strokes = [];
    }
    else if (action === 'tattoo-import' && args.id === 'local' && acceptNewImport) {
      tattooData.importRevision++;
      tattooData.tattoos.push({ ...newTattoo(args), normalBitmap: exportedTattoo.normal, glowBitmap: exportedTattoo.glow });
    }
    else if (action === 'window-maximize') state.maximized = args.value;
    else if (action === 'tattoo-clear') tattooData.tattoos = [];
    else if (action === 'tattoo-add') tattooData.tattoos.push({ id: randomUUID().replaceAll('-', ''), part: args.part, name: 'Грудь', direction: args.direction,
      x: .5, y: .5, scale: 1, rotation: 0, opacity: 1, strokes: [], normalBitmap: "", glowBitmap: "", mirrored: false });
    else if (action === 'tattoo-bake-chunk' && (tattoo || args.id === 'local')) {
      if (args.index === 0) bakeChunks = [];
      assert.equal(args.index, bakeChunks.length); bakeChunks.push(args.text);
      if (bakeChunks.length !== args.count) return;
      const baked = JSON.parse(bakeChunks.join('')); assert.equal(baked.id, args.id);
      if (delayBake) {
        // The retry reaches the client after the original request was accepted.
        if (releaseBake) { releaseBake(); return; }
        await new Promise(resolve => { releaseBake = resolve; });
      }
      if (args.id === 'local') tattoo = newTattoo(baked);
      assert.equal(typeof baked.recipe, 'string'); assert.equal(baked.normal, undefined);
      // Browser fixture emulates the server reply; server security/rasterization has separate C# tests.
      const channels = await page.evaluate(async ({ recipe, basis }) => {
        const { makeLayer, loadBitmap, paint, flatten, encodeBitmap } = window.tattooTools;
        const layers = [];
        for (const data of JSON.parse(recipe)) {
          const layer = makeLayer(); Object.assign(layer, { visible: data.visible, opacity: data.opacity });
          if (data.useBase) await Promise.all([loadBitmap(layer.normal, basis.normalBitmap), loadBitmap(layer.glow, basis.glowBitmap)]);
          for (const s of data.strokes) [layer.normal, layer.glow].forEach((c, i) => paint(c.getContext('2d'), s, !!i));
          layers.push(layer);
        }
        return flatten(layers).map(encodeBitmap);
      }, { recipe: baked.recipe, basis: tattoo });
      [tattoo.normalBitmap, tattoo.glowBitmap] = channels; tattoo.strokes = []; tattoo.artworkProof = randomUUID();
      if (args.id === 'local') tattooData.tattoos.push(tattoo);
      for (const key of ['x', 'y', 'scale', 'rotation', 'opacity']) if (baked[key] !== undefined) tattoo[key] = baked[key];
    }
    else if (action === 'tattoo-stroke' && tattoo) tattoo.strokes.push({ color: args.color, width: args.width, glow: args.glow, erase: args.erase, points: args.points });
    else if (action === 'tattoo-transform' && tattoo) Object.assign(tattoo, args);
    else if (action === 'tattoo-mirror' && tattoo) {
      tattoo.x = 1 - tattoo.x; tattoo.rotation = -tattoo.rotation; tattoo.mirrored = !tattoo.mirrored;
      tattoo.strokes.forEach(stroke => { stroke.points = stroke.points.split(';').map(p => {
        const [x, y] = p.split(',').map(Number); return [1 - x, y].join(',');
      }).join(';'); });
    }
    else if (action === 'tattoo-undo' && tattoo) tattoo.strokes.pop();
    else if (action === 'tattoo-copy' && tattoo) state.tattoos.push({ ...JSON.parse(JSON.stringify(tattoo)), id: randomUUID().replaceAll('-', ''), direction: args.direction });
    else if (action === 'tattoo-remove' && tattoo) state.tattoos = state.tattoos.filter(t => t.id !== tattoo.id);
    await publish();
    await page.evaluate(mask => { window.tattooMask = mask; }, masks[0]);
  });
  try {
    await page.goto(`http://127.0.0.1:${server.address().port}/`);
    await page.addScriptTag({ content: fs.readFileSync(path.join(root, 'TGUI/packages/tgui/interfaces/tattooBitmapUtils.js'), 'utf8').replaceAll('export ', '') + '; window.tattooTools = { makeLayer, loadBitmap, paint, flatten, encodeBitmap };' });
    await page.waitForFunction(() => window.__tguiAppBooted__);
    masks = await page.evaluate(async png => {
      const img = new Image(); img.src = 'data:image/png;base64,' + png; await img.decode();
      return Array.from({ length: 4 }, (_, direction) => {
        const canvas = document.createElement('canvas'); canvas.width = canvas.height = 32;
        const columns = img.width / 32;
        canvas.getContext('2d').drawImage(img, direction % columns * 32, Math.floor(direction / columns) * 32, 32, 32, 0, 0, 32, 32);
        return canvas.toDataURL();
      });
    }, torsoPng);
    const previews = await page.evaluate(async frames => Promise.all(frames.map(async png => {
      const img = new Image(); img.src = png; await img.decode();
      const c = document.createElement('canvas'); c.width = c.height = 32; const ctx = c.getContext('2d'); ctx.drawImage(img, 0, 0);
      ctx.globalCompositeOperation = 'source-atop'; ctx.fillStyle = '#d6ab91'; ctx.fillRect(0, 0, 32, 32);
      // A visible existing marking in the drawing surface, independent of the clipping mask.
      ctx.fillStyle = '#00ccff'; ctx.fillRect(15, 15, 2, 2); return c.toDataURL();
    })), masks);
    state.parts[0].frames = masks.map((image, direction) => ({ image, direction, previewImage: previews[direction] }));
    await publish();
    await page.getByText('Не смотря на неограниченные возможности импорта татуировок, они должны соблюдать атмосферу и логику игры. За нарушение атмосферы вы будете наказаны', { exact: true }).waitFor();
    await page.getByText('Импорт сторонних PNG доступен с третьего тира доната. Собственные PNG, подписанные сервером для вашего аккаунта, можно загрузить без доната.', { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).waitFor();
    assert.equal(state.tattoos.length, 1, 'Opening an empty editor creates its first editable drawing');
    await page.waitForFunction(() => document.querySelector('.TattooStudio__list button')?.getAttribute('aria-pressed') === 'true');
    const drawing = page.getByLabel('Рисование татуировки на выбранной части тела');
    const bounds = await drawing.boundingBox();
    await page.waitForFunction(() => {
      const canvas = document.querySelector('.TattooStudio__canvas'); const p = canvas.getContext('2d').getImageData(250, 250, 1, 1).data;
      return p[0] === 0 && p[1] === 204 && p[2] === 255;
    });
    async function stroke(x1, y1, x2, y2) {
      await page.mouse.move(bounds.x + bounds.width * x1, bounds.y + bounds.height * y1);
      await page.mouse.down();
      await page.mouse.move(bounds.x + bounds.width * x2, bounds.y + bounds.height * y2, { steps: 30 });
      await page.mouse.up();
    }
    await page.waitForFunction(() => document.body.textContent.includes('Завершить рисунок'));
    await stroke(.15, .48, .85, .48);
    assert.equal(state.tattoos[0].strokes.length, 0, 'Strokes stay local until finishing');
    await page.getByRole('button', { name: 'Добавить слой', exact: true }).click();
    await page.getByRole('combobox', { name: 'Слой рисунка', exact: true }).click();
    assert.equal(await page.getByRole('option').count(), 2); await page.keyboard.press('Escape');
    await page.getByLabel('Светящиеся чернила').check();
    await stroke(.45, .2, .55, .8);
    await page.getByRole('button', { name: 'Отменить', exact: true }).click();
    await page.getByRole('button', { name: 'Повторить', exact: true }).click();
    const countBefore = messages.length;
    // More than the former 64-stroke limit, with no growth of persistent history.
    for (let i = 0; i < 70; i++) {
      await page.mouse.move(bounds.x + bounds.width * (.4 + i % 10 * .01), bounds.y + bounds.height * (.4 + Math.floor(i / 10) * .01));
      await page.mouse.down(); await page.mouse.up();
    }
    assert.equal(messages.length, countBefore, 'Painting does not send individual strokes');
    await page.mouse.move(bounds.x + bounds.width * .5, bounds.y + bounds.height * .5);
    await page.mouse.wheel(0, -460);
    await page.waitForFunction(() => {
      const label = document.querySelector('.TattooStudio__viewportTools span');
      return Number(label?.textContent.match(/(\d+)%/)?.[1]) > 150;
    });
    assert.equal(await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).isVisible(), true);
    await page.mouse.down({ button: 'middle' });
    await page.mouse.move(bounds.x + bounds.width * .58, bounds.y + bounds.height * .52, { steps: 5 });
    await page.mouse.up({ button: 'middle' });
    assert.equal(messages.length, countBefore, 'Zoom and pan never commit artwork');
    await page.getByRole('button', { name: 'Сбросить вид', exact: true }).click();
    await page.getByRole('button', { name: 'Переместить', exact: true }).click();
    await stroke(.5, .5, .56, .5);
    assert.equal(state.tattoos[0].x, .5, 'Unfinished placement remains local');
    await page.getByRole('button', { name: 'Кисть', exact: true }).click();
    await page.getByLabel('Видимость слоя').uncheck();
    await page.getByLabel('Видимость слоя').check();
    await page.getByRole('button', { name: 'Слой ниже', exact: true }).click();
    await page.getByRole('button', { name: 'Слой выше', exact: true }).click();
    await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).click();
    await page.waitForFunction(() => document.querySelector('button') && [...document.querySelectorAll('button')].some(b => b.textContent === 'Редактировать рисунок'));
    assert.ok(state.tattoos[0].normalBitmap && state.tattoos[0].glowBitmap);
    assert.ok(state.tattoos[0].x > .55, 'Finishing atomically saves unfinished placement and artwork');
    await page.getByRole('button', { name: 'Сбросить размещение', exact: true }).click();
    assert.deepEqual(state.tattoos[0].strokes, []);
    assert.equal(state.tattoos[0].layers, undefined);
    assert.equal(await page.getByRole('button', { name: 'Отменить', exact: true }).isDisabled(), true);
    const normalBefore = state.tattoos[0].normalBitmap;
    await page.getByRole('button', { name: 'Сохранить PNG', exact: true }).click();
    await page.waitForTimeout(50);
    assert.deepEqual(exportedTattoo, { normal: normalBefore, glow: state.tattoos[0].glowBitmap });
    await page.getByRole('button', { name: 'Редактировать рисунок', exact: true }).click();
    await page.waitForFunction(() => document.body.textContent.includes('Завершить рисунок'));
    await page.getByRole('combobox', { name: 'Слой рисунка', exact: true }).click();
    assert.equal(await page.getByRole('option').count(), 1, 'Reopening starts from a flattened image'); await page.keyboard.press('Escape');
    assert.equal(await page.getByRole('button', { name: 'Отменить', exact: true }).isDisabled(), true);
    assert.equal(await page.getByRole('button', { name: 'Сохранить PNG', exact: true }).isDisabled(), true);
    assert.equal(await page.getByRole('button', { name: 'Загрузить PNG', exact: true }).isDisabled(), true);
    await page.getByRole('button', { name: 'Ластик', exact: true }).click();
    await stroke(.2, .48, .4, .48);
    await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).click();
    await page.waitForFunction(() => [...document.querySelectorAll('button')].some(b => b.textContent === 'Редактировать рисунок'));
    assert.notEqual(state.tattoos[0].normalBitmap, normalBefore, 'Eraser changes baked pixels');
    await page.getByRole('button', { name: 'Загрузить PNG', exact: true }).click();
    await page.waitForTimeout(80);
    assert.equal(state.tattoos[0].normalBitmap, normalBefore, 'PNG import action restores the exported artwork');
    await page.getByRole('button', { name: 'Переместить', exact: true }).click();
    await stroke(.5, .5, .58, .52); await page.waitForTimeout(100);
    assert.ok(state.tattoos[0].x > .55);
    const originalX = state.tattoos[0].x, originalBitmap = state.tattoos[0].normalBitmap;
    await page.getByRole('button', { name: 'Отразить по горизонтали', exact: true }).click(); await page.waitForTimeout(80);
    await page.getByRole('button', { name: 'Отразить по горизонтали', exact: true }).click(); await page.waitForTimeout(80);
    assert.ok(Math.abs(state.tattoos[0].x - originalX) < .00001);
    assert.equal(state.tattoos[0].normalBitmap, originalBitmap);
    await page.screenshot({ path: path.join(output, 'studio.png'), fullPage: true });
    const clipped = await drawing.evaluate(async canvas => {
      const pixels = canvas.getContext('2d').getImageData(0, 0, 512, 512).data;
      const img = new Image(); img.src = window.tattooMask; await img.decode();
      const mask = document.createElement('canvas'); mask.width = mask.height = 512;
      const mc = mask.getContext('2d'); mc.imageSmoothingEnabled = false; mc.drawImage(img, 0, 0, 512, 512);
      const mp = mc.getImageData(0, 0, 512, 512).data;
      let leaks = 0; for (let i = 3; i < pixels.length; i += 4) if (!mp[i] && pixels[i]) leaks++; return leaks;
    });
    assert.equal(clipped, 0);
    await page.getByRole('button', { name: 'Копировать на следующий ракурс', exact: true }).click();
    await page.waitForFunction(() => document.querySelectorAll('.TattooStudio__list button').length === 2);
    assert.equal(state.tattoos[1].normalBitmap, originalBitmap);
    state.machine = true; state.parts[0].covered = true; await publish();
    await page.waitForFunction(() => document.querySelector('.TattooStudio__canvas--blocked') !== null);
    assert.equal(await page.getByRole('button', { name: /Завершить рисунок|Редактировать рисунок/, exact: true }).isDisabled(), true);
    state.machine = false; state.parts[0].covered = false; state.disabled = true; await publish();
    await page.waitForFunction(() => document.body.textContent.includes('Нанесение татуировок выключено в настройках.'));
    assert.equal(await page.getByRole('button', { name: 'Новая татуировка', exact: true }).isDisabled(), true);
    assert.equal(await page.getByRole('button', { name: 'Загрузить PNG', exact: true }).isDisabled(), true);
    assert.equal(await page.getByRole('button', { name: /Завершить рисунок|Редактировать рисунок/, exact: true }).isDisabled(), true);
    state.disabled = false; await publish();
    await page.waitForFunction(() => [...document.querySelectorAll('button')].some(b => /Завершить рисунок|Редактировать рисунок/.test(b.textContent) && !b.disabled));
    state.disabled = true; state.banned = true; state.status = 'Доступ к системе татуировок заблокирован администрацией.'; await publish();
    await page.getByText(state.status, { exact: true }).waitFor();
    assert.equal(await page.getByRole('button', { name: 'Новая татуировка', exact: true }).isDisabled(), true);
    assert.equal(await page.getByRole('button', { name: 'Сохранить PNG', exact: true }).isDisabled(), true);
    state.disabled = state.banned = false; state.status = ''; await publish();
    testInterface = 'CharacterEditor'; state = { available: true, mode: 'markings', setup: { characters: [] },
      tabs: [{ id: 4, mode: 'markings', name: 'Внешность' }], tattooEditor: state };
    await publish();
    const actions = page.locator('.GraphiteHeader');
    await actions.getByRole('button', { name: 'Меню редактора' }).click();
    await page.getByText('Сбросить все правки', { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Закрыть окно', exact: true }).click();
    await actions.getByRole('button', { name: 'Закрыть', exact: true }).waitFor();
    await actions.getByRole('button', { name: 'Развернуть', exact: true }).click();
    await actions.getByRole('button', { name: 'Свернуть', exact: true }).click();
    await actions.getByRole('button', { name: 'Развернуть', exact: true }).waitFor();
    await page.setViewportSize({ width: 420, height: 760 });
    const headerFits = await actions.evaluate(node => [...node.children].every(button => {
      const bounds = button.getBoundingClientRect(); return bounds.left >= 0 && bounds.right <= window.innerWidth;
    }));
    assert.equal(headerFits, true, 'Header actions must fit the minimum editor width');
    await page.setViewportSize({ width: 920, height: 760 });
    const panel = page.locator('.GraphiteTattoos');
    assert.equal(await panel.count(), 0, 'No hidden drawing session while selecting markings');
    await page.getByRole('button', { name: 'Татуировки', exact: true }).click();
    await panel.waitFor();
    assert.equal(await panel.locator('.TattooStudio__layers').count(), 0, 'Existing artwork opens for viewing');
    const brush = panel.getByRole('button', { name: 'Кисть', exact: true });
    await brush.click();
    await panel.locator('.TattooStudio__layers').waitFor();
    await panel.getByRole('button', { name: 'Отбросить изменения' }).click();
    state.tattooEditor.importRevision = 0;
    await page.getByText('Очистить все татуировки', { exact: true }).click();
    await page.waitForFunction(() => document.querySelector('.GraphiteTattoos')?.dataset.count === '0');
    assert.deepEqual(state.tattooEditor.tattoos, []);
    const afterClear = messages.length;
    await panel.locator('.TattooStudio__layers').waitFor();
    assert.equal(await brush.getAttribute('aria-pressed'), 'true');
    assert.equal(await panel.getByRole('button', { name: 'Завершить рисунок' }).isDisabled(), true);
    const blankImport = panel.getByRole('button', { name: 'Загрузить PNG' });
    await blankImport.click();
    // An unrelated profile update can arrive before the first native file-busy message.
    await publish();
    assert.ok(await blankImport.isDisabled());
    assert.ok(await panel.getByRole('button', { name: 'Сзади', exact: true }).isDisabled());
    assert.deepEqual(state.tattooEditor.tattoos, [], 'Canceling the file dialog leaves the profile empty');
    state.tattooEditor.importRevision++;
    await publish();
    await panel.getByRole('button', { name: 'Сзади', exact: true }).click();
    await panel.locator('.TattooStudio__layers').waitFor();
    assert.equal(await brush.getAttribute('aria-pressed'), 'true');
    await page.getByRole('button', { name: 'Особенности', exact: true }).click();
    await panel.waitFor({ state: 'detached' });
    await page.getByRole('button', { name: 'Татуировки', exact: true }).click();
    await panel.waitFor();
    assert.deepEqual(state.tattooEditor.tattoos, []);
    assert.equal(messages.slice(afterClear).some(m => m.action === 'tattoo-add' || m.action === 'tattoo-remove'), false);
    state.tattooEditor.parts.push({ ...state.tattooEditor.parts[0], id: 'Head', name: 'Голова' });
    await publish();
    const region = page.getByRole('combobox', { name: 'Область татуировки', exact: true });
    await region.click();
    assert.equal(await page.locator('select[aria-label="Область татуировки"]').count(), 0);
    await page.getByRole('option', { name: 'Голова', exact: true }).click();
    assert.match(await region.innerText(), /Голова/);
    await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).waitFor();
    assert.equal(await brush.getAttribute('aria-pressed'), 'true');
    for (const [width, height] of [[420, 360], [800, 450], [1840, 960], [920, 760]]) {
      await page.setViewportSize({ width, height });
      const fits = await panel.evaluate(node => {
        const page = node.closest('.GraphiteScroll');
        const inspector = node.querySelector('.TattooStudio__inspector');
        const canvas = node.querySelector('canvas');
        const buttons = node.querySelectorAll('.TattooStudio__tools button, .TattooStudio__commit button');
        const visible = element => {
          const box = element.getBoundingClientRect();
          if (box.height <= 0 || box.width <= 0 || box.top < 0 || box.left < 0 ||
            box.right > innerWidth + 1 || box.bottom > innerHeight + 1) return false;
          for (let parent = element.parentElement; parent; parent = parent.parentElement) {
            const style = getComputedStyle(parent);
            const rect = parent.getBoundingClientRect();
            const x = rect.left + parent.clientLeft;
            const y = rect.top + parent.clientTop;
            if (style.overflowX !== 'visible' && (box.left < x - 1 || box.right > x + parent.clientWidth + 1)) return false;
            if (style.overflowY !== 'visible' && (box.top < y - 1 || box.bottom > y + parent.clientHeight + 1)) return false;
          }
          return true;
        };
        const initial = canvas.getBoundingClientRect();
        inspector.scrollTop = inspector.scrollHeight;
        const after = canvas.getBoundingClientRect();
        inspector.scrollTop = 0;
        return (innerWidth !== 1840 || inspector.scrollHeight <= inspector.clientHeight + 1) &&
          page.scrollHeight <= page.clientHeight + 1 && page.scrollWidth <= page.clientWidth + 1 &&
          inspector.scrollWidth <= inspector.clientWidth + 1 && visible(canvas) && buttons.length === 7 &&
          [...buttons].every(visible) && initial.width === initial.height && initial.y === after.y;
      });
      assert.equal(fits, true, 'Drawing tools and square canvas must stay in view at ' + width + '×' + height);
    }
    await page.locator('.TattooStudio__canvas').scrollIntoViewIfNeeded();
    const draw = await page.locator('.TattooStudio__canvas').boundingBox();
    await page.mouse.move(draw.x + draw.width / 2, draw.y + draw.height / 2);
    await page.mouse.down(); await page.mouse.move(draw.x + draw.width * .55, draw.y + draw.height * .55); await page.mouse.up();
    await page.locator('.GraphiteInk').waitFor();
    assert.deepEqual(await page.locator('.TattooStudio__canvas').boundingBox(), draw,
      'The first unfinished stroke must not resize or move the canvas');
    await page.getByRole('button', { name: 'Особенности', exact: true }).click();
    await page.keyboard.press('Control+s');
    assert.equal(await panel.count(), 1, 'Unbaked strokes must survive navigation attempts');
    assert.equal(messages.some(m => m.action === 'save'), false);
    await region.click(); await page.keyboard.press('Home'); await page.keyboard.press('Enter');
    await page.getByRole('alertdialog', { name: 'Смена области татуировки' }).waitFor();
    await page.getByRole('button', { name: 'Остаться', exact: true }).click();
    assert.match(await region.innerText(), /Голова/);
    await region.click(); await page.getByRole('option', { name: 'Грудь', exact: true }).click();
    await page.getByRole('button', { name: 'Сохранить и перейти', exact: true }).click();
    await page.waitForFunction(() => document.querySelector('[role="combobox"][aria-label="Область татуировки"]').textContent.includes('Грудь'));
    const head = state.tattooEditor.tattoos.at(-1);
    assert.equal(head.part, 'Head');
    assert.equal(messages.slice(afterClear).filter(m => m.action === 'tattoo-add').length, 0);
    assert.equal(state.tattooEditor.tattoos.length, 1);
    assert.ok(head.normalBitmap);
    await page.locator('.GraphiteInk').waitFor({ state: 'detached' });
    acceptNewImport = true;
    await panel.getByRole('button', { name: 'Загрузить PNG' }).click();
    await page.waitForFunction(() => document.querySelector('.GraphiteTattoos')?.dataset.count === '2');
    await panel.getByRole('button', { name: 'Редактировать рисунок' }).waitFor();
    assert.equal(state.tattooEditor.tattoos.at(-1).part, 'Chest');
    assert.equal(state.tattooEditor.tattoos.at(-1).normalBitmap, exportedTattoo.normal);
    assert.equal(await panel.getByRole('button', { name: 'Сохранить PNG' }).isEnabled(), true);
    await region.click(); await page.keyboard.press('Escape');
    assert.equal(await page.getByRole('listbox', { name: 'Область татуировки' }).count(), 0);
    await page.screenshot({ path: path.join(output, 'body-part-dropdown.png'), fullPage: true });
    await panel.getByRole('button', { name: 'Сзади', exact: true }).click();
    const finishBlank = panel.getByRole('button', { name: 'Завершить рисунок', exact: true });
    await panel.locator('.TattooStudio__layers').waitFor();
    await panel.locator('canvas').click();
    delayBake = true;
    await page.evaluate(() => {
      const schedule = window.setTimeout;
      window.setTimeout = (callback, ms, ...args) => {
        if (ms !== 30000) return schedule(callback, ms, ...args);
        window.setTimeout = schedule;
        return schedule(callback, 0, ...args);
      };
    });
    await finishBlank.click();
    await panel.getByText('Не получено подтверждение.', { exact: false }).waitFor();
    const submitted = bakeChunks.join('');
    assert.ok(await panel.getByRole('button', { name: 'Отбросить изменения' }).isEnabled());
    assert.ok(await panel.getByRole('button', { name: 'Отменить', exact: true }).isDisabled());
    await panel.locator('canvas').click();
    await finishBlank.click();
    await panel.getByRole('button', { name: 'Редактировать рисунок' }).waitFor();
    assert.equal(bakeChunks.join(''), submitted, 'Timeout and retry must preserve the exact submitted strokes');
    assert.equal(state.tattooEditor.tattoos.length, 3, 'Only the delayed original creates a slot');
    delayBake = false;
    const contextFrames = await page.evaluate(() => {
      const mask = (x, y, width, height) => {
        const c = document.createElement('canvas'); c.width = c.height = 32;
        const ctx = c.getContext('2d'); ctx.fillStyle = '#ffffff'; ctx.fillRect(x, y, width, height); return c.toDataURL();
      };
      const ink = color => {
        const c = document.createElement('canvas'); c.width = c.height = 256;
        const ctx = c.getContext('2d'); ctx.fillStyle = color; ctx.fillRect(0, 0, 256, 256); return c.toDataURL().split(',')[1];
      };
      return { chest: mask(10, 14, 12, 12), head: mask(13, 2, 6, 8), red: ink('#ff0000'), green: ink('#00ff00') };
    });
    testInterface = 'TattooStudio';
    const makeInk = (id, part, png) => ({ id, part, name: part, direction: 0, x: .5, y: .5, scale: 1, rotation: 0, opacity: 1, strokes: [], normalBitmap: png, glowBitmap: '' });
    state = { maxTattoos: 8, tattoos: [makeInk('head-context', 'Head', contextFrames.red), makeInk('chest-context', 'Chest', contextFrames.green)], parts: [
      { id: 'Chest', name: 'Грудь', frames: [{ direction: 0, image: contextFrames.chest, previewImage: contextFrames.chest }] },
      { id: 'Head', name: 'Голова', frames: [{ direction: 0, image: contextFrames.head, previewImage: contextFrames.head,
        placement: { a: 1, b: 0, c: 0, d: 1, e: .1, f: .05 } }] },
    ] };
    await publish();
    await page.waitForFunction(() => {
      const ctx = document.querySelector('.TattooStudio__canvas')?.getContext('2d'); if (!ctx) return false;
      const head = ctx.getImageData(307, 128, 1, 1).data, chest = ctx.getImageData(256, 320, 1, 1).data;
      return head[0] > 250 && head[3] >= 54 && head[3] <= 58 && chest[1] > 250 && chest[3] === 255;
    });
    await page.getByRole('combobox', { name: 'Область татуировки', exact: true }).click();
    await page.getByRole('option', { name: 'Голова', exact: true }).click();
    await page.waitForFunction(() => {
      const ctx = document.querySelector('.TattooStudio__canvas').getContext('2d');
      const head = ctx.getImageData(256, 102, 1, 1).data, chest = ctx.getImageData(205, 294, 1, 1).data;
      return head[0] > 250 && head[3] === 255 && chest[1] > 250 && chest[3] >= 54 && chest[3] <= 58;
    });
    await page.screenshot({ path: path.join(output, 'dimmed-body-context.png'), fullPage: true });
    // Both entry points must emit authoritative pixel recipes, including one-pixel erasing.
    for (const entry of ['TattooStudio', 'CharacterEditor', 'Pen']) {
      const full = await page.evaluate(() => { const c = document.createElement('canvas'); c.width = c.height = 32; const ctx = c.getContext('2d'); ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, 32, 32); return c.toDataURL(); });
      const pixelTattoo = { id: randomUUID().replaceAll('-', ''), part: 'Chest', direction: 0, x: .5, y: .5, scale: 1, rotation: 0, opacity: 1, strokes: [], normalBitmap: '', glowBitmap: '' };
      const editorData = { machine: entry !== 'CharacterEditor', washable: entry === 'Pen', inkColor: '#2456ABFF', tattoos: [pixelTattoo], parts: [{ id: 'Chest', name: 'Грудь', frames: [{ direction: 0, image: full, previewImage: full }] }] };
      testInterface = entry === 'Pen' ? 'TattooStudio' : entry;
      state = entry === 'CharacterEditor' ? { available: true, mode: 'markings', setup: { characters: [] },
      tabs: [{ id: 4, mode: 'markings', name: 'Внешность' }], tattooEditor: editorData } : editorData;
      await page.goto(`http://127.0.0.1:${server.address().port}/`);
      await page.addScriptTag({ content: fs.readFileSync(path.join(root, 'TGUI/packages/tgui/interfaces/tattooBitmapUtils.js'), 'utf8').replaceAll('export ', '') + '; window.tattooTools = { makeLayer, loadBitmap, paint, flatten, encodeBitmap };' });
      await page.waitForFunction(() => window.__tguiAppBooted__); await publish();
      if (entry === 'CharacterEditor') {
        await page.getByRole('button', { name: 'Татуировки', exact: true }).click();
        await page.getByRole('button', { name: 'Редактировать рисунок', exact: true }).click();
      }
      await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).waitFor();
      if (entry === 'Pen') {
        assert.equal(await page.getByRole('checkbox', { name: 'Светящиеся чернила', exact: true }).count(), 0);
        assert.equal(await page.getByText('Цвет ручки:', { exact: false }).count(), 1);
        assert.equal(await page.getByText('Рисунки ручкой смываются жидкостями и не сохраняются между раундами. Постоянные татуировки здесь не изменяются.', { exact: true }).count(), 1);
      }
      await page.getByRole('checkbox', { name: 'Пиксельное рисование', exact: true }).check();
      await page.getByRole('slider', { name: 'Толщина кисти', exact: true }).fill('1');
      const luminous = entry === 'CharacterEditor';
      if (luminous) await page.getByRole('checkbox', { name: 'Светящиеся чернила', exact: true }).check();
      await page.locator('.TattooStudio__canvas').scrollIntoViewIfNeeded();
      const zoomBox = await page.locator('.TattooStudio__canvas').boundingBox();
      await page.mouse.move(zoomBox.x + zoomBox.width / 2, zoomBox.y + zoomBox.height / 2); await page.mouse.wheel(0, -450);
      await page.waitForFunction(() => document.querySelector('.TattooStudio__viewportTools span').textContent !== 'Приближение: 100%');
      // Wheel coordinates are integral in Chromium. Account for the rounded zoom anchor
      // when aiming at the centre of native pixel (16,16) on the 32x32 body grid.
      const dot = async () => {
        await page.locator('.TattooStudio__canvas').scrollIntoViewIfNeeded();
        const c = await page.locator('.TattooStudio__canvas').boundingBox();
        const zoom = Math.exp(450 * .0015);
        const point = (origin, size, anchor) => {
          const pivot = (Math.floor(anchor + size / 2) - anchor) / size;
          return origin + size * (pivot + (16.5 / 32 - pivot) * zoom);
        };
        await page.mouse.click(point(c.x, c.width, zoomBox.x), point(c.y, c.height, zoomBox.y));
      };
      await dot();
      await page.screenshot({ path: path.join(output, entry + '-body-pixel.png'), fullPage: true });
      await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).click();
      await page.getByRole('button', { name: 'Редактировать рисунок', exact: true }).waitFor();
      const recipe = JSON.parse(JSON.parse(bakeChunks.join('')).recipe);
      assert.equal(recipe[0].strokes[0].pixel, true); assert.equal(recipe[0].strokes[0].width, 1 / 256);
      assert.equal(recipe[0].strokes[0].grid.width, 32); assert.equal(recipe[0].strokes[0].grid.height, 32);
      if (entry === 'Pen') { assert.equal(recipe[0].strokes[0].color, '#2456ABFF'); assert.equal(recipe[0].strokes[0].glow, false); }
      const painted = await page.evaluate(async png => {
        const c = document.createElement('canvas'); c.width = c.height = 256;
        const img = new Image(); img.src = 'data:image/png;base64,' + png; await img.decode(); c.getContext('2d').drawImage(img, 0, 0);
        const bytes = c.getContext('2d').getImageData(0, 0, 256, 256).data, alpha = [], xs = [], ys = [];
        for (let y = 0; y < 256; y++) for (let x = 0; x < 256; x++) if (bytes[(y * 256 + x) * 4 + 3]) { alpha.push(bytes[(y * 256 + x) * 4 + 3]); xs.push(x); ys.push(y); }
        return { alpha, bounds: [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)] };
      }, luminous ? pixelTattoo.glowBitmap : pixelTattoo.normalBitmap);
      assert.deepEqual(painted.alpha, Array(64).fill(255), entry + ' saves one body pixel as an aligned 8x8 artwork block');
      assert.deepEqual(painted.bounds, [128, 128, 135, 135], entry + ' snaps to the native body grid at 197% zoom');
      await page.getByRole('button', { name: 'Редактировать рисунок', exact: true }).click();
      await page.getByRole('button', { name: 'Ластик', exact: true }).click(); await dot();
      await page.screenshot({ path: path.join(output, entry + '-pixel.png'), fullPage: true });
      await page.getByRole('button', { name: 'Завершить рисунок', exact: true }).click();
      await page.getByRole('button', { name: 'Редактировать рисунок', exact: true }).waitFor();
      assert.equal(pixelTattoo.normalBitmap, ''); assert.equal(pixelTattoo.glowBitmap, '');
    }
    assert.deepEqual(errors, []);
    fs.writeFileSync(path.join(output, 'browser-results.json'), JSON.stringify({ passed: true, penDrawing: true, penColorLocked: true, dimmedBodyParts: true, contextInk: true, bodyPlacement: true, maximizeRestoreButton: true, tattooBanUi: true, autoEditing: true, wheelZoom: true, panDuringEditing: true, unfinishedPlacement: true, temporaryLayers: true, painting70Strokes: true, reopenLayers: 1, noSavedHistory: true, maskLeaks: clipped, errors }, null, 2));
    console.log('PASS: dimmed body and ink, body placement, maximize/restore, tattoo ban UI, auto editing, wheel zoom, pan, unfinished placement, temporary layers, 70 strokes, bake, reopen, erase, undo reset, glow, mirror, copy, clipping, covered skin, pixel drawing and erasing in machine and character editor, pen drawing with locked ink and no glow');
  } catch (error) {
    console.error('Page errors:', errors);
    console.error('Rendered page:', await page.locator('body').innerText());
    await page.screenshot({ path: path.join(output, 'studio-failure.png'), fullPage: true });
    throw error;
  } finally { await browser.close(); server.close(); }
})().catch(error => { console.error(error); server.close(); process.exitCode = 1; });
