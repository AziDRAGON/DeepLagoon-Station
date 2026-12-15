import { memo, useEffect, useRef, useState } from 'react';

// Self-contained strokes also work in the client before icon fonts have loaded.
const paths = {
  layers: 'M2 7 12 2 22 7 12 12Z M2 12l10 5 10-5 M2 17l10 5 10-5',
  catalog: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  properties: 'M3 6h4m4 0h10M3 12h10m4 0h4M3 18h4m4 0h10M7 4h4v4H7zM13 10h4v4h-4zM7 16h4v4H7z',
  settings: 'M3 7h3m6 0h9M3 17h9m6 0h3M6 7a3 3 0 1 0 6 0 3 3 0 0 0-6 0M12 17a3 3 0 1 0 6 0 3 3 0 0 0-6 0',
  help: 'M2 12a10 10 0 1 0 20 0 10 10 0 0 0-20 0M9 9a3 3 0 1 1 5 2l-2 2v1m0 3h.1',
  select: 'M4 3l16 7-7 3-3 7z', pan: 'M7 12V6a1.5 1.5 0 0 1 3 0v5-7a1.5 1.5 0 0 1 3 0v7-6a1.5 1.5 0 0 1 3 0v6-3a1.5 1.5 0 0 1 3 0v6a7 7 0 0 1-13 4l-3-6q0-3 3-1l1 1',
  brush: 'M4 11l9 9 3-3-2-4 7-7a2 2 0 0 0-3-3l-7 7-4-2z M5 12l-3 4 6 6 4-3m-6-2-2 2',
  line: 'M4 20 20 4', pick: 'M15 5l2-2a3 3 0 0 1 4 4l-3 3m-6-6 8 8m-7-6L4 15v3l-2 4 4-2h3l9-9',
  networks: 'M4 4h5v5H4z M15 15h5v5h-5z M9 6.5h8.5V15 M6.5 9v8.5H15',
  rotate: 'M21 5v6h-6 M21 11a9 9 0 1 0-2 7',
  undo: 'M9 5 3 11l6 6M3 11h11a6 6 0 0 1 6 6v2',
  redo: 'M15 5l6 6-6 6M21 11H10a6 6 0 0 0-6 6v2',
  compare: 'M4 3h16q1 0 1 1v16q0 1-1 1H4q-1 0-1-1V4q0-1 1-1M12 3v18',
  mirror: 'M12 2v3m0 4v6m0 4v3M3 17 8 7v10zM21 17 16 7v10z',
  reference: 'M3 3h18v18H3zM3 17l5-5 4 4 5-6 4 4M7 8a1.5 1.5 0 1 0 3 0 1.5 1.5 0 0 0-3 0',
  issues: 'M2 21 12 3l10 18zM12 10v4m0 3h.1', close: 'M6 6l12 12M6 18 18 6',
  left: 'M15 6l-6 6 6 6', right: 'M9 6l6 6-6 6', down: 'M6 9l6 6 6-6',
  check: 'M4 12l5 5L20 6', fit: 'M3 9V3h6m6 0h6v6m0 6v6h-6m-6 0H3v-6',
  eye: 'M2 12Q12-3 22 12 12 27 2 12zM9 12a3 3 0 1 0 6 0 3 3 0 0 0-6 0',
  hidden: 'M3 3l18 18M9 5q7-2 13 7l-3 4M5 8l-3 4q6 9 13 7',
  tile: 'M3 4h18v16H3zM3 10h18M10 10v10', entity: 'M3 7l9-5 9 5v10l-9 5-9-5zM3 7l9 5 9-5M12 12v10',
  wire: 'M14 2 4 14h7l-1 8 10-12h-7z', gas: 'M3 8h8a3 3 0 1 0-3-3M2 12h16a3 3 0 1 0-3-3M4 16h9a3 3 0 1 1-3 3',
  disposal: 'M5 8v12M5 4a2 2 0 1 0 0 4 2 2 0 0 0 0-4M14 5h4v11m-2 2a2 2 0 1 0 4 0 2 2 0 0 0-4 0M10 8l3-3-3-3',
  spawn: 'M12 22S4 15 4 10a8 8 0 0 1 16 0c0 5-8 12-8 12M9 10a3 3 0 1 0 6 0 3 3 0 0 0-6 0',
};

export const GridIcon = memo(({ name }) => <svg className="GridEditor__icon" aria-hidden="true"
  viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round">
  <path d={paths[name]} />
</svg>);

