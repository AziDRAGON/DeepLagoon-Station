import { memo, useCallback, useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { EmbeddedSelect } from '../components/EmbeddedSelect';
import { recoverCyrillicEl } from '../components/recoverCyrillicEl';
import { Action, SymbolIcon } from './character/Controls';
import { Modal } from './character/EditorFrame';
import './character/Traits.scss';

const pageSize = 24;
const signed = points => points > 0 ? '+' + points : String(points);
const unit = (value, one, few, many) => {
  const n = Math.abs(value);
  if (n % 100 >= 11 && n % 100 <= 14) return many;
  return n % 10 === 1 ? one : n % 10 >= 2 && n % 10 <= 4 ? few : many;
};

const normalize = text => text.trim().toLowerCase().replaceAll('ё', 'е');
const categoryId = trait => (trait.categoryId || trait.category)
  ? 'category/' + (trait.categoryId || trait.category) : 'group/' + trait.group;

const groupTraits = (traits, groups, state, showUnavailable) => {
  const all = { id: 'all', name: 'Все черты', rows: [] };
  const chosen = { id: 'chosen', name: 'Выбранные', rows: [] };
  const categories = new Map([[all.id, all], [chosen.id, chosen]]);
  const byId = new Map();
  // Older catalogs expose only the broad editor groups.
  const legacy = !traits?.some(trait => trait.categoryId || trait.category);
  if (legacy) {
    for (const group of groups || []) {
      const id = 'group/' + group.id;
      categories.set(id, { id, name: group.name, rows: [] });
    }
  }
  for (const entry of traits || []) {
    const id = categoryId(entry);
    if (!categories.has(id)) {
      const name = entry.category || groups?.find(group => group.id === entry.group)?.name || 'Другие';
      categories.set(id, { id, name, rows: [] });
    }
    const category = categories.get(id);
    const trait = { ...entry, ...state?.[entry.id], category: category.name, section: id };
    byId.set(trait.id, trait);
    if (!showUnavailable && !trait.selected && !trait.available) continue;
    all.rows.push(trait);
    category.rows.push(trait);
    if (trait.selected) chosen.rows.push(trait);
  }
  const tabs = Array.from(categories.values()).filter(group => group !== chosen && group !== all);
  if (!legacy) tabs.sort((left, right) => left.name.localeCompare(right.name, 'ru'));
  return { categories, byId, tabs: [all, ...tabs], all, chosen, initial: legacy && tabs.length ? tabs[0] : all };
};

const reveal = (box, button) => {
  if (!box || !button) return;
  const item = button.getBoundingClientRect();
  const area = box.getBoundingClientRect();
  const offset = item.top < area.top ? item.top - area.top
    : item.bottom > area.bottom ? item.bottom - area.bottom : 0;
  if (offset) box.scrollTo({ top: box.scrollTop + offset, behavior: 'instant' });
};

const ApplyTrait = ({ trait, onApply, current }) =>
  <Action className="trait-apply" tabIndex={current ? 0 : -1}
    icon={trait.selected ? 'cross' : 'plus'} disabled={!trait.selected && !trait.canSelect}
    onClick={event => onApply(trait.id, event)}>{trait.selected ? 'Убрать' : 'Добавить'}</Action>;

const TraitRow = memo(({ trait, current, onRead, onApply, onPreview, hidePreview, tipId, pinned }) =>
  <li className="GraphiteTraitEntry" onPointerEnter={onPreview} onPointerLeave={hidePreview}
    onFocus={event => {
      if (!event.currentTarget.contains(event.relatedTarget)) onPreview(event);
    }}
    onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) hidePreview(); }}>
    <button type="button" aria-pressed={current} tabIndex={current ? 0 : -1}
      aria-expanded={pinned} aria-controls={pinned ? tipId : undefined}
      aria-describedby={pinned ? undefined : tipId}
      data-trait-id={trait.id} className="GraphiteTraitRow" onClick={event => onRead(event.currentTarget, trait.id, !event.detail)}>
      <span>{trait.name}{!trait.available && trait.reason && <small>{trait.reason}</small>}</span>
      <span aria-label={trait.selected ? 'Применена' : undefined}>
        {trait.selected && <SymbolIcon icon="check" />}
      </span>
      <b className={trait.points < 0 ? 'is-cost' : trait.points > 0 ? 'is-gain' : ''}>{signed(trait.points)}</b>
    </button>
    <ApplyTrait trait={trait} onApply={onApply} current={current} />
  </li>);

