const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const resources = path.resolve(__dirname, '../../Resources/Web/DeepLagoon');
const screenshots = process.env.APARTMENT_EDITOR_OUTPUT_DIRECTORY || path.resolve(__dirname, '../../.local/codex/apartment-interior');
fs.mkdirSync(screenshots, { recursive: true });
const data = JSON.parse(fs.readFileSync(process.env.APARTMENT_EDITOR_SNAPSHOT || path.resolve(__dirname, '../../.local/codex/apartment-interior/apartment-room-preview.json'), 'utf8'));

(async () => {
  const server = http.createServer((req, res) => {
    const file = path.resolve(resources, '.' + new URL(req.url, 'http://localhost').pathname);
    if (!file.startsWith(resources + path.sep) || !fs.existsSync(file)) { res.writeHead(404).end(); return; }
    res.setHeader('Content-Type', ({ '.html': 'text/html', '.js': 'application/javascript', '.css': 'text/css' })[path.extname(file)] || 'application/octet-stream');
    res.end(fs.readFileSync(file));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  let browser;
  try {
    browser = await chromium.launch({ channel: 'msedge', headless: true });
    const page = await browser.newPage({ viewport: { width: 940, height: 650 } });
    const errors = [];
    page.on('pageerror', error => errors.push(String(error)));
    await page.addInitScript(() => {
      const NativeImage = window.Image;
      window.Image = class extends NativeImage {
        set src(value) {
          if (!value.startsWith('res://deeplagoon/Web/DeepLagoon/bridge?')) { super.src = value; return; }
          queueMicrotask(() => this.onload?.(new Event('load')));
        }
      };
    });
    await page.goto(`http://127.0.0.1:${server.address().port}/interface.html`);
    await page.waitForFunction(() => window.__tguiAppBooted__);
    await page.evaluate(data => window.update(JSON.stringify({ type: 'update', payload: {
      replaceData: true, config: { interface: 'ApartmentEditor', status: 2, title: 'Квартира', window: { key: 'apartment-room', fancy: false } }, data,
    } })), data);
    await page.locator('.ApartmentEditor__fixture').first().waitFor({ state: 'attached' });
    assert.equal(await page.locator('[data-floor-sprite]').count(), data.scene.tiles.length);
    for (const tile of data.scene.tiles) {
      const floor = page.locator(`[data-floor-sprite="${tile.x},${tile.y}"]`);
      assert.equal(await floor.getAttribute('href'), tile.url);
      assert.ok(tile.url.startsWith('data:image/png;base64,'));
    }
    const movableWalls = data.catalog.filter(item => item.images?.some(image => image.worldAligned));
    assert.ok(movableWalls.length > 0);
    for (const wall of movableWalls) {
      assert.equal(wall.images.filter(image => image.worldAligned).length, 4);
      const placed = data.layout.find(item => item.furniture === wall.id);
      if (placed) assert.equal(await page.locator(`[data-placement="${placed.id}"] img`).count(), wall.images.length);
    }
    const occupiedCells = new Set(data.scene.occupied.map(cell => `${cell.x},${cell.y}`));
    assert.equal(await page.locator('.ApartmentEditor__fixture').count(), data.scene.objects.filter(object => !object.wall && !object.door && occupiedCells.has(`${Math.floor(object.x)},${Math.floor(object.y)}`)).length);
    assert.equal(await page.locator('.ApartmentEditor__ghost .ApartmentEditor__planSprite').count(), data.layout.length);
    await page.waitForFunction(() => [...document.querySelectorAll('.ApartmentEditor__planSprite img')].every(image => image.complete && image.naturalWidth > 0));
    for (const item of data.layout) {
      const definition = data.catalog.find(entry => entry.id === item.furniture);
      assert.ok(definition.images?.length > 0, `Missing sprite: ${definition.name}`);
      assert.ok(await page.locator(`[data-placement="${item.id}"] img`).count() > 0);
    }
    assert.equal(await page.locator('.ApartmentEditor__tile.void').count(), data.width * data.height - data.scene.tiles.length);
    assert.ok(await page.locator('.ApartmentEditor__tile.wall').count() > 0);
    assert.match(await page.locator('.ApartmentEditor header').innerText(), new RegExp(String(data.number)));
    const checkFit = async () => {
      await page.waitForFunction(() => {
        const view = document.querySelector('.ApartmentEditor__viewport');
        const plan = document.querySelector('.ApartmentEditor__plan').getBoundingClientRect();
        const box = view.getBoundingClientRect();
        return plan.width <= view.clientWidth - 28 && plan.height <= view.clientHeight - 28
          && Math.abs(plan.x + plan.width / 2 - box.x - view.clientWidth / 2) < 3
          && Math.abs(plan.y + plan.height / 2 - box.y - view.clientHeight / 2) < 3;
      });
    };
    for (const size of [{ width: 620, height: 440 }, { width: 1366, height: 768 }, { width: 1920, height: 1080 }, { width: 940, height: 650 }]) {
      await page.setViewportSize(size);
      await checkFit();
      const cell = await page.locator('[data-cell]').first().boundingBox();
      assert.ok(Math.abs(cell.width - cell.height) < 1);
      assert.ok(await page.locator('.ApartmentEditor__viewport').evaluate(node => node.clientHeight) > 40);
      await page.screenshot({ path: path.join(screenshots, `apartment-${size.width}x${size.height}.png`) });
    }
    await page.getByRole('button', { name: 'Сетка', exact: true }).click();
    assert.equal(await page.locator('.ApartmentEditor__plan.grid').count(), 0);
    await page.getByRole('button', { name: 'Сетка', exact: true }).click();
    assert.equal(await page.locator('.ApartmentEditor__plan.grid').count(), 1);
    const rect = await page.locator('.ApartmentEditor__plan').boundingBox();
    assert.ok(Math.abs(rect.width / rect.height - data.width / data.height) < .01);
    await page.screenshot({ path: path.join(screenshots, 'apartment-editor.png') });
    const fixed = new Set(data.scene.occupied.map(cell => `${cell.x},${cell.y}`));
    const reserved = new Set(data.reservedCells.map(cell => `${cell.x},${cell.y}`));
    const free = data.scene.tiles.filter(cell => !fixed.has(`${cell.x},${cell.y}`) && !reserved.has(`${cell.x},${cell.y}`) && !data.layout.some(item => item.x === cell.x && item.y === cell.y) && (cell.x !== data.arrivalX || cell.y !== data.arrivalY));
    const mapped = data.catalog.find(item => item.id === 'map_80') || data.catalog.find(item => item.existingOnly);
    const original = data.layout.find(item => item.id === mapped.placementId);
    await page.getByRole('button', { name: 'Исходный интерьер', exact: true }).click();
    const movableWall = movableWalls.find(wall => data.layout.some(item => item.id === wall.placementId));
    assert.ok(movableWall);
    await page.locator(`[data-existing="${movableWall.id}"]`).click();
    await page.locator(`[data-cell="${free[1].x},${free[1].y}"]`).click();
    const movedWall = page.locator(`[data-placement="${movableWall.placementId}"]`);
    assert.equal(await movedWall.locator('img').count(), movableWall.images.length);
    assert.ok((await movedWall.locator('img').evaluateAll(images => new Set(images.map(image => image.src)).size)) > 1);
    await page.screenshot({ path: path.join(screenshots, 'wall-moved.png') });
    await page.getByRole('button', { name: 'Отменить', exact: true }).click();
    await page.locator(`[data-existing="${mapped.id}"]`).click();
    assert.equal(await page.getByRole('button', { name: 'Убрать · Delete', exact: true }).isDisabled(), false);
    await page.getByRole('button', { name: 'Увеличить масштаб', exact: true }).click();
    const enlarged = await page.locator('.ApartmentEditor__plan').boundingBox();
    assert.ok(enlarged.width > rect.width);
    const viewport = page.locator('.ApartmentEditor__viewport');
    await viewport.hover();
    const zoomBeforeWheel = await page.getByLabel('Масштаб', { exact: true }).innerText();
    await page.mouse.wheel(0, -200);
    await page.waitForFunction(previous => document.querySelector('[aria-label="Масштаб"]').textContent !== previous, zoomBeforeWheel);
    const camera = () => page.locator('.ApartmentEditor__viewport').evaluate(node => {
      const plan = node.querySelector('.ApartmentEditor__plan').getBoundingClientRect();
      return { width: plan.width, height: plan.height, x: node.scrollLeft / plan.width, y: node.scrollTop / plan.height };
    });
    const manual = await camera();
    await page.setViewportSize({ width: 1200, height: 800 });
    await page.waitForFunction(previous => {
      const node = document.querySelector('.ApartmentEditor__viewport');
      const plan = node.querySelector('.ApartmentEditor__plan').getBoundingClientRect();
      return Math.abs(node.scrollLeft / plan.width - previous.x) < .01 && Math.abs(node.scrollTop / plan.height - previous.y) < .01
        && Math.abs(node.querySelector('.ApartmentEditor__surface').offsetWidth - plan.width - node.clientWidth) < 2;
    }, manual);
    const resized = await camera();
    assert.ok(Math.abs(resized.width - manual.width) < 1);
    assert.ok(Math.abs(resized.x - manual.x) < .01 && Math.abs(resized.y - manual.y) < .01);
    const panBox = await viewport.boundingBox();
    const previousScroll = await viewport.evaluate(node => ({ x: node.scrollLeft, y: node.scrollTop }));
    await page.mouse.move(panBox.x + panBox.width / 2, panBox.y + panBox.height / 2);
    await page.mouse.down({ button: 'middle' });
    await page.mouse.move(panBox.x + panBox.width / 2 + 50, panBox.y + panBox.height / 2 + 35, { steps: 5 });
    await page.mouse.up({ button: 'middle' });
    const nextScroll = await viewport.evaluate(node => ({ x: node.scrollLeft, y: node.scrollTop }));
    assert.ok(Math.abs(previousScroll.x - nextScroll.x - 50) < 2 && Math.abs(previousScroll.y - nextScroll.y - 35) < 2);
    assert.equal(await page.locator('.ApartmentEditor footer .primary').isDisabled(), true);
    const cell = page.locator(`[data-cell="${free[0].x},${free[0].y}"]`);
    await cell.scrollIntoViewIfNeeded();
    await cell.click();
    const movedBox = await page.locator(`[data-placement="${original.id}"]`).boundingBox();
    const cellBox = await cell.boundingBox();
    assert.ok(Math.abs(movedBox.x - cellBox.x) < 3 && Math.abs(movedBox.y - cellBox.y) < 3);
    assert.equal(await page.locator('.ApartmentEditor__ghost.invalid').count(), 0);
    assert.equal(await page.locator('.ApartmentEditor footer .primary').isEnabled(), true);
    await page.locator(`[data-placement="${original.id}"]`).click({ button: 'right' });
    const menu = page.getByRole('dialog', { name: 'Предметы на клетке', exact: true });
    await menu.waitFor();
    await page.screenshot({ path: path.join(screenshots, "context-menu.png") });
    assert.ok(await menu.getByRole('listitem').count() >= 1);
    assert.equal(await menu.locator('.remove').evaluate(node => getComputedStyle(node).backgroundColor), 'rgb(150, 44, 60)');
    assert.equal(await menu.locator('.move').evaluate(node => getComputedStyle(node).backgroundColor), 'rgb(29, 87, 144)');
    await menu.getByRole('button', { name: 'Убрать', exact: true }).click();
    assert.equal(await page.locator(`[data-placement="${original.id}"]`).count(), 0);
    await page.getByRole('button', { name: /^Хранилище/ }).click();
    await page.screenshot({ path: path.join(screenshots, 'storage.png') });
    await page.locator(`[data-stored="${original.id}"]`).click();
    await page.locator(`[data-cell="${free[0].x},${free[0].y}"]`).click();
    assert.equal(await page.locator(`[data-placement="${original.id}"]`).count(), 1);
    await page.getByRole('button', { name: 'Отменить', exact: true }).click();
    await page.getByRole('button', { name: 'Отменить', exact: true }).click();
    await page.getByRole('button', { name: 'Отменить', exact: true }).click();
    assert.equal(await page.locator('.ApartmentEditor footer .primary').isDisabled(), true);
    await page.getByRole('button', { name: 'Все', exact: true }).click();
    const search = page.getByRole('searchbox', { name: 'Поиск предметов' });
    const floor = data.products?.find(item => item.id === 'DLAptFloorFloorWood');
    if (floor) {
      await search.fill(floor.name);
      const purchase = page.locator('[data-buy="DLAptFloorFloorWood"]');
      assert.match(await purchase.innerText(), /LC/);
      if (await purchase.isEnabled()) {
        await purchase.click();
        const dialog = page.getByRole('dialog', { name: 'Покупка набора мебели' });
        assert.match(await dialog.innerText(), new RegExp(`${floor.price} LC`));
        await dialog.getByRole('button', { name: 'Отмена', exact: true }).click();
      }
    }
    const chair = data.catalog.find(item => item.id === 'DLAptChair' && item.maxCount > 0)
      || data.catalog.find(item => item.id === 'DLAptDecor006' && item.maxCount > 0);
    assert.ok(chair, 'The fixture must include a purchased chair.');
    await search.fill(chair.name);
    await page.locator(`[data-place="${chair.id}"]`).click();
    await page.locator(`[data-cell="${free[1].x},${free[1].y}"]`).click();
    assert.equal(await page.locator('.ApartmentEditor__ghost:not(.hover)').count(), data.layout.length + 1);
    // A non-blocking chair may overlap a fixture. The arrival cell must always stay clear.
    const restricted = new Set(data.scene.restricted.map(cell => `${cell.x},${cell.y}`));
    const obstacle = data.scene.occupied.find(cell => !reserved.has(`${cell.x},${cell.y}`) &&
      !restricted.has(`${cell.x},${cell.y}`) && (cell.x !== data.arrivalX || cell.y !== data.arrivalY) &&
      data.scene.tiles.some(tile => tile.x === cell.x && tile.y === cell.y));
    assert.ok(obstacle);
    assert.ok(!chair.blocksMovement);
    await page.locator(`[data-cell="${obstacle.x},${obstacle.y}"]`).click();
    assert.equal(await page.locator('.ApartmentEditor__ghost.invalid').count(), 0);
    assert.equal(await page.locator('.ApartmentEditor footer .primary').isEnabled(), true);
    await page.locator(`[data-cell="${data.arrivalX},${data.arrivalY}"]`).click();
    assert.equal(await page.locator('.ApartmentEditor__ghost.invalid').count(), 1);
    assert.equal(await page.locator('.ApartmentEditor footer .primary').isDisabled(), true);
    await page.getByRole('button', { name: 'Сбросить изменения', exact: true }).click();
    await page.getByRole('button', { name: 'Уместить', exact: true }).click();
    await checkFit();
    await page.screenshot({ path: path.join(screenshots, 'apartment-editor.png') });
    // The last purchased chair is in shared storage. Its product card must restore the
    // actual placement ID, and cancelling the draft must return it to storage.
    await search.fill('');
    const sameModel = data.layout.filter(item => item.furniture === chair.id).length;
    const stock = sameModel + 1;
    const saved = { id: 'stored_from_another_room', furniture: chair.id, rotation: 0 };
    const shared = { ...data, token: 'shared-storage', stored: [saved],
      products: [{ ...chair, id: chair.product || chair.id, stock, price: 1, packSize: 1, variants: [{ id: chair.id }] }] };
    await page.evaluate(data => window.update(JSON.stringify({ type: 'update', payload: {
      replaceData: true, config: { interface: 'ApartmentEditor', status: 2, title: 'Квартира', window: { key: 'apartment-room', fancy: false } }, data,
    } })), shared);
    await page.getByRole('button', { name: 'Из хранилища', exact: true }).click();
    await cell.click();
    assert.equal(await page.locator(`[data-placement="${saved.id}"]`).count(), 1);
    await page.getByRole('button', { name: 'Сбросить изменения', exact: true }).click();
    await page.getByRole('button', { name: /^Хранилище/ }).click();
    assert.equal(await page.locator(`[data-stored="${saved.id}"]`).count(), 1);
    assert.equal(await page.locator(`[data-placement="${saved.id}"]`).count(), 0);
    assert.deepEqual(errors, []);
    console.log(`PASS: real apartment snapshot, ${data.scene.tiles.length} tiles, ${data.scene.objects.length} fixtures, responsive square grid at 620x440 through 1920x1080, resize/zoom/pan, original furniture movement, undo and protected fixtures`);
  } finally {
    await browser?.close();
    await new Promise(resolve => server.close(resolve));
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
