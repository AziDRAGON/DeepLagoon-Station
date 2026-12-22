// Production bundle smoke test. PLAYWRIGHT_MODULE may point at an installed Playwright package.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const root = path.resolve(__dirname, '../../Resources/Web/DeepLagoon');
const png = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l9sAAAAASUVORK5CYII=';

(async () => {
  const server = http.createServer((request, response) => {
    const file = path.resolve(root, '.' + new URL(request.url, 'http://localhost').pathname);
    if (!file.startsWith(root + path.sep) || !fs.existsSync(file)) { response.writeHead(404).end(); return; }
    const ext = path.extname(file);
    response.setHeader('Content-Type', ({ '.html': 'text/html', '.js': 'application/javascript', '.css': 'text/css', '.woff2': 'font/woff2' })[ext] || 'application/octet-stream');
    response.end(fs.readFileSync(file));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  let browser;
  try {
    browser = await chromium.launch({ channel: process.env.BROWSER_CHANNEL || 'msedge', headless: true });
    const page = await browser.newPage({ viewport: { width: 1100, height: 760 } });
    const errors = [];
    page.on('pageerror', error => errors.push(String(error)));
    const transport = process.env.BRIDGE_TRANSPORT || 'image';
    await page.addInitScript(({ png, transport }) => {
      window.__sent = [];
      window.__fetchBridgeRequests = 0;
      window.__deeplagoonFetchBridge = transport === 'fetch' || transport === 'post';
      window.__deeplagoonPostBridge = transport === 'post';
      const respond = message => {
        if (message.type === 'act/icons') {
          if (!window.__firstHairBatch && document.querySelector('.GraphiteTiles')) {
            const bounds = document.querySelector('.GraphiteTiles').closest('.GraphiteScroll').getBoundingClientRect();
            const visible = [...document.querySelectorAll('.GraphiteTiles > button')].filter(button => {
              const box = button.getBoundingClientRect();
              return box.bottom >= bounds.top && box.top <= bounds.bottom &&
                box.right >= bounds.left && box.left <= bounds.right;
            });
            window.__firstHairBatch = { ids: message.payload.ids.split(','), names: visible.map(button => button.title) };
          }
          window.update(JSON.stringify({ type: 'update', payload: { data: { iconBatch: { icons:
            message.payload.ids.split(',').map(id => ({ id, layers: [{ url: window.__hairFrames?.[id] || png, color: '#ffffff' }] })) } } } }));
        }
      };
      const nativeFetch = window.fetch.bind(window);
      window.fetch = async (url, options) => {
        if (!url.startsWith('res://deeplagoon/Web/DeepLagoon/bridge')) return nativeFetch(url, options);
        const posted = options?.method === 'POST';
        const [type, payload] = posted ? [options.body.slice(0, options.body.indexOf('\n')), options.body.slice(options.body.indexOf('\n') + 1)] : url.split('?')[1].split('&');
        const message = { type: posted ? type : decodeURIComponent(type), payload: JSON.parse(posted ? payload : decodeURIComponent(payload)) };
        window.__fetchBridgeRequests++;
        window.__sent.push(message);
        queueMicrotask(() => respond(message));
        return { ok: true, arrayBuffer: async () => new ArrayBuffer(0) };
      };
      const NativeImage = window.Image;
      window.Image = class extends NativeImage {
        set src(value) {
          if (!value.startsWith('res://deeplagoon/Web/DeepLagoon/bridge?')) { super.src = value; return; }
          const [type, payload] = value.split('?')[1].split('&');
          const message = { type: decodeURIComponent(type), payload: JSON.parse(decodeURIComponent(payload)) };
          window.__sent.push(message);
          queueMicrotask(() => {
            this.onload?.(new Event('load'));
            respond(message);
          });
        }
      };
    }, { png, transport });
    await page.goto(`http://127.0.0.1:${server.address().port}/interface.html`);
    await page.waitForFunction(() => window.__tguiAppBooted__);
    const face = await page.evaluate(() => {
      const frame = (...rect) => {
        const c = document.createElement('canvas');
        c.width = c.height = 32;
        c.getContext('2d').fillRect(...rect);
        return c.toDataURL();
      };
      window.__hairFrames = {
        'marking/Hair0': frame(8, 1, 16, 6), 'marking/Hair1': frame(8, 1, 16, 31),
        'side/marking/Hair0': frame(5, 1, 21, 21), 'back/marking/Hair0': frame(7, 1, 18, 30),
        'marking/LongBeard': frame(12, 10, 8, 22),
      };
      return frame(11, 3, 10, 9);
    });
    const checkThumbnail = async (slot, minY, maxY, compact = false) => {
      await slot.locator('img').nth(1).waitFor();
      const fits = await slot.evaluate(async (node, { minY, maxY, compact }) => {
        const images = [...node.querySelectorAll('img')];
        await Promise.all(images.map(image => image.decode()));
        const box = node.getBoundingClientRect();
        const [base, layer] = images.map(image => image.getBoundingClientRect());
        return Math.abs(base.x - layer.x) < .1 && Math.abs(base.width - layer.width) < .1 &&
          Math.abs(base.y - layer.y) < .1 && Math.abs(base.height - layer.height) < .1 &&
          base.top + minY * base.height / 32 >= box.top - 1 &&
          base.top + maxY * base.height / 32 <= box.bottom + 1 &&
          (!compact || base.height >= Math.min(box.width, box.height) * 1.7);
      }, { minY, maxY, compact });
      assert.ok(fits, 'Head and style share a frame, short styles fill it and long ends remain inside');
    };
    const state = { available: true, mode: 'appearance', name: 'Test', age: 25, sex: 0, gender: 0, spawn: 0,
      species: 'Human', height: 1, width: 1, minAge: 18, maxAge: 100, hairColor: '#ffffff', beardColor: '#ffffff',
      skinColor: '#ffffff', eyeColor: '#ffffff', hairStyle: 'Hair0', beardStyle: 'FacialHairShaved',
      appearance: {}, tabs: [
        { id: 0, mode: 'appearance', name: 'Основное' },
        { id: 4, mode: 'markings', name: 'Внешность' },
      ], previewSlots: [], speciesOptions: [{ id: 'Human', name: 'Human' }],
      hairOptions: Array.from({ length: 100 }, (_, i) => ({ id: `Hair${i}`, name: `Hair ${i}`, iconId: `marking/Hair${i}` })),
      hairPreviewImage: face, hairPreviewSide: face, hairPreviewBack: face,
      beardOptions: [{ id: 'LongBeard', name: 'Длинная борода', iconId: 'marking/LongBeard' },
        { id: 'FacialHairShaved', name: 'Без бороды' }] };
    const publish = data => page.evaluate(data => {
      const dynamic = { ...data };
      const catalogue = {};
      for (const key of ['hairOptions', 'beardOptions', 'speciesOptions', 'departments', 'traits', 'markingOptions']) {
        catalogue[key] = dynamic[key];
        delete dynamic[key];
      }
      window.update(JSON.stringify({ type: 'update', payload: {
        replaceData: true, replaceStaticData: true, resetPartialData: true,
        static_data: catalogue,
        config: { interface: 'CharacterEditor', status: 2, window: { key: 'deeplagoon', fancy: false } }, data: dynamic } }));
    }, data);
    await publish(state);
    await page.getByRole('button', { name: 'Внешность', exact: true }).waitFor();
    const ageInput = page.getByRole('spinbutton', { name: 'Возраст' });
    await ageInput.fill('25.0');
    await ageInput.blur();
    assert.equal(await page.locator('.GraphiteStatus.is-changed').count(), 0);
    assert.equal(await page.evaluate(() => window.__sent.some(m => m.type === 'act/age')), false);
    await ageInput.fill('26');
    await ageInput.blur();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/age' && m.payload.value === 26));
    await publish({ ...state, age: 26 });
    await page.locator('.GraphiteSaved').waitFor();
    assert.equal(await page.evaluate(() => window.__sent.filter(m => m.type === 'act/icons').length), 0,
      'Basics must not request hair icons');
    await page.getByRole('button', { name: 'Внешность', exact: true }).click();
    const tiles = page.locator('.GraphiteTiles > button');
    await tiles.first().waitFor();
    assert.ok(await tiles.count() < state.hairOptions.length, 'The gallery must not mount the entire catalogue');
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/icons'));
    const visibleIds = await page.evaluate(() => window.__sent.filter(m => m.type === 'act/icons').flatMap(m => m.payload.ids.split(',')));
    const batch = await page.evaluate(() => window.__firstHairBatch);
    assert.ok(batch.ids.length > 0 && visibleIds.length < state.hairOptions.length);
    for (const id of batch.ids) {
      const item = state.hairOptions.find(option => option.iconId === id);
      assert.ok(item && batch.names.includes(item.name), 'Off-screen thumbnail requested: ' + id);
    }
    await checkThumbnail(tiles.first().locator('.HairThumbnail'), 1, 12, true);
    await checkThumbnail(tiles.nth(1).locator('.HairThumbnail'), 1, 32);
    const viewSize = page.viewportSize();
    await page.setViewportSize({ width: 1740, height: 980 });
    await page.waitForFunction(() => {
      const area = document.querySelector('.GraphiteScroll');
      return area.scrollHeight > area.clientHeight && document.querySelectorAll('.GraphiteTiles > button').length > 18;
    });
    for (const [label, prefix] of [['Сбоку', 'side/'], ['Сзади', 'back/']]) {
      await page.locator('.GraphiteAngles').getByRole('button', { name: label }).click();
      await page.waitForFunction(prefix => window.__sent.some(m =>
        m.type === 'act/icons' && m.payload.ids.includes(prefix + 'marking/')), prefix);
    }
    await page.locator('.GraphiteAngles').getByRole('button', { name: 'Два вида' }).click();
    assert.equal(await tiles.first().locator('.CharacterEditor__sprite').count(), 2);
    await checkThumbnail(tiles.first().locator('.HairThumbnail').nth(1), 1, 22);
    await page.locator('.GraphiteAngles').getByRole('button', { name: 'Спереди' }).click();
    await page.setViewportSize(viewSize);
    const firstPage = await tiles.count();
    assert.ok(firstPage < state.hairOptions.length);
    await page.locator('.GraphiteScroll').evaluate(el => el.scrollTo({ top: el.scrollHeight, behavior: 'instant' }));
    await page.waitForFunction(count =>
      document.querySelectorAll('.GraphiteTiles > button').length > count, firstPage);
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/icons'
      && m.payload.ids.split(',').some(id => /^marking\/Hair(1[89]|[2-9]\d)$/.test(id))));
    const afterScroll = await tiles.count();
    assert.equal(afterScroll - firstPage, 18, 'Scroll extends the list by one batch');
    assert.ok(await page.locator('.GraphiteScroll').evaluate(el => el.scrollTop > 0));
    await page.evaluate(() => window.update(JSON.stringify({ type: 'update', payload: { data: { hairColor: '#123456' } } })));
    assert.equal(await tiles.count(), afterScroll, 'Incremental colour update must preserve the gallery');
    await page.getByRole('searchbox', { name: 'Поиск причёски' }).fill('Hair 99');
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter');
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/hair-style' && m.payload.value === 'Hair99'));
    await page.getByRole('button', { name: 'Лицо', exact: true }).click();
    await checkThumbnail(tiles.first().locator('.HairThumbnail'), 3, 32);
    await page.getByRole('button', { name: 'Причёска', exact: true }).click();
    assert.equal(await page.getByRole('searchbox', { name: 'Поиск причёски' }).inputValue(), 'Hair 99');
    await page.getByRole('button', { name: 'Основное', exact: true }).click();
    await page.evaluate(() => window.DeepLagoonHealth.ping());
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'health/pong'));
    // The common text normalizer has already decoded entities. Keep literal names as text.
    await publish({ ...state, mode: 'company', companyOptions: [{
      id: 'one', name: 'Test company', descriptionHtml: '<span>First</span><br>&lt;Damien&gt; &amp; team',
    }] });
    const details = page.locator('.CharacterEditor__companies details');
    await details.locator('summary').click();
    assert.equal(await details.locator('div').first().textContent(), 'First\n<Damien> & team');
    assert.equal(await details.locator('damien').count(), 0);
    const companySearch = page.getByRole('searchbox', { name: 'Поиск компании' });
    await companySearch.fill('несуществующая');
    await details.waitFor({ state: 'detached' });
    await companySearch.fill('TEST');
    await details.waitFor();
    await publish({ ...state, mode: 'voice', speechBarks: {
      title: 'Голос', search: 'Поиск голоса', voice: 'string', timbreLabel: 'Тембр', preview: 'Прослушать голос',
      typingLabel: 'Индикатор', parameters: [], random: 'Случайный голос', reset: 'Сбросить голос',
    }, speechBarkVoices: [{ name: 'Muted String', id: 'string' }, { name: 'Cat', id: 'cat' }] });
    const voices = page.locator('.GraphiteVoices button');
    const voiceField = page.getByRole('searchbox', { name: 'Поиск голоса' });
    await voiceField.fill('неттакогоголоса');
    await page.getByText('Голоса не найдены').waitFor();
    await voiceField.fill('CAT');
    await page.getByRole('button', { name: 'Cat', exact: true }).waitFor();
    assert.equal(await voices.count(), 1);
    await voices.first().click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/speech-bark-select' && m.payload.value === 'cat'));
    await page.getByRole('button', { name: 'Прослушать голос' }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/speech-bark-preview'));
    const description = { ...state, mode: 'flavor', maxFlavorLength: 4096, flavorText: '', oocNotes: '' };
    await publish(description);
    const descriptionTabs = page.getByRole('navigation', { name: 'Раздел описания' });
    const text = page.locator('.GraphiteDescription textarea:visible');
    await text.fill('Дежурный врач');
    await page.getByRole('button', { name: 'Форматирование', exact: true }).click();
    assert.ok((await page.getByRole('region', { name: 'Текст с оформлением' }).textContent()).includes('Дежурный врач'));
    await page.getByRole('button', { name: 'К тексту', exact: true }).click();
    assert.equal(await text.inputValue(), 'Дежурный врач');
    await page.getByRole('button', { name: 'Карточка персонажа', exact: true }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/character-card'));
    await descriptionTabs.getByText('OOC', { exact: true }).click();
    await text.fill('Заметка');
    await descriptionTabs.getByText('Изображения', { exact: true }).click();
    assert.equal(await text.count(), 0);
    // Revisit both fields before the client acknowledges the edits.
    await descriptionTabs.getByText('Текст', { exact: true }).click();
    assert.equal(await text.inputValue(), 'Дежурный врач');
    await descriptionTabs.getByText('OOC', { exact: true }).click();
    assert.equal(await text.inputValue(), 'Заметка');
    await publish({ ...description, flavorText: 'Дежурный врач', oocNotes: 'Заметка' });
    await publish({ ...state, mode: 'jobs', departments: [{ id: 'med', name: 'Medical', jobs: [{ id: 'Doctor', name: 'Doctor', allowed: true, priority: 0 }] }], jobState: { Doctor: { allowed: true, priority: 3 } } });
    await page.getByText('Высокий', { exact: true }).waitFor();
    await page.evaluate(() => window.update(JSON.stringify({ type: 'update', payload: { data: { jobState: { Doctor: { allowed: true, priority: 0 } } } } })));
    await page.getByText('Никогда', { exact: true }).waitFor();
    await publish({ ...state, mode: 'traits', traitGroups: [{ id: 'speech', name: 'Speech' }],
      traits: ['A', 'B'].map(id => ({ id, name: 'Trait ' + id, group: 'speech', points: 1 })),
      traitState: { A: { available: false, selected: false }, B: { available: true, selected: false } } });
    const traitList = page.getByRole('list', { name: 'Speech' });
    await traitList.getByText('Trait B', { exact: true }).waitFor();
    assert.equal(await traitList.getByText('Trait A', { exact: true }).count(), 0);
    assert.equal(await traitList.getByText('+1', { exact: true }).count(), 1);
    await page.evaluate(() => window.update(JSON.stringify({ type: 'update', payload: { data: {
      traitState: { A: { available: true, selected: true }, B: { available: false, selected: false } },
    } } })));
    await traitList.getByText('Trait A', { exact: true }).waitFor();
    assert.equal(await traitList.getByText('Trait B', { exact: true }).count(), 0);

    assert.equal(await traitList.locator('[aria-label="Применена"]').count(), 1);

    const beforeTraitCheck = page.viewportSize();
    await page.setViewportSize({ width: 1024, height: 640 });
    const traitFixtures = [
      { id: 'short', name: 'Короткая черта', description: 'Короткий текст' },
      { id: 'long', name: 'Нову-Недерик', description: 'Длинное описание языка. '.repeat(160) },
      ...Array.from({ length: 42 }, (_, i) => ({ id: 'example' + i, name: 'Язык ' + i })),
    ].map(trait => ({ ...trait, group: 'speech', points: 1, slots: 1, available: true, canSelect: true }));
    await publish({ ...state, mode: 'traits', traitGroups: [
      { id: 'speech', name: 'Speech' }, { id: 'quirks', name: 'Quirks' },
    ], traits: traitFixtures, traitState: {} });
    await traitList.getByText('Короткая черта', { exact: true }).waitFor();
    const shortRow = page.locator('[data-trait-id="short"]');
    const longRow = page.locator('[data-trait-id="long"]');
    const apply = shortRow.locator('..').locator('.trait-apply');
    const applyPosition = await apply.boundingBox();
    assert.ok(applyPosition.y + applyPosition.height <= 640, 'Apply must be visible without leaving the trait list');
    await shortRow.hover();
    const tip = page.getByRole('tooltip');
    await tip.getByText('Короткий текст').waitFor();
    await shortRow.press('ArrowDown');
    await tip.getByText('Нову-Недерик', { exact: true }).waitFor();
    assert.deepEqual(await apply.boundingBox(), applyPosition);
    const rect = await tip.boundingBox();
    const traitRect = await longRow.boundingBox();
    assert.ok(rect.y >= 0 && rect.y + rect.height <= 641);
    assert.ok(rect.y >= traitRect.y + traitRect.height - 1 || rect.y + rect.height <= traitRect.y + 1);
    await longRow.press('Enter');
    const traitDialog = page.getByRole('region', { name: 'Описание черты' });
    await traitDialog.waitFor();
    assert.equal(await page.locator('.GraphiteModal').count(), 0);
    assert.ok(await traitDialog.locator('.GraphiteTraitFull').evaluate(el => el.scrollHeight > el.clientHeight));
    assert.deepEqual(await apply.boundingBox(), applyPosition);
    await page.keyboard.press('Escape');
    await traitDialog.waitFor({ state: 'hidden' });
    await traitList.getByRole('button', { name: /Нову-Недерик/ }).press('End');
    const oldScroll = await traitList.evaluate(list => list.scrollTop);
    assert.ok(oldScroll > 0);
    await page.getByRole('tab', { name: 'Quirks' }).click();
    await page.getByRole('tab', { name: 'Speech' }).click();
    assert.equal(await traitList.evaluate(list => list.scrollTop), oldScroll);
    // Inserting unavailable rows above the last row of page one must not
    // redirect the action to the first trait or move the inspected row.
    const unavailable = { ...traitFixtures[0], id: 'hidden', name: 'Недоступная черта', available: false };
    await publish({ ...state, mode: 'traits', traitGroups: [{ id: 'speech', name: 'Speech' }],
      traits: [unavailable, ...traitFixtures].map(trait => ({ ...trait, categoryId: 'languages', category: 'Языки' })), traitState: {} });
    await page.getByRole('tab', { name: /Языки/ }).click();
    const inspected = page.locator('[data-trait-id="example21"]');
    await inspected.click();
    await traitDialog.waitFor();
    await inspected.click();
    await traitDialog.waitFor({ state: 'hidden' });
    await inspected.click();
    await traitDialog.waitFor();
    await page.keyboard.press('Escape');
    await traitDialog.waitFor({ state: 'hidden' });
    assert.equal(await page.locator('.GraphiteTraitRow').count(), 24);
    const inspectedTop = (await inspected.boundingBox()).y;
    await page.getByRole('button', { name: 'Показать недоступные' }).click();
    await page.locator('[data-trait-id="hidden"]').waitFor();
    assert.equal(await inspected.getAttribute('aria-pressed'), 'true');
    assert.ok(Math.abs((await inspected.boundingBox()).y - inspectedTop) <= 1);
    await inspected.locator('..').locator('.trait-apply').click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/trait' && m.payload.id === 'example21'));

    // Sort the entire category, including rows beyond the first page. Point
    // signs mean gain/cost, not a judgment about whether the trait is useful.
    const priced = [
      ['gear', 'Доступ к специальному снаряжению', -6],
      ['speech', 'Заикание', -2],
      ['zero', 'Зрение', 0],
      ...Array.from({ length: 24 }, (_, i) => ['extra' + i, 'К навигации ' + i, 0]),
      ['sleep', 'Нарколепсия', 6], ['mute', 'Немота', 6], ['slow', 'Утомляемость', 4],
    ].map(([id, name, points]) => ({ id, name, points, available: true, canSelect: true, slots: 1,
      categoryId: 'languages', category: 'Языки', description: id.startsWith('extra') ? '' : 'для поиска',
      selected: ['gear', 'sleep', 'zero'].includes(id) }));
    const pricedState = { ...state, mode: 'traits', traits: priced, traitState: {},
      traitBudget: { valid: true, slots: 3, maxSlots: 14, points: 10 } };
    await publish(pricedState);
    const sortTraits = page.getByRole('combobox', { name: 'Сортировка черт' });
    const sortBy = async label => {
      await sortTraits.click();
      await page.getByRole('option', { name: label, exact: true }).click();
      assert.equal(await sortTraits.locator('span').first().textContent(), label);
    };
    const displayedIds = () => page.locator('.GraphiteTraitList [data-trait-id]')
      .evaluateAll(rows => rows.map(row => row.dataset.traitId));
    await page.locator('[data-trait-id="gear"]').waitFor();
    assert.equal(await sortTraits.locator('span').first().textContent(), 'По названию');
    const beforeSort = await page.evaluate(() => window.__sent.length);
    await sortBy('Сначала дают очки');
    assert.equal((await displayedIds()).length, 24);
    assert.deepEqual((await displayedIds()).slice(0, 4), ['sleep', 'mute', 'slow', 'zero']);
    const findTrait = page.getByRole('searchbox', { name: 'Поиск черт' });
    await findTrait.fill('для поиска');
    assert.deepEqual(await displayedIds(), ['sleep', 'mute', 'slow', 'zero', 'speech', 'gear']);
    await sortBy('Сначала тратят очки');
    assert.deepEqual(await displayedIds(), ['gear', 'speech', 'zero', 'slow', 'sleep', 'mute']);
    await page.getByRole('button', { name: 'Выбранные черты' }).click();
    assert.deepEqual(await displayedIds(), ['gear', 'zero', 'sleep']);
    await page.getByRole('tab', { name: /Языки/ }).click();
    await sortBy('По названию');
    assert.deepEqual((await displayedIds()).slice(0, 3), ['gear', 'speech', 'zero']);
    await page.setViewportSize({ width: 404, height: 344 });
    await sortBy('Сначала тратят очки');
    assert.ok(await sortTraits.evaluate(control => {
      const header = control.parentElement;
      const label = control.firstElementChild;
      return label.scrollWidth <= label.clientWidth + 1 && header.scrollWidth <= header.clientWidth + 1
        && header.nextElementSibling.clientHeight > 0;
    }), 'The sort label and list must fit a small editor');
    await sortBy('По названию');
    assert.equal(await page.evaluate(start => window.__sent.slice(start).some(message =>
      ['act/trait', 'act/clear-traits', 'act/save'].includes(message.type)), beforeSort), false);

    const kitCategories = Array.from({ length: 28 }, (_, i) => ({ id: 'cat' + i, name: 'Категория ' + i, root: true }));
    const equipment = { points: 10, maxPoints: 10, customRoleName: true, roleName: 'Врач', maxRoleNameLength: 32, job: 'doctor', jobs: [{ id: 'doctor', name: 'Врач' }],
      categories: kitCategories, items: kitCategories.map((item, i) => ({
        id: 'item' + i, name: 'Предмет ' + i, category: item.id, allowed: true, canSelect: true,
      })), specialTraitId: 'hidden', specialTraitName: 'Доступ к специальному снаряжению' };
    await page.setViewportSize({ width: 1280, height: 750 });
    // A personal equipment selection can arrive as just one changed page.
    const belts = [0, 1].map(i => ({ id: 'b' + i, name: 'Пояс ' + i,
      category: 'cat0', selected: i === 0, allowed: true, canSelect: true }));
    await publish({ ...state, mode: 'equipment', equipment: { job: 'doctor', jobs: equipment.jobs },
      equipmentItemCount: 2, equipmentItems0: belts, equipmentCategories: kitCategories, equipmentJobItems: [] });
    await page.getByRole('button', { name: 'Личные вещи', exact: true }).click();
    const belt = page.locator('.KitPick').filter({ hasText: 'Пояс 1' });
    await belt.waitFor();
    assert.equal(await belt.getAttribute('aria-pressed'), 'false');
    await page.evaluate(items => window.update(JSON.stringify({ type: 'update',
      payload: { data: { equipmentItems0: items } } })), belts.map(item => ({ ...item, selected: !item.selected })));
    await page.locator('.KitPick[aria-pressed=true]').filter({ hasText: 'Пояс 1' }).waitFor();
    assert.equal(await page.locator('.KitPick[aria-pressed=true]').count(), 1);
    const equipmentDraftId = 43;
    await publish({ ...state, mode: 'equipment', equipment, draftId: equipmentDraftId });
    const sidebar = page.getByRole('navigation', { name: 'Категории снаряжения' });
    await sidebar.evaluate(el => { el.scrollTop = el.scrollHeight; });
    const offset = await sidebar.evaluate(el => el.scrollTop);
    assert.ok(offset > 0);
    for (const i of [25, 27, 24]) {
      await sidebar.getByRole('button').filter({ hasText: 'Категория ' + i }).click();
      await page.locator('.KitPick').getByText('Предмет ' + i, { exact: true }).waitFor();
      assert.equal(await sidebar.evaluate(el => el.scrollTop), offset);
    }
    for (const [i, roleName] of ['Стажёр', 'Врач смены', 'Терапевт'].entries()) {
      await page.getByRole('button', { name: 'Фильтры и стоимость' }).click();
      await page.getByLabel('Имя для этой роли').fill(roleName);
      if (i === 0) await page.keyboard.press('Escape');
      if (i === 1) await page.locator('.EquipmentBrowser__backdrop').click({ position: { x: 4, y: 4 } });
      if (i === 2) await page.getByRole('button', { name: 'Готово' }).click();
      await page.waitForFunction(value => window.__sent.some(m =>
        m.type === 'act/equipment/role-name' && m.payload.value === value), roleName);
    }
    assert.equal(await page.evaluate(() => window.__sent.filter(m => m.type === 'act/equipment/role-name').length), 3);
    await page.getByRole('button', { name: 'Специальное', exact: true }).click();
    await page.setViewportSize({ width: 404, height: 344 });
    await page.locator('.KitScopeMenu').waitFor();
    assert.ok(await page.locator('.KitTop').evaluate(el => el.scrollWidth <= el.clientWidth + 1));
    const openInventory = page.locator('.GraphiteTitle [aria-label="Слоты и руки"]');
    const inventoryDialog = page.getByRole('dialog', { name: 'Слоты и руки' });
    const inventoryButton = name => inventoryDialog.getByRole('button', { name, exact: true });
    const picker = inventoryDialog.locator('.SlotPicker[role=dialog]');
    const pickerOptions = picker.locator('button.SlotPicker__item');
    const option = (kind, id) => picker.locator(`button.SlotPicker__item[data-kind="${kind}"][data-id="${id}"]`);
    const choiceRequests = new Set();
    const actionAfter = async (type, trigger) => {
      const start = await page.evaluate(() => window.__sent.length);
      await trigger();
      const message = await page.waitForFunction(([start, type]) =>
        window.__sent.slice(start).find(m => m.type === type), [start, 'act/' + type]);
      return (await message.jsonValue()).payload;
    };
    const openChoices = async (name, target, draftId, hand = false) => {
      const button = inventoryButton(name);
      const payload = await actionAfter('preview-choices', () => button.click());
      const { request } = payload;
      assert.ok(Number.isInteger(request) && !choiceRequests.has(request), 'Every opening needs its own request');
      choiceRequests.add(request);
      assert.equal(payload.target, target);
      assert.equal(payload.hand, String(hand));
      assert.equal(payload.draftId, draftId);
      await picker.waitFor();
      assert.equal(await picker.getAttribute('aria-label'), 'Выбор · ' + name);
      assert.equal(await button.getAttribute('aria-expanded'), 'true');
      assert.ok(await picker.locator('.SlotPicker__search').evaluate(el => el === document.activeElement));
      assert.equal(await pickerOptions.count(), 0, 'Previous choices must not remain clickable while loading');
      return { request, target, hand, revision: 100 + request, personalItems: [], jobItems: [], handItems: [],
        points: 6, maxPoints: 10, balance: 800, jobPoints: 5 };
    };
    const sendChoices = (quickPicker, patch = {}) => page.evaluate(data => {
      window.update(JSON.stringify({ type: 'update', payload: { data } }));
      return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    }, { quickPicker, ...patch });
    const backAtSlot = async name => {
      await picker.waitFor({ state: 'detached' });
      assert.ok(await inventoryButton(name).evaluate(el => el === document.activeElement),
        'The inventory must stay open and return focus to ' + name);
    };
    const waitForAnchor = selector => page.waitForFunction(selector => {
      const scene = document.querySelector(selector)?.getBoundingClientRect();
      const bounds = window.__sent.filter(message => message.type === 'act/preview-bounds').at(-1)?.payload;
      return scene && bounds && ['x', 'y', 'width', 'height'].every(key => bounds[key] === Math.round(scene[key]));
    }, selector);
    const mainScene = '.GraphiteMain > .GraphiteStage .GraphiteStage__scene';
    await waitForAnchor(mainScene);
    await openInventory.click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/preview-slots' && m.payload.value === 'true'));
    // Missing hand data must not expose a half-built panel or move the doll ahead of it.
    await page.locator('.GraphiteMain[aria-busy=true]').waitFor();
    assert.equal(await inventoryDialog.count(), 0);
    await waitForAnchor(mainScene);
    await page.keyboard.press('Escape');
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/preview-slots' && m.payload.value === 'false'));
    const sendSlots = item => page.evaluate(item => window.update(JSON.stringify({ type: 'update',
      payload: { data: { previewSlots: [{ id: 'head', name: 'Голова', images: [], item }], previewHands: [] } } })), item);
    await sendSlots('Берет');
    await page.waitForFunction(() => !document.querySelector('.GraphiteMain[aria-busy=true]'));
    assert.equal(await inventoryDialog.count(), 0, 'Late data must not reopen an inventory cancelled with Escape');
    await openInventory.click();
    await inventoryDialog.getByText('Берет', { exact: true }).waitFor();
    await waitForAnchor(mainScene);
    await sendSlots('Шлем');
    await inventoryDialog.getByText('Шлем', { exact: true }).waitFor();
    // Inside equipment, picking a slot is local too. Escape dismisses one level at a time.
    const head = await openChoices('Голова', 'head', equipmentDraftId);
    const helmet = { id: 'helmet', name: 'Шлем', allowed: true, canSelect: true, selected: true, cost: 2 };
    await sendChoices({ ...head, personalItems: [helmet] });
    assert.equal(await option('personal', helmet.id).getAttribute('aria-pressed'), 'true');
    assert.ok(await picker.evaluate(el => {
      const rect = el.getBoundingClientRect();
      const list = el.querySelector('.SlotPicker__list');
      return rect.left >= 0 && rect.top >= 0 && rect.right <= innerWidth + 1 && rect.bottom <= innerHeight + 1
        && el.scrollWidth <= el.clientWidth + 1 && list.clientHeight > 0 && list.scrollWidth <= list.clientWidth + 1;
    }), 'Quick choices must fit at 404 × 344');
    const closed = await actionAfter('preview-choices-close', () => page.keyboard.press('Escape'));
    assert.equal(closed.request, head.request);
    await backAtSlot('Голова');
    await waitForAnchor(mainScene);
    await page.keyboard.press('Escape');
    await inventoryDialog.waitFor({ state: 'detached' });
    assert.ok(await openInventory.evaluate(node => document.activeElement === node), 'Escape returns focus to the slots trigger');
    await waitForAnchor(mainScene);
    await openInventory.click();
    await inventoryDialog.getByText('Шлем', { exact: true }).waitFor();
    assert.equal(await inventoryDialog.getByText('Берет', { exact: true }).count(), 0);
    await waitForAnchor(mainScene);
    await page.keyboard.press('Escape');
    await waitForAnchor(mainScene);
    await page.setViewportSize(beforeTraitCheck);

    await publish(state);
    await page.getByRole('button', { name: 'Внешность', exact: true }).click();
    await page.getByRole('button', { name: 'Тело', exact: true }).click();
    const height = page.getByRole('slider', { name: 'Рост', exact: true });
    await height.waitFor();
    await page.evaluate(() => { window.__sent = []; });
    await height.evaluate(input => {
      input.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }));
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      for (let i = 0; i <= 40; i++) {
        set.call(input, String(0.8 + i / 100));
        input.dispatchEvent(new Event('input', { bubbles: true }));
      }
      window.dispatchEvent(new PointerEvent('pointerup'));
    });
    await page.waitForFunction(() => window.__sent.some(message => message.type === 'act/height' && message.payload.value === 1.2));
    const heights = await page.evaluate(() => window.__sent.filter(message => message.type === 'act/height'));
    assert.ok(heights.length <= 3, `41 slider changes should be coalesced: ${heights.length}`);
    assert.equal(heights.at(-1).payload.value, 1.2, 'Release must flush the final size');
    await page.evaluate(() => { window.__sent = []; });
    await page.getByRole('button', { name: 'Повернуть влево' }).evaluate(button => { button.click(); button.click(); });
    await page.waitForFunction(() => window.__sent.filter(message => message.type === 'act/rotate').length === 2);
    const zoom = await page.evaluate(() => document.body.style.zoom);
    await page.evaluate(() => document.dispatchEvent(new WheelEvent('wheel', { ctrlKey: true, deltaY: -100, bubbles: true, cancelable: true })));
    assert.equal(await page.evaluate(() => document.body.style.zoom), zoom, 'Embedded editor must not install page zoom');

    let presentation = 0;
    const show = async (name, data) => {
      const current = ++presentation;
      await page.evaluate(({ name, data, current }) => window.update(JSON.stringify({ type: 'update', payload: {
        replaceData: true, replaceStaticData: true, resetPartialData: true, static_data: {},
        config: { interface: name, presentation: current, status: 2, window: { key: 'deeplagoon', fancy: false } }, data,
      } })), { name, data, current });
      await page.waitForFunction(id => window.__sent.some(m =>
        m.type === 'health/presented' && m.payload.presentation === id), current);
    };
    const width = page.getByRole('slider', { name: 'Ширина', exact: true });
    const tall = await height.boundingBox(), wide = await width.boundingBox();
    const stage = await page.locator('.GraphiteStage__scene').boundingBox();
    assert.ok(tall.width > 5 * tall.height && wide.width > 5 * wide.height, 'Both sliders have usable tracks');
    assert.ok(tall.x >= stage.x + stage.width && wide.x >= stage.x + stage.width,
      'Body sliders must stay clear of the native sprite');
    await page.getByRole('button', { name: 'Основное', exact: true }).click();
    const race = await page.locator('.CharacterEditor__speciesRow > .CharacterEditor__field').boundingBox();
    const guide = await page.getByRole('button', { name: 'Справка о расе', exact: true }).boundingBox();
    assert.ok(guide.x >= race.x + race.width && Math.abs(guide.y + guide.height - race.y - race.height) < 2, 'Race guide shares the selector row');
    await page.getByRole('button', { name: 'Внешность', exact: true }).click();
    await page.getByRole('button', { name: 'Причёска', exact: true }).click();
    await page.getByRole('button', { name: 'Все причёски', exact: true }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/catalog-open' && m.payload.kind === 'hair'));
    await show('CharacterCatalog', { ...state, kind: 'hair' });
    await checkThumbnail(page.locator('.HairCarousel__catalog .HairThumbnail').nth(1), 1, 32);
    assert.equal(await page.locator('.CharacterEditor__catalogGrid > button').count(), 100, 'Floating catalog contains every choice');
    await page.getByRole('searchbox').fill('Hair 99');
    await page.getByRole('button', { name: 'Hair 99', exact: true }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/hair-style' && m.payload.value === 'Hair99'));
    await page.keyboard.press('Escape');
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/catalog-close'));
    const options = [
      { id: 'A', name: 'Body A', part: 'Chest', category: 'Торс', combinationCategory: 'Chest' },
      { id: 'B', name: 'Body B', part: 'Chest', category: 'Торс', combinationCategory: 'Chest' },
      { id: 'C', name: 'Head C', part: 'Head', category: 'Голова', combinationCategory: 'Head',
        typeId: 'Ears', races: [{ id: 'Vox', name: 'Вокс' }] },
    ];
    const selected = options.slice(0, 2).map((option, index) => ({ ...option, index, colors: [] }));
    await publish({ ...state, mode: 'markings', markingOptions: options, markings: selected });
    await page.getByRole('region', { name: 'Выбор элементов' }).waitFor();
    assert.equal(await page.locator('.GraphiteScroll details > summary').filter({ hasText: /Торс|Голова/ }).count(), 0);
    assert.equal(await page.locator('.GraphiteRange').count(), 0, 'Appearance overlay tab must not contain body size sliders');
    await page.evaluate(() => {
      window.__moves = [];
      const animate = Element.prototype.animate;
      Element.prototype.animate = function (frames, options) {
        if (this.dataset.markingKey) window.__moves.push({ id: this.dataset.markingId, frames, options });
        return animate.call(this, frames, options);
      };
      window.__sent = [];
    });
    await page.getByRole('button', { name: 'Ниже: Body A', exact: true }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/marking-move' && m.payload.index === 0 && m.payload.value === 1));
    await page.evaluate(markings => window.update(JSON.stringify({ type: 'update', payload: { data: { markings } } })), [
      { ...selected[1], index: 0 }, { ...selected[0], index: 1 },
    ]);
    await page.waitForFunction(() => window.__moves.length === 2);
    assert.deepEqual(await page.locator('[data-marking-id]').evaluateAll(nodes => nodes.map(node => node.dataset.markingId)), ['B', 'A']);
    const row = page.locator('[data-marking-id=A]');
    assert.notEqual(await row.evaluate(node => getComputedStyle(node).backgroundColor), 'rgba(0, 0, 0, 0)');
    assert.ok(await row.evaluate(node => [...node.querySelectorAll('.Button')].every(button => {
      const outer = node.getBoundingClientRect(), inner = button.getBoundingClientRect();
      return inner.left >= outer.left && inner.right <= outer.right;
    })), 'Highlight includes action buttons');
    await page.evaluate(() => { window.__sent = []; });
    await row.click({ button: 'right' });
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/marking-remove' && m.payload.index === 1));
    // Both the catalogue and the editable layers belong to this editor session.
    await page.getByRole('region', { name: 'Каталог особенностей' }).waitFor();
    assert.equal(await page.evaluate(() => window.__sent.some(m => m.type === 'act/catalog-open')), false);
    const categories = page.getByRole('navigation', { name: 'Категории особенностей' });
    await categories.waitFor();
    assert.equal(await page.locator('[data-marking-option]').count(), 3);
    const content = await page.locator('.CharacterEditor__catalogContent').boundingBox();
    const navigation = await categories.boundingBox();
    assert.ok(navigation.y + navigation.height <= content.y + 1, 'Category buttons sit above the current catalogue');
    const markingSearch = page.getByRole('searchbox', { name: 'Поиск особенностей' });
    await markingSearch.fill('head');
    assert.equal(await page.locator('[data-marking-option]').count(), 1);
    await markingSearch.press('Escape');
    await page.getByRole('button', { name: 'Фильтр', exact: true }).click();
    await page.getByRole('combobox', { name: 'Тип элемента' }).click();
    await page.getByRole('option', { name: 'Уши', exact: true }).click();
    assert.equal(await page.locator('[data-marking-option]').count(), 1);
    await page.getByRole('button', { name: 'Сбросить фильтры', exact: true }).click();
    const markingRace = page.getByRole('combobox', { name: 'Расовая категория' });
    await markingRace.click();
    await page.getByRole('option', { name: 'Вокс', exact: true }).click();
    assert.equal(await page.locator('[data-marking-option]').count(), 1);
    await page.evaluate(() => window.update(JSON.stringify({ type: 'update',
      payload: { data: { markingSpeciesRestricted: true } } })));
    await page.getByRole('note').filter({ hasText: 'Генная модификация' }).waitFor();
    assert.ok(await markingRace.isDisabled());
    assert.equal(await page.locator('[data-marking-option]').count(), 3);
    await page.getByRole('button', { name: 'Фильтр', exact: true }).click();
    await categories.getByRole('button', { name: 'Голова', exact: true }).click();
    assert.equal(await page.locator('[data-marking-option=C]').count(), 1);
    assert.equal(await page.locator('[data-marking-option=A]').count(), 0);
    await categories.getByRole('button', { name: 'Торс', exact: true }).click();
    await page.getByRole('checkbox', { name: 'Комбинировать: Торс' }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/marking-combine' && m.payload.value === 'Chest'));
    await page.locator('[data-marking-option=A]').click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/marking-toggle' && m.payload.value === 'A'));
    await page.evaluate(() => window.update(JSON.stringify({ type: 'update', payload: { data: { markings: [] } } })));
    await page.locator('[data-marking-option=A][aria-pressed=false]').waitFor();
    assert.equal(await page.locator('[data-marking-option=A]').getAttribute('aria-pressed'), 'false');
    await page.evaluate(() => { window.__sent = []; });
    await page.locator('[data-marking-option=A]').click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/marking-toggle' && m.payload.value === 'A'));
    await page.setViewportSize({ width: 360, height: 600 });
    await page.getByRole('combobox', { name: 'Категория особенностей' }).waitFor();
    assert.ok(await page.locator('.CharacterEditor').evaluate(node => node.scrollWidth <= node.clientWidth + 1), 'Resized catalog must not overflow horizontally');
    await page.setViewportSize({ width: 1100, height: 760 });
    const manyMarkings = Array.from({ length: 155 }, (_, i) =>
      ({ ...options[0], id: 'layer-' + i, name: 'Элемент ' + i }));
    await publish({ ...state, mode: 'markings', markingOptions: manyMarkings, markings: [] });
    await page.locator('[data-marking-option=layer-0]').waitFor();
    const markingList = page.locator('.GraphiteMarkingBrowser .CharacterEditor__catalogContent');
    const loadedMarkings = await markingList.locator('[data-marking-option]').count();
    assert.ok(loadedMarkings > 0 && loadedMarkings < manyMarkings.length);
    await markingList.evaluate(node => { node.scrollTop = node.scrollHeight; });
    await page.waitForFunction(before => document.querySelectorAll('[data-marking-option]').length > before, loadedMarkings);
    await markingSearch.fill('Элемент 154');
    await page.locator('[data-marking-option=layer-154]').waitFor();

    await show('CharacterColorPicker', { id: 'color-test', value: '#ff0000', appearance: { theme: 'light' } });
    await page.getByRole('button', { name: 'HSV', exact: true }).click();
    await page.evaluate(() => { window.__sent = []; });
    await page.getByRole('slider', { name: 'H', exact: true }).evaluate(input => {
      input.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }));
      const set = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      for (let i = 0; i <= 120; i++) {
        set.call(input, String(i));
        input.dispatchEvent(new Event('input', { bubbles: true }));
      }
      window.dispatchEvent(new PointerEvent('pointerup'));
    });
    await page.waitForFunction(() => window.__sent.some(message => message.type === 'act/color-picker-change' && message.payload.value === '#00ff00'));
    assert.ok(await page.evaluate(() => window.__sent.filter(message => message.type === 'act/color-picker-change').length <= 3), 'Color changes must be throttled');
    assert.ok(await page.locator('.CharacterColorDialog.theme-light').count(), 'Theme object reaches the color dialog');

    await show('ChatComposer', { session: 1, revision: 1, text: 'first', channel: '1', emoteChannel: '2', maxLength: 1000, channels: [] });
    await page.getByRole('textbox', { name: 'Сообщение', exact: true }).waitFor();
    await page.waitForFunction(() => window.__sent.some(message => message.type === 'act/presented' && message.payload.session === 1));
    await show('ChatComposer', { session: 2, revision: 2, text: '', channel: '1', emoteChannel: '2', maxLength: 1000, channels: [] });
    await page.keyboard.type('second opening');
    await page.getByRole('textbox', { name: 'Сообщение', exact: true }).press('Enter');
    await page.waitForFunction(() => window.__sent.some(message => message.type === 'act/submit' && message.payload.session === 2 && message.payload.text === 'second opening'));

    const setup = { selected: 0, canCreate: true, notes: true, playtimes: [],
      characters: [{ slot: 0, name: 'Мира Вейл' }, { slot: 1, name: 'Лилия Север' }] };
    const equipmentTab = { id: 6, mode: 'equipment', name: 'Снаряжение' };
    const draft = { ...state, setup, draftId: 57, dirty: true, canUndo: true, appearance: { fontSize: 17 },
      tabs: [...state.tabs, equipmentTab],
      name: setup.characters[0].name, changes: [{ label: 'Причёска' }],
      previewSlots: Array.from({ length: 22 }, (_, i) => ({ id: 'slot' + i, name: 'Слот ' + i,
        item: i ? '' : 'Шлем', images: i ? [] : [{ url: png, color: '#ffffff' }], background: png })),
      previewHands: [{ id: 'left', name: 'Левая рука', iconId: 'item/Book' }] };
    // Close with an open picker, change the draft, and restore the old dimensions.
    // The underlying HTML survives but the controls and action IDs must be fresh.
    await show('CharacterEditor', draft);
    const editorSize = page.viewportSize();
    const profileName = page.locator('.GraphiteProfile:visible b');
    assert.equal(await profileName.textContent(), setup.characters[0].name);
    // The header opens the picker. Only its explicit inner action may spend a slot.
    const openPeople = page.locator('.GraphiteHeader .GraphiteNew');
    const people = page.getByRole('dialog', { name: 'Персонажи' });
    const addCharacter = people.getByRole('button', { name: 'Создать персонажа', exact: true });
    const profileActions = () => page.evaluate(() => window.__sent.filter(message =>
      ['act/setup/create', 'act/setup/select', 'act/setup/delete', 'act/save'].includes(message.type)).map(m => m.type));
    const previousActions = await profileActions();
    await openPeople.click();
    await people.waitFor();
    assert.equal(await people.locator('.GraphitePerson').count(), setup.characters.length);
    await page.keyboard.press('Escape');
    await people.waitFor({ state: 'detached' });
    await openPeople.click();
    await people.waitFor();
    assert.deepEqual(await profileActions(), previousActions, 'Opening the picker must leave profiles untouched');
    await actionAfter('setup/create', () => addCharacter.dblclick());
    assert.deepEqual(await profileActions(), [...previousActions, 'act/setup/create']);
    const newProfile = { slot: 2, name: 'Роза Ветрова' };
    await page.evaluate(setup => window.update(JSON.stringify({ type: 'update', payload: { data: { setup } } })),
      { ...setup, canCreate: false, characters: [...setup.characters, newProfile] });
    await people.getByText('Создан · открыть').waitFor();
    assert.equal(await people.locator('.GraphitePerson').count(), setup.characters.length + 1);
    assert.equal(await profileName.textContent(), setup.characters[0].name);
    assert.ok(await addCharacter.isDisabled());
    await page.keyboard.press('Escape');
    await people.waitFor({ state: 'detached' });
    await openPeople.click();
    await people.waitFor();
    assert.ok(await addCharacter.isDisabled());
    assert.deepEqual(await profileActions(), [...previousActions, 'act/setup/create']);
    await page.setViewportSize({ width: 900, height: 600 });
    await page.evaluate(() => window.update(JSON.stringify({ type: 'suspend' })));
    await page.locator('.Graphite').waitFor({ state: 'detached' });
    await page.setViewportSize(editorSize);
    await show('CharacterEditor', { ...draft, name: setup.characters[1].name,
      setup: { ...setup, selected: 1 }, dirty: false, changes: [] });
    assert.equal(await profileName.textContent(), setup.characters[1].name);
    assert.equal(await page.locator('.GraphiteModal, .GraphiteStatus.is-changed').count(), 0);
    await page.getByRole('button', { name: 'Повернуть влево' }).click();
    await page.waitForFunction(id => window.__sent.some(m =>
      m.type === 'act/rotate' && m.payload._editor === id), presentation);
    await page.evaluate(() => window.update(JSON.stringify({ type: 'suspend' })));
    await show('CharacterEditor', draft);
    assert.equal(await profileName.textContent(), setup.characters[0].name);
    const sky = page.locator('.GraphiteStage__sky');
    await sky.evaluate(node => node.decode());
    assert.ok(await sky.evaluate(node => node.naturalWidth >= 400 && node.naturalHeight >= 800));
    const changeBackground = page.getByRole('button', { name: 'Сменить фон' });
    const zoomStage = page.getByRole('button', { name: 'Приблизить персонажа' });
    const sight = page.locator('.GraphiteStage__orbit');
    const platform = page.locator('.GraphiteStage__floor');
    const checkBackdrop = async (grid, zoomed = false) => {
      await page.locator(grid ? '.GraphiteStage.scene-1' : '.GraphiteStage.scene-0').waitFor();
      assert.equal(await changeBackground.getAttribute('aria-description'), grid ? 'Тёмная сетка' : 'Орбита');
      assert.equal(await zoomStage.getAttribute('aria-pressed'), String(zoomed));
      assert.equal(await sight.count(), Number(grid));
      assert.equal(await platform.count(), Number(grid && !zoomed));
      if (!grid) assert.ok(await sky.evaluate(node =>
        getComputedStyle(node).filter === 'none' && getComputedStyle(node.parentElement, '::before').backgroundImage === 'none'),
      'The planet must remain clear of the old filter and full-height gradient');
    };
    await checkBackdrop(false);
    for (const grid of [true, false]) {
      await changeBackground.click();
      await checkBackdrop(grid);
      assert.equal(await sky.isVisible(), !grid);
    }
    // The host can enable native drawing after the web view has mounted.
    await page.evaluate(() => {
      window.__orbitEvents = [];
      window.DeepLagoonNativeBackground = { publish: data => window.__orbitEvents.push(data) };
      window.__deeplagoonNativeBackground = true;
      window.dispatchEvent(new Event('deeplagoon/native-background'));
    });
    const checkOrbit = () => page.waitForFunction(() => {
      const expected = document.querySelector('.GraphiteMain .GraphiteStage').getBoundingClientRect();
      const bounds = window.__orbitEvents.at(-1)?.orbit;
      return bounds && Math.abs(bounds.left * innerWidth - expected.x) < 1
        && Math.abs(bounds.width * innerWidth - expected.width) < 1
        && Math.abs(bounds.top * innerHeight - expected.y) < 1
        && Math.abs(bounds.height * innerHeight - expected.height) < 1;
    });
    await checkOrbit();
    await sky.waitFor({ state: 'hidden' });
    await changeBackground.click();
    await page.waitForFunction(() => !window.__orbitEvents.at(-1)?.orbit);
    await checkBackdrop(true);
    await zoomStage.click();
    await checkBackdrop(true, true);
    await changeBackground.click();
    await checkOrbit();
    await checkBackdrop(false, true);
    await zoomStage.click();
    await checkBackdrop(false);
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await sky.waitFor({ state: 'visible' });
    await page.waitForFunction(() => !window.__orbitEvents.at(-1)?.orbit);
    await checkBackdrop(false);
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    await checkOrbit();
    await page.locator('.GraphiteStatus.is-changed').click();
    await page.waitForFunction(() => window.__sent.some(m =>
      m.type === 'act/preview-bounds' && m.payload.originalX >= 0 &&
      m.payload.originalX + m.payload.width < m.payload.x));
    await page.keyboard.press('Escape');
    await page.locator('.GraphiteHistory button').first().click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/draft-undo'));
    const beforeSlots = page.viewportSize();
    const slotToggle = page.getByRole('button', { name: 'Слоты и руки', exact: true });
    const stagePosition = () => page.evaluate(selector => {
      const scene = document.querySelector(selector).getBoundingClientRect();
      return {
        rect: [scene.x, scene.y, scene.width, scene.height],
        stages: document.querySelectorAll('.GraphiteStage__scene').length,
        moves: window.__sent.filter(m => m.type === 'act/preview-bounds').length,
        hides: window.__sent.filter(m => m.type === 'act/preview-occluded' && m.payload.value === 'true').length,
      };
    }, mainScene);
    for (const [width, height] of [[404, 344], [900, 600], [1840, 960]]) {
      await page.setViewportSize({ width, height });
      await checkOrbit();
      await waitForAnchor(mainScene);
      const initial = await stagePosition();
      assert.equal(initial.stages, 1);
      assert.ok(initial.rect[2] > 85 && initial.rect[3] > 60);
      await slotToggle.click();
      await inventoryDialog.getByText('Шлем', { exact: true }).waitFor();
      await checkOrbit();
      await sky.waitFor({ state: 'hidden' });
      assert.deepEqual(await stagePosition(), initial, 'Slots must not move or hide the live doll on open at ' + width);
      assert.ok(await inventoryDialog.evaluate((panel, compact) => {
        const rect = document.querySelector('.GraphiteStage__scene').getBoundingClientRect();
        const slots = panel.querySelector('.GraphiteSlots');
        const [first, second] = [...slots.children].map(row => row.getBoundingClientRect());
        const visible = window.__sent.filter(m => m.type === 'act/preview-occluded').at(-1)?.payload.value === 'false';
        return visible && panel.getBoundingClientRect().left >= rect.right - 1
          && panel.scrollWidth <= panel.clientWidth + 1 && panel.scrollHeight <= panel.clientHeight + 1
          && slots.scrollWidth <= slots.clientWidth + 1 && slots.clientHeight > 0
          && (compact ? first.bottom <= second.top + 1 : first.right <= second.left + 1);
      }, width === 404), 'The slots panel must fit beside the live scene at ' + width);
      if (width === 1840) await slotToggle.click();
      else if (width === 900) await inventoryDialog.getByRole('button', { name: 'Закрыть слоты и руки' }).click();
      else await page.keyboard.press('Escape');
      await inventoryDialog.waitFor({ state: 'detached' });
      await waitForAnchor(mainScene);
      assert.deepEqual(await stagePosition(), initial, 'Closing slots must preserve the live doll at ' + width);
    }
    await slotToggle.click();
    await inventoryDialog.waitFor();
    const startChoices = await page.evaluate(() => window.__sent.length);
    for (const remove of [() => inventoryButton('Снять · Слот 0').click(),
      () => inventoryButton('Слот 0').click({ button: 'right' })]) {
      assert.equal((await actionAfter('preview-slot-remove', remove)).value, 'slot0');
    }

    // From Basics, switching targets must discard a delayed list without closing the inventory.
    const stale = await openChoices('Слот 0', 'slot0', draft.draftId);
    const job = await openChoices('Слот 2', 'slot2', draft.draftId);
    await sendChoices({ ...stale, personalItems: [helmet] });
    assert.equal(await pickerOptions.count(), 0);
    const uniform = { id: 'coat', name: 'Халат', group: 'DoctorOuter', groupName: 'Верхняя одежда',
      jobItem: true, cost: 50, allowed: true, canSelect: true };
    const equip = async ({ request, revision }, kind, item) => {
      const { _page, _sequence, ...sent } = await actionAfter('preview-equip', () => option(kind, item.id).click());
      assert.deepEqual(sent, { request, revision, draftId: draft.draftId, kind, id: item.id,
        group: item.group ?? '', handKey: item.handKey ?? '', _editor: presentation });
    };
    await sendChoices({ ...job, jobItems: [uniform] });
    await equip(job, 'job', uniform);
    const clothed = draft.previewSlots.map(slot => slot.id === job.target ? { ...slot, item: uniform.name } : slot);
    await sendChoices({ request: job.request, applied: true }, { previewSlots: clothed });
    await backAtSlot('Слот 2');
    await inventoryDialog.getByText(uniform.name, { exact: true }).waitFor();

    const hats = await openChoices('Слот 0', 'slot0', draft.draftId);
    const beret = { id: 'beret', name: 'Берет Иней', allowed: true, canSelect: true, cost: 3 };
    const locked = { id: 'locked', name: 'Шапка Иней', allowed: false, canSelect: false, reason: 'Нужна черта' };
    const manyHats = Array.from({ length: 72 }, (_, i) =>
      ({ id: 'cap' + i, name: 'Кепка ' + i, allowed: true, canSelect: true }));
    await sendChoices({ ...hats, personalItems: [...manyHats, beret, locked] });
    assert.equal(await pickerOptions.count(), 24, 'A long list should render only one page');
    const firstHat = await pickerOptions.first().getAttribute('data-id');
    await picker.getByRole('button', { name: 'Далее' }).click();
    assert.notEqual(await pickerOptions.first().getAttribute('data-id'), firstHat);
    await picker.locator('input.SlotPicker__search').fill('Иней');
    const lockedOption = option('personal', locked.id);
    assert.ok(await lockedOption.isDisabled());
    assert.equal(await lockedOption.locator('.SlotPicker__reason').innerText(), locked.reason);
    assert.match(await option('personal', beret.id).locator('.SlotPicker__cost').innerText(), /3/);
    await sendChoices({ request: job.request, applied: true });
    assert.equal(await pickerOptions.count(), 2, 'An old success must not dismiss the active filtered list');
    await equip(hats, 'personal', beret);
    await sendChoices({ ...hats, error: 'Не хватает очков', personalItems: [locked] });
    assert.equal(await picker.getByRole('alert').innerText(), 'Не хватает очков');
    assert.equal(await option('personal', beret.id).count(), 0, 'Rejected choices must refresh availability');
    assert.equal((await actionAfter('preview-choices-close', () => inventoryButton('Закрыть выбор').click())).request, hats.request);
    await backAtSlot('Слот 0');

    const hand = await openChoices('Левая рука', 'left', draft.draftId, true);
    const book = { id: 'book', name: 'Книга', handKey: 'personal/book', allowed: true, canSelect: true };
    await sendChoices({ ...hand, handItems: [book] });
    await equip(hand, 'hand', book);
    await sendChoices({ request: hand.request, applied: true });
    await backAtSlot('Левая рука');
    const reopened = await openChoices('Слот 0', 'slot0', draft.draftId);
    assert.equal(await picker.locator('.SlotPicker__search').inputValue(), '');
    const localActions = await page.evaluate(start => window.__sent.slice(start).filter(m =>
      ['act/preview-slot', 'act/preview-hand', 'act/equipment/all-slots', 'act/select-tab', 'act/preview-slots',
        'act/preview-choices', 'act/preview-equip', 'act/preview-choices-close'].includes(m.type))
      .map(m => [m.type, m.payload.request]), startChoices);
    assert.deepEqual(localActions, [
      ['act/preview-choices', stale.request], ['act/preview-choices', job.request], ['act/preview-equip', job.request],
      ['act/preview-choices', hats.request], ['act/preview-equip', hats.request], ['act/preview-choices-close', hats.request],
      ['act/preview-choices', hand.request], ['act/preview-equip', hand.request], ['act/preview-choices', reopened.request],
    ], 'Slot edits must stay on the original tab and submit only once');
    // Closing and reopening after an edit must show the slots, not the last item list.
    await slotToggle.click();
    await inventoryDialog.waitFor({ state: 'detached' });
    await slotToggle.click();
    await inventoryDialog.waitFor();
    assert.equal(await picker.count(), 0);
    await sendChoices({ ...reopened, personalItems: [helmet] });
    assert.equal(await picker.count(), 0, 'An old picker cannot reappear after toggling the inventory');
    const fresh = await openChoices('Слот 2', 'slot2', draft.draftId);
    await sendChoices({ ...fresh, jobItems: [{ ...uniform, selected: true }] }, { showClothes: false });
    await inventoryDialog.getByText('Одежда скрыта', { exact: true }).waitFor();
    assert.equal(await option('job', uniform.id).getAttribute('aria-pressed'), 'true');
    const allGear = await actionAfter('select-tab', () => inventoryButton('Всё снаряжение').click());
    assert.equal(allGear.value, equipmentTab.id);
    await page.waitForFunction(start => window.__sent.slice(start).some(m => m.type === 'act/equipment/all-slots'), startChoices);
    await inventoryDialog.waitFor({ state: 'detached' });
    await sendChoices({ ...reopened, personalItems: [helmet] });
    assert.equal(await inventoryDialog.count(), 0, 'Late choices must not reopen a closed inventory');
    assert.equal(await page.evaluate(request => window.__sent.some(m =>
      m.type === 'act/preview-choices-close' && m.payload.request === request), fresh.request), false);
    await page.setViewportSize(beforeSlots);
    await page.locator('.GraphiteProfile:visible').click();
    await page.getByRole('button', { name: 'Статистика' }).click();
    await page.getByRole('button', { name: 'Заметки администрации' }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/setup/notes'));
    await page.getByRole('dialog', { name: 'Статистика' }).waitFor();
    await page.keyboard.press('Escape');
    await page.getByRole('dialog', { name: 'Персонажи' }).waitFor();
    await page.getByText('Лилия Север', { exact: true }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/setup/select' && m.payload.slot === 1));
    await publish({ ...draft, pendingSlot: 1 });
    await page.getByRole('button', { name: 'Продолжить редактирование' }).click();
    await page.waitForFunction(() => window.__sent.some(m => m.type === 'act/setup/cancel-switch'));
    await publish(draft);
    await page.locator('.GraphiteBackdrop').waitFor({ state: 'detached' });
    const oldViewport = page.viewportSize();
    for (const [width, height] of [[1204, 844], [810, 565], [404, 344]]) {
      await page.setViewportSize({ width, height });
      await checkOrbit();
      const field = await page.locator('.CharacterEditor__speciesRow .CharacterEditor__field').boundingBox();
      assert.ok(field.width >= 120, 'The guide must leave room for the species name');
      const scene = await page.locator('.GraphiteStage__scene').boundingBox();
      assert.ok(scene.height >= 70 && scene.y >= 0 && scene.y + scene.height < height);
      await waitForAnchor(mainScene);
      const orbitPosition = await stagePosition();
      await changeBackground.click();
      await page.waitForFunction(() => !window.__orbitEvents.at(-1)?.orbit);
      await checkBackdrop(true);
      assert.deepEqual(await stagePosition(), orbitPosition, 'Changing to the grid moved the doll at ' + width);
      const floor = await platform.boundingBox();
      assert.ok(floor.y > scene.y + scene.height / 2 && floor.y + floor.height <= scene.y + scene.height + 1);
      const ring = await sight.boundingBox();
      assert.ok(Math.abs(ring.width - ring.height) < 1 && ring.width <= scene.width && ring.height <= scene.height + 1);
      await changeBackground.click();
      await checkOrbit();
      await checkBackdrop(false);
      assert.deepEqual(await stagePosition(), orbitPosition, 'Returning to orbit moved the doll at ' + width);
      assert.ok(await page.locator('.GraphiteStatus.is-changed').isVisible());
      assert.ok(await page.locator('.GraphiteHeader').evaluate(node => node.scrollWidth <= node.clientWidth));
    }
    await page.setViewportSize(oldViewport);

    await publish({ available: false, mode: 'appearance' });
    await page.getByText('Выберите персонажа.', { exact: false }).waitFor();
    assert.equal(await page.locator('.GraphiteTiles').count(), 0);
    assert.deepEqual(errors, []);

    // Keep the module in flight while an update arrives. Neither a blank page nor
    // the previous interface can acknowledge the new presentation.
    const demoModule = '**/tgui-DeepLagoonDemo.bundle.js';
    let release;
    const held = new Promise(resolve => { release = resolve; });
    const requested = page.waitForRequest(demoModule, { timeout: 5000 });
    await page.route(demoModule, async route => { await held; await route.continue(); });
    const loaded = show('DeepLagoonDemo', { count: 1 });
    await requested;
    await page.evaluate(() => {
      window.update(JSON.stringify({ type: 'update', payload: { data: { count: 42 } } }));
      return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    });
    assert.equal(await page.evaluate(id => window.__sent.some(m =>
      m.type === 'health/presented' && m.payload.presentation === id), presentation), false);
    release();
    await loaded;
    assert.ok(await page.getByText('Value received from the server: 42', { exact: true }).isVisible());
    await page.unroute(demoModule);

    await page.waitForTimeout(1050);
    await page.evaluate(() => {
      window.__sent = [];
      for (let i = 0; i < 20; i++) Byond.topic({ type: 'log', level: 'warn', ns: 'test', message: 'x'.repeat(5000) });
    });
    await page.waitForFunction(() => window.__sent.filter(message => message.type === 'log').length === 5);
    assert.ok(await page.evaluate(() => window.__sent.filter(message => message.type === 'log').every(message => message.payload.message.length === 2048)));
    await page.waitForTimeout(1050);
    // The departments catalog is intentionally read only while jobs are visible.
    await publish({ ...state, mode: 'jobs', departments: {} });
    await page.getByRole('alert').waitFor();
    await page.getByRole('button', { name: 'Перезагрузить окно / Reload window', exact: true }).waitFor();
    await page.waitForFunction(() => window.__sent.some(message => message.type === 'log' && message.payload.level === 'error' && message.payload.ns === 'render'));
    await page.getByRole('button', { name: 'Перезагрузить окно / Reload window', exact: true }).click();
    await page.waitForFunction(() => window.__tguiAppBooted__);
    await publish(state);
    await page.getByRole('button', { name: 'Внешность', exact: true }).click();
    await page.getByRole('button', { name: 'Тело', exact: true }).click();
    await page.getByRole('slider', { name: 'Рост', exact: true }).waitFor();
    assert.equal(await page.evaluate(() => window.__fetchBridgeRequests > 0), transport === 'fetch' || transport === 'post');
    console.log(`PASS: production boot, native catalog actions and search, company text, character creation, trait point sorting, keyboard, filter anchoring, equipment categories, role names, orbit, quick slot and hand choices, delayed replies, on-demand slots and scroll restoration, overlay toggle/context removal, animated ordering, catalogue category layout, slider placement, ${visibleIds.length} lazy icons, incremental catalogues, size/color throttle and release, repeated clicks, embedded zoom, composer reuse, bounded page logs, error fallback and reload`);
  } finally {
    await browser?.close();
    await new Promise(resolve => server.close(resolve));
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