const TraitMeta = ({ trait }) => <small>
  {trait.category} · {trait.slots} {unit(trait.slots, 'слот', 'слота', 'слотов')}
  {' · '}{signed(trait.points)} {unit(trait.points, 'очко', 'очка', 'очков')}
  {trait.selected && ' · Применена'}
</small>;

const Description = ({ trait }) => <>
  {trait.reason && <p className="GraphiteTraitReason">{trait.reason}</p>}
  <p>{trait.description || 'Описание отсутствует.'}</p>
</>;

// Anchor in the editing pane, clear of the native preview. Measure once after
// the hover delay, never on pointer movement or on each rendered frame.
const tipPosition = row => {
  const box = row.getBoundingClientRect();
  const pane = row.closest('.GraphiteWork').getBoundingClientRect();
  const width = Math.min(448, pane.width - 16);
  const left = Math.min(box.left, pane.right - width - 8);
  const above = box.top > window.innerHeight - box.bottom;
  const room = above ? box.top : window.innerHeight - box.bottom;
  return {
    width, left, maxHeight: room - 14,
    ...(above ? { bottom: window.innerHeight - box.top + 6 } : { top: box.bottom + 6 }),
  };
};

const TraitTip = ({ tip, trait, id, close, openGear }) =>
  <div id={id} role={tip.pinned ? 'region' : 'tooltip'} aria-label={tip.pinned ? 'Описание черты' : undefined}
    className={'GraphiteTraitTip' + (tip.pinned ? ' is-pinned' : '')} style={tip.style}>
    <header>
      <strong>{trait.name}</strong>
      {tip.pinned && <Action name="Закрыть описание" icon="cross" onClick={close} />}
    </header>
    <TraitMeta trait={trait} />
    <div className="GraphiteTraitFull" tabIndex={tip.pinned ? 0 : undefined}><Description trait={trait} /></div>
    {tip.pinned
      ? trait.gearAccess && openGear && <Action icon="bag" name="К снаряжению" className="GraphiteTraitGear"
        onClick={() => { close(); openGear(); }}>К снаряжению</Action>
      : <small>Нажмите на название, чтобы закрепить</small>}
  </div>;