const scaleKey = 'gridEditor.uiScale';
const automaticScale = () => window.innerWidth < 760 || window.innerHeight < 640 ? 90 : 100;

export function useEditorScale() {
  const [settings, setSettings] = useState(() => {
    try {
      const value = JSON.parse(localStorage.getItem(scaleKey));
      if (Number.isInteger(value?.percent) && value.percent >= 85 && value.percent <= 120)
        return { percent: value.percent, auto: !!value.auto, locked: !!value.locked };
    } catch { /* Storage is optional in embedded clients. */ }
    return { percent: 100, auto: true, locked: false };
  });
  const [automatic, setAutomatic] = useState(automaticScale);
  useEffect(() => {
    const resize = () => setAutomatic(automaticScale());
    window.addEventListener('resize', resize);
    return () => window.removeEventListener('resize', resize);
  }, []);
  const percent = settings.auto && !settings.locked ? automatic : settings.percent;
  const change = patch => {
    const next = { ...settings, percent, ...patch };
    setSettings(next);
    try { localStorage.setItem(scaleKey, JSON.stringify(next)); } catch { /* Session only. */ }
  };
  return { ...settings, percent, change };
}

export function EditorMenus({ scale, active }) {
  const [menu, setMenu] = useState(null);
  const container = useRef(null);
  useEffect(() => {
    if (!active) setMenu(null);
    if (!menu || !active) return;
    const outside = event => { if (!container.current?.contains(event.target)) setMenu(null); };
    const escape = event => {
      if (event.key !== 'Escape') return;
      event.stopPropagation();
      setMenu(null);
      container.current?.querySelector('[aria-expanded=true]')?.focus();
    };
    document.addEventListener('pointerdown', outside, true);
    window.addEventListener('keydown', escape, true);
    return () => {
      document.removeEventListener('pointerdown', outside, true);
      window.removeEventListener('keydown', escape, true);
    };
  }, [menu, active]);
  const button = (id, label) => <button title={label} aria-label={label} aria-expanded={menu === id}
    onClick={() => setMenu(menu === id ? null : id)}><GridIcon name={id} /></button>;
  return <div ref={container} className="GridEditor__menus">
    {button('settings', 'Масштаб интерфейса')}
    {button('help', 'Управление')}
    {menu && <div className="GridEditor__popover">
      {menu === 'settings' ? <>
        <label>Масштаб интерфейса <output>{scale.percent}%</output>
          <input type="range" aria-label="Масштаб интерфейса" min="85" max="120" step="5" value={scale.percent}
            disabled={scale.locked} onChange={event => scale.change({ percent: Number(event.target.value), auto: false })} />
        </label>
        <label><input type="checkbox" checked={scale.auto} disabled={scale.locked}
          onChange={event => scale.change({ auto: event.target.checked })} />Автомасштабирование</label>
        <label><input type="checkbox" checked={scale.locked}
          onChange={event => scale.change({ locked: event.target.checked, auto: false })} />Закрепить масштаб</label>
      </> : <>
        <strong>Управление</strong>
        <span>S — выбрать и копировать под курсором<br />S + ЛКМ — выделить область<br />Shift + ЛКМ — выбор</span>
        <span>M / Shift+M — отразить ↔ / ↕<br />D — удалить выделение<br />D + ЛКМ — удалить объект или область</span>
        <span>ПКМ — меню или сброс кисти<br />ПКМ + движение — перенос выделения</span>
        <span>Стрелки — перемещение, Shift — быстрее<br />Пробел + ЛКМ или СКМ — перемещение<br />Колесо — масштаб карты</span>
      </>}
    </div>}
  </div>;
}

export function LayerVisibility({ layers, setLayers, entries, compact }) {
  return <section className={'GridEditor__panelSection GridEditor__visibility' + (compact ? ' compact' : '')}>
    <strong>Видимость</strong>
    <div>{entries.map(([id, name]) => <label key={id} className={id} title={name}>
      <input type="checkbox" aria-label={name} checked={layers[id]}
        onChange={event => setLayers({ ...layers, [id]: event.target.checked })} />
      <GridIcon name={id === 'decal' ? 'brush' : id} /><span>{name}</span>
      <GridIcon name={layers[id] ? 'eye' : 'hidden'} />
    </label>)}</div>
  </section>;
}
