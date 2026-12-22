import { memo, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { EmbeddedSelect } from '../components/EmbeddedSelect';
import { LazySprite } from '../components/LazySprite';
import { ColorSquare, PlayerColorPicker } from '../components/PlayerColorPicker';
import { TintedSprite } from '../components/PlayerTheme';
import { recoverCyrillicEl } from '../components/recoverCyrillicEl';
import { BackpackWindows } from './BackpackEditor';
import { Action, SymbolIcon } from './character/Controls';
import { rank as fuzzyRank } from './fuzzySearch';
import './EquipmentBrowser.scss';
import './character/Equipment.scss';

const scopes = [
  ['role', 'По роли', 'shirt'],
  ['personal', 'Личные вещи', 'bag'],
  ['special', 'Специальное', 'trait'],
];
// The native editor patches independent pages. Preserve unchanged array identities
// on unrelated updates (e.g. rotating the preview), including for an empty slot.
const batchSize = 64;
export const assembleEquipment = (data, previous) => {
  if (data.equipmentItemCount == null) return data.equipment;
  const pages = [];
  for (let offset = 0; offset < data.equipmentItemCount; offset += batchSize) {
    pages.push(data['equipmentItems' + pages.length]);
  }
  const reuse = previous?.pages?.length === pages.length
    && pages.every((page, i) => previous.pages[i] === page);
  return {
    ...data.equipment, pages, items: reuse ? previous.items : pages.flat(),
    categories: data.equipmentCategories, jobItems: data.equipmentJobItems,
  };
};

const pageSize = 24;
const equipmentKey = item => item.handKey || (item.jobItem ? 'job/' + item.group : 'personal') + '/' + item.id;
const itemName = item => item.customName || item.name;
const groupId = item => item.jobItem ? 'job/' + item.group : 'item/' + item.category;
const price = item => {
  const value = Number(item.cost || 0);
  if (item.jobItem && !item.costInPoints) return value ? '$' + value.toLocaleString('ru-RU') : '';
  return value + ' очк.';
};
const limitText = group => {
  if (group?.max == null) return '';
  if (group.min === group.max) return 'Выбрать ' + group.max;
  if (group.min) return 'От ' + group.min + ' до ' + group.max;
  return 'До ' + group.max + (group.max % 10 === 1 && group.max % 100 !== 11 ? ' предмета' : ' предметов');
};

const Sprite = ({ item, color = item.color?.slice(0, 7) || '#ffffff' }) =>
  <span className="EquipmentBrowser__sprite">
    {item.iconId ? <LazySprite id={item.iconId} color={color} />
      : item.images?.length ? item.images.map((image, index) =>
        <TintedSprite key={index} image={image.url} color={color} baseColor={image.color} />)
        : <SymbolIcon icon="box" />}
  </span>;

// Build the category index only when the game sends another catalogue. The
// order of role groups comes from the role, not a local list of known jobs.
const indexCatalog = (data, scope) => {
  const names = new Map((data.categories || []).map(entry => [entry.id, entry.name]));
  const parents = new Map();
  if (scope !== 'special') {
    const roots = new Set((data.categories || []).filter(entry => entry.root).map(entry => entry.id));
    for (const entry of data.categories || []) {
      for (const child of entry.children || []) {
        if (!roots.has(child.id)) parents.set(child.id, entry.id);
      }
    }
  }
  const items = data.hand ? data.handItems || [] : [
    ...(scope === 'role' || scope === 'all'
      ? (data.jobItems || []).map(item => ({ ...item, jobItem: true })) : []),
    ...(scope === 'role' ? [] : (data.items || []).filter(item =>
      scope === 'all' || !!item.special === (scope === 'special'))),
  ];
  const roots = new Map();
  const leaves = new Map();
  for (const item of items) {
    const id = groupId(item);
    const name = item.jobItem ? item.groupName : names.get(item.category);
    if (!leaves.has(id)) {
      let parent = item.category;
      const seen = new Set();
      while (!item.jobItem && parents.has(parent) && !seen.has(parent)) {
        seen.add(parent);
        parent = parents.get(parent);
      }
      const rootId = item.jobItem ? id : 'item/' + parent;
      const label = name || (item.jobItem ? 'По роли' : item.category || 'Без категории');
      if (!roots.has(rootId)) roots.set(rootId, {
        id: rootId, name: item.jobItem ? label : names.get(parent) || label,
        min: item.min, max: item.max, items: [], children: [],
      });
      const root = roots.get(rootId);
      const leaf = { id, name: label, root, items: [] };
      root.children.push(leaf);
      leaves.set(id, leaf);
    }
    const leaf = leaves.get(id);
    leaf.items.push(item);
    leaf.root.items.push(item);
  }
  return { items, roots, leaves, selected: items.filter(item => item.selected) };
};

const ItemRow = memo(({ item, caption, act, open, showTrait, linkedTrait }) => {
  const links = item.traitLinks?.filter(trait => trait.id !== linkedTrait);
  const choose = () => item.handKey ? act('hand-select', { key: item.handKey })
    : act(item.jobItem ? 'job-select' : 'select', { id: item.id, group: item.group });
  const customizable = item.canPaint || item.canRename || item.canDescribe || (item.canHeirloom && item.selected);
  return <div className="KitRow" tabIndex={-1} data-chosen={!!item.selected}>
    <button type="button" className="KitPick" disabled={!item.canSelect} aria-pressed={!!item.selected}
      title={[itemName(item), item.reason, item.groupName, item.donor].filter(Boolean).join(' · ')} onClick={choose}>
      <Sprite item={item} />
      <span className="KitItemName"><strong>{itemName(item)}</strong>
        {caption && <small>{caption}</small>}
        {item.donor && <small>{item.donor}</small>}
        {!item.allowed && item.reason && <small className="KitWarning">{item.reason}</small>}
      </span>
      <span className="KitPrice">{price(item)}</span>
      <SymbolIcon icon={item.selected ? 'check' : item.canSelect ? 'plus' : 'info'} />
    </button>
    {customizable && <Action className="KitMore" icon="more" name={'Настроить · ' + itemName(item)}
      onClick={() => open({ type: 'item', key: equipmentKey(item) })} />}
    {!item.allowed && !!links?.length && showTrait &&
      <div className="EquipmentBrowser__traitLinks">
        {links.map(trait => <Action key={trait.id} icon="trait" onClick={() => showTrait(trait.id)}>
          {trait.name}
        </Action>)}
      </div>}
  </div>;
});

const EditItem = ({ item, act, close }) => {
  const [mode, setMode] = useState('');
  const [color, setColor] = useState(item.color?.slice(0, 7) || '#ffffff');
  const [name, setName] = useState(item.customName || '');
  const [description, setDescription] = useState(item.description || '');
  const send = (action, values) => {
    act(action, { id: item.id, group: item.group, jobItem: !!item.jobItem, ...values });
    close();
  };
  if (!mode) return <>
    <Sprite item={item} />
    {item.description && <p>{item.description}</p>}
    {item.canPaint && <Action icon="paint" onClick={() => setMode('paint')}>Покрасить</Action>}
    {(item.canRename || item.canDescribe) && <Action icon="edit" onClick={() => setMode('rename')}>
      Название и описание
    </Action>}
    {item.canHeirloom && item.selected && <Action aria-pressed={!!item.heirloom} icon={item.heirloom ? 'check' : 'box'}
      onClick={() => send('heirloom')}>Семейная реликвия</Action>}
  </>;
  return <>
    {mode === 'paint' ? <>
      <Sprite item={item} color={color} />
      <ColorSquare label="Цвет предмета" value={color} onChange={setColor} />
      <PlayerColorPicker value={color} onChange={setColor} channels />
      <Action icon="reset" onClick={() => send('paint', { value: '' })}>Сбросить покраску</Action>
    </> : <>
      {item.canRename && <label>Название<input autoFocus type="text" value={name} onKeyDown={recoverCyrillicEl}
        maxLength={32} onChange={event => setName(event.target.value)} /></label>}
      {item.canDescribe && <label>Описание<textarea value={description} maxLength={512}
        onKeyDown={recoverCyrillicEl} onChange={event => setDescription(event.target.value)} /></label>}
    </>}
    <footer><Action onClick={close}>Отмена</Action>
      <Action className="is-primary" onClick={() => mode === 'paint'
        ? send('paint', { value: color }) : send('rename', { name, description })}>Применить</Action>
    </footer>
  </>;
};

const Panel = ({ title, close, children }) => {
  const panel = useRef(null);
  useLayoutEffect(() => {
    const previous = document.activeElement;
    panel.current.focus({ preventScroll: true });
    return () => { if (previous?.isConnected) previous.focus({ preventScroll: true }); };
  }, []);
  const onKey = event => {
    if (event.isComposing || event.nativeEvent.isComposing) return;
    if (event.ctrlKey || event.metaKey) event.stopPropagation();
    if (event.key === 'Escape') { event.preventDefault(); close(); }
    if (event.key !== 'Tab') return;
    const elements = panel.current.querySelectorAll('button:enabled,input:enabled,textarea:enabled,[tabindex="0"]');
    const first = elements[0], last = elements[elements.length - 1];
    if (event.target === panel.current || event.target === (event.shiftKey ? first : last)) {
      event.preventDefault();
      (event.shiftKey ? last : first)?.focus();
    }
  };
  return <div className="EquipmentBrowser__backdrop" onClick={event => {
    if (event.currentTarget === event.target) close();
  }}>
    <section className="EquipmentBrowser__modal" ref={panel} tabIndex={-1} role="dialog"
      aria-modal="true" aria-label={title} onKeyDown={onKey}>
      <header><strong>{title}</strong><Action name="Закрыть" icon="cross" onClick={close} /></header>
      {children}
    </section>
  </div>;
};


const Browse = ({ data = {}, act, active = true, roleTarget, specialTarget, showTrait, openJobs, backpack }) => {
  const [scope, setScope] = useState(data.jobItems?.length ? 'role' : 'personal');
  const [query, setQuery] = useState('');
  const [selectedOnly, setSelectedOnly] = useState(false);
  const [unavailable, setUnavailable] = useState(false);
  const [category, setCategory] = useState('');
  const [subgroup, setSubgroup] = useState('');
  const [modal, open] = useState(null);
  const [limits, setLimits] = useState({});
  const offsets = useRef(new Map());
  const lastRole = useRef(active ? null : roleTarget);
  const lastSpecial = useRef(active ? null : specialTarget);
  const sidebar = useRef(null);
  const results = useRef(null);
  const sentinel = useRef(null);
  const backpackId = useId();
  const backpackButton = useRef(null);
  const inSlot = data.hand || data.slot;
  const currentScope = inSlot ? 'all' : scope;
  const special = currentScope === 'special';
  const showBlocked = unavailable || special;
  const close = () => open(null);
  const chooseGroup = (id = '') => {
    setCategory(id);
    setSubgroup('');
    setQuery('');
    setSelectedOnly(false);
  };
  const changeScope = next => {
    chooseGroup();
    setScope(next);
  };
  const resetSlot = () => {
    chooseGroup();
    act('all-slots');
  };

  useLayoutEffect(() => {
    if (!active) return;
    if (specialTarget && specialTarget !== lastSpecial.current) {
      if (currentScope !== 'special') changeScope('special');
      if (inSlot) act('all-slots');
    } else if (roleTarget && roleTarget !== lastRole.current && data.job === roleTarget.id) {
      changeScope('role');
      if (inSlot) act('all-slots');
    }
    lastSpecial.current = specialTarget;
    if (!roleTarget || data.job === roleTarget.id) lastRole.current = roleTarget;
  }, [active, data.job, specialTarget, roleTarget, inSlot, currentScope]);
  useLayoutEffect(() => {
    chooseGroup();
    close();
  }, [data.slotFocus, data.hand, data.slot, data.job]);
  useEffect(() => { if (!active) close(); }, [active]);

  const catalog = useMemo(() => active ? indexCatalog(data, currentScope) : null,
    [active, currentScope, data.categories, data.hand, data.handItems, data.items, data.jobItems]);
  const searching = !!query.trim();
  const branch = searching || selectedOnly ? null : catalog?.roots.get(category);
  const leaf = branch?.children.find(child => child.id === subgroup);
  const matches = useMemo(() => {
    if (!catalog) return [];
    const source = selectedOnly ? catalog.selected : leaf?.items || branch?.items || catalog.items;
    const visible = showBlocked ? source : source.filter(item => item.selected || (item.allowed && item.canSelect));
    return searching ? fuzzyRank(visible, query, itemName,
      item => [item.id, item.name, catalog.leaves.get(groupId(item))?.name].filter(Boolean).join(' ')) : visible;
  }, [catalog, selectedOnly, leaf, branch, showBlocked, searching, query]);

  // Keep the category column mounted. Only the results column moves as the
  // player switches categories, and restoring an offset never animates.
  const sourceKey = JSON.stringify([data.job, data.slot, data.hand, currentScope]);
  const viewKey = JSON.stringify([sourceKey, branch?.id, leaf?.id, selectedOnly, showBlocked]);
  const limitKey = searching ? 'search' : viewKey;
  const visibleCount = limits[limitKey] || pageSize;
  const focusIndex = useRef(null);
  const grow = () => {
    if (sentinel.current?.contains(document.activeElement)) focusIndex.current = visibleCount;
    setLimits(previous => ({
      ...previous, [limitKey]: (previous[limitKey] || pageSize) + pageSize,
    }));
  };
  useLayoutEffect(() => {
    const index = focusIndex.current;
    focusIndex.current = null;
    if (index == null || index >= visibleCount) return;
    const row = results.current?.querySelector('.EquipmentBrowser__grid')?.children[index];
    (row?.querySelector('button:enabled') || row)?.focus();
  }, [limitKey, visibleCount]);
  useLayoutEffect(() => {
    if (active) sidebar.current?.scrollTo({ top: offsets.current.get(sourceKey) || 0, behavior: 'instant' });
  }, [active, sourceKey]);
  useLayoutEffect(() => {
    if (active) results.current?.scrollTo({
      top: searching ? 0 : offsets.current.get(viewKey) || 0, behavior: 'instant',
    });
  }, [active, viewKey, query]);
  useEffect(() => {
    if (!active || !sentinel.current || !results.current) return;
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting && entry.target === sentinel.current)) grow();
    }, { root: results.current });
    observer.observe(sentinel.current);
    return () => observer.disconnect();
  }, [active, limitKey, visibleCount, matches.length]);
  if (!active) return null;

  const item = modal?.type === 'item' && catalog.items.find(item => equipmentKey(item) === modal.key);
  const groups = [{ id: '', name: 'Все категории', items: catalog.items }, ...catalog.roots.values()];
  const withCategories = !data.hand && groups.length > 1;
  const pageTitle = searching ? 'Найдено · ' + matches.length : selectedOnly ? 'Выбранные вещи'
    : branch?.name || (special ? 'Специальные вещи' : 'Все категории');
  const search = selectedOnly ? 'Поиск по выбранным вещам' : inSlot || scope === 'all' ? 'Поиск снаряжения'
    : special ? 'Поиск специальных вещей' : scope === 'role' ? 'Поиск по всему комплекту' : 'Поиск личных вещей';
  const blocked = matches.length === 0 && !showBlocked && !selectedOnly;
  const showPersonal = currentScope !== 'role';
  const showRole = currentScope === 'role' || currentScope === 'all';
  return <div className="EquipmentBrowser">
    <div className="KitTop">
      <div className="KitToolbar">
        {inSlot ? <Action icon="cross" name="Сбросить фильтр слота" onClick={resetSlot}>
          {inSlot} · Все слоты
        </Action> : <>
          <EmbeddedSelect className="KitScopeMenu" value={scope} aria-label="Раздел снаряжения"
            onChange={event => changeScope(event.target.value)}>
            {scopes.map(([id, name]) => <option key={id} value={id}>{name}</option>)}
            <option value="all">Все разделы</option>
          </EmbeddedSelect>
          <nav className="EquipmentBrowser__scopes" aria-label="Разделы снаряжения">
            {scopes.map(([id, name, icon]) => <button key={id} type="button" aria-pressed={scope === id}
              onClick={() => changeScope(id)}>
              <SymbolIcon icon={icon} />{name}
            </button>)}
          </nav>
        </>}
        <button ref={backpackButton} type="button" className="GraphiteAction KitPack"
          aria-haspopup="dialog" aria-controls={modal?.type === 'pack' ? backpackId : undefined}
          aria-expanded={modal?.type === 'pack'} title="Редактирование содержимого рюкзака" aria-label="Рюкзак"
          onClick={() => { open({ type: 'pack' }); act('backpack-open'); }}>
          <SymbolIcon icon="bag" /><span>Рюкзак</span>
        </button>
        <Action name="Фильтры и стоимость" icon="settings" aria-pressed={unavailable || scope === 'all'}
          onClick={() => open({ type: 'filters' })} />
      </div>
      <div className="KitBudget" aria-label="Бюджет снаряжения">
        {!!data.jobs?.length && <EmbeddedSelect aria-label="Роль для примерки" value={data.job}
          onChange={event => act('job', { value: event.target.value })}>
          {!data.jobs.some(job => job.id === data.job) && <option value={data.job || ''}>Выберите роль</option>}
          {data.jobs.map(job => <option value={job.id} key={job.id}>{job.name}</option>)}
        </EmbeddedSelect>}
        {showRole && data.maxJobPoints > 0 && <span title="Очки формы"><small>Очки формы</small>
          <b>{data.jobPoints} / {data.maxJobPoints}</b></span>}
        {showPersonal && <span title="Очки снаряжения"><small>Очки снаряжения</small><b>{data.points} / {data.maxPoints}</b></span>}
        {showRole && data.cost != null && <span className="KitMoney"><small>Стоимость</small><b>{data.cost}</b></span>}
        {showRole && openJobs && <Action className="KitJobs" name="К профессиям" icon="back"
          onClick={openJobs}><span>К ролям</span></Action>}
      </div>
      {special && data.specialTraitId && showTrait &&
        <div className="KitGate" data-ready={!!data.specialTraitSelected}>
          <SymbolIcon icon={data.specialTraitSelected ? 'check' : 'trait'} />
          <span>{data.specialTraitName}</span>
          <Action title={data.specialTraitName} onClick={() => showTrait(data.specialTraitId)}>
            {data.specialTraitSelected ? 'К черте' : 'Выбрать черту'}
          </Action>
        </div>}
      <div className="KitSearch">
        <div className="GraphiteSearch">
          <SymbolIcon icon="search" />
          <input type="search" aria-label="Поиск снаряжения" placeholder={search} value={query}
            onKeyDown={recoverCyrillicEl} onChange={event => {
              setQuery(event.target.value);
              setLimits(previous => ({ ...previous, search: pageSize }));
            }} />
          {query && <Action icon="cross" name="Очистить поиск" onClick={() => setQuery('')} />}
        </div>
        <Action aria-pressed={selectedOnly} icon="check" name={'Выбрано · ' + catalog.selected.length}
          onClick={() => { setSelectedOnly(!selectedOnly); setQuery(''); }}>
          <span>Выбрано · </span>{catalog.selected.length}
        </Action>
      </div>
    </div>
    <div className="KitLibrary" data-grouped={withCategories}>
      {withCategories && <>
        <nav className="KitCategories" aria-label="Категории снаряжения" ref={sidebar}
          onScroll={event => offsets.current.set(sourceKey, event.currentTarget.scrollTop)}>
          <div className="GraphiteKicker">Категории</div>
          {groups.map(group => <button type="button" key={group.id} aria-pressed={!selectedOnly && group.id === (branch?.id || '')}
            onClick={() => chooseGroup(group.id)}>
            <span>{group.name}</span><small>{group.items.length}</small>
          </button>)}
        </nav>
        <EmbeddedSelect className="KitCategoryMenu" aria-label="Категория снаряжения" value={branch?.id || ''}
          onChange={event => chooseGroup(event.target.value)}>
          {groups.map(group => <option key={group.id} value={group.id}>{[group.name, group.items.length, limitText(group)].filter(Boolean).join(' · ')}</option>)}
        </EmbeddedSelect>
      </>}
      <div className="KitPage">
        <div className="KitPageTitle"><strong>{pageTitle}</strong>
          <small>{limitText(branch) || (showRole ? 'Цена' : 'Очки')}</small>
        </div>
        <div className="EquipmentBrowser__results" ref={results} role="region" tabIndex={0} aria-label="Список снаряжения"
          onScroll={event => { if (!searching) offsets.current.set(viewKey, event.currentTarget.scrollTop); }}>
          {branch?.children.length > 1 && <EmbeddedSelect aria-label="Подкатегория" value={leaf?.id || ''}
            onChange={event => setSubgroup(event.target.value)}>
            <option value="">Все подкатегории</option>
            {branch.children.map(child => <option key={child.id} value={child.id}>{child.name}</option>)}
          </EmbeddedSelect>}
          {!matches.length && <div className="KitEmpty" role="status">
            {selectedOnly && !searching ? 'Нет выбранных вещей' : 'Ничего не найдено'}
            {blocked && <Action icon="eye" onClick={() => setUnavailable(true)}>Показать недоступные</Action>}
            {inSlot && <Action onClick={resetSlot}>Все слоты</Action>}
          </div>}
          <div className="EquipmentBrowser__grid" aria-label="Каталог снаряжения">
            {matches.slice(0, visibleCount).map(entry => {
              const categoryName = catalog.leaves.get(groupId(entry))?.name;
              const caption = !branch && entry.jobItem
                ? [categoryName, limitText(entry)].filter(Boolean).join(' · ')
                : !branch || (branch.children.length > 1 && !leaf) ? categoryName : '';
              return <ItemRow key={equipmentKey(entry)} item={entry} caption={caption}
                act={act} open={open} showTrait={showTrait} linkedTrait={special && data.specialTraitId} />;
            })}
          </div>
          {visibleCount < matches.length && <div ref={sentinel}>
            <Action icon="down" onClick={grow}>Показать ещё · {matches.length - visibleCount}</Action>
          </div>}
        </div>
      </div>
    </div>
    {modal?.type === 'filters' && <Panel title="Снаряжение" close={close}>
      <div className="KitCosts">
        <span>Счёт персонажа</span><strong>{data.balance}</strong>
        <span>Стоимость снаряжения</span><strong>{data.cost}</strong>
        <span>Очки снаряжения</span><strong>{data.points} / {data.maxPoints}</strong>
        {data.maxJobPoints > 0 && <><span>Очки формы</span><strong>{data.jobPoints} / {data.maxJobPoints}</strong></>}
      </div>
      {data.customRoleName && <label>Имя для этой роли<input type="text" defaultValue={data.roleName || ''}
        onKeyDown={event => {
          if (event.nativeEvent.isComposing || recoverCyrillicEl(event)) return;
          // Commit before Escape unmounts the panel, just as a click outside does.
          if (event.key === 'Enter' || event.key === 'Escape') event.currentTarget.blur();
        }}
        maxLength={data.maxRoleNameLength} onBlur={event => {
          if (event.target.value !== (data.roleName || '')) act('role-name', { value: event.target.value });
        }} /></label>}
      {!inSlot && <Action icon="box" aria-pressed={scope === 'all'} onClick={() => {
        changeScope(scope === 'all' ? 'role' : 'all'); close();
      }}>Все разделы вместе</Action>}
      {!special && <Action icon="eye" aria-pressed={unavailable} onClick={() => setUnavailable(!unavailable)}>
        Показать недоступные
      </Action>}
      <Action className="is-danger" onClick={() => { act('remove-unavailable'); close(); }}>Убрать недоступные личные вещи</Action>
      <Action onClick={close}>Готово</Action>
    </Panel>}
    {item && <Panel title={itemName(item)} close={close}>
      <EditItem item={item} act={act} close={close} />
    </Panel>}
    {modal?.type === 'pack' && <BackpackWindows key={backpack?.container || ''} data={backpack} act={act}
      dialogId={backpackId} showUnavailable={unavailable} onClose={() => {
        act('backpack-close'); close(); backpackButton.current?.focus({ preventScroll: true });
      }} />}
  </div>;
};

export const EquipmentBrowser = memo(props =>
  <Browse key={props.characterSlot} {...props} />
);