export const CharacterTraits = ({ data, act, target, openGear }) => {
  const { mode, traits, traitGroups, traitState, traitBudget } = data;
  const active = mode === 'traits';
  const uid = useId();
  const [section, setSection] = useState(null);
  const [query, setQuery] = useState('');
  const [order, setOrder] = useState('name');
  const [showUnavailable, setShowUnavailable] = useState(false);
  const [limits, setLimits] = useState({});
  const [modal, setModal] = useState(null);
  const list = useRef(null);
  const sidebar = useRef(null);
  const positions = useRef({});
  const lastTarget = useRef(null);
  const pending = useRef(null);
  const removal = useRef(null);
  const chosenButton = useRef(null);
  const catalog = useMemo(() => active
    ? groupTraits(traits, traitGroups, traitState, showUnavailable) : null,
  [active, traits, traitGroups, traitState, showUnavailable]);

  const search = normalize(query);
  const group = search ? catalog?.all : catalog?.categories.get(section) || catalog?.initial;
  const key = order + '/' + (search ? 'search' : group?.id);
  const rows = useMemo(() => {
    if (!group) return [];
    const matches = !search ? group.rows : group.rows.filter(trait =>
      normalize([trait.name, trait.category, trait.description].join(' ')).includes(search));
    // The catalogue is already in localized name order. Keep that order for
    // equal costs and sort the whole result before taking the visible page.
    if (order === 'name') return matches;
    const direction = order === 'gain' ? -1 : 1;
    return matches.slice().sort((a, b) => direction * (a.points - b.points));
  }, [group, search, order]);
  const [inspected, setInspected] = useState({});
  const inspect = useCallback(id => setInspected(previous =>
    previous[key] === id ? previous : { ...previous, [key]: id }), [key]);
  const focused = useMemo(() => rows.findIndex(item => item.id === inspected[key]), [rows, inspected, key]);
  const limit = Math.max(limits[key] || pageSize, Math.ceil((focused + 1) / pageSize) * pageSize);
  const visible = useMemo(() => rows.slice(0, limit), [rows, limit]);
  const detail = rows[focused] || rows[0];
  const anchor = useRef(null);
  const [tip, setTip] = useState(null);
  const delay = useRef(null);
  const dismissTip = useCallback(() => {
    clearTimeout(delay.current);
    setTip(null);
  }, []);
  const hidePreview = useCallback(() => {
    clearTimeout(delay.current);
    setTip(previous => previous?.pinned ? previous : null);
  }, []);
  const preview = useCallback(event => {
    const row = event.currentTarget;
    const id = row.firstElementChild.dataset.traitId;
    clearTimeout(delay.current);
    delay.current = setTimeout(() => {
      if (row.isConnected && (row.matches(':hover') || row.contains(document.activeElement)))
        setTip(previous => previous?.pinned ? previous : { id, style: tipPosition(row) });
    }, 280);
  }, []);
  useLayoutEffect(() => {
    dismissTip();
    return () => clearTimeout(delay.current);
  }, [active, key, search, showUnavailable, modal, dismissTip]);
  const closeTip = () => {
    tip?.button?.focus({ preventScroll: true });
    dismissTip();
  };
  useLayoutEffect(() => {
    if (!tip) return;
    const bubble = document.getElementById(uid + '-tip');
    if (tip.keyboard) bubble?.querySelector('.GraphiteTraitFull')?.focus({ preventScroll: true });
    const outside = event => {
      if (!bubble?.contains(event.target) && !tip.button?.contains(event.target)) dismissTip();
    };
    const escape = event => {
      if (event.key !== 'Escape') return;
      event.preventDefault();
      closeTip();
    };
    window.addEventListener('resize', dismissTip);
    document.addEventListener('keydown', escape);
    document.addEventListener('pointerdown', outside, true);
    document.addEventListener('focusin', outside);
    return () => {
      window.removeEventListener('resize', dismissTip);
      document.removeEventListener('keydown', escape);
      document.removeEventListener('pointerdown', outside, true);
      document.removeEventListener('focusin', outside);
    };
  }, [tip, dismissTip, uid]);
  const read = useCallback((button, id, keyboard) => {
    clearTimeout(delay.current);
    inspect(id);
    const style = tipPosition(button.parentElement);
    setTip(previous => previous?.pinned && previous.id === id
      ? null : { id, style, button, pinned: true, keyboard, scrollTop: list.current.scrollTop });
  }, [inspect]);
  const apply = useCallback((id, event) => {
    removal.current = !event.detail && group?.id === 'chosen'
      ? { key, button: event.currentTarget, index: rows.findIndex(item => item.id === id) }
      : null;
    dismissTip();
    inspect(id);
    act('trait', { id });
  }, [act, inspect, dismissTip, group, key, rows]);

  // The unavailable filter may insert rows before the inspected trait, even
  // across a page boundary. Keep the same action target and screen position.
  const toggleUnavailable = () => {
    const current = list.current.querySelector('[aria-pressed=true]');
    if (current && detail && (!showUnavailable || detail.available || detail.selected)) {
      inspect(detail.id);
      anchor.current = { id: detail.id, top: current.getBoundingClientRect().top };
    }
    setShowUnavailable(!showUnavailable);
  };
  useLayoutEffect(() => {
    const previous = anchor.current;
    anchor.current = null;
    if (!active || !previous || previous.id !== detail?.id) return;
    const current = list.current.querySelector('[aria-pressed=true]');
    if (current) list.current.scrollTop += current.getBoundingClientRect().top - previous.top;
  }, [active, showUnavailable, detail?.id]);

  const chooseGroup = id => {
    if (!search && list.current) positions.current[key] = list.current.scrollTop;
    setSection(id);
    setQuery('');
  };

  useLayoutEffect(() => {
    if (!catalog || !target || target === lastTarget.current) return;
    const entry = catalog.byId.get(target.id);
    if (!entry) return;
    lastTarget.current = target;
    if (!entry.selected && !entry.available) setShowUnavailable(true);
    chooseGroup(entry.section);
    pending.current = { id: entry.id, key: order + '/' + entry.section };
  }, [catalog, target, order]);

  // Record list offsets independently of the description. Ordinary clicks never scroll.
  useLayoutEffect(() => {
    if (!active) {
      pending.current = null;
      setModal(null);
      return;
    }
    list.current.scrollTo({ top: search ? 0 : positions.current[key] || 0, behavior: 'instant' });
    sidebar.current.scrollTo({ top: positions.current.sidebar || 0, behavior: 'instant' });
  }, [active, key, search]);

  useLayoutEffect(() => {
    const removed = removal.current;
    if (removed && (!active || removed.key !== key || !removed.button.isConnected)) {
      removal.current = null;
      if (active && removed.key === key && document.activeElement === document.body && !pending.current) {
        const neighbor = rows[Math.min(removed.index, rows.length - 1)];
        if (neighbor) pending.current = { id: neighbor.id, key };
        else chosenButton.current?.focus({ preventScroll: true });
      }
    }
    if (!active || !pending.current || pending.current.key !== key) return;
    const index = rows.findIndex(trait => trait.id === pending.current.id);
    if (index < 0) return;
    if (index >= limit) {
      setLimits(previous => ({ ...previous, [key]: Math.ceil((index + 1) / pageSize) * pageSize }));
      return;
    }
    inspect(pending.current.id);
    pending.current = null;
    const button = list.current.children[index]?.firstElementChild;
    button?.focus({ preventScroll: true });
    reveal(list.current, button);
    reveal(sidebar.current, sidebar.current.querySelector('[aria-selected=true]'));
  }, [active, target, rows, key, limit, inspect]);

  if (!active) return null;
  const { tabs, chosen } = catalog;
  const close = () => setModal(null);

  const navigateTab = (event, index) => {
    let next;
    switch (event.key) {
      case 'ArrowUp':
      case 'ArrowLeft': next = (index + tabs.length - 1) % tabs.length; break;
      case 'ArrowDown':
      case 'ArrowRight': next = (index + 1) % tabs.length; break;
      case 'Home': next = 0; break;
      case 'End': next = tabs.length - 1; break;
      default: return;
    }
    event.preventDefault();
    chooseGroup(tabs[next].id);
    const button = event.currentTarget.parentElement.children[next];
    button.focus({ preventScroll: true });
    reveal(sidebar.current, button);
  };
  const navigateList = event => {
    if (!event.target.dataset.traitId) return;
    const index = visible.findIndex(trait => trait.id === event.target.dataset.traitId);
    let next;
    switch (event.key) {
      case 'ArrowUp': next = Math.max(0, index - 1); break;
      case 'ArrowDown': next = Math.min(rows.length - 1, index + 1); break;
      case 'Home': next = 0; break;
      case 'End': next = rows.length - 1; break;
      default: return;
    }
    event.preventDefault();
    if (next >= limit) {
      pending.current = { id: rows[next].id, key };
      setLimits(previous => ({ ...previous, [key]: Math.ceil((next + 1) / pageSize) * pageSize }));
      return;
    }
    inspect(rows[next].id);
    const button = list.current.children[next].firstElementChild;
    button.focus({ preventScroll: true });
    reveal(list.current, button);
  };

  return <div className="GraphiteTraits" onKeyDown={event => {
    if (!modal) return;
    event.stopPropagation();
    if (event.key === 'Escape') { event.preventDefault(); close(); }
  }}>
    <div className="GraphiteTraitTools">
      <div className="GraphiteTraitFunds">
        <div role="status">
          <span>Осталось очков <b>{traitBudget?.points ?? 0}</b></span>
          <span>Слоты <b>{traitBudget?.slots ?? 0} / {traitBudget?.maxSlots ?? 0}</b></span>
        </div>
        <Action icon="eye" name="Показать недоступные" aria-pressed={showUnavailable}
          onClick={toggleUnavailable}><span>Недоступные</span></Action>
        <Action icon="reset" name="Очистить все черты" disabled={!chosen.rows.length && traitBudget?.valid !== false}
          onClick={() => setModal('clear')}><span>Очистить все черты</span></Action>
      </div>
      <div className="GraphiteTraitFind">
        <div className="GraphiteSearch">
          <SymbolIcon icon="search" />
          <input type="search" aria-label="Поиск черт" placeholder="Поиск по всем чертам"
            value={query} onChange={event => setQuery(event.target.value)}
            onKeyDown={event => recoverCyrillicEl(event, event.nativeEvent.isComposing)} />
          {query && <Action icon="cross" name="Очистить поиск" onClick={() => setQuery('')} />}
        </div>
        <Action ref={chosenButton} icon="check" name="Выбранные черты" aria-pressed={group === chosen}
          onClick={() => chooseGroup(group === chosen ? 'all' : 'chosen')}>
          <span>Выбранные · </span>{chosen.rows.length}
        </Action>
      </div>
      {traitBudget?.valid === false && <div role="alert" className="GraphiteTraitReason">
        {traitBudget.reasons?.map(reason => <div key={reason}>{reason}</div>)}
      </div>}
    </div>

    <div className="GraphiteTraitCatalog">
      <div ref={sidebar} className="GraphiteTraitSidebar"
        onScroll={event => { positions.current.sidebar = event.currentTarget.scrollTop; }}>
        <div className="GraphiteKicker">Категории</div>
        <nav role="tablist" aria-label="Категории черт" aria-orientation="vertical">
          {tabs.map((tab, index) => <button type="button" role="tab" key={tab.id}
            aria-controls={uid} aria-selected={tab === group} tabIndex={tab === group || (group === chosen && !index) ? 0 : -1}
            onClick={() => chooseGroup(tab.id)} onKeyDown={event => navigateTab(event, index)}>
            <span>{tab.name}</span><small>{tab.rows.length}</small>
          </button>)}
        </nav>
      </div>
      <div className="GraphiteTraitResults" role="tabpanel" aria-label={group.name} id={uid}>
        <header>
          <strong>{search ? 'Найдено · ' + rows.length : group.name}</strong>
          <EmbeddedSelect className="GraphiteTraitCategory" aria-label="Категория черт" value={group.id}
            title={group.name} onChange={event => chooseGroup(event.target.value)}>
            {[...tabs, chosen].map(tab => <option key={tab.id} value={tab.id}>{tab.name} · {tab.rows.length}</option>)}
          </EmbeddedSelect>
          <EmbeddedSelect className="GraphiteTraitOrder" aria-label="Сортировка черт" value={order}
            onChange={event => setOrder(event.target.value)}>
            <option value="name">По названию</option>
            <option value="gain">Сначала дают очки</option>
            <option value="cost">Сначала тратят очки</option>
          </EmbeddedSelect>
        </header>
        <ul ref={list} aria-label={group.name} className="GraphiteTraitList" onKeyDown={navigateList}
          onScroll={event => {
            positions.current[key] = event.currentTarget.scrollTop;
            // A scroll queued before the click may be delivered after the tip opens.
            if (tip && tip.scrollTop !== event.currentTarget.scrollTop) dismissTip();
          }}>
          {visible.map(trait => <TraitRow key={trait.id} trait={trait} current={trait === detail}
            onRead={read} onApply={apply} onPreview={preview} hidePreview={hidePreview}
            pinned={!!tip?.pinned && tip.id === trait.id} tipId={tip?.id === trait.id ? uid + '-tip' : undefined} />)}
          {rows.length > limit && <li><Action icon="down" className="GraphiteTraitMore"
            onClick={event => {
              if (!event.detail) pending.current = { id: rows[limit].id, key };
              setLimits(previous => ({ ...previous, [key]: limit + pageSize }));
            }}>
            Показать ещё · {rows.length - limit}
          </Action></li>}
          {!rows.length && <li className="GraphiteTraitEmpty" role="status">
            {search ? 'Ничего не найдено' : group === chosen ? 'Нет выбранных черт' : 'Нет доступных черт'}
          </li>}
        </ul>
      </div>
    </div>
    {tip && !modal && catalog.byId.has(tip.id) &&
      createPortal(<TraitTip tip={tip} trait={catalog.byId.get(tip.id)} id={uid + '-tip'}
        close={closeTip} openGear={openGear} />, list.current.closest('.Graphite'))}
    {modal && createPortal(<Modal title="Очистить все черты?" close={close}>
      <div className="GraphiteRow">
        <Action className="is-danger" onClick={() => { close(); act('clear-traits'); }}>Очистить</Action>
        <Action onClick={close}>Отмена</Action>
      </div>
    </Modal>, list.current.closest('.Graphite'))}
  </div>;
};
