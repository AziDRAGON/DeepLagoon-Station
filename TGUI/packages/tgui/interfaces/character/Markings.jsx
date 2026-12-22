import { memo, useEffect, useMemo, useRef, useState } from 'react';
import { EmbeddedSelect } from '../../components/EmbeddedSelect';
import { LazySprite } from '../../components/LazySprite';
import { recoverCyrillicEl } from '../../components/recoverCyrillicEl';
import { filter as fuzzyFilter } from '../fuzzySearch';
import { Action, SymbolIcon } from './Controls';
import './Markings.scss';

const typeNames = { Tail: 'Хвост', Snout: 'Морды', Ears: 'Уши', Antennae: 'Антенны', Wings: 'Крылья' };
const batch = 24;
const empty = [];
const defaults = { query: '', category: '', type: '', race: '' };
const categoryKey = item => item.categoryId || item.combinationCategory || item.category;

// The client already applies visibility, species and sex restrictions. Index
// only its catalogue, independently of colour changes and inventory updates.
const indexOptions = options => {
  const categories = new Map(), types = new Map(), races = new Map();
  for (const option of options) {
    categories.set(categoryKey(option), option.category);
    if (option.typeId) types.set(option.typeId, typeNames[option.typeId] || option.typeId);
    for (const race of option.races || []) races.set(race.id, race.name);
  }
  return { categories, types, races: new Map([...races].sort((a, b) => a[1].localeCompare(b[1], 'ru'))) };
};

const MarkingTile = memo(({ option, chosen, inline, act }) => {
  const toggle = () => act('marking-toggle', { value: option.id });
  return <button type="button" className="cursor-interaction" data-marking-option={option.id}
    title={option.name} aria-pressed={chosen} onClick={toggle} onContextMenu={event => {
      if (chosen) { event.preventDefault(); toggle(); }
    }}>
    <div className="CharacterEditor__sprite">{option.iconId && <LazySprite id={option.iconId} />}</div>
    <span>{option.name}</span>
    {inline && chosen && <SymbolIcon icon="check" />}
  </button>;
});

export const MarkingChoices = ({ options, selected, picked, act }) => {
  const ids = picked || new Set(selected.map(item => item.id));
  return <div className="CharacterEditor__tiles">
    {options.map(option => <MarkingTile key={option.id} option={option} chosen={ids.has(option.id)}
      inline={!!picked} act={act} />)}
  </div>;
};

const FilterSelect = ({ label, all, items, value, change, disabled }) =>
  <EmbeddedSelect aria-label={label} value={value} disabled={disabled}
    onChange={event => change(event.target.value)}>
    <option value="">{all}</option>
    {[...items].map(([id, name]) => <option key={id} value={id}>{name}</option>)}
  </EmbeddedSelect>;

export const MarkingCatalog = ({ data, act, children }) => {
  const options = data.markingOptions || empty;
  const selected = data.markings || empty;
  const restricted = !!data.markingSpeciesRestricted;
  const { categories, types, races } = useMemo(() => indexOptions(options), [options]);
  const [filters, setFilters] = useState(defaults);
  const [filterOpen, setFilterOpen] = useState(false);
  const [collapsed, setCollapsed] = useState(false);
  const [limit, setLimit] = useState(batch);
  const input = useRef(null), list = useRef(null), more = useRef(null);
  const category = categories.has(filters.category) ? filters.category : '';
  const race = !restricted && races.has(filters.race) ? filters.race : '';
  const type = types.has(filters.type) ? filters.type : '';
  const { query } = filters;
  const filterCount = Number(!!race) + Number(!!type);
  const change = patch => {
    setFilters(previous => ({ ...previous, ...patch }));
    setLimit(batch);
    list.current.scrollTop = 0;
  };
  const matches = useMemo(() => {
    const subset = options.filter(item => (!category || categoryKey(item) === category)
      && (!type || item.typeId === type) && (!race || item.races?.some(entry => entry.id === race)));
    return query ? fuzzyFilter(subset, query, item => item.name + ' ' + item.id) : subset;
  }, [options, category, type, race, query]);
  const groups = useMemo(() => {
    const grouped = new Map();
    for (const option of matches) {
      const id = categoryKey(option);
      if (!grouped.has(id)) grouped.set(id, []);
      grouped.get(id).push(option);
    }
    return [...grouped];
  }, [matches]);
  const picked = useMemo(() => new Set(selected.map(item => item.id)), [selected]);
  const combined = new Set(data.combinedMarkingCategories?.map(item => item.id));
  const hasMore = limit < matches.length;
  // Keep the first render small. Re-observe the end after each batch so a
  // tall viewport can fill up without requiring a first scroll or a timer.
  useEffect(() => {
    const node = more.current;
    if (!node || !window.IntersectionObserver) return;
    const observer = new IntersectionObserver(entries => {
      if (node !== more.current || !entries.at(-1)?.isIntersecting || document.activeElement === node) return;
      observer.disconnect();
      setLimit(limit + batch);
    }, { root: list.current, rootMargin: '0px 0px 140px' });
    observer.observe(node);
    return () => observer.disconnect();
  }, [limit, hasMore, matches]);
  let remaining = limit;
  return <section className="CharacterEditor__anatomySelection GraphiteMarkings" aria-label="Выбор элементов"
    data-collapsed={collapsed}>
    <div className="GraphiteMarkingBrowser">
      <div className="GraphiteRow">
        <div className="GraphiteSearch">
          <SymbolIcon icon="search" />
          <input ref={input} type="search" aria-label="Поиск особенностей" placeholder="Поиск особенностей"
            value={query} onChange={event => change({ query: event.target.value })} onKeyDown={event => {
              if (recoverCyrillicEl(event, event.nativeEvent.isComposing) || event.nativeEvent.isComposing) return;
              if (event.key === 'Escape' && query) { event.preventDefault(); change({ query: '' }); }
              if (event.key === 'ArrowDown' || event.key === 'Enter') {
                event.preventDefault();
                list.current.querySelector('[data-marking-option]')?.focus();
              }
            }} />
          <small role="status" aria-label="Найдено">{matches.length}</small>
          {query && <Action name="Очистить поиск" icon="cross" onClick={() => {
            change({ query: '' }); input.current.focus();
          }} />}
        </div>
        <Action name="Фильтр" aria-expanded={filterOpen} aria-controls="marking-catalog-filter"
          icon="settings" onClick={() => setFilterOpen(!filterOpen)}>
          <span>Фильтр</span>{filterCount > 0 && <b>{filterCount}</b>}
        </Action>
      </div>
      {filterOpen && <div id="marking-catalog-filter" className="GraphiteMarkingFilters">
        <FilterSelect label="Тип элемента" all="Все типы" items={types} value={type} change={type => change({ type })} />
        <FilterSelect label="Расовая категория" all={restricted ? data.speciesName || data.species : 'Все расы'}
          items={races} disabled={restricted} value={race} change={race => change({ race })} />
        <Action name="Сбросить фильтры" icon="reset" disabled={!filterCount} onClick={() => change({ type: '', race: '' })} />
        {restricted && <small role="note">Для особенностей других рас нужна черта «Генная модификация».</small>}
      </div>}
      <nav className="GraphiteMarkingCategories" aria-label="Категории особенностей">
        <Action aria-pressed={!category} onClick={() => change({ category: '' })}>Все</Action>
        {[...categories].map(([id, name]) => <Action key={id} aria-pressed={category === id}
          onClick={() => change({ category: id })}>{name}</Action>)}
        <FilterSelect label="Категория особенностей" all="Все категории" items={categories}
          value={category} change={category => change({ category })} />
      </nav>
      <div className="CharacterEditor__catalogContent" ref={list} role="region" aria-label="Каталог особенностей">
        {groups.map(([id, options]) => {
          if (remaining <= 0) return null;
          const visible = options.length <= remaining ? options : options.slice(0, remaining);
          remaining -= visible.length;
          const key = options[0].combinationCategory;
          return <section className="GraphiteMarkingGroup" key={id}>
            <header><strong>{categories.get(id)}</strong>
              {key && <label title="При отключении в каждом слоте останется верхний слой">
                <input type="checkbox" checked={combined.has(key)} aria-label={'Комбинировать: ' + categories.get(id)}
                  onChange={() => act('marking-combine', { value: key })} />Комбинировать
              </label>}
            </header>
            <MarkingChoices options={visible} picked={picked} act={act} />
          </section>;
        })}
        {!matches.length && <div className="GraphiteRow">
          <span role="status">Ничего не найдено</span>
          {(query || category || filterCount > 0) && <Action onClick={() => change(defaults)}>Показать все</Action>}
        </div>}
        {hasMore && <Action ref={more} className="GraphiteMore" icon="down" onClick={() => {
          setLimit(limit + batch);
          requestAnimationFrame(() => list.current?.querySelectorAll('[data-marking-option]')[limit]?.focus());
        }}>Показать ещё · {matches.length - limit}</Action>}
      </div>
    </div>
    <div className="GraphiteMarkingSelection">
      <header className="GraphiteRow">
        <Action aria-expanded={!collapsed} icon="down" onClick={() => setCollapsed(!collapsed)}>Выбрано · {selected.length}</Action>
        <Action name="Отменить изменения особенностей и татуировок" disabled={!data.canUndoAppearance}
          icon="reset" onClick={() => act('appearance-undo')} />
        <Action name="Вернуть изменения особенностей и татуировок" disabled={!data.canRedoAppearance}
          icon="reset" className="is-redo" onClick={() => act('appearance-redo')} />
      </header>
      {!collapsed && (selected.length ? children :
        <small>Выберите особенность, чтобы настроить её цвет и положение.</small>)}
    </div>
  </section>;
};
